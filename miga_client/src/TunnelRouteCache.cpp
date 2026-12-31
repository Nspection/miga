#include "TunnelRouteCache.h"
#include <algorithm>
#include <memory>
#include <ranges>
#include <tuple>

uint64_t TunnelRouteCache::Revision() const { return revision_.load(); }

std::optional<bool> TunnelRouteCache::FakeIpRoute(uint32_t address) const {
    constexpr uint32_t first = 0xc6120000, last = 0xc613ffff;
    if (address && (address < first || address > last)) return false;
    std::lock_guard lock(fakeIpMutex_);
    RefreshFakeIpRoutes();
    if (!fakeIpRoutesKnown_) return std::nullopt;
    if (!address) return !fakeIpRoutes_.empty();
    return std::any_of(fakeIpRoutes_.begin(), fakeIpRoutes_.end(), [&](const auto& prefix) {
        return prefix.first <= address && address <= prefix.second;
    });
}

void TunnelRouteCache::RefreshFakeIpRoutes() const {
    constexpr uint32_t first = 0xc6120000, last = 0xc613ffff;
    constexpr ULONG maximumProofRoutes = 4096;
    const auto now = std::chrono::steady_clock::now();
    const auto revision = Revision();
    if (fakeIpRevision_ != revision || now - fakeIpChecked_ >= std::chrono::seconds(2)) {
        PMIB_IPFORWARD_TABLE2 raw = nullptr;
        fakeIpRoutesKnown_ = GetIpForwardTable2(AF_INET, &raw) == NO_ERROR && raw;
        const std::unique_ptr<MIB_IPFORWARD_TABLE2, decltype(&FreeMibTable)> table(raw, FreeMibTable);
        fakeIpRoutes_.clear();
        ipv4Routes_.clear();
        ipv4Paths_.clear();
        ipv4RoutesComplete_ = table && table->NumEntries <= maximumProofRoutes;
        if (fakeIpRoutesKnown_) for (ULONG i = 0; i < table->NumEntries; ++i) {
            const auto& route = table->Table[i];
            const auto length = route.DestinationPrefix.PrefixLength;
            if (length > 32 || route.ValidLifetime == 0) continue;
            const auto mask = length ? ~uint32_t{0} << (32 - length) : 0;
            const auto low = ntohl(route.DestinationPrefix.Prefix.Ipv4.sin_addr.s_addr) & mask;
            const auto high = low | ~mask;
            if (length && low <= last && high >= first) fakeIpRoutes_.emplace_back(low, high);
            if (ipv4RoutesComplete_) {
                const auto nextHop = route.NextHop.si_family == AF_INET ? ntohl(route.NextHop.Ipv4.sin_addr.s_addr) : 0;
                ipv4Routes_.push_back({low, high, {route.InterfaceLuid.Value, route.InterfaceIndex, nextHop}});
            }
        }
        fakeIpChecked_ = now;
        fakeIpRevision_ = revision;
    }
}

std::optional<TunnelRouteCache::Ipv4Path> TunnelRouteCache::UniqueIpv4Path(uint32_t address) const {
    if (auto cached = ipv4Paths_.find(address); cached != ipv4Paths_.end()) return cached->second;
    // Equal-length routes with different paths require Windows metric or
    // source selection. They cannot establish this proof from the snapshot.
    std::optional<Ipv4Path> result;
    uint64_t smallest = uint64_t{1} << 32;
    for (const auto& route : ipv4Routes_) {
        if (address < route.low || address > route.high) continue;
        const auto span = uint64_t{route.high} - route.low;
        if (span < smallest) {
            smallest = span;
            result = route.path;
        } else if (span == smallest && result != route.path) result.reset();
    }
    if (ipv4Paths_.size() < 1024) ipv4Paths_.emplace(address, result);
    return result;
}

std::optional<TunnelRouteCache::SyntheticDirectPath> TunnelRouteCache::EquivalentSyntheticDirectPath(
    uint32_t fake, uint32_t peer, bool requireExactHostRoute) const {
    std::lock_guard lock(fakeIpMutex_);
    RefreshFakeIpRoutes();
    if (!fakeIpRoutesKnown_ || !ipv4RoutesComplete_ || fakeIpRevision_ != Revision()) return std::nullopt;
    bool exact = false;
    for (const auto& [first, last] : fakeIpRoutes_) {
        if (fake < first || fake > last) continue;
        if (first != last || !requireExactHostRoute) return std::nullopt;
        exact = true;
    }
    if (exact != requireExactHostRoute) return std::nullopt;
    const auto fakePath = UniqueIpv4Path(fake);
    if (!fakePath || !fakePath->interfaceIndex || !fakePath->interfaceLuid || !fakePath->nextHop ||
        fakePath != UniqueIpv4Path(peer)) return std::nullopt;
    return SyntheticDirectPath{*fakePath, fakeIpRevision_};
}

