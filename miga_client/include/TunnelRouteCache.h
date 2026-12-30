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
#include <string>
#include <string_view>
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
    // No address requests a check of the whole synthetic range. Nullopt means the routing table was unavailable.
    std::optional<bool> FakeIpRoute(uint32_t address = 0) const;
    struct Ipv4Path {
        uint64_t interfaceLuid = 0;
        uint32_t interfaceIndex = 0;
        uint32_t nextHop = 0;
        bool operator==(const Ipv4Path&) const = default;
    };
    struct SyntheticDirectPath {
        Ipv4Path path;
        uint64_t revision;
    };
    std::optional<SyntheticDirectPath> EquivalentSyntheticDirectPath(uint32_t fake, uint32_t peer,
        bool requireExactHostRoute) const;
    struct SyntheticUdpPaths {
        Ipv4Path fake, peer;
        uint64_t revision;
    };
    std::optional<SyntheticUdpPaths> SyntheticUdpRoute(uint32_t fake, uint32_t peer) const;
    struct DnsEndpoint {
        uint32_t interfaceIndex = 0;
        uint32_t ipv4 = 0;
        std::array<uint8_t, 16> ipv6{};
        bool operator==(const DnsEndpoint&) const = default;
    };
    bool PreserveSystemDns(std::string_view name, const DnsEndpoint& endpoint, bool privateServer, bool tcp);
    struct Changes {
        enum class Prefixes { All, ExcludingHost };
        uint64_t revision = 0;
        bool complete = false;
        bool NetworkChanged(uint32_t index) const;
        bool RouteChanged(uint32_t address, Prefixes prefixes = Prefixes::All) const;
        bool InterfaceNotified(uint32_t index) const;
    private:
        friend class TunnelRouteCache;
        struct Entry {
            uint32_t index = 0;
            uint32_t network = 0;
            uint32_t mask = 0;
        };
        std::array<Entry, 64> entries{};
        size_t count = 0;
    };
    Changes ChangesSince(uint64_t revision) const;
    uint64_t DnsPolicyVersion() const { return dnsPolicyVersion_.load(); }
    uint64_t RefreshDnsPolicyVersion();
    struct DnsPolicyChanges {
        uint64_t version = 0;
        bool requireClientQuery = false;
        bool Affects(uint32_t interfaceIndex) const;
    private:
        friend class TunnelRouteCache;
        bool all = false;
        std::array<uint32_t, 64> interfaces{};
        size_t count = 0;
    };
    DnsPolicyChanges DnsPolicyChangesSince(uint64_t version) const;
    ~TunnelRouteCache();
    DWORD Start();
    DWORD Stop();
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
    void RefreshDnsPolicy(uint64_t revision);
    void CheckDnsPolicy();
    mutable std::mutex dnsPolicyMutex_;
    std::atomic<uint64_t> dnsPolicyVersion_{1};
    uint64_t dnsAllChangedAt_ = 1;
    uint64_t dnsLostChangesAt_ = 0;
    uint64_t dnsVirtualIpv6ChangedAt_ = 0;
    std::array<std::pair<uint64_t, uint32_t>, 64> dnsInterfaceChanges_{};
    size_t nextDnsInterfaceChange_ = 0;
    uint64_t dnsPolicyRevision_ = 0;
    std::chrono::steady_clock::time_point dnsPolicyChecked_{};
    bool hasDnsPolicy_ = false;
    std::vector<std::wstring> dnsSuffixes_;
    std::vector<DnsEndpoint> dnsServers_;
    std::vector<DnsEndpoint> configuredDnsServers_;
    std::vector<uint32_t> dnsVirtualInterfaces_;
    std::vector<std::pair<uint32_t, uint32_t>> dnsGateways_;
    std::vector<RouterDns> routerDns_;
    uint64_t routerDnsRevision_ = 0;
    std::chrono::steady_clock::time_point routerDnsChecked_{};
    std::multimap<std::array<uint8_t, 16>, uint32_t> localInterfaces6_;
    uint64_t localInterfaces6Revision_ = 0;
    std::unordered_multimap<uint32_t, uint32_t> localInterfaces_;
    uint64_t localInterfacesRevision_ = 0;
    friend struct TunnelRouteCacheTestAccess;
    void Changed(uint32_t index, uint32_t network = 0, uint32_t mask = 0);
    void RefreshFakeIpRoutes() const;
    std::optional<Ipv4Path> UniqueIpv4Path(uint32_t address) const;
    struct Ipv4Route { uint32_t low, high; Ipv4Path path; };
    mutable std::mutex fakeIpMutex_;
    mutable uint64_t fakeIpRevision_ = 0;
    mutable std::chrono::steady_clock::time_point fakeIpChecked_{};
    mutable bool fakeIpRoutesKnown_ = false;
    mutable std::vector<std::pair<uint32_t, uint32_t>> fakeIpRoutes_;
    mutable bool ipv4RoutesComplete_ = false;
    mutable std::vector<Ipv4Route> ipv4Routes_;
    mutable std::unordered_map<uint32_t, std::optional<Ipv4Path>> ipv4Paths_;
    mutable std::mutex changeMutex_;
    std::array<Changes::Entry, 64> changes_{};
    std::atomic<uint64_t> revision_{1};
    HANDLE routeNotification_ = nullptr;
    HANDLE addressNotification_ = nullptr;
    HANDLE interfaceNotification_ = nullptr;
    static VOID CALLBACK RouteChanged(PVOID context, PMIB_IPFORWARD_ROW2, MIB_NOTIFICATION_TYPE);
    static VOID CALLBACK AddressChanged(PVOID context, PMIB_UNICASTIPADDRESS_ROW, MIB_NOTIFICATION_TYPE);
    static VOID CALLBACK InterfaceChanged(PVOID context, PMIB_IPINTERFACE_ROW, MIB_NOTIFICATION_TYPE);
};
