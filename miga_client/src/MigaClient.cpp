#include <winsock2.h>
#include "MigaClient.h"
#include "ServiceManager.h"
#include "TunnelControl.h"
#include "CaptureSession.h"
#include "ProtocolProfiles.h"
#include <chrono>
#include <fstream>

using namespace std;

namespace {
// A console test and an installed service must never both own NETWORK.
struct CaptureLease {
    HANDLE handle = nullptr;
    bool Acquire() {
        if (handle) return true;
        handle = CreateMutexW(nullptr, FALSE, L"Global\\MIGA.NetworkCapture.v1");
        if (!handle) return false;
        const DWORD result = WaitForSingleObject(handle, 0);
        if (result == WAIT_OBJECT_0 || result == WAIT_ABANDONED) return true;
        CloseHandle(handle); handle = nullptr;
        return false;
    }
    void Release() {
        if (handle) { ReleaseMutex(handle); CloseHandle(handle); handle = nullptr; }
    }
    ~CaptureLease() { Release(); }
};
constexpr wchar_t appliedConfig[] = L"config.applied.sha256";
constexpr wchar_t temporaryReceipt[] = L"config.applied.sha256.tmp";

bool RecordAppliedConfig(const std::string& revision, bool fullRouting) {
    std::ofstream receipt(temporaryReceipt, std::ios::binary | std::ios::trunc);
    static unsigned long long sequence = 0;
    receipt << revision << '\n' << GetCurrentProcessId() << ':' << ++sequence
        << "\nrouting_mode=" << (fullRouting ? "full" : "split");
    receipt.close();
    // A concurrent reader can briefly deny replacement after the new policy is live.
    // Retry publication only, never reapply the configuration or advance its sequence.
    if (receipt) {
        for (DWORD delay = 5; ; delay *= 2) {
            if (MoveFileExW(temporaryReceipt, appliedConfig, MOVEFILE_REPLACE_EXISTING)) return true;
            const auto error = GetLastError();
            if (delay > 160 || (error != ERROR_SHARING_VIOLATION && error != ERROR_ACCESS_DENIED &&
                error != ERROR_LOCK_VIOLATION)) break;
            Sleep(delay);
        }
    }
    DeleteFileW(temporaryReceipt);
    return false;
}
}

CMigaClient::CMigaClient()
    : m_Config(&m_Logger)
    , m_NetworkRuntime(&m_Config, &m_Logger) {
    m_Logger.log(LOGGER_LEVEL_INFO, "client_created");
}

CMigaClient::~CMigaClient() {
    Stop();
    m_Logger.log(LOGGER_LEVEL_INFO, "client_destroyed");
}

bool CMigaClient::Initialize(const string& configPath, bool consoleOutput) {
    m_Logger.log(LOGGER_LEVEL_INFO, "client_initializing");

    if (!m_Config.Load(configPath)) {
        m_Logger.log(LOGGER_LEVEL_ERROR, "config_load_failed");
        return false;
    }

    m_Logger.enable(m_Config.GetLogLevel(), consoleOutput);
    m_Logger.startAsync();

    m_Logger.log(LOGGER_LEVEL_INFO, "client_initialized");
    return true;
}

void CMigaClient::RunConsole() {
    m_Logger.log(LOGGER_LEVEL_INFO, "client_starting mode=console");

    CaptureLease owner;
    if (!owner.Acquire() || !m_NetworkRuntime.Start())
        return;

    m_Logger.log(LOGGER_LEVEL_INFO, "client_running mode=console stop_action=press_enter");
    cin.get();

    Stop();
}

std::uint32_t CMigaClient::StartTunnel(bool filter, const std::string& requiredRevision) {
    if (!Initialize(CONFIG_FILE_NAME, false)) {
        m_NetworkRuntime.RevokeSyntheticUdp();
        return ERROR_INVALID_DATA;
    }
    if (!requiredRevision.empty() && m_Config.GetRevision() != requiredRevision) {
        m_NetworkRuntime.RevokeSyntheticUdp();
        return ERROR_REVISION_MISMATCH;
    }
    if (!m_NetworkRuntime.StartFromConfig(filter)) return ERROR_NOT_READY;
    if (!ServiceManager::FlushDnsCache()) {
        m_Logger.log(LOGGER_LEVEL_WARNING, "dns_cache_flush_failed error=" + std::to_string(GetLastError()));
        return ERROR_GEN_FAILURE;
    }
    if (!RecordAppliedConfig(m_Config.GetRevision(), m_NetworkRuntime.IsFullRouting())) return ERROR_WRITE_FAULT;
    if (!m_NetworkRuntime.IsRunning()) return ERROR_NOT_READY;
    m_AppliedRevision = m_Config.GetRevision();
    std::lock_guard lock(m_ServiceMutex);
    if (m_StopRequested || m_TunnelCommand == miga::service::Disconnect) return ERROR_CANCELLED;
    return miga::service::WriteSetting(L"Mode", L"running");
}