std::optional<TunnelRouteCache::SyntheticUdpPaths> TunnelRouteCache::SyntheticUdpRoute(uint32_t fake, uint32_t peer) const {
    std::lock_guard lock(fakeIpMutex_);
    RefreshFakeIpRoutes();
    if (!fakeIpRoutesKnown_ || !ipv4RoutesComplete_ || fakeIpRevision_ != Revision()) return std::nullopt;
    for (const auto& [first, last] : fakeIpRoutes_)
        if (first <= fake && fake <= last) return std::nullopt;
    const auto fakePath = UniqueIpv4Path(fake);
    const auto peerPath = UniqueIpv4Path(peer);
    if (!fakePath || !peerPath || !fakePath->interfaceIndex || !fakePath->interfaceLuid ||
        fakePath->interfaceIndex != peerPath->interfaceIndex || fakePath->interfaceLuid != peerPath->interfaceLuid)
        return std::nullopt;
    return SyntheticUdpPaths{*fakePath, *peerPath, fakeIpRevision_};
}

bool TunnelRouteCache::PreserveSystemDns(std::string_view name, const DnsEndpoint& endpoint, bool privateServer, bool tcp) {
    // DNS names in this path are normalized by the packet parser.
    if ((!name.empty() && name.find('.') == std::string_view::npos) || name.ends_with(".local") ||
        name.ends_with(".localhost") || name.ends_with(".home.arpa") || name.ends_with(".intranet") ||
        name.ends_with(".internal") || name.ends_with(".corp") || name.ends_with(".lan") ||
        name.ends_with(".in-addr.arpa") || name.ends_with(".ip6.arpa")) return true;
    std::lock_guard lock(dnsPolicyMutex_);
    CheckDnsPolicy();
    if (hasDnsPolicy_ || std::find(dnsVirtualInterfaces_.begin(), dnsVirtualInterfaces_.end(), endpoint.interfaceIndex) !=
        dnsVirtualInterfaces_.end()) return true;
    if (privateServer && std::find(dnsGateways_.begin(), dnsGateways_.end(),
        std::pair{endpoint.interfaceIndex, endpoint.ipv4}) == dnsGateways_.end()) return true;
    // A name is unavailable at the handshake. With a Windows DNS suffix configured,
    // preserve TCP sessions to a DNS server listed on that interface.
    if (tcp && !dnsSuffixes_.empty() &&
        std::find(dnsServers_.begin(), dnsServers_.end(), endpoint) != dnsServers_.end()) return true;
    for (const auto& suffix : dnsSuffixes_) {
        if (suffix.empty() || suffix.size() > name.size()) continue;
        const auto offset = name.size() - suffix.size();
        if (offset && name[offset - 1] != '.') continue;
        const auto tail = std::wstring(name.begin() + offset, name.end());
        if (CompareStringOrdinal(tail.data(), static_cast<int>(tail.size()), suffix.data(),
            static_cast<int>(suffix.size()), TRUE) == CSTR_EQUAL) return true;
    }
    return false;
}

uint64_t TunnelRouteCache::RefreshDnsPolicyVersion() {
    std::lock_guard lock(dnsPolicyMutex_);
    CheckDnsPolicy();
    return DnsPolicyVersion();
}

bool TunnelRouteCache::DnsPolicyChanges::Affects(uint32_t index) const {
    return all || (count && !index) ||
        std::find(interfaces.begin(), interfaces.begin() + count, index) != interfaces.begin() + count;
}

TunnelRouteCache::DnsPolicyChanges TunnelRouteCache::DnsPolicyChangesSince(uint64_t version) const {
    std::lock_guard lock(dnsPolicyMutex_);
    DnsPolicyChanges result;
    result.version = DnsPolicyVersion();
    result.all = version < dnsAllChangedAt_ || version < dnsLostChangesAt_;
    result.requireClientQuery = version < dnsVirtualIpv6ChangedAt_;
    if (!result.all) for (const auto& [changedAt, index] : dnsInterfaceChanges_) {
        if (changedAt > version) result.interfaces[result.count++] = index;
    }
    return result;
}

