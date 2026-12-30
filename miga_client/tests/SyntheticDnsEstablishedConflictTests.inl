    static bool SyntheticDnsEstablishedConflictTests(Logger& logger, ConfigManager& source) {
        constexpr uint32_t index = 7, sourceIp = 0xc0000201, upstream = 0xcb007101, peer = 0xcb007125;
        constexpr uint32_t gateway = 0xc00002fe;
        constexpr uint16_t clientPort = 53000, resolverPort = 59901, establishedPort = 54500;
        auto runtime = Fixture(logger, source);
        auto& routes = runtime->windowsRoutes;
        TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway);
        auto& resolver = runtime->syntheticDns;
        auto& config = *runtime->config;
        config.servers.clear();
        config.blockedRoutes.processRules = {"blocked.exe"};
        config.dnsResolverEnabled = true;
        config.dnsResolverReserveRange = true;
        config.dnsResolverReservedThrough = SyntheticDnsStore::LastAddress;
        config.Index();
        SyntheticDnsResolverTestAccess::SetMockPort(resolver, resolverPort);
        const auto initial = submissions.size();
        size_t failures = 0;
        const auto check = [&](const char* control, bool success) {
            fprintf(stderr, "MIGA-61 established-fake-conflict %s %s\n", control, success ? "PASS" : "FAIL");
            failures += !success;
        };
        const auto receive = [&](Packet packet) { Receive(*runtime, std::move(packet)); Pump(*runtime); };
        const auto parse = [](Packet& packet) {
            assert(packet.view.Read(packet.bytes->data(), packet.bytes->size()));
        };
        const auto owner = [&](const Packet& packet, const char* name, uint64_t endpoint, int64_t timestamp) {
            const auto pid = static_cast<uint32_t>(endpoint);
            runtime->directory.Observe(packet.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{Identity(pid, name), endpoint, timestamp}), Clock::now());
        };
        auto request = DnsPacket(6160, false);
        request.address.Network.IfIdx = index;
        owner(request, "dns.exe", clientPort, 100);
        receive(request);
        const bool sentQuery = submissions.size() == initial + 1 && lastSubmissionOutbound &&
            Read32(submissions.back().data() + 16) == upstream && Read16(submissions.back().data() + 20) == resolverPort;
        check("upstream-query", sentQuery);
        auto answer = DnsPacket(sentQuery ? Read16(submissions.back().data() + 28) : 0, true, {peer});
        answer.address.Network.IfIdx = index;
        Write16(answer.bytes->data() + 22, resolverPort);
        parse(answer);
        receive(answer);
        PacketView view;
        DnsMessage message;
        const bool answered = submissions.size() == initial + 2 && !lastSubmissionOutbound &&
            view.Read(submissions.back().data(), submissions.back().size()) &&
            message.Read(submissions.back().data(), view) && message.addresses.size() == 1;
        const auto fake = answered ? message.addresses.front().first : SyntheticDnsStore::FirstAddress;
        check("positive-fake-answer", answered && resolver.Issued(fake) && message.addresses.front().second == 60);

        const auto tcp = [&](bool outbound, uint16_t port, uint32_t remote, uint8_t flags, int64_t timestamp,
            uint32_t sequence, uint32_t ack, size_t payload = 0, uint32_t interfaceIndex = 0) {
            auto packet = MakePacket(true, outbound ? port : 443, outbound ? 443 : port, sequence);
            auto& bytes = *packet.bytes;
            bytes.resize(40 + payload, 0x5a);
            Write16(bytes.data() + 2, static_cast<uint16_t>(bytes.size()));
            Write32(bytes.data() + 12, outbound ? sourceIp : remote);
            Write32(bytes.data() + 16, outbound ? remote : sourceIp);
            Write32(bytes.data() + 28, ack);
            bytes[33] = flags;
            packet.address.Outbound = outbound;
            packet.address.Timestamp = timestamp;
            packet.address.Network.IfIdx = interfaceIndex ? interfaceIndex : index;
            parse(packet);
            return packet;
        };
        const auto capture = [&](const char* control, const Packet& packet, uint32_t expectedPeer) {
            const auto before = submissions.size();
            receive(packet);
            const auto count = submissions.size() - before;
            uint32_t wirePeer = 0;
            if (count && submissions.back().size() >= 40)
                wirePeer = Read32(submissions.back().data() + (lastSubmissionOutbound ? 16 : 12));
            fprintf(stderr, "MIGA-61 established-fake-conflict %s sent=%zu wire-peer=%08x\n", control, count, unsigned(wirePeer));
            check(control, expectedPeer ? count == 1 && lastSubmissionOutbound == packet.address.Outbound &&
                wirePeer == expectedPeer && submissions.back()[33] == (*packet.bytes)[33] &&
                submissions.back().size() == packet.bytes->size() : count == 0);
        };
        const auto start = [&](uint16_t port, uint32_t address, uint64_t endpoint, const char* process = "vpn-client.exe") {
            auto syn = tcp(true, port, address, 2, 200, 123, 0);
            owner(syn, process, endpoint, 100);
            return syn;
        };
        const auto syn = start(establishedPort, fake, 54700);
        capture("initial-syn-translated", syn, peer);
        capture("matching-syn-ack-translated", tcp(false, establishedPort, peer, 0x12, 210, 3000, 124), fake);
        capture("final-client-ack-translated", tcp(true, establishedPort, fake, 0x10, 220, 124, 3001), peer);
        const auto halfOpen = start(54501, fake, 54701);
        capture("half-open-syn-translated-before-conflict", halfOpen, peer);
        capture("late-ack-syn-translated-before-conflict", start(54504, fake, 54704), peer);
        capture("late-ack-syn-ack-translated-before-conflict", tcp(false, 54504, peer, 0x12, 210, 4000, 124), fake);

        TunnelRouteCacheTestAccess::NotifyIpv4HostRoute(routes, index, fake);
        TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {{fake, fake}});
        TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway, fake);
        TunnelRouteCacheTestAccess::SetDnsPolicy(routes);
        check("host-route-present", routes.FakeIpRoute(fake) == true);
        capture("established-data-translated-after-host-route", tcp(true, establishedPort, fake, 0x18, 230, 124, 3001, 32), peer);
        capture("established-wire-reply-translated-back", tcp(false, establishedPort, peer, 0x18, 240, 3001, 156, 16), fake);
        capture("host-route-rejects-invalid-final-ack", tcp(true, 54504, fake, 0x10, 230, 124, 4002), 0);
        capture("host-route-allows-confirmed-final-ack", tcp(true, 54504, fake, 0x10, 240, 124, 4001), peer);
        capture("late-ack-connection-data-translated", tcp(true, 54504, fake, 0x18, 250, 124, 4001, 32), peer);
        capture("host-route-rejects-new-syn", start(54502, fake, 54702), 0);
        capture("host-route-rejects-retransmitted-syn", tcp(true, establishedPort, fake, 2, 250, 123, 0), 0);
        capture("host-route-rejects-half-open-data", tcp(true, 54501, fake, 0x18, 230, 124, 3001, 32), 0);
        capture("host-route-rejects-other-interface", tcp(true, establishedPort, fake, 0x18, 260, 156, 3017, 32, 8), 0);
        capture("fake-source-on-inbound-wire-still-blocked", tcp(false, establishedPort, fake, 0x18, 270, 3017, 156, 16), 0);
        capture("other-owner-to-real-peer-remains-blocked", start(54503, peer, 54703, "blocked.exe"), 0);
        capture("other-interface-wire-reply-rejected", tcp(false, establishedPort, peer, 0x18, 278, 3017, 156, 16, 8), 0);

        TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway, fake, gateway - 1);
        capture("different-host-route-gateway-still-blocked", tcp(true, establishedPort, fake, 0x18, 279, 156, 3017, 32), 0);
        TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway, fake);

        TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {{0xc6120000, 0xc613ffff}});
        capture("broad-route-still-blocked", tcp(true, establishedPort, fake, 0x18, 280, 156, 3017, 32), 0);
        TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {}, false);
        capture("unavailable-table-still-blocked", tcp(true, establishedPort, fake, 0x18, 290, 156, 3017, 32), 0);
        TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {{fake, fake}});
        auto reused = tcp(true, establishedPort, fake, 0x18, 310, 156, 3017, 32);
        owner(reused, "blocked.exe", 54711, 300);
        capture("recycled-tuple-new-owner-still-blocked", reused, 0);
        ++runtime->routingEpoch;
        capture("changed-policy-does-not-inherit-pin", tcp(true, 54504, fake, 0x18, 320, 156, 4001, 32), 0);
        submissions.resize(initial);
        fprintf(stderr, "MIGA-61 established-fake-conflict failures=%zu\n", failures);
        return failures == 0;
    }
