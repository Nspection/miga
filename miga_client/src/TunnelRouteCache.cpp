#include "TunnelRouteCache.h"
#include <algorithm>

uint64_t TunnelRouteCache::Revision() const { return revision_.load(); }

TunnelRouteCache::~TunnelRouteCache() { Stop(); }

DWORD TunnelRouteCache::Start() {
    Stop();
    auto code = NotifyRouteChange2(AF_INET, RouteChanged, this, FALSE, &routeNotification_);
    if (code == NO_ERROR) code = NotifyUnicastIpAddressChange(AF_UNSPEC, AddressChanged, this, FALSE, &addressNotification_);
    if (code == NO_ERROR) code = NotifyIpInterfaceChange(AF_INET, InterfaceChanged, this, FALSE, &interfaceNotification_);
    if (code != NO_ERROR) Stop();
    Changed(0);
    return code;
}

void TunnelRouteCache::Stop() {
    for (auto* handle : { &routeNotification_, &addressNotification_, &interfaceNotification_ }) {
        if (*handle) CancelMibChangeNotify2(*handle);
        *handle = nullptr;
    }
}

DWORD TunnelRouteCache::Resolve(uint32_t destination, Route& route) const {
    const auto revision = revision_.load();
    const auto now = std::chrono::steady_clock::now();
    if (route.mtu && route.revision == revision && now - route.checked < std::chrono::seconds(5)) return NO_ERROR;
    route = {{}, 0, revision, now};
    SOCKADDR_INET target{};
    target.Ipv4.sin_family = AF_INET;
    target.Ipv4.sin_addr.s_addr = destination;
    SOCKADDR_INET source{};
    MIB_IPFORWARD_ROW2 best{};
    auto code = GetBestRoute2(nullptr, 0, nullptr, &target, 0, &best, &source);
    if (code != NO_ERROR) return code;
    MIB_IPINTERFACE_ROW network{};
    InitializeIpInterfaceEntry(&network);
    network.Family = AF_INET;
    network.InterfaceLuid = best.InterfaceLuid;
    code = GetIpInterfaceEntry(&network);
    if (code != NO_ERROR) return code;
    if (source.Ipv4.sin_addr.s_addr == 0 || network.NlMtu < 68) return ERROR_BAD_NETPATH;
    route.path = {source.Ipv4.sin_addr.s_addr, best.InterfaceLuid.Value, best.NextHop.Ipv4.sin_addr.s_addr};
    route.mtu = network.NlMtu;
    return NO_ERROR;
}

uint32_t TunnelRouteCache::LocalInterface(uint32_t address, uint32_t preferred) {
    const auto revision = Revision();
    if (localInterfacesRevision_ != revision) {
        PMIB_UNICASTIPADDRESS_TABLE table = nullptr;
        if (GetUnicastIpAddressTable(AF_INET, &table) != NO_ERROR) return preferred;
        localInterfaces_.clear();
        for (ULONG i = 0; i < table->NumEntries; ++i) {
            const auto& row = table->Table[i];
            localInterfaces_.emplace(row.Address.Ipv4.sin_addr.s_addr, row.InterfaceIndex);
        }
        FreeMibTable(table);
        localInterfacesRevision_ = revision;
    }
    const auto [first, end] = localInterfaces_.equal_range(address);
    for (auto match = first; match != end; ++match) {
        if (match->second == preferred) return preferred;
    }
    return first == end ? preferred : first->second;
}

uint32_t TunnelRouteCache::LocalInterface6(const std::array<uint8_t, 16>& address, uint32_t preferred) {
    const auto revision = Revision();
    if (localInterfaces6Revision_ != revision) {
        PMIB_UNICASTIPADDRESS_TABLE table = nullptr;
        if (GetUnicastIpAddressTable(AF_INET6, &table) != NO_ERROR) return preferred;
        localInterfaces6_.clear();
        for (ULONG i = 0; i < table->NumEntries; ++i) {
            const auto& row = table->Table[i];
            std::array<uint8_t, 16> ip{};
            std::copy_n(row.Address.Ipv6.sin6_addr.s6_addr, 16, ip.begin());
            localInterfaces6_.emplace(ip, row.InterfaceIndex);
        }
        FreeMibTable(table);
        localInterfaces6Revision_ = revision;
    }
    const auto [first, end] = localInterfaces6_.equal_range(address);
    for (auto it = first; it != end; ++it) if (it->second == preferred) return preferred;
    return first == end ? preferred : first->second;
}