void TunnelRouteCache::CheckDnsPolicy() {
    const auto revision = Revision();
    if (dnsPolicyRevision_ == revision &&
        std::chrono::steady_clock::now() - dnsPolicyChecked_ < std::chrono::seconds(2)) return;
    const auto previous = std::tuple{hasDnsPolicy_, std::move(dnsSuffixes_), std::move(dnsServers_), std::move(dnsGateways_)};
    const auto previousConfigured = std::move(configuredDnsServers_);
    auto previousVirtual = std::move(dnsVirtualInterfaces_);
    RefreshDnsPolicy(revision);
    const auto normalize = [](auto& interfaces) {
        std::sort(interfaces.begin(), interfaces.end());
        interfaces.erase(std::unique(interfaces.begin(), interfaces.end()), interfaces.end());
    };
    normalize(previousVirtual);
    normalize(dnsVirtualInterfaces_);
    const auto applicable = [](const auto& servers, const auto& virtuals) {
        return servers | std::views::filter([&virtuals](const DnsEndpoint& server) {
            return server.ipv4 || server.ipv6 == std::array<uint8_t, 16>{} ||
                !std::binary_search(virtuals.begin(), virtuals.end(), server.interfaceIndex);
        });
    };
    const bool configuredChanged = previousConfigured != configuredDnsServers_;
    const bool globalChange = previous != std::tie(hasDnsPolicy_, dnsSuffixes_, dnsServers_, dnsGateways_) ||
        (configuredChanged && !std::ranges::equal(applicable(previousConfigured, previousVirtual),
            applicable(configuredDnsServers_, dnsVirtualInterfaces_)));
    if (!globalChange && !configuredChanged && previousVirtual == dnsVirtualInterfaces_) return;

    // IPv6 servers on an interface whose DNS stays with Windows do not
    // invalidate an issued answer on another interface. A new DNS request
    // must still prove the upstream choice before we can refresh that answer.
    const auto version = DnsPolicyVersion() + 1;
    if (globalChange) dnsAllChangedAt_ = version;
    else {
        if (configuredChanged) dnsVirtualIpv6ChangedAt_ = version;
        const auto record = [&](uint32_t index) {
            auto& entry = dnsInterfaceChanges_[nextDnsInterfaceChange_];
            dnsLostChangesAt_ = (std::max)(dnsLostChangesAt_, entry.first);
            entry = {version, index};
            nextDnsInterfaceChange_ = (nextDnsInterfaceChange_ + 1) % dnsInterfaceChanges_.size();
        };
        const auto recordRemoved = [&](const auto& oldList, const auto& newList) {
            for (const auto index : oldList) {
                if (!std::binary_search(newList.begin(), newList.end(), index)) record(index);
            }
        };
        recordRemoved(previousVirtual, dnsVirtualInterfaces_);
        recordRemoved(dnsVirtualInterfaces_, previousVirtual);
        if (configuredChanged) {
            const auto recordChangedServers = [&](const auto& oldList, const auto& newList) {
                for (const auto& server : oldList) {
                    if (std::find(newList.begin(), newList.end(), server) == newList.end()) record(server.interfaceIndex);
                }
            };
            recordChangedServers(previousConfigured, configuredDnsServers_);
            recordChangedServers(configuredDnsServers_, previousConfigured);
        }
    }
    dnsPolicyVersion_.store(version);
}

