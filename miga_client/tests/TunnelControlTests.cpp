#include <winsock2.h>
#include "MigaClient.h"
#include "ServiceManager.h"
#include "TunnelControl.h"
#include "ProtocolProfiles.h"
#include <filesystem>
#include <future>

namespace {
std::mutex gate;
std::condition_variable changed;
std::wstring mode;
std::wstring state;
std::string events;
std::atomic<bool> running{false};
std::atomic<bool> failed{false};
bool driverReady = false;
bool historyInitialized = false;
bool configured = false;
bool flushOk = true;
int transientFailures = 0;
bool writeOk = true;
bool closeOk = true;

void Check(bool value, const char* reason) {
    if (!value) { std::cerr << reason << std::endl; std::exit(1); }
}

void Await(const std::wstring& expected) {
    std::unique_lock lock(gate);
    const bool received = changed.wait_for(lock, std::chrono::seconds(3), [&] { return state.ends_with(expected); });
    if (!received) std::wcerr << L"expected " << expected << L", got " << state << std::endl;
    Check(received, "tunnel did not publish the expected transition");
}
}

namespace miga::service {
std::wstring choice;
std::wstring captureStart;
std::wstring TestRead(const wchar_t* name) {
    if (std::wstring(name) == L"CaptureStart") return captureStart;
    return std::wstring(name) == L"CaptureChoice" ? choice : mode;
}
DWORD TestWrite(const wchar_t* name, const std::wstring& value) {
    std::lock_guard lock(gate);
    if (std::wstring(name) == L"CaptureBoot")
        Check(historyInitialized, "capture boot timestamp invalidated legacy Fake IP history");
    if (std::wstring(name) == L"Mode") {
        if (!writeOk) return ERROR_ACCESS_DENIED;
        mode = value;
    }
    else if (std::wstring(name) == L"CaptureChoice") choice = value;
    else if (std::wstring(name) == L"CaptureStart") captureStart = value;
    else if (std::wstring(name) == L"Status") state = value;
    changed.notify_one();
    return ERROR_SUCCESS;
}
}

#define ReadSetting TestRead
#define WriteSetting TestWrite
#include "../src/MigaClient.cpp"

Logger::Logger() = default;
Logger::~Logger() = default;
void Logger::log(int, const std::string&, std::chrono::system_clock::time_point) {}
void Logger::enable(int, bool) {}
void Logger::startAsync() {}
ConfigManager::ConfigManager(Logger*, std::function<bool(const std::string&, miga::runtime::ProfileEndpoint&)>) {}
bool ConfigManager::Load(const std::string&) { m_Revision = "test"; return configured; }
int ConfigManager::GetLogLevel() const { return 0; }
struct NetworkRuntime::Impl {};
NetworkRuntime::NetworkRuntime(ConfigManager*, Logger*) {}
NetworkRuntime::~NetworkRuntime() = default;
void NetworkRuntime::EnableServiceHistory() { historyInitialized = true; }
bool NetworkRuntime::Start() { return false; }
unsigned long NetworkRuntime::StartSyntheticGuard() { return ERROR_SUCCESS; }
unsigned long NetworkRuntime::StopSyntheticGuard() { return ERROR_SUCCESS; }
unsigned long NetworkRuntime::Disconnect(const std::string&) { return Stop(); }
bool NetworkRuntime::HasSyntheticGuard() const { return false; }
bool NetworkRuntime::HasSyntheticHistory() const { return false; }
void NetworkRuntime::RevokeSyntheticUdp() {}
bool NetworkRuntime::StartFromConfig(bool filter) { events += filter ? "filter " : "start "; running = true; return true; }
const char* NetworkRuntime::ProbeCapture() { return driverReady ? "ready" : "missing"; }
bool NetworkRuntime::CaptureFailed() const { return failed; }
bool NetworkRuntime::CaptureReceiving() const { return running; }
bool NetworkRuntime::CaptureSending() const { return false; }
unsigned long NetworkRuntime::Stop() {
    events += "stop ";
    running = false;
    return closeOk ? ERROR_SUCCESS : ERROR_BUSY;
}
bool NetworkRuntime::IsRunning() const { return running; }
bool NetworkRuntime::IsFullRouting() const { return false; }
bool NetworkRuntime::ReloadConfig(const std::string&, std::string* revision) {
    events += "reload "; *revision = "updated"; return true;
}
void NetworkRuntime::RememberNegotiatedProfiles(std::unordered_set<std::string>&) const {}
bool ServiceManager::FlushDnsCache() {
    events += "flush ";
    if (flushOk && !transientFailures) return true;
    if (transientFailures) --transientFailures;
    SetLastError(ERROR_GEN_FAILURE);
    return false;
}
ProtocolProfiles::~ProtocolProfiles() = default;
void ProtocolProfiles::StartStorage() {}
void ProtocolProfiles::Stop() {}

