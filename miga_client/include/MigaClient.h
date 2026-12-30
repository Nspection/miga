#pragma once

#include "Logger.h"
#include "ConfigManager.h"
#include "NetworkRuntime.h"
#include <condition_variable>
#include <cstdint>
#include <mutex>
#include <unordered_set>
#include <vector>

class CMigaClient {
private:
    Logger m_Logger;
    ConfigManager m_Config;
    NetworkRuntime m_NetworkRuntime;
    bool m_StopRequested = false;
    std::uint32_t m_TunnelCommand = 0;
    bool m_CommandBusy = false;
    std::string m_AppliedRevision;
    std::uint32_t StartTunnel(bool filter, const std::string& requiredRevision = {});
    enum class Cleanup { None, Runtime, Disconnect, Dns };
    Cleanup m_Cleanup = Cleanup::None; // Owned by the serial service command loop.
    std::uint32_t FinishCleanup();
    std::uint32_t StopTunnel(bool disconnect = false);
    std::mutex m_ServiceMutex;
    std::condition_variable m_ServiceWake;
    std::unordered_set<std::string> m_RememberedNegotiations;
    void RememberNegotiatedProtocols();

public:
    CMigaClient();
    ~CMigaClient();

    bool Initialize(const std::string& configPath, bool consoleOutput);
    void RunConsole();
    std::uint32_t RunService(bool (*reportReady)(), void (*reportStopping)());
    void Stop();

    void RequestStop();
    std::uint32_t RequestTunnelCommand(std::uint32_t command);
    void ReloadConfig();

    Logger& GetLogger();
};

extern CMigaClient* g_Client;