void TunnelRouteCache::RefreshDnsPolicy(uint64_t revision) {
    dnsPolicyRevision_ = revision;
    dnsPolicyChecked_ = std::chrono::steady_clock::now();
    hasDnsPolicy_ = false;
    dnsSuffixes_.clear();
    dnsServers_.clear();
    configuredDnsServers_.clear();
    dnsVirtualInterfaces_.clear();
    dnsGateways_.clear();
    // Defer to Windows for all DNS while a local or Group Policy NRPT is present.
    for (const auto path : {
        L"SOFTWARE\\Policies\\Microsoft\\Windows NT\\DNSClient\\DnsPolicyConfig",
        L"SYSTEM\\CurrentControlSet\\Services\\Dnscache\\Parameters\\DnsPolicyConfig"}) {
        HKEY key = nullptr;
        const auto opened = RegOpenKeyExW(HKEY_LOCAL_MACHINE, path, 0, KEY_QUERY_VALUE | KEY_WOW64_64KEY, &key);
        if (opened == ERROR_FILE_NOT_FOUND || opened == ERROR_PATH_NOT_FOUND) continue;
        if (opened != ERROR_SUCCESS) { hasDnsPolicy_ = true; return; }
        DWORD rules = 0;
        const auto queried = RegQueryInfoKeyW(key, nullptr, nullptr, nullptr, &rules,
            nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr);
        RegCloseKey(key);
        if (queried != ERROR_SUCCESS || rules) { hasDnsPolicy_ = true; return; }
    }

    const auto addSuffix = [&](const wchar_t* value) {
        if (!value || !*value) return;
        std::wstring suffix(value);
        if (suffix.ends_with(L'.')) suffix.pop_back();
        if (!suffix.empty()) dnsSuffixes_.push_back(std::move(suffix));
    };
    wchar_t primary[256]{};
    DWORD primaryLength = static_cast<DWORD>(std::size(primary));
    if (GetComputerNameExW(ComputerNameDnsDomain, primary, &primaryLength)) addSuffix(primary);
    const bool hasPrimarySuffix = !dnsSuffixes_.empty();
    ULONG size = 15000;
    std::vector<uint8_t> buffer;
    IP_ADAPTER_ADDRESSES* adapters = nullptr;
    for (int attempt = 0; attempt < 3; ++attempt) {
        buffer.resize(size);
        adapters = reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buffer.data());
        const auto code = GetAdaptersAddresses(AF_UNSPEC, GAA_FLAG_INCLUDE_GATEWAYS |
            GAA_FLAG_SKIP_UNICAST | GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST |
            GAA_FLAG_SKIP_FRIENDLY_NAME, nullptr, adapters, &size);
        if (code == NO_ERROR) break;
        adapters = nullptr;
        if (code != ERROR_BUFFER_OVERFLOW) break;
    }
    if (!adapters) { hasDnsPolicy_ = true; return; }
    for (auto adapter = adapters; adapter; adapter = adapter->Next) {
        if (adapter->OperStatus != IfOperStatusUp) continue;
        const auto suffixCount = dnsSuffixes_.size();
        addSuffix(adapter->DnsSuffix);
        if (adapter->Length >= sizeof(*adapter))
            for (auto suffix = adapter->FirstDnsSuffix; suffix; suffix = suffix->Next) addSuffix(suffix->String);
        const bool hasSuffix = hasPrimarySuffix || dnsSuffixes_.size() != suffixCount;
        for (auto dns = adapter->FirstDnsServerAddress; dns; dns = dns->Next) {
            const auto* address = dns->Address.lpSockaddr;
            if (!address) continue;
            DnsEndpoint endpoint;
            if (address->sa_family == AF_INET && adapter->IfIndex) {
                endpoint.interfaceIndex = adapter->IfIndex;
                endpoint.ipv4 = ntohl(reinterpret_cast<const sockaddr_in*>(address)->sin_addr.s_addr);
            } else if (address->sa_family == AF_INET6 && adapter->Ipv6IfIndex) {
                endpoint.interfaceIndex = adapter->Ipv6IfIndex;
                const auto& ip = reinterpret_cast<const sockaddr_in6*>(address)->sin6_addr;
                std::copy_n(ip.s6_addr, endpoint.ipv6.size(), endpoint.ipv6.begin());
            } else {
                continue;
            }
            configuredDnsServers_.push_back(endpoint);
            if (hasSuffix) dnsServers_.push_back(endpoint);
        }
        MIB_IF_ROW2 entry{};
        entry.InterfaceLuid = adapter->Luid;
        const bool virtualInterface = adapter->IfType == IF_TYPE_PPP || adapter->IfType == IF_TYPE_TUNNEL ||
            (GetIfEntry2(&entry) == NO_ERROR && !entry.InterfaceAndOperStatusFlags.HardwareInterface);
        if (virtualInterface) {
            if (adapter->IfIndex) dnsVirtualInterfaces_.push_back(adapter->IfIndex);
            if (adapter->Ipv6IfIndex) dnsVirtualInterfaces_.push_back(adapter->Ipv6IfIndex);
            continue;
        }
        for (auto gateway = adapter->FirstGatewayAddress; gateway; gateway = gateway->Next) {
            const auto address = gateway->Address.lpSockaddr;
            if (address && address->sa_family == AF_INET)
                dnsGateways_.emplace_back(adapter->IfIndex,
                    ntohl(reinterpret_cast<const sockaddr_in*>(address)->sin_addr.s_addr));
        }
    }
}

TunnelRouteCache::~TunnelRouteCache() { Stop(); }

