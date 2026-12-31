    static bool SyntheticDnsRouteNotificationTests(Logger& logger, ConfigManager& source) {
        using namespace std::chrono_literals;
        constexpr uint32_t dnsInterface = 7;
        constexpr uint32_t localIp = 0xc0000201;
        constexpr uint32_t upstream = 0xcb007101;
        constexpr uint32_t replacementUpstream = 0xcb007102;
        constexpr uint32_t peer = 0xcb007125;
        constexpr uint32_t unrelatedRoute = 0xcb00714d;
        constexpr uint16_t resolverPort = 59901;
        SyntheticDnsResolver emptyAllocator;
        const auto first = SyntheticDnsResolverTestAccess::Allocate(emptyAllocator, "example.com", upstream,
            localIp, dnsInterface);
        assert(first);
        const auto firstFake = *first;
        struct Scenario {
            const char* name;
            uint32_t notifiedInterface;
            uint32_t prefix;
            bool beforeAnswer = false;
            bool tableKnown = true;
            bool unknownNetwork = false;
            bool dnsChanged = false;
            bool beforeDispatch = false;
            MIB_NOTIFICATION_TYPE notification = MibAddInstance;
            uint8_t prefixLength = 32;
        };
        size_t failures = 0;
        for (const auto& scenario : {
            Scenario{"no-notification", 0, 0},
            Scenario{"unrelated-same-interface", dnsInterface, unrelatedRoute},
            Scenario{"unrelated-other-interface", 8, unrelatedRoute},
            Scenario{.name = "unrelated-host-metric", .notifiedInterface = 8, .prefix = unrelatedRoute,
                .notification = MibParameterNotification},
            Scenario{.name = "source-host-metric", .notifiedInterface = 8, .prefix = localIp,
                .notification = MibParameterNotification},
            Scenario{.name = "upstream-host-metric", .notifiedInterface = 8, .prefix = upstream,
                .notification = MibParameterNotification},
            Scenario{.name = "peer-host-metric", .notifiedInterface = 8, .prefix = peer,
                .notification = MibParameterNotification},
            Scenario{.name = "default-route-metric", .notifiedInterface = 8, .prefix = 0,
                .notification = MibParameterNotification, .prefixLength = 0},
            Scenario{.name = "invalid-prefix-metric", .notifiedInterface = 8, .prefix = unrelatedRoute,
                .notification = MibParameterNotification, .prefixLength = 33},
            Scenario{.name = "unknown-route-notification", .notifiedInterface = 8, .prefix = unrelatedRoute,
                .notification = MibInitialNotification},
            Scenario{"fake-32-after-answer", dnsInterface, firstFake},
            Scenario{"fake-32-before-answer", dnsInterface, firstFake, true},
            Scenario{"unknown-table-after-answer", dnsInterface, unrelatedRoute, false, false},
            Scenario{"unknown-network-notification", dnsInterface, 0, false, true, true},
            Scenario{"new-route-to-source", 8, localIp},
            Scenario{"new-route-to-upstream", 8, upstream},
            Scenario{"configured-upstream-changed", dnsInterface, unrelatedRoute, false, true, false, true},
            Scenario{"new-route-to-real-peer", 8, peer},
            Scenario{"fake-32-before-answer-dispatch", dnsInterface, firstFake, false, true, false, false, true},
        }) {
            auto runtime = Fixture(logger, source);
            auto& resolver = runtime->syntheticDns;
            auto& routes = runtime->windowsRoutes;
            auto& config = *runtime->config;
            config.servers.clear();
            config.blockedRoutes.processRules = {"blocked.exe"};
            config.dnsResolverEnabled = true;
            config.dnsResolverReserveRange = true;
            config.dnsResolverReservedThrough = SyntheticDnsStore::LastAddress;
            config.Index();
            SyntheticDnsResolverTestAccess::SetMockPort(resolver, resolverPort);
            const auto initial = submissions.size();
            const auto check = [&](const char* control, bool passed) {
                fprintf(stderr, "MIGA-61 %s %s %s\n", scenario.name, control, passed ? "PASS" : "FAIL");
                failures += !passed;
            };
            const auto receive = [&](Packet packet) {
                packet.address.Network.IfIdx = dnsInterface;
                Receive(*runtime, std::move(packet));
                Pump(*runtime);
            };
            const auto parse = [](Packet& packet) {
                assert(packet.view.Read(packet.bytes->data(), packet.bytes->size()));
            };
            const auto capture = [&](const Packet& packet, bool outbound, uint32_t address, uint8_t flags) {
                const auto before = submissions.size();
                receive(packet);
                const auto count = submissions.size() - before;
                const auto matches = count == 1 && lastSubmissionOutbound == outbound &&
                    lastSubmissionAddress.Network.IfIdx == dnsInterface && submissions.back().size() == 40 &&
                    Read32(submissions.back().data() + (outbound ? 16 : 12)) == address &&
                    submissions.back()[33] == flags;
                fprintf(stderr, "MIGA-61 %s TCP port=%u sends=%zu direction=%s address=%08x flags=%02x\n",
                    scenario.name, unsigned(outbound ? packet.view.tuple.localPort : packet.view.tuple.remotePort),
                    count, count ? (lastSubmissionOutbound ? "out" : "in") : "none",
                    count ? unsigned(Read32(submissions.back().data() + (lastSubmissionOutbound ? 16 : 12))) : 0,
                    count && submissions.back().size() == 40 ? unsigned(submissions.back()[33]) : 0);
                return address ? matches : count == 0;
            };
            const auto syn = [&](uint16_t port, uint32_t destination, const char* owner = "ordinary.exe") {
                auto packet = MakePacket(true, port);
                packet.address.Network.IfIdx = dnsInterface;
                Write32(packet.bytes->data() + 16, destination);
                parse(packet);
                runtime->directory.Observe(packet.view.tuple,
                    std::make_shared<const SocketOwner>(SocketOwner{Identity(port, owner), port, 100}), Clock::now());
                return packet;
            };
            const auto reply = [&](uint16_t port, uint32_t address) {
                auto packet = MakePacket(true, 443, port);
                Write32(packet.bytes->data() + 12, address);
                Write32(packet.bytes->data() + 16, localIp);
                (*packet.bytes)[33] = 0x12;
                packet.address.Outbound = 0;
                packet.address.Timestamp = 210;
                parse(packet);
                return packet;
            };
            const auto notify = [&] {
                if (!scenario.notifiedInterface) return;
                const auto revision = routes.Revision();
                if (scenario.unknownNetwork) TunnelRouteCacheTestAccess::NotifyUnknownNetwork(routes);
                else TunnelRouteCacheTestAccess::NotifyIpv4Route(routes, scenario.notifiedInterface, scenario.prefix,
                    scenario.prefixLength, scenario.notification);
                // Feed the route-table result after the real callback invalidates its cached revision.
                std::vector<std::pair<uint32_t, uint32_t>> covered;
                if (scenario.prefix == firstFake) covered.emplace_back(firstFake, firstFake);
                TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, std::move(covered), scenario.tableKnown);
                TunnelRouteCacheTestAccess::SetDnsPolicy(routes);
                if (scenario.dnsChanged)
                    TunnelRouteCacheTestAccess::ChangeConfiguredDns(routes, dnsInterface, replacementUpstream);
                const auto coverage = routes.FakeIpRoute(firstFake);
                fprintf(stderr, "MIGA-61 %s route if=%u prefix=%08x/%u revision=%llu->%llu coverage=%d\n",
                    scenario.name, unsigned(scenario.notifiedInterface), unsigned(scenario.prefix),
                    unsigned(scenario.prefixLength),
                    static_cast<unsigned long long>(revision), static_cast<unsigned long long>(routes.Revision()),
                    coverage.has_value() ? int(*coverage) : -1);
                check("route-callback", routes.Revision() > revision &&
                    coverage == (scenario.tableKnown ? std::optional<bool>{scenario.prefix == firstFake} : std::nullopt));
            };
            const auto query = [&](uint16_t id, uint16_t clientPort, bool expectSynthetic, auto beforeReply) {
                const auto resolverAddress = id == 6101 && scenario.dnsChanged ? replacementUpstream : upstream;
                auto request = DnsPacket(id, false);
                Write16(request.bytes->data() + 20, clientPort);
                Write32(request.bytes->data() + 16, resolverAddress);
                parse(request);
                runtime->directory.Observe(request.view.tuple,
                    std::make_shared<const SocketOwner>(SocketOwner{Identity(clientPort, "dns.exe"), clientPort, 100}),
                    Clock::now());
                const auto before = submissions.size();
                receive(request);
                uint16_t upstreamId = 0;
                const bool sentQuery = submissions.size() == before + 1 && lastSubmissionOutbound &&
                    Read32(submissions.back().data() + 16) == resolverAddress &&
                    Read16(submissions.back().data() + 20) == (expectSynthetic ? resolverPort : clientPort);
                if (sentQuery) upstreamId = Read16(submissions.back().data() + 28);
                check(expectSynthetic ? "dns-upstream" : "dns-system-upstream", sentQuery);
                beforeReply();
                auto response = DnsPacket(upstreamId, true, {peer});
                Write32(response.bytes->data() + 12, resolverAddress);
                Write16(response.bytes->data() + 22, expectSynthetic ? resolverPort : clientPort);
                parse(response);
                const auto sent = submissions.size();
                if (scenario.beforeDispatch && id == 6100) {
                    response.address.Network.IfIdx = dnsInterface;
                    Receive(*runtime, response);
                    std::function<void()> action;
                    while (runtime->classifierCommands.Pop(action)) { action(); action = {}; }
                    notify();
                    Pump(*runtime);
                } else receive(response);
                DnsMessage parsed;
                uint32_t address = 0, ttl = 0;
                const bool clientReply = submissions.size() == sent + 1 && !lastSubmissionOutbound &&
                    Read16(submissions.back().data() + 22) == clientPort &&
                    Read16(submissions.back().data() + 28) == id;
                PacketView view;
                if (clientReply && view.Read(submissions.back().data(), submissions.back().size()) &&
                    parsed.Read(submissions.back().data(), view) && parsed.addresses.size() == 1) {
                    address = parsed.addresses.front().first;
                    ttl = parsed.addresses.front().second;
                }
                fprintf(stderr, "MIGA-61 %s DNS id=%u sends=%zu client_reply=%d A=%08x ttl=%u issued=%d\n",
                    scenario.name, unsigned(id), submissions.size() - sent, int(clientReply), unsigned(address),
                    unsigned(ttl), int(resolver.Issued(firstFake)));
                return std::pair{address, ttl};
            };
            const auto refreshConnection = [&](uint16_t port, uint32_t newPeer, const char* control) {
                const auto before = submissions.size();
                receive(syn(port, firstFake));
                const bool refresh = submissions.size() == before + 1 && lastSubmissionOutbound &&
                    submissions.back()[9] == 17 && Read32(submissions.back().data() + 16) == upstream &&
                    Read16(submissions.back().data() + 20) == resolverPort;
                check(control, refresh);
                if (refresh) {
                    auto response = DnsPacket(Read16(submissions.back().data() + 28), true, {newPeer});
                    Write16(response.bytes->data() + 22, resolverPort);
                    parse(response);
                    const auto sent = submissions.size();
                    receive(response);
                    check("refreshed-real-peer-used", submissions.size() == sent + 1 && lastSubmissionOutbound &&
                        submissions.back()[9] == 6 && Read32(submissions.back().data() + 16) == newPeer);
                }
                check("refreshed-real-peer-syn-ack", capture(reply(port, newPeer), false, firstFake, 0x12));
            };

            const auto [address, ttl] = query(6100, 53000, true, [&] {
                if (scenario.beforeAnswer) notify();
            });
            if (scenario.beforeAnswer || scenario.beforeDispatch) {
                check(scenario.beforeDispatch ? "queued-fake-answer-not-emitted" : "in-flight-answer-cannot-issue-fake",
                    !address && resolver.Issued(firstFake) == scenario.beforeDispatch);
                const auto [freshAddress, freshTtl] = query(6101, 53001, false, [] {});
                check("fresh-system-dns-real-answer", freshAddress == peer && freshTtl == 60);
                check(scenario.beforeDispatch ? "issued-fake-prefix-blocked" : "unissued-fake-prefix-system-path",
                    capture(syn(54100, firstFake), true, scenario.beforeDispatch ? 0 : firstFake, 2));
            } else {
                check("first-positive-dns", address == firstFake && ttl == 60 && resolver.Issued(firstFake));
                const auto existing = syn(54101, firstFake);
                check("first-fake-syn", capture(existing, true, peer, 2));
                check("first-fake-syn-ack", capture(reply(54101, peer), false, firstFake, 0x12));
                const auto native = syn(54102, peer);
                check("first-native-syn", capture(native, true, peer, 2));
                const auto expiry = SyntheticDnsResolverTestAccess::DirectAnswerExpiry(resolver, "example.com",
                    upstream, localIp, dnsInterface);
                check("positive-ttl-before-event", expiry && *expiry > Clock::now());
                notify();
                const bool available = scenario.prefix != firstFake && scenario.tableKnown;
                const bool globalNotification = scenario.unknownNetwork || scenario.prefixLength != 32 ||
                    scenario.notification == MibInitialNotification;
                const bool bound = available && !globalNotification && !scenario.dnsChanged &&
                    scenario.prefix != upstream && scenario.prefix != localIp;
                if (scenario.prefix == peer) {
                    refreshConnection(54103, peer + 1, "real-peer-route-forces-dns-refresh-before-syn");
                } else {
                    check("first-new-fake-syn-without-fresh-dns", capture(syn(54103, firstFake), true, bound ? peer : 0, 2));
                }
                if (bound && scenario.prefix != peer)
                    check("first-new-fake-syn-ack", capture(reply(54103, peer), false, firstFake, 0x12));
                else if (!available)
                    check("inbound-fake-conflict", capture(reply(54103, firstFake), false, 0, 0x12));
                check("issued-address-history", resolver.Issued(firstFake));
                check("neighboring-native-reply", capture(reply(54102, peer), false, peer, 0x12));
                auto ack = existing;
                (*ack.bytes)[33] = 0x10;
                ack.address.Timestamp = 220;
                parse(ack);
                check("established-fake-neighbor", capture(ack, true, available ? peer : 0, 0x10));
                const auto [freshAddress, freshTtl] = query(6101, 53001, available, [] {});
                const bool correctAddress = scenario.dnsChanged
                    ? SyntheticDnsStore::Contains(freshAddress) && freshAddress != firstFake && resolver.Issued(freshAddress)
                    : freshAddress == (available ? firstFake : peer);
                check("fresh-dns-answer", correctAddress && freshTtl == 60);
                check("syn-after-fresh-dns", capture(syn(54104, freshAddress ? freshAddress : firstFake), true, peer, 2));
                check("syn-ack-after-fresh-dns", capture(reply(54104, peer), false, freshAddress, 0x12));
                if (scenario.prefix == firstFake) {
                    TunnelRouteCacheTestAccess::NotifyIpv4HostRoute(routes, dnsInterface, firstFake, MibDeleteInstance);
                    TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes);
                    TunnelRouteCacheTestAccess::SetDnsPolicy(routes);
                    check("fake-route-deleted", routes.FakeIpRoute(firstFake) == false && resolver.Issued(firstFake));
                    check("fake-route-deletion-keeps-warm-answer", capture(syn(54107, firstFake), true, peer, 2));
                    check("fake-route-deletion-keeps-reverse-translation", capture(reply(54107, peer), false, firstFake, 0x12));
                }

                if (!scenario.notifiedInterface) {
                    const auto refreshedExpiry = SyntheticDnsResolverTestAccess::DirectAnswerExpiry(resolver,
                        "example.com", upstream, localIp, dnsInterface);
                    auto boundary = syn(54105, firstFake);
                    RouteDecision warm, expired;
                    SyntheticDnsResolver::Outputs out;
                    if (refreshedExpiry) {
                        resolver.Route(boundary, config, "ordinary.exe", runtime->buffers, *refreshedExpiry - 1s, warm, out);
                        resolver.Route(boundary, config, "ordinary.exe", runtime->buffers, *refreshedExpiry, expired, out);
                    }
                    check("ttl-one-second-before-expiry", refreshedExpiry && !warm.resolutionPending &&
                        warm.route.kind == FlowRoute::Kind::Direct && warm.route.translatedIp == peer);
                    check("ttl-at-expiry", refreshedExpiry && expired.resolutionPending &&
                        expired.route.kind == FlowRoute::Kind::Unavailable);
                }
            }
            check("same-real-peer-blocked-owner", capture(syn(54106, peer, "blocked.exe"), true, 0, 2));
            submissions.resize(initial);
        }
        fprintf(stderr, "MIGA-61 route notification regression failures=%zu\n", failures);
        return failures == 0;
    }
