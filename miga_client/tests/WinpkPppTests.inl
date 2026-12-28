namespace {
struct MockWinpkPpp {
    struct Address {
        SOCKADDR_INET ip{};
        IP_ADAPTER_UNICAST_ADDRESS row{};

        void Set(ADDRESS_FAMILY family, std::initializer_list<uint8_t> bytes,
            IP_ADAPTER_UNICAST_ADDRESS* next = nullptr) {
            ip.si_family = family;
            auto* target = family == AF_INET ? reinterpret_cast<uint8_t*>(&ip.Ipv4.sin_addr) : ip.Ipv6.sin6_addr.s6_addr;
            std::copy(bytes.begin(), bytes.end(), target);
            row.Address = {reinterpret_cast<sockaddr*>(&ip),
                static_cast<int>(family == AF_INET ? sizeof(sockaddr_in) : sizeof(sockaddr_in6))};
            row.DadState = IpDadStatePreferred;
            row.Next = next;
        }
    };
    static inline bool ppp = true, ethernet4 = true, ethernet6 = false, ppp4 = true, ppp6 = false;
    static inline bool pppLinkLocal6 = false, ethernetGlobal6 = false;
    static inline bool failRoutes = false, nullRoutes = false, otherInterface = false;
    static inline bool pppHasMac = false, routeUsesPpp = false;
    static inline bool pppDown = false, adapterPending = false, raceInTable = false, failDriverHealth = false;
    static inline bool notifyInReset = false, failReset = false;
    static inline DWORD raceSendError = NO_ERROR;
    static inline BYTE nextHopMac = 9, sentMac = 0;
    static inline DWORD queued = 0;
    static inline ULONG pppMetric = 20, ethernetMetric = 20;
    static inline ULONG pppIpv6Index = 8;
    static inline unsigned routeTables = 0, routeQueries = 0, submissions = 0;
    static inline std::vector<MIB_IPFORWARD_ROW2> routes;
    static inline std::vector<uint64_t> tableMemory;

    static MIB_IPFORWARD_ROW2 Route(bool viaPpp, ADDRESS_FAMILY family, uint8_t bits,
        std::initializer_list<uint8_t> address = {}, ULONG metric = 0) {
        MIB_IPFORWARD_ROW2 route{};
        route.InterfaceLuid.Value = viaPpp ? 13 : 12;
        route.InterfaceIndex = viaPpp ? 8 : 7;
        auto& prefix = route.DestinationPrefix;
        prefix.Prefix.si_family = family;
        prefix.PrefixLength = bits;
        auto* target = family == AF_INET ? reinterpret_cast<uint8_t*>(&prefix.Prefix.Ipv4.sin_addr)
            : prefix.Prefix.Ipv6.sin6_addr.s6_addr;
        std::copy(address.begin(), address.end(), target);
        route.Metric = metric;
        route.ValidLifetime = ULONG_MAX;
        return route;
    }

    static WinpkPacketIo::Api Api() {
        auto api = MockWinpk::Api();
        api.adapters = [](HANDLE driver, TCP_AdapterList* result) -> BOOL {
            if (!adapterPending) return MockWinpk::Api().adapters(driver, result);
            result->m_nAdapterCount = 0;
            return TRUE;
        };
        api.filters = [](HANDLE driver, DWORD* count) -> BOOL {
            return !failDriverHealth && MockWinpk::Api().filters(driver, count);
        };
        api.addresses = [](ULONG family, ULONG flags, PVOID reserved, PIP_ADAPTER_ADDRESSES row, PULONG size) -> ULONG {
            static Address eth4, eth6, vpn4, vpn6;
            static IP_ADAPTER_ADDRESSES vpn, other;
            const auto result = MockWinpk::Api().addresses(family, flags, reserved, row, size);
            if (result != NO_ERROR) return result;
            eth4.Set(AF_INET, {192, 168, 1, 7}, ethernet6 ? &eth6.row : nullptr);
            eth6.Set(AF_INET6, {static_cast<uint8_t>(ethernetGlobal6 ? 0x20 : 0xfe), 0x80});
            vpn4.Set(AF_INET, {100, 64, 1, 7}, ppp6 ? &vpn6.row : nullptr);
            vpn6.Set(AF_INET6, {static_cast<uint8_t>(pppLinkLocal6 ? 0xfe : 0xfd), 0x80});
            row->FirstUnicastAddress = ethernet4 ? &eth4.row : (ethernet6 ? &eth6.row : nullptr);
            row->Ipv4Metric = row->Ipv6Metric = ethernetMetric;
            vpn = {};
            vpn.OperStatus = pppDown ? IfOperStatusDown : IfOperStatusUp;
            vpn.IfType = IF_TYPE_PPP;
            vpn.IfIndex = 8;
            vpn.Ipv6IfIndex = pppIpv6Index;
            vpn.Ipv4Metric = vpn.Ipv6Metric = pppMetric;
            vpn.Luid.Value = 13;
            vpn.PhysicalAddressLength = pppHasMac ? 6 : 0;
            vpn.FirstUnicastAddress = ppp4 ? &vpn4.row : (ppp6 ? &vpn6.row : nullptr);
            other = *row;
            other.Luid.Value = 14;
            other.IfIndex = other.Ipv6IfIndex = 9;
            row->Next = ppp ? &vpn : (otherInterface ? &other : nullptr);
            if (ppp && otherInterface) vpn.Next = &other;
            return NO_ERROR;
        };
        api.routes = [](ADDRESS_FAMILY family, PMIB_IPFORWARD_TABLE2* result) -> DWORD {
            assert(family == AF_UNSPEC);
            ++routeTables;
            if (raceInTable) RouteChanged(AF_INET6);
            *result = nullptr;
            if (failRoutes) return ERROR_ACCESS_DENIED;
            if (nullRoutes) return NO_ERROR;
            const auto bytes = offsetof(MIB_IPFORWARD_TABLE2, Table) + routes.size() * sizeof(routes.front());
            tableMemory.resize((bytes + 7) / 8);
            auto* table = reinterpret_cast<PMIB_IPFORWARD_TABLE2>(tableMemory.data());
            table->NumEntries = static_cast<ULONG>(routes.size());
            std::copy(routes.begin(), routes.end(), table->Table);
            *result = table;
            return NO_ERROR;
        };
        api.freeTable = [](PVOID table) { assert(table == tableMemory.data()); };
        api.queueSize = [](HANDLE, HANDLE adapter, DWORD* count) -> BOOL {
            assert(adapter == MockWinpk::adapter);
            *count = queued;
            return TRUE;
        };
        api.route = [](NET_LUID* luid, NET_IFINDEX interfaceIndex, const SOCKADDR_INET* source,
            const SOCKADDR_INET* destination, ULONG, PMIB_IPFORWARD_ROW2 route, SOCKADDR_INET* selected) -> DWORD {
            assert(!luid && !interfaceIndex && source->si_family == AF_INET && destination->si_family == AF_INET);
            ++routeQueries;
            route->InterfaceLuid.Value = routeUsesPpp ? 13 : 12;
            *selected = *source;
            return NO_ERROR;
        };
        api.neighbor = [](PMIB_IPNET_ROW2 neighbor) -> DWORD {
            assert(neighbor->InterfaceLuid.Value == 12);
            neighbor->PhysicalAddressLength = 6;
            neighbor->PhysicalAddress[0] = nextHopMac;
            neighbor->State = NlnsReachable;
            return NO_ERROR;
        };
        api.send = [](HANDLE, PETH_M_REQUEST request) -> BOOL {
            assert(request->hAdapterHandle == MockWinpk::adapter);
            ++submissions;
            sentMac = request->EthPacket[0].Buffer->m_IBuffer[0];
            if (raceSendError) {
                RouteChanged(AF_INET);
                SetLastError(raceSendError);
                return FALSE;
            }
            return TRUE;
        };
        api.receive = api.send;
        api.resetEvent = [](HANDLE ready) -> BOOL {
            if (notifyInReset) RouteChanged(AF_INET6);
            if (failReset) {
                SetLastError(ERROR_INVALID_HANDLE);
                return FALSE;
            }
            return ResetEvent(ready);
        };
        return api;
    }

    static void RouteChanged(ADDRESS_FAMILY family) {
        auto row = Route(true, family, 0);
        MockWinpk::routeChanged(nullptr, &row, MibParameterNotification);
    }
    static void InterfaceChanged(ADDRESS_FAMILY family) {
        MIB_IPINTERFACE_ROW row{};
        row.Family = family;
        row.InterfaceLuid.Value = 13;
        MockWinpk::interfaceChanged(nullptr, &row, MibParameterNotification);
    }
};

void WinpkPppTests() {
    using Vpn = MockWinpkPpp;
    using Result = WinpkPacketIo::SendResult;
    const auto default4 = Vpn::Route(false, AF_INET, 0);
    const auto split4 = Vpn::Route(true, AF_INET, 24, {10, 16, 30});
    const auto split6 = Vpn::Route(true, AF_INET6, 48, {0xfd, 0x10, 0x12, 0x34, 0x56, 0x78});
    WinpkPacketIo io;
    io.api = Vpn::Api();
    auto probe = [&](std::string_view expected, bool full = false) {
        const auto activations = MockWinpk::activations;
        assert(std::string_view(io.Open(true, full)) == expected);
        assert(io.Close() == ERROR_SUCCESS);
        assert(MockWinpk::activations == activations && !MockWinpk::activeEvent);
    };
    // Each sibling prefix covers the part of the enclosing unicast range
    // that branches away before reaching the one excluded subnet.
    auto coverExcept = [](ADDRESS_FAMILY family, std::array<uint8_t, 16> address, unsigned length) {
        for (unsigned bit = family == AF_INET ? 0 : 3; bit < length; ++bit) {
            auto route = Vpn::Route(true, family, static_cast<uint8_t>(bit + 1));
            auto* target = family == AF_INET
                ? reinterpret_cast<uint8_t*>(&route.DestinationPrefix.Prefix.Ipv4.sin_addr)
                : route.DestinationPrefix.Prefix.Ipv6.sin6_addr.s6_addr;
            const auto mask = static_cast<uint8_t>(0x80 >> (bit % 8));
            std::copy_n(address.begin(), bit / 8, target);
            target[bit / 8] = (address[bit / 8] ^ mask) & static_cast<uint8_t>(~(mask - 1));
            Vpn::routes.push_back(route);
        }
    };

    Vpn::routes = {default4, split4};
    probe("ready");
    probe("isolation", true);
    Vpn::routes.push_back(Vpn::Route(true, AF_INET, 0, {}, 1));
    probe("ready");
    Vpn::pppMetric = 19;
    probe("isolation"); // Equal summed metric is unsafe even with an Ethernet default.
    Vpn::pppMetric = 18;
    probe("isolation");
    Vpn::pppMetric = 20;
    Vpn::routes = {default4, Vpn::Route(true, AF_INET, 1), Vpn::Route(true, AF_INET, 1, {128})};
    probe("isolation");
    Vpn::routes = {default4};
    coverExcept(AF_INET, {127}, 8);
    probe("isolation"); // 0/2, 64/3, 96/4, 112/5, 120/6, 124/7, 126/8 and 128/1.
    Vpn::routes = {default4};
    coverExcept(AF_INET, {10}, 8);
    probe("isolation");
    Vpn::routes = {default4};
    coverExcept(AF_INET, {100, 64}, 10);
    probe("isolation");
    Vpn::routes = {default4};
    coverExcept(AF_INET, {169, 254}, 16);
    probe("isolation");
    Vpn::routes = {default4};
    coverExcept(AF_INET, {198, 18}, 15);
    probe("isolation");
    Vpn::routes = {default4};
    coverExcept(AF_INET, {203, 0, 113}, 24);
    probe("isolation");
    Vpn::routes = {default4};
    for (unsigned i = 1; i < 224; ++i) {
        Vpn::routes.push_back(Vpn::Route(true, AF_INET, 9, {static_cast<uint8_t>(i), 0}));
        if (i != 8) Vpn::routes.push_back(Vpn::Route(true, AF_INET, 9, {static_cast<uint8_t>(i), 128}));
    }
    probe("ready"); // 8.128.0.0/9 remains on Ethernet.
    Vpn::routes.push_back(Vpn::Route(true, AF_INET, 9, {8, 128}));
    probe("isolation");
    Vpn::routes.push_back(Vpn::Route(false, AF_INET, 9, {8, 128}));
    probe("isolation"); // A PPP tie at the same prefix still may capture it.
    Vpn::routes.back().Metric = 1;
    Vpn::routes[Vpn::routes.size() - 2].Metric = 2;
    probe("ready"); // Ethernet wins this prefix on combined metric.

    Vpn::routes = {split4};
    probe("unknown"); // A partial table cannot prove an Ethernet fallback.
    Vpn::routes = {default4, split4};
    Vpn::routes.back().InterfaceLuid.Value = 40;
    probe("unknown");
    Vpn::routes.back() = split4;
    Vpn::routes.back().DestinationPrefix.PrefixLength = 33;
    probe("unknown");
    Vpn::routes.back() = split4;
    Vpn::nullRoutes = true;
    probe("unknown");
    Vpn::nullRoutes = false;
    Vpn::failRoutes = true;
    probe("unknown");
    Vpn::failRoutes = false;
    Vpn::otherInterface = true;
    probe("isolation");
    Vpn::otherInterface = false;
    Vpn::pppHasMac = true;
    probe("isolation");
    Vpn::pppHasMac = false;

    Vpn::ethernet6 = Vpn::ppp6 = true;
    Vpn::routes.push_back(split6);
    probe("ready"); // ULA route with no IPv6 default or globally configured IPv6.
    Vpn::routes.back().InterfaceIndex = 7;
    probe("unknown");
    Vpn::routes.back().InterfaceIndex = 0;
    probe("unknown");
    Vpn::pppIpv6Index = 0;
    probe("unknown"); // Matching zero indices still do not identify an IPv6 link.
    Vpn::pppIpv6Index = 8;
    Vpn::routes.back() = split6;
    Vpn::pppLinkLocal6 = true;
    Vpn::routes.back() = Vpn::Route(true, AF_INET6, 64, {0xfe, 0x80});
    probe("ready");
    Vpn::routes.back() = Vpn::Route(true, AF_INET6, 3, {0x20});
    probe("unknown"); // A public PPP route with only a link-local source is unproven.
    Vpn::pppLinkLocal6 = false;
    probe("isolation");
    Vpn::routes.back() = Vpn::Route(true, AF_INET6, 4, {0x20});
    Vpn::routes.push_back(Vpn::Route(true, AF_INET6, 4, {0x30}));
    probe("isolation");
    Vpn::ethernetGlobal6 = true;
    const auto default6 = Vpn::Route(false, AF_INET6, 0);
    Vpn::routes = {default4, split4, default6};
    coverExcept(AF_INET6, {0x20, 0x01, 0x0d, 0xb8}, 32);
    probe("isolation");
    Vpn::routes = {default4, split4, default6};
    coverExcept(AF_INET6, {0x3f, 0xff}, 20);
    probe("isolation");
    Vpn::routes = {default4, split4, default6};
    coverExcept(AF_INET6, {0x26, 0x06, 0x47}, 24);
    probe("ready");
    Vpn::routes = {default4, split4, Vpn::Route(false, AF_INET6, 0), Vpn::Route(true, AF_INET6, 0, {}, 5)};
    probe("ready");
    Vpn::ethernetMetric = 25;
    probe("isolation");
    Vpn::ethernetMetric = 20;
    Vpn::routes.back() = Vpn::Route(true, AF_INET6, 48, {0x20, 0x01, 0x0d, 0xb8});
    probe("ready");
    Vpn::ppp6 = Vpn::ethernet6 = false;
    Vpn::routes = {default4, split4};

    MockWinpk::failRegisterAddress = true;
    MockWinpk::failCancel = true;
    assert(std::string_view(io.Open()) == "unknown" && !MockWinpk::mode);
    assert(io.Close() == ERROR_ACCESS_DENIED && MockWinpk::routeChanged);
    assert(!MockWinpk::interfaceChanged && !MockWinpk::addressChanged);
    Vpn::RouteChanged(AF_INET6);
    MockWinpk::failRegisterAddress = MockWinpk::failCancel = false;
    assert(io.Close() == ERROR_SUCCESS && !MockWinpk::routeChanged);

    assert(std::string_view(io.Open()) == "ready" && io.HasPpp()); // Split at startup.
    Vpn::ppp = false;
    Vpn::routes.pop_back();
    Vpn::InterfaceChanged(AF_INET);
    assert(!io.TopologyCurrent() && io.RefreshTopology() && io.TopologyCurrent() && !io.HasPpp());
    Vpn::ppp = true;
    Vpn::routes.push_back(split4);
    Vpn::InterfaceChanged(AF_INET6);
    assert(io.RefreshTopology() && io.TopologyCurrent() && io.HasPpp()); // Split appears after activation.

    std::array<uint8_t, 20> ip{0x45, 0, 0, 20};
    ip[12] = 192;
    ip[16] = 10;
    ip[17] = 16;
    ip[18] = 30;
    ip[19] = 5;
    PacketContext context{};
    context.Outbound = true;
    const auto routeTables = Vpn::routeTables;
    assert(io.Send(ip.data(), ip.size(), &context, 1) == Result::Sent && Vpn::sentMac == 9);
    assert(io.Send(ip.data(), ip.size(), &context, 1) == Result::Sent && Vpn::routeQueries == 1);
    assert(Vpn::routeTables == routeTables);
    auto loopback = Vpn::Route(false, AF_INET, 8, {127});
    loopback.InterfaceLuid.Info.IfType = IF_TYPE_SOFTWARE_LOOPBACK;
    MockWinpk::routeChanged(nullptr, &loopback, MibParameterNotification);
    assert(io.TopologyCurrent());
    Vpn::RouteChanged(AF_INET6);
    assert(io.Send(ip.data(), ip.size(), &context, 1) == Result::Rejected);
    Vpn::nextHopMac = 10;
    assert(io.RefreshTopology() && io.TopologyCurrent());
    assert(io.Send(ip.data(), ip.size(), &context, 1) == Result::Sent && Vpn::sentMac == 10);
    assert(Vpn::routeQueries == 2 && Vpn::routeTables == routeTables + 1);
    Vpn::routeUsesPpp = true;
    Vpn::RouteChanged(AF_INET);
    assert(io.RefreshTopology() && io.TopologyCurrent());
    assert(io.Send(ip.data(), ip.size(), &context, 1) == Result::Rejected);
    Vpn::routeUsesPpp = false;

    PacketContext delayed{};
    auto remember = [&](uint8_t*, size_t, PacketContext capture, auto) { delayed = capture; return true; };
    bool received = false;
    assert(SetEvent(MockWinpk::activeEvent) && io.Read(remember, received) && delayed.link.valid);
    auto newer = delayed;
    MockWinpk::addressChanged(nullptr, nullptr, MibAddInstance);
    Vpn::queued = 1;
    assert(io.RefreshTopology() && io.TopologyCurrent());
    Vpn::queued = 0;
    assert(io.Read(remember, received) && delayed.link.generation == newer.link.generation); // FIFO frame discarded.
    assert(io.Send(ip.data(), ip.size(), &delayed, 1) == Result::Rejected);
    assert(SetEvent(MockWinpk::activeEvent) && io.Read(remember, received));
    assert(delayed.link.generation != newer.link.generation);
    std::array<uint8_t, 40> ipv6{0x60, 0, 0, 0, 0, 0, 59, 64};
    auto outbound6 = delayed;
    outbound6.IPv6 = outbound6.Outbound = outbound6.link.outbound = true;
    outbound6.link.destination[0] = ipv6[24] = 0x20;
    assert(io.Send(ipv6.data(), ipv6.size(), &outbound6, 1) == Result::Sent);
    ipv6.back() = 1;
    assert(io.Send(ipv6.data(), ipv6.size(), &outbound6, 1) == Result::Rejected);
    const auto submitted = Vpn::submissions;
    assert(SetEvent(MockWinpk::activeEvent) && io.Read([&](uint8_t* bytes, size_t length, PacketContext captured, auto) {
        assert(io.Queue(bytes, length, captured) == Result::Queued);
        Vpn::RouteChanged(AF_INET6);
        return true;
    }, received)); // A change inside a read discards buffered sends.
    assert(Vpn::submissions == submitted && !io.TopologyCurrent());

    Vpn::routes.push_back(Vpn::Route(true, AF_INET, 0));
    assert(!io.RefreshTopology());
    assert(io.Send(ip.data(), ip.size(), &context, 1) == Result::Rejected);
    MockWinpk::failCancel = true;
    assert(io.Close() == ERROR_ACCESS_DENIED && !MockWinpk::activeEvent && !MockWinpk::mode);
    Vpn::RouteChanged(AF_INET);
    MockWinpk::failCancel = false;
    assert(io.Close() == ERROR_SUCCESS && !MockWinpk::routeChanged);

    Vpn::ppp = false;
    Vpn::routes = {default4};
    assert(std::string_view(io.Open(false, true)) == "ready");
    Vpn::ppp = true;
    Vpn::routes.push_back(split4);
    Vpn::InterfaceChanged(AF_INET);
    assert(!io.RefreshTopology()); // MIGA Full cannot bypass PPP traffic.
    assert(io.Close() == ERROR_SUCCESS);
}

void WinpkPppSettlingTests() {
    using namespace std::chrono_literals;
    using Vpn = MockWinpkPpp;
    using Result = WinpkPacketIo::SendResult;
    const auto eth = Vpn::Route(false, AF_INET, 0);
    const auto split = Vpn::Route(true, AF_INET, 24, {10, 16, 30});
    Vpn::routes = {eth, split};
    WinpkPacketIo io;
    io.api = Vpn::Api();
    assert(std::string_view(io.Open()) == "ready");

    const auto now = WinpkPacketIo::Clock::now();
    bool received = false;
    auto noDispatch = [](auto...) { assert(false); return false; };
    std::array<uint8_t, 20> ip{0x45, 0, 0, 20};
    ip[12] = 192;
    ip[16] = 8;
    PacketContext outbound{};
    outbound.Outbound = true;
    auto pending = [&](auto time, std::string_view expected) {
        assert(io.RefreshTopology(time) && !io.TopologyCurrent());
        assert(io.Diagnostic() == expected);
        assert(io.Read(noDispatch, received));
        assert(io.Send(ip.data(), ip.size(), &outbound, 1) == Result::Rejected);
    };

    Vpn::ppp4 = false;
    Vpn::InterfaceChanged(AF_INET);
    pending(now, "ppp_address_pending");
    Vpn::pppDown = true;
    pending(now + 50ms, "routes_pending"); // GAA marks PPP down before deleting its IPv4 routes.
    Vpn::ppp = false;
    pending(now + 100ms, "routes_pending"); // GAA removes PPP while the forwarding table still lists it.
    Vpn::routes = {eth};
    Vpn::adapterPending = true;
    pending(now + 150ms, "binding_pending");
    Vpn::adapterPending = Vpn::pppDown = false;
    assert(io.RefreshTopology(now + 200ms) && io.TopologyCurrent() && !io.HasPpp());
    assert(std::string_view(io.Diagnostic()) == "none");

    Vpn::ppp = Vpn::ppp4 = true;
    Vpn::routes = {eth, split};
    Vpn::InterfaceChanged(AF_INET);
    assert(io.RefreshTopology(now + 250ms) && io.TopologyCurrent() && io.HasPpp());
    Vpn::failRoutes = true;
    Vpn::RouteChanged(AF_INET);
    pending(now + 300ms, "route_query");
    Vpn::failRoutes = false;
    Vpn::raceInTable = true;
    pending(now + 900ms, "snapshot_changed");
    assert(!io.RefreshTopology(now + 1050ms) && !io.TopologyCurrent()); // New notifications did not extend the deadline.
    Vpn::raceInTable = false;
    assert(io.Close() == ERROR_SUCCESS);

    assert(std::string_view(io.Open()) == "ready");
    Vpn::failRoutes = true;
    pending(now, "route_query");
    Vpn::failDriverHealth = true;
    assert(!io.RefreshTopology(now + 50ms) && std::string_view(io.Diagnostic()) == "driver_health");
    Vpn::failRoutes = Vpn::failDriverHealth = false;
    assert(io.Close() == ERROR_SUCCESS);

    assert(std::string_view(io.Open()) == "ready");
    Vpn::otherInterface = true;
    Vpn::InterfaceChanged(AF_INET);
    assert(!io.RefreshTopology(now) && std::string_view(io.Diagnostic()) == "foreign_interface");
    Vpn::otherInterface = false;
    assert(io.Close() == ERROR_SUCCESS);

    assert(std::string_view(io.Open()) == "ready");
    Vpn::routes.push_back(Vpn::Route(true, AF_INET, 0));
    Vpn::RouteChanged(AF_INET);
    assert(!io.RefreshTopology(now) && std::string_view(io.Diagnostic()) == "full_ppp");
    Vpn::routes.pop_back();
    assert(io.Close() == ERROR_SUCCESS);

    assert(std::string_view(io.Open()) == "ready");
    const auto submissions = Vpn::submissions;
    Vpn::raceSendError = ERROR_OPERATION_ABORTED;
    assert(io.Send(ip.data(), ip.size(), &outbound, 1) == Result::Rejected);
    assert(Vpn::submissions == submissions + 1 && !io.TopologyCurrent());
    Vpn::raceSendError = NO_ERROR;
    assert(io.RefreshTopology(now) && io.TopologyCurrent());
    assert(Vpn::submissions == submissions + 1); // Ambiguous send was not replayed.
    Vpn::notifyInReset = true;
    assert(SetEvent(MockWinpk::activeEvent) && io.Read(noDispatch, received));
    assert(!io.TopologyCurrent() && !received);
    assert(io.RefreshTopology(now + 50ms) && io.TopologyCurrent());
    Vpn::failReset = true;
    assert(SetEvent(MockWinpk::activeEvent) && !io.Read(noDispatch, received));
    assert(std::string_view(io.Diagnostic()) == "event_reset");
    Vpn::notifyInReset = Vpn::failReset = false;
    assert(io.Close() == ERROR_SUCCESS);

    assert(std::string_view(io.Open()) == "ready");
    Vpn::raceSendError = ERROR_INVALID_HANDLE;
    assert(io.Send(ip.data(), ip.size(), &outbound, 1) == Result::Failed);
    assert(std::string_view(io.Diagnostic()) == "driver_send");
    Vpn::raceSendError = NO_ERROR;
    assert(io.Close() == ERROR_SUCCESS);

    // A signaled stop prevents sleeping through a temporary discovery error.
    HANDLE stop = CreateEventW(nullptr, TRUE, TRUE, nullptr);
    assert(stop);
    Vpn::ppp4 = false;
    assert(std::string_view(io.Open(false, false, stop)) == "isolation" && !MockWinpk::mode);
    Vpn::ppp4 = true;
    assert(CloseHandle(stop) && io.Close() == ERROR_SUCCESS);
}
}