std::optional<TunnelRouteCache::Ipv4Dns> TunnelRouteCache::PairedRouterDns(
    const std::array<uint8_t, 16>& server, uint32_t interfaceIndex) {
    if (!interfaceIndex) return std::nullopt;
    if (routerDnsRevision_ != Revision() ||
        std::chrono::steady_clock::now() - routerDnsChecked_ >= std::chrono::seconds(2))
        RefreshRouterDns();
    if (routerDnsRevision_ != Revision()) return std::nullopt;
    for (const auto& entry : routerDns_) {
        if (entry.interfaceIndex == interfaceIndex && entry.server == server) return entry.ipv4;
    }
    return std::nullopt;
}

bool TunnelRouteCache::SameRouter(const MIB_IPNET_ROW2& neighbor4, const MIB_IPNET_ROW2* neighbor6,
    const std::array<uint8_t, 16>& server) {
    const auto hasMac = [](const MIB_IPNET_ROW2& neighbor) {
        return neighbor.PhysicalAddressLength == 6 &&
            neighbor.State != NlnsIncomplete && neighbor.State != NlnsUnreachable;
    };
    if (!hasMac(neighbor4)) return false;
    const auto* mac = neighbor4.PhysicalAddress;
    if (neighbor6) return hasMac(*neighbor6) && std::equal(mac, mac + 6, neighbor6->PhysicalAddress);
    // A router's IPv6 neighbor entry may be absent before the first packet.
    const std::array<uint8_t, 16> eui64{0xfe, 0x80, 0, 0, 0, 0, 0, 0,
        static_cast<uint8_t>(mac[0] ^ 2), mac[1], mac[2], 0xff, 0xfe, mac[3], mac[4], mac[5]};
    return server == eui64;
}

