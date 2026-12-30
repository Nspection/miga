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
        constexpr uint16_t inboundReset = 54510, outboundReset = 54511, clientFirst = 54512, peerFirst = 54513, plainSecond = 54514;
        for (const auto port : {inboundReset, outboundReset, clientFirst, peerFirst, plainSecond}) {
            capture("teardown-control-syn", start(port, fake, port + 200), peer);
            capture("teardown-control-syn-ack", tcp(false, port, peer, 0x12, 210, 3000, 124), fake);
            capture("teardown-control-ack", tcp(true, port, fake, 0x10, 220, 124, 3001), peer);
        }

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

        capture("wrong-interface-rst-ack-rejected", tcp(false, inboundReset, peer, 0x14, 230, 3001, 124, 0, 8), 0);
        capture("peer-rst-ack-translated", tcp(false, inboundReset, peer, 0x14, 240, 3001, 124), fake);
        capture("client-data-after-peer-reset-rejected", tcp(true, inboundReset, fake, 0x18, 250, 124, 3001, 8), 0);
        capture("client-rst-ack-translated", tcp(true, outboundReset, fake, 0x14, 230, 124, 3001), peer);
        capture("peer-data-after-client-reset-rejected", tcp(false, outboundReset, peer, 0x18, 240, 3001, 124, 8), 0);

        capture("client-first-fin-ack-translated", tcp(true, clientFirst, fake, 0x11, 230, 124, 3001), peer);
        capture("peer-acks-client-first-fin", tcp(false, clientFirst, peer, 0x10, 240, 3001, 125), fake);
        capture("wrong-interface-second-fin-rejected", tcp(false, clientFirst, peer, 0x11, 245, 3001, 125, 5, 8), 0);
        const auto peerFin = tcp(false, clientFirst, peer, 0x11, 250, 3001, 125, 5);
        capture("peer-second-fin-ack-translated", peerFin, fake);
        capture("peer-short-fin-before-data-ack-rejected", tcp(false, clientFirst, peer, 0x11, 253, 3006, 125), 0);
        capture("client-wrong-final-ack-rejected", tcp(true, clientFirst, fake, 0x10, 255, 125, 3006), 0);
        const auto clientAck = tcp(true, clientFirst, fake, 0x10, 260, 125, 3007);
        capture("client-final-ack-translated", clientAck, peer);
        auto peerRetry = peerFin;
        peerRetry.address.Timestamp = 261;
        capture("peer-second-fin-retransmission-translated", peerRetry, fake);
        auto repeatedClientAck = clientAck;
        repeatedClientAck.address.Timestamp = 262;
        capture("client-repeated-final-ack-translated", repeatedClientAck, peer);
        capture("peer-fin-retry-shifted-sequence-rejected", tcp(false, clientFirst, peer, 0x11, 263, 3002, 125, 4), 0);
        capture("peer-fin-retry-changed-ack-rejected", tcp(false, clientFirst, peer, 0x11, 264, 3001, 126, 5), 0);
        auto changedPeerPayload = tcp(false, clientFirst, peer, 0x11, 265, 3001, 125, 5);
        (*changedPeerPayload.bytes)[40] ^= 1;
        capture("peer-fin-retry-changed-payload-rejected", changedPeerPayload, 0);
        capture("peer-short-fin-after-data-ack-translated", tcp(false, clientFirst, peer, 0x11, 266, 3006, 125), fake);
        capture("client-first-fin-not-replayed-after-close", tcp(true, clientFirst, fake, 0x11, 267, 124, 3001), 0);
        capture("client-data-after-two-fins-rejected", tcp(true, clientFirst, fake, 0x18, 270, 125, 3007, 8), 0);
        auto reopened = tcp(true, clientFirst, fake, 0x10, 290, 125, 3007);
        constexpr uint64_t reopenedEndpoint = 54812;
        owner(reopened, "blocked.exe", reopenedEndpoint, 280);
        const auto replacement = runtime->directory.Find(reopened.view.tuple, reopened.address.Timestamp, false, Clock::now());
        check("reopened-tuple-has-new-owner", replacement && replacement->owner->endpointId == reopenedEndpoint);
        capture("other-owner-exact-final-ack-rejected", reopened, 0);

        capture("peer-first-fin-ack-translated", tcp(false, peerFirst, peer, 0x11, 230, 3001, 124), fake);
        capture("client-acks-peer-first-fin", tcp(true, peerFirst, fake, 0x10, 240, 124, 3002), peer);
        const auto clientFin = tcp(true, peerFirst, fake, 0x11, 250, 124, 3002, 7);
        capture("client-second-fin-ack-translated", clientFin, peer);
        capture("client-short-fin-before-data-ack-rejected", tcp(true, peerFirst, fake, 0x11, 253, 131, 3002), 0);
        capture("peer-wrong-final-ack-rejected", tcp(false, peerFirst, peer, 0x10, 255, 3002, 131), 0);
        const auto peerAck = tcp(false, peerFirst, peer, 0x10, 260, 3002, 132);
        capture("peer-final-ack-translated", peerAck, fake);
        auto clientRetry = clientFin;
        clientRetry.address.Timestamp = 261;
        capture("client-second-fin-retransmission-translated", clientRetry, peer);
        auto repeatedPeerAck = peerAck;
        repeatedPeerAck.address.Timestamp = 262;
        capture("peer-repeated-final-ack-translated", repeatedPeerAck, fake);
        capture("client-fin-retry-wrong-interface-rejected", tcp(true, peerFirst, fake, 0x11, 263, 124, 3002, 7, 8), 0);
        auto changedClientPayload = tcp(true, peerFirst, fake, 0x11, 264, 124, 3002, 7);
        (*changedClientPayload.bytes)[46] ^= 1;
        capture("client-fin-retry-changed-payload-rejected", changedClientPayload, 0);
        capture("client-fin-retry-wrong-flags-rejected", tcp(true, peerFirst, fake, 0x19, 265, 124, 3002, 7), 0);
        capture("client-short-fin-after-data-ack-translated", tcp(true, peerFirst, fake, 0x11, 266, 131, 3002), peer);
        capture("peer-data-after-two-fins-rejected", tcp(false, peerFirst, peer, 0x18, 270, 3002, 132, 8), 0);
        auto foreignFin = clientRetry;
        foreignFin.address.Timestamp = 290;
        owner(foreignFin, "blocked.exe", 54813, 280);
        capture("other-owner-exact-second-fin-rejected", foreignFin, 0);

        capture("plain-first-fin-translated", tcp(true, plainSecond, fake, 0x11, 230, 124, 3001), peer);
        capture("plain-second-fin-translated", tcp(false, plainSecond, peer, 0x11, 240, 3001, 125), fake);
        capture("plain-second-fin-retry-translated", tcp(false, plainSecond, peer, 0x11, 250, 3001, 125), fake);
        capture("plain-final-ack-translated", tcp(true, plainSecond, fake, 0x10, 260, 125, 3002), peer);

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