DWORD TunnelRouteCache::Start() {
    auto code = Stop();
    if (code != NO_ERROR) return code;
    code = NotifyRouteChange2(AF_INET, RouteChanged, this, FALSE, &routeNotification_);
    if (code == NO_ERROR) code = NotifyUnicastIpAddressChange(AF_UNSPEC, AddressChanged, this, FALSE, &addressNotification_);
    if (code == NO_ERROR) code = NotifyIpInterfaceChange(AF_INET, InterfaceChanged, this, FALSE, &interfaceNotification_);
    if (code != NO_ERROR) Stop();
    Changed(0);
    return code;
}

DWORD TunnelRouteCache::Stop() {
    DWORD error = NO_ERROR;
    for (auto* handle : { &routeNotification_, &addressNotification_, &interfaceNotification_ }) {
        if (!*handle) continue;
        const auto code = CancelMibChangeNotify2(*handle);
        if (code == NO_ERROR) *handle = nullptr;
        else if (error == NO_ERROR) error = code;
    }
    return error;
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

void TunnelRouteCache::Changed(uint32_t index, uint32_t network, uint32_t mask) {
    std::lock_guard lock(changeMutex_);
    const auto revision = Revision() + 1;
    changes_[revision % changes_.size()] = {index, network, mask};
    revision_.store(revision);
}

TunnelRouteCache::Changes TunnelRouteCache::ChangesSince(uint64_t revision) const {
    std::lock_guard lock(changeMutex_);
    Changes result;
    result.revision = Revision();
    if (!revision || result.revision - revision > changes_.size()) return result;
    result.complete = true;
    for (auto current = revision + 1; current <= result.revision; ++current)
        result.entries[result.count++] = changes_[current % changes_.size()];
    return result;
}

bool TunnelRouteCache::Changes::NetworkChanged(uint32_t index) const {
    return !complete || !index || std::any_of(entries.begin(), entries.begin() + count, [&](const auto& entry) {
        return !entry.mask && (!entry.index || entry.index == index);
    });
}

bool TunnelRouteCache::Changes::InterfaceNotified(uint32_t index) const {
    return !complete || !index || std::any_of(entries.begin(), entries.begin() + count, [&](const auto& entry) {
        return !entry.index || entry.index == index;
    });
}

bool TunnelRouteCache::Changes::RouteChanged(uint32_t address, Prefixes prefixes) const {
    return !complete || std::any_of(entries.begin(), entries.begin() + count, [&](const auto& entry) {
        return entry.mask && (prefixes == Prefixes::All || entry.mask != ~uint32_t{0}) &&
            (address & entry.mask) == entry.network;
    });
}

VOID CALLBACK TunnelRouteCache::RouteChanged(PVOID context, PMIB_IPFORWARD_ROW2 row, MIB_NOTIFICATION_TYPE type) {
    auto& routes = *static_cast<TunnelRouteCache*>(context);
    // A parameter change on a known IPv4 host route affects only that destination.
    // Keep broader or incomplete parameter notifications conservative.
    if (row && row->InterfaceIndex && row->DestinationPrefix.Prefix.si_family == AF_INET &&
        row->DestinationPrefix.PrefixLength > 0 && row->DestinationPrefix.PrefixLength <= 32 &&
        (type == MibAddInstance || type == MibDeleteInstance ||
            (type == MibParameterNotification && row->DestinationPrefix.PrefixLength == 32 &&
                row->DestinationPrefix.Prefix.Ipv4.sin_addr.s_addr))) {
        const auto mask = ~uint32_t{0} << (32 - row->DestinationPrefix.PrefixLength);
        const auto network = ntohl(row->DestinationPrefix.Prefix.Ipv4.sin_addr.s_addr) & mask;
        routes.Changed(row->InterfaceIndex, network, mask);
    } else {
        routes.Changed(0);
    }
}

VOID CALLBACK TunnelRouteCache::AddressChanged(PVOID context, PMIB_UNICASTIPADDRESS_ROW row, MIB_NOTIFICATION_TYPE) {
    static_cast<TunnelRouteCache*>(context)->Changed(row ? row->InterfaceIndex : 0);
}

VOID CALLBACK TunnelRouteCache::InterfaceChanged(PVOID context, PMIB_IPINTERFACE_ROW row, MIB_NOTIFICATION_TYPE) {
    static_cast<TunnelRouteCache*>(context)->Changed(row ? row->InterfaceIndex : 0);
}