std::uint32_t CMigaClient::StopTunnel(bool disconnect) {
    m_Cleanup = disconnect ? Cleanup::Disconnect : Cleanup::Runtime;
    m_RememberedNegotiations.clear();
    DeleteFileW(appliedConfig);
    return FinishCleanup();
}

std::uint32_t CMigaClient::FinishCleanup() {
    // Keep retries on the command thread. No delayed flush may cross a new Connect.
    DWORD error = ERROR_SUCCESS;
    for (unsigned attempt = 0; attempt < 3 && m_Cleanup != Cleanup::None; ++attempt) {
        if (attempt) Sleep(50 * attempt);
        if (m_Cleanup == Cleanup::Runtime || m_Cleanup == Cleanup::Disconnect) {
            error = m_Cleanup == Cleanup::Disconnect ? m_NetworkRuntime.Disconnect(m_AppliedRevision) : m_NetworkRuntime.Stop();
            if (error != ERROR_SUCCESS) {
                m_Logger.log(LOGGER_LEVEL_WARNING, "tunnel_release_failed error=" + std::to_string(error));
                continue;
            }
            m_Cleanup = Cleanup::Dns;
        }
        if (ServiceManager::FlushDnsCache()) {
            m_Cleanup = Cleanup::None;
            return ERROR_SUCCESS;
        }
        error = GetLastError();
        if (!error) error = ERROR_GEN_FAILURE;
        m_Logger.log(LOGGER_LEVEL_WARNING, "dns_cache_flush_failed error=" + std::to_string(error));
    }
    return error;
}

