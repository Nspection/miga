#pragma once

#include <memory>
#include <string>
#include <unordered_set>

class ConfigManager;
class Logger;

class NetworkRuntime {
public:
    NetworkRuntime(ConfigManager* configuration, Logger* logger);
    ~NetworkRuntime();
    bool Start();
    bool StartFromConfig(bool winpk = false);
    static const char* ProbeCapture();
    bool CaptureFailed() const;
    bool CaptureReceiving() const;
    bool CaptureSending() const;
    unsigned long Stop();
    void EnableServiceHistory();
    bool ReloadConfig(const std::string& path, std::string* revision = nullptr);
    bool IsRunning() const;
    bool IsFullRouting() const;
    void RememberNegotiatedProfiles(std::unordered_set<std::string>& remembered) const;
private:
    friend struct NetworkRuntimeTests;
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