void TunnelRouteCache::RefreshRouterDns() {
    routerDnsRevision_ = Revision();
    routerDnsChecked_ = std::chrono::steady_clock::now();
    routerDns_.clear();
    // DNS settings can also change without an address or route notification.
    ULONG size = 15000;
    std::vector<uint8_t> buffer;
    IP_ADAPTER_ADDRESSES* adapters = nullptr;
    for (int attempt = 0; attempt < 3; ++attempt) {
        buffer.resize(size);
        adapters = reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buffer.data());
        const auto result = GetAdaptersAddresses(AF_UNSPEC, GAA_FLAG_INCLUDE_GATEWAYS |
            GAA_FLAG_SKIP_UNICAST | GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST |
            GAA_FLAG_SKIP_FRIENDLY_NAME, nullptr, adapters, &size);
        if (result == NO_ERROR) break;
        adapters = nullptr;
        if (result != ERROR_BUFFER_OVERFLOW) return;
    }
    for (auto adapter = adapters; adapter; adapter = adapter->Next) {
        if (!adapter->IfIndex || !adapter->Ipv6IfIndex || adapter->OperStatus != IfOperStatusUp) continue;
        uint32_t ipv4 = 0;
        bool ambiguous = false;
        std::vector<IN6_ADDR> ipv6;
        for (auto dns = adapter->FirstDnsServerAddress; dns; dns = dns->Next) {
            const auto* server = dns->Address.lpSockaddr;
            if (!server) continue;
            if (server->sa_family == AF_INET6) {
                const auto& ip = *reinterpret_cast<const sockaddr_in6*>(server);
                if (IN6_IS_ADDR_LINKLOCAL(&ip.sin6_addr) &&
                    (!ip.sin6_scope_id || ip.sin6_scope_id == adapter->Ipv6IfIndex))
                    ipv6.push_back(ip.sin6_addr);
            } else if (server->sa_family == AF_INET) {
                const auto ip = reinterpret_cast<const sockaddr_in*>(server)->sin_addr.s_addr;
                for (auto gateway = adapter->FirstGatewayAddress; gateway; gateway = gateway->Next) {
                    const auto* address = gateway->Address.lpSockaddr;
                    if (!address || address->sa_family != AF_INET ||
                        ip != reinterpret_cast<const sockaddr_in*>(address)->sin_addr.s_addr) continue;
                    if (ipv4 && ipv4 != ip) ambiguous = true;
                    ipv4 = ip;
                    break;
                }
            }
        }
        if (!ipv4 || ambiguous || ipv6.empty()) continue;
        SOCKADDR_INET target{}, source{};
        target.Ipv4.sin_family = AF_INET;
        target.Ipv4.sin_addr.s_addr = ipv4;
        MIB_IPFORWARD_ROW2 best{};
        if (GetBestRoute2(nullptr, 0, nullptr, &target, 0, &best, &source) != NO_ERROR ||
            best.InterfaceLuid.Value != adapter->Luid.Value || !source.Ipv4.sin_addr.s_addr ||
            best.NextHop.Ipv4.sin_addr.s_addr) continue;

        // The router can advertise IPv6 DNS even without an IPv6 default route.
        // An adapter shared by two DNS addresses does not establish that they
        // belong to the same router. Compare their link-layer addresses.
        MIB_IPNET_ROW2 neighbor4{};
        neighbor4.Address = target;
        neighbor4.InterfaceLuid = adapter->Luid;
        if (GetIpNetEntry2(&neighbor4) != NO_ERROR) continue;
        for (const auto& server : ipv6) {
            MIB_IPNET_ROW2 neighbor6{};
            neighbor6.Address.Ipv6.sin6_family = AF_INET6;
            neighbor6.Address.Ipv6.sin6_addr = server;
            neighbor6.Address.Ipv6.sin6_scope_id = adapter->Ipv6IfIndex;
            neighbor6.InterfaceLuid = adapter->Luid;
            const auto status = GetIpNetEntry2(&neighbor6);
            if (status != NO_ERROR && status != ERROR_NOT_FOUND) continue;
            std::array<uint8_t, 16> bytes{};
            std::copy_n(server.s6_addr, bytes.size(), bytes.begin());
            if (!SameRouter(neighbor4, status == NO_ERROR ? &neighbor6 : nullptr, bytes)) continue;
            if (std::any_of(routerDns_.begin(), routerDns_.end(), [&](const RouterDns& pair) {
                return pair.interfaceIndex == adapter->Ipv6IfIndex && pair.server == bytes;
            })) continue;
            routerDns_.push_back({bytes, adapter->Ipv6IfIndex,
                {ntohl(ipv4), ntohl(source.Ipv4.sin_addr.s_addr), adapter->IfIndex}});
        }
    }
}

void TunnelRouteCache::Changed(uint32_t index) {
    std::lock_guard lock(changeMutex_);
    const auto revision = ++revision_;
    // A callback without an interface cannot be attributed safely.
    if (index && changedAt_.size() < 1024) {
        try {
            changedAt_[index] = revision;
            return;
        } catch (const std::bad_alloc&) {}
    }
    changedAt_.clear();
    allChangedAt_ = revision;
}

bool TunnelRouteCache::InterfaceChangedSince(uint32_t index, uint64_t revision) const {
    std::lock_guard lock(changeMutex_);
    if (!index || revision < allChangedAt_) return true;
    const auto found = changedAt_.find(index);
    return found != changedAt_.end() && found->second > revision;
}

VOID CALLBACK TunnelRouteCache::RouteChanged(PVOID context, PMIB_IPFORWARD_ROW2 row, MIB_NOTIFICATION_TYPE) {
    static_cast<TunnelRouteCache*>(context)->Changed(row ? row->InterfaceIndex : 0);
}

VOID CALLBACK TunnelRouteCache::AddressChanged(PVOID context, PMIB_UNICASTIPADDRESS_ROW row, MIB_NOTIFICATION_TYPE) {
    static_cast<TunnelRouteCache*>(context)->Changed(row ? row->InterfaceIndex : 0);
}

VOID CALLBACK TunnelRouteCache::InterfaceChanged(PVOID context, PMIB_IPINTERFACE_ROW row, MIB_NOTIFICATION_TYPE) {
    static_cast<TunnelRouteCache*>(context)->Changed(row ? row->InterfaceIndex : 0);
}