std::uint32_t CMigaClient::RunService(bool (*reportReady)(), void (*reportStopping)()) {
    using namespace miga::service;
    DeleteFileW(appliedConfig);
    CaptureLease owner;
    CaptureSession capture;
    // The legacy-address guard reads the Tunnel key's last-write time.
    // Writing CaptureBoot first would disable Fake IP even on a clean reboot.
    m_NetworkRuntime.EnableServiceHistory();
    if (!capture.Initialize()) return ERROR_WRITE_FAULT;
    bool filter = false;
    ProtocolProfiles storage;
    storage.captureControl = [&](const std::string& line) {
        return capture.Request(nlohmann::json::parse(line), [] { return NetworkRuntime::ProbeCapture(); },
            [&] { return m_NetworkRuntime.IsRunning(); },
            [&] { return m_NetworkRuntime.CaptureReceiving(); },
            [&] { return m_NetworkRuntime.CaptureSending(); }).dump();
    };
    storage.StartStorage();
    unsigned long long sequence = 0;
    auto publish = [&](DWORD state, DWORD error = ERROR_SUCCESS) {
        return WriteSetting(L"Status", std::to_wstring(GetCurrentProcessId()) + L":" + std::to_wstring(++sequence)
            + L":" + std::to_wstring(state) + L":" + std::to_wstring(error));
    };
    bool active = false;
    DWORD guardError = ERROR_SUCCESS;
    if (m_NetworkRuntime.HasSyntheticHistory())
        guardError = owner.Acquire() ? m_NetworkRuntime.StartSyntheticGuard() : ERROR_BUSY;
    if (ReadSetting(L"Mode") == L"running")
        m_TunnelCommand = ReadSetting(L"CaptureStart") == L"v1" ? ConnectWithCapture : Connect;
    DWORD result = publish(m_TunnelCommand ? SERVICE_START_PENDING : SERVICE_STOPPED, guardError);
    if (result != ERROR_SUCCESS || !reportReady()) {
        m_NetworkRuntime.StopSyntheticGuard();
        return result == ERROR_SUCCESS ? ERROR_NOT_READY : result;
    }
    std::unique_lock lock(m_ServiceMutex);
    while (!m_StopRequested) {
        m_ServiceWake.wait_for(lock, std::chrono::seconds(1), [this] { return m_StopRequested || m_TunnelCommand; });
        if (m_StopRequested) break;
        auto command = m_TunnelCommand;
        m_TunnelCommand = 0;
        const bool lost = active && !m_NetworkRuntime.IsRunning() && command != Disconnect;
        m_CommandBusy = command != 0 || lost;
        lock.unlock();
        DWORD error = ERROR_SUCCESS;
        if (command == Reload && !active) m_NetworkRuntime.RevokeSyntheticUdp();
        if (lost) {
            m_NetworkRuntime.RevokeSyntheticUdp();
            capture.Publish("lost");
            if (!filter || !m_NetworkRuntime.CaptureFailed()) {
                result = ERROR_GEN_FAILURE;
                break;
            }
            // Only a local adapter failure allows one recovery attempt. A manual
            // disconnect queued during cleanup always wins over the retry.
            result = publish(SERVICE_START_PENDING);
            if (result != ERROR_SUCCESS) break;
            const auto policy = m_AppliedRevision;
            const auto choice = CaptureChoice::Load();
            if (choice.WantsFilter() && (choice.revision == INT64_MAX ||
                !CaptureChoice{choice.revision + 1, choice.preference, true}.Save(choice.revision)))
                error = ERROR_WRITE_FAULT;
            capture.Publish("cleanup");
            const DWORD cleanup = StopTunnel();
            if (cleanup != ERROR_SUCCESS) error = cleanup;
            active = false;
            filter = false;
            {
                std::lock_guard check(m_ServiceMutex);
                if (m_StopRequested || m_TunnelCommand == Disconnect) error = ERROR_CANCELLED;
            }
            if (!error && (policy.empty() || !capture.Publish("pending"))) error = ERROR_INVALID_DATA;
            if (!error) {
                error = StartTunnel(false, policy);
                active = error == ERROR_SUCCESS;
                if (!active) StopTunnel();
            }
            if (!active && m_Cleanup == Cleanup::None && !m_NetworkRuntime.HasSyntheticGuard()) owner.Release();
            if (active) capture.Publish("active", "windivert", m_AppliedRevision);
            else capture.Publish(m_Cleanup == Cleanup::None ? "lost" : "cleanup");
            result = publish(active ? SERVICE_RUNNING : SERVICE_STOPPED, error);
            lock.lock();
            m_CommandBusy = false;
            if (result != ERROR_SUCCESS) break;
            continue;
        }
        if ((command == Connect || command == ConnectWithCapture) && !active) {
            if (!capture.Publish("pending")) { result = ERROR_WRITE_FAULT; break; }
            result = publish(SERVICE_START_PENDING);
            if (result != ERROR_SUCCESS) break;
            error = FinishCleanup();
            if (error == ERROR_SUCCESS) {
                if (!owner.Acquire()) error = ERROR_BUSY;
                if (!error && m_NetworkRuntime.HasSyntheticHistory()) error = m_NetworkRuntime.StartSyntheticGuard();
                if (!error) error = WriteSetting(L"CaptureStart", command == ConnectWithCapture ? L"v1" : L"legacy");
                auto choice = CaptureChoice::Load();
                filter = command == ConnectWithCapture && choice.WantsFilter();
                if (!error && filter) {
                    // Keep an interrupted or rejected activation on WinDivert until explicit retry.
                    auto held = choice;
                    held.held = true;
                    if (held.revision == INT64_MAX || ++held.revision == INT64_MAX || !held.Save(choice.revision))
                        error = ERROR_RETRY;
                    else {
                        choice = held;
                        filter = std::string_view(NetworkRuntime::ProbeCapture()) == "ready";
                    }
                }
                if (!error) {
                    std::lock_guard check(m_ServiceMutex);
                    if (m_StopRequested || m_TunnelCommand == Disconnect) error = ERROR_CANCELLED;
                }
                if (!error) error = StartTunnel(filter);
                if (filter && error == ERROR_NOT_READY && m_NetworkRuntime.CaptureFailed()) {
                    const auto policy = m_Config.GetRevision();
                    if (StopTunnel() == ERROR_SUCCESS && !policy.empty()) {
                        bool allowRetry;
                        { std::lock_guard check(m_ServiceMutex); allowRetry = !m_StopRequested && m_TunnelCommand != Disconnect; }
                        if (allowRetry && capture.Publish("pending")) {
                            filter = false;
                            error = StartTunnel(false, policy);
                        }
                    }
                }
                if (!error && filter) {
                    // A later explicit choice wins. Never overwrite it with a stale completion.
                    CaptureChoice confirmed{choice.revision + 1, "winpkfilter", false};
                    if (!confirmed.Save(choice.revision) && CaptureChoice::Load().revision == choice.revision)
                        error = ERROR_WRITE_FAULT;
                }
                active = error == ERROR_SUCCESS;
                // Preserve the last requested mode when runtime startup fails. The
                // separate status reports this failure, and explicit Disconnect clears Mode.
                if (!active && owner.handle && m_Cleanup == Cleanup::None) StopTunnel();
            }
        } else if (command == Disconnect) {
            capture.Publish("cleanup");
            result = publish(SERVICE_STOP_PENDING);
            if (result != ERROR_SUCCESS) break;
            error = WriteSetting(L"Mode", L"stopped");
            if (error == ERROR_SUCCESS) {
                error = active ? StopTunnel(true) : FinishCleanup();
                active = false;
            }
            else m_Logger.log(LOGGER_LEVEL_WARNING, "disconnect_mode_write_failed error=" + std::to_string(error));
        } else if (!active && command && m_Cleanup != Cleanup::None) {
            error = FinishCleanup();
        } else if (command == Reload && active) {
            if (!capture.Publish("pending")) { result = ERROR_WRITE_FAULT; break; }
            ReloadConfig();
        } else if (!command && active) {
            RememberNegotiatedProtocols();
        }
        lock.lock();
        // Preserve the four-field receipt. A failed disconnect remains retryable
        // after reopening Agent. The original Win32 cause is in the service log.
        if (!active && m_Cleanup != Cleanup::None && command == Disconnect) error = ERROR_RETRY;
        if (command) {
            if (command == Disconnect && !active && m_Cleanup == Cleanup::None && !m_NetworkRuntime.HasSyntheticHistory())
                m_NetworkRuntime.StopSyntheticGuard();
            if (!active && m_Cleanup == Cleanup::None && !m_NetworkRuntime.HasSyntheticGuard()) owner.Release();
            if (active) capture.Publish("active", filter ? "winpkfilter" : "windivert", m_AppliedRevision);
            else capture.Publish(m_Cleanup != Cleanup::None ? "cleanup" : error ? "unknown" : "off");
            result = publish(active ? SERVICE_RUNNING : SERVICE_STOPPED, error);
        }
        m_CommandBusy = false;
        if (result != ERROR_SUCCESS) break;
    }
    if (lock.owns_lock()) lock.unlock();
    capture.Publish("cleanup");
    reportStopping();
    storage.Stop();
    m_NetworkRuntime.RevokeSyntheticUdp();
    if (active) StopTunnel();
    else FinishCleanup();
    const auto closeGuard = m_NetworkRuntime.StopSyntheticGuard();
    if (result == ERROR_SUCCESS) result = closeGuard;
    return result;
}

