#pragma once

#include <winsock2.h>
#include <ws2tcpip.h>
#include <cstdint>
#include <initializer_list>
#include <iphlpapi.h>
#include <atomic>
#include <array>
#include <map>
#include <mutex>
#include <chrono>
#include <unordered_map>
#include <optional>
#include <vector>

class TunnelRouteCache {
public:
    struct Path {
        uint32_t source = 0;
        uint64_t interfaceLuid = 0;
        uint32_t nextHop = 0;
        bool operator==(const Path&) const = default;
    };
    struct Route {
        Path path;
        uint32_t mtu = 0;
        uint64_t revision = 0;
        std::chrono::steady_clock::time_point checked{};
    };
    uint64_t Revision() const;
    bool InterfaceChangedSince(uint32_t index, uint64_t revision) const;
    ~TunnelRouteCache();
    DWORD Start();
    void Stop();
    DWORD Resolve(uint32_t destination, Route& route) const;
    uint32_t LocalInterface(uint32_t address, uint32_t preferred);
    uint32_t LocalInterface6(const std::array<uint8_t, 16>& address, uint32_t preferred);
    struct Ipv4Dns {
        uint32_t upstream, source, interfaceIndex;
    };
    std::optional<Ipv4Dns> PairedRouterDns(const std::array<uint8_t, 16>& server, uint32_t interfaceIndex);
private:
    struct RouterDns {
        std::array<uint8_t, 16> server;
        uint32_t interfaceIndex;
        Ipv4Dns ipv4;
    };
    static bool SameRouter(const MIB_IPNET_ROW2& neighbor4, const MIB_IPNET_ROW2* neighbor6,
        const std::array<uint8_t, 16>& server);
    void RefreshRouterDns();
    std::vector<RouterDns> routerDns_;
    uint64_t routerDnsRevision_ = 0;
    std::chrono::steady_clock::time_point routerDnsChecked_{};
    std::multimap<std::array<uint8_t, 16>, uint32_t> localInterfaces6_;
    uint64_t localInterfaces6Revision_ = 0;
    std::unordered_multimap<uint32_t, uint32_t> localInterfaces_;
    uint64_t localInterfacesRevision_ = 0;
    friend struct TunnelRouteCacheTestAccess;
    void Changed(uint32_t index);
    mutable std::mutex changeMutex_;
    std::unordered_map<uint32_t, uint64_t> changedAt_;
    uint64_t allChangedAt_ = 1;
    std::atomic<uint64_t> revision_{1};
    HANDLE routeNotification_ = nullptr;
    HANDLE addressNotification_ = nullptr;
    HANDLE interfaceNotification_ = nullptr;
    static VOID CALLBACK RouteChanged(PVOID context, PMIB_IPFORWARD_ROW2, MIB_NOTIFICATION_TYPE);
    static VOID CALLBACK AddressChanged(PVOID context, PMIB_UNICASTIPADDRESS_ROW, MIB_NOTIFICATION_TYPE);
    static VOID CALLBACK InterfaceChanged(PVOID context, PMIB_IPINTERFACE_ROW, MIB_NOTIFICATION_TYPE);
};