int main() {
    namespace fs = std::filesystem;
    const auto path = fs::path("tunnel-test-" + std::to_string(GetCurrentProcessId()));
    Check(fs::create_directory(path), "test directory");
    fs::current_path(path);
    CMigaClient client;
    auto service = std::async(std::launch::async, [&] { return client.RunService([] { return true; }, [] {}); });
    Await(L":1:1:0");
    Check(events.empty(), "idle controller touched the network");
    auto send = [&](DWORD command) { Check(!client.RequestTunnelCommand(command), "control rejected"); };
    send(129);
    Await(L":3:1:13");
    Check(!running && mode.empty() && !fs::exists(appliedConfig), "missing configuration changed unset intent");
    configured = true;
    events.clear();
    send(129);
    Await(L":5:4:0");
    Check(events == "start flush " && fs::exists(appliedConfig) && mode == L"running", "start DNS or receipt");
    send(128);
    Await(L":6:4:0");
    send(130);
    Await(L":8:1:0");
    Check(events == "start flush reload flush stop flush " && !fs::exists(appliedConfig) && mode == L"stopped",
        "stop must flush DNS after network shutdown");
    flushOk = false;
    send(129);
    Await(L":10:1:31");
    Check(!running && !fs::exists(appliedConfig), "failed flush must not confirm startup");
    flushOk = true;
    events.clear();
    send(129);
    Await(L":12:4:0");
    writeOk = false;
    events.clear();
    send(130);
    Await(L":14:4:5");
    Check(running && mode == L"running" && events.empty(), "failed mode write tore down the tunnel");
    writeOk = true;
    flushOk = false;
    send(130);
    Await(L":16:1:1237");
    Check(!running && mode == L"stopped" && !fs::exists(appliedConfig), "DNS failure left the tunnel active");
    Check(events == "stop flush flush flush ", "DNS retries were not bounded or repeated teardown");
    events.clear();
    flushOk = true;
    send(130);
    Await(L":18:1:0");
    Check(events == "flush ", "disconnect retry acknowledged success without retrying just DNS");
    events.clear();
    send(129);
    Await(L":20:4:0");
    closeOk = false;
    events.clear();
    send(130);
    Await(L":22:1:1237");
    Check(events == "stop stop stop ", "cleanup flushed DNS before releasing the runtime");
    events.clear();
    send(129);
    Await(L":24:1:170");
    Check(!running && events == "stop stop stop ", "started a tunnel over unresolved handles");
    closeOk = true;
    events.clear();
    send(129);
    Await(L":26:4:0");
    Check(events == "stop flush start flush ", "cleanup did not finish before reconnect");
    events.clear();
    transientFailures = 1;
    send(130);
    Await(L":28:1:0");
    Check(!running && events == "stop flush flush ", "temporary DNS failure repeated teardown");
    events.clear();
    send(130);
    Await(L":30:1:0");
    Check(events.empty(), "repeated disconnect touched a clean runtime");
    send(129);
    Await(L":32:4:0");
    events.clear();
    client.RequestStop();
    Check(service.get() == ERROR_SUCCESS && mode == L"running" && events == "stop flush ",
        "SCM shutdown must preserve desired state and flush DNS");
    // A service restart after an update must preserve the previously enabled VPN
    // even when configuration is temporarily unavailable.
    configured = false;
    state.clear();
    CMigaClient restarted;
    auto retry = std::async(std::launch::async, [&] { return restarted.RunService([] { return true; }, [] {}); });
    Await(L":3:1:13");
    Check(!running && mode == L"running" && !fs::exists(appliedConfig), "failed restart lost VPN intent");
    Check(!restarted.RequestTunnelCommand(130), "disconnect after failed restart rejected");
    Await(L":5:1:0");
    Check(mode == L"stopped", "manual disconnect must clear VPN intent");
    restarted.RequestStop();
    Check(retry.get() == ERROR_SUCCESS, "shutdown after failed restart");
    using miga::service::CaptureChoice;
    using miga::service::choice;
    Check(CaptureChoice::Parse(L"1:7:winpkfilter:0").WantsFilter(), "valid preference rejected");
    Check(!CaptureChoice::Parse(L"1:7:winpkfilter:1").WantsFilter(), "held preference retried");
    for (const auto* bad : {L"",L"2:7:winpkfilter:0",L"1:-1:winpkfilter:0",L"1:3x:winpkfilter:0",L"1:2:windivert:1",L"1:3:winpkfilter:00"})
        Check(!CaptureChoice::Parse(bad).revision, "corrupt preference accepted");
    state.clear(); mode = L"stopped"; configured = true; choice = L"1:9:winpkfilter:0";
    CMigaClient fallback;
    auto run = std::async(std::launch::async, [&] { return fallback.RunService([] { return true; }, [] {}); });
    Await(L":1:1:0");
    Check(!fallback.RequestTunnelCommand(131), "versioned connect rejected");
    Await(L":3:4:0");
    Check(running && choice == L"1:10:winpkfilter:1", "missing filter did not hold preference and restore WinDivert");
    Check(!fallback.RequestTunnelCommand(130), "stop rejected");
    Await(L":5:1:0");
    fallback.RequestStop();
    Check(run.get() == ERROR_SUCCESS, "fallback shutdown");
    state.clear(); events.clear(); mode = L"running"; driverReady = true;
    choice = L"1:11:winpkfilter:0";
    CMigaClient recovered;
    auto resumed = std::async(std::launch::async, [&] { return recovered.RunService([] { return true; }, [] {}); });
    Await(L":3:4:0");
    Check(events == "filter flush " && choice == L"1:13:winpkfilter:0", "restart lost adapter preference");
    failed = true;
    running = false;
    Await(L":5:4:0");
    Check(events == "filter flush stop flush start flush " && choice == L"1:14:winpkfilter:1",
        "active capture loss must release before fallback and prevent repeated attempts");
    Check(!recovered.RequestTunnelCommand(130), "manual disconnect after recovery rejected");
    Await(L":7:1:0");
    recovered.RequestStop();
    Check(resumed.get() == ERROR_SUCCESS && mode == L"stopped", "manual off lost after recovery");
    miga::service::CaptureSession session;
    Check(session.Initialize(), "session boot");
    nlohmann::json save = {{"id",std::string(32,'b')},{"action","save"},{"preference","windivert"},{"held",false},{"revision",14}};
    auto yes = [] { return true; };
    auto repeat = [&] { return session.Request(save, [] { return "missing"; }, yes, yes, yes); };
    Check(repeat().at("ok") == true, "save failed");
    Check(session.Publish("pending") && session.Publish("active","windivert","test"), "publish failed");
    auto replay = repeat();
    Check(replay.at("generation") == 1 && replay.at("snapshot").at("Revision") == 15, "stale replay or duplicate write");
    choice = L"1:16:winpkfilter:0";
    Check(repeat().at("error") == "conflict", "superseded request acknowledged");
    fs::current_path("..");
    Check(fs::remove(path), "receipt cleanup");
    std::cout << "Tunnel control, retries, DNS ordering, receipts and SCM shutdown passed\n";
}