void CMigaClient::Stop() {
    RequestStop();
    m_Logger.log(LOGGER_LEVEL_INFO, "client_stopping");
    m_NetworkRuntime.Stop();
    m_Logger.log(LOGGER_LEVEL_INFO, "client_stopped");
}

void CMigaClient::RequestStop() {
    {
        std::lock_guard lock(m_ServiceMutex);
        m_StopRequested = true;
    }
    m_ServiceWake.notify_one();
}

std::uint32_t CMigaClient::RequestTunnelCommand(std::uint32_t command) {
    {
        std::lock_guard lock(m_ServiceMutex);
        if (m_StopRequested) return ERROR_SERVICE_CANNOT_ACCEPT_CTRL;
        if (command != miga::service::Disconnect && (m_CommandBusy || m_TunnelCommand))
            return ERROR_SERVICE_CANNOT_ACCEPT_CTRL;
        m_TunnelCommand = command;
    }
    m_ServiceWake.notify_one();
    return NO_ERROR;
}

void CMigaClient::RememberNegotiatedProtocols() {
    m_NetworkRuntime.RememberNegotiatedProfiles(m_RememberedNegotiations);
}

void CMigaClient::ReloadConfig() {
    m_Logger.log(LOGGER_LEVEL_INFO, "config_reloading");
    m_NetworkRuntime.RevokeSyntheticUdp();
    std::string revision;
    if (!m_NetworkRuntime.ReloadConfig(CONFIG_FILE_NAME, &revision)) {
        m_Logger.log(LOGGER_LEVEL_ERROR, "config_reload_failed");
        return;
    }
    if (!ServiceManager::FlushDnsCache()) {
        const auto error = GetLastError();
        m_Logger.log(LOGGER_LEVEL_WARNING, "dns_cache_flush_failed error=" + std::to_string(error));
    }
    m_AppliedRevision = revision;
    if (!RecordAppliedConfig(revision, m_NetworkRuntime.IsFullRouting())) m_Logger.log(LOGGER_LEVEL_ERROR, "config_receipt_write_failed");
    m_Logger.log(LOGGER_LEVEL_INFO, "config_reloaded");
}
extern CMigaClient* g_Client;

Logger& CMigaClient::GetLogger() { return m_Logger; }
