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
            uint32_t sequence, uint32_t ack, size_t payload = 0, uint32_t interfaceIndex = 0, uint32_t subInterface = 0) {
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
            packet.address.Network.SubIfIdx = subInterface;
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
                submissions.back().size() == packet.bytes->size() &&
                Read32(submissions.back().data() + 24) == packet.view.tcp.sequence &&
                Read32(submissions.back().data() + 28) == packet.view.tcp.acknowledgment : count == 0);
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
        constexpr uint16_t bareReset = 54515, foreignReset = 54516, advancedReset = 54517;
        constexpr uint16_t crossedClientFirst = 54518, crossedPeerFirst = 54519;
        constexpr uint16_t closingReset = 54520, timeWaitReset = 54521, replacedReset = 54522;
        constexpr uint16_t pendingClientFin = 54523, pendingPeerFin = 54524, pendingReplacedFin = 54525;
        constexpr uint16_t closingPendingAck = 54526, closingFailedAck = 54527;
        constexpr uint16_t finWaitPending = 54528, finWaitFailed = 54529, finWaitSuccess = 54530;
        constexpr uint16_t timeWaitBeforeClientAck = 54531, timeWaitAfterClientAck = 54532;
        constexpr uint16_t closingWithoutObservedAck = 54533;
        constexpr uint16_t foreignPreRouteFin = 54534, foreignPreRouteReset = 54535;
        constexpr uint16_t distantPreRouteFin = 54536, acknowledgedPreRouteFin = 54537;
        constexpr uint16_t earlierPreRouteFin = 54538, laterPreRouteFin = 54539, replacedPreRouteFin = 54540;
        constexpr uint16_t overflowPreRouteFin = 54541, ambiguousPreRouteFin = 54542;
        constexpr uint16_t pinBeforePeerFinAck = 54543, pinDuringCrossedClose = 54544;
        constexpr uint16_t pinnedPeerFirst = 54545, pinnedClientFirst = 54546, pinnedFailedFin = 54547;
        constexpr uint16_t failedFinDataAck = 54548, failedFinRetry = 54549, failedOneFinSend = 54550;
        constexpr uint16_t failedOldFin = 54551, failedFinBeforePin = 54552, rejectedFinSend = 54553;
        constexpr uint16_t ackBeforePeerFin = 54554, ackDeliveredAfterPeerFin = 54555, failedAckBeforePeerFin = 54556;
        constexpr uint16_t clientFinBeforeCompletion = 54557, lateOneFinSend = 54558, replacedPendingPeerFin = 54559;
        constexpr uint16_t failedFinBeforeDataAck = 54560, peerFinalAckBeforeCompletion = 54561;
        for (const auto port : {inboundReset, outboundReset, clientFirst, peerFirst, plainSecond, bareReset,
            foreignReset, advancedReset, crossedClientFirst, crossedPeerFirst, closingReset, timeWaitReset,
            replacedReset, pendingClientFin, pendingPeerFin, pendingReplacedFin, closingPendingAck, closingFailedAck,
            finWaitPending, finWaitFailed, finWaitSuccess, timeWaitBeforeClientAck, timeWaitAfterClientAck,
            closingWithoutObservedAck, foreignPreRouteFin, foreignPreRouteReset, distantPreRouteFin,
            acknowledgedPreRouteFin, earlierPreRouteFin, laterPreRouteFin, replacedPreRouteFin,
            overflowPreRouteFin, ambiguousPreRouteFin, pinBeforePeerFinAck, pinDuringCrossedClose,
            pinnedPeerFirst, pinnedClientFirst, pinnedFailedFin, failedFinDataAck, failedFinRetry,
            failedOneFinSend, failedOldFin, failedFinBeforePin, rejectedFinSend, ackBeforePeerFin,
            ackDeliveredAfterPeerFin, failedAckBeforePeerFin, clientFinBeforeCompletion, lateOneFinSend,
            replacedPendingPeerFin, failedFinBeforeDataAck, peerFinalAckBeforeCompletion}) {
            capture("teardown-control-syn", start(port, fake, port + 200), peer);
            capture("teardown-control-syn-ack", tcp(false, port, peer, 0x12, 210, 3000, 124), fake);
            capture("teardown-control-ack", tcp(true, port, fake, 0x10, 220, 124, 3001), peer);
        }

        check("r8-original-route", routes.FakeIpRoute(fake) == false);
        capture("r8-foreign-fin-uses-original-route",
            tcp(false, foreignPreRouteFin, peer, 0x11, 230, 3001, 124, 0, 8), fake);
        capture("r8-foreign-reset-uses-original-route",
            tcp(false, foreignPreRouteReset, peer, 0x04, 230, 3001, 0, 0, index, 1), fake);
        capture("r8-distant-fin-uses-original-route",
            tcp(false, distantPreRouteFin, peer, 0x11, 230, 0x40000000, 124), fake);
        capture("r8-pre-route-peer-fin-with-data",
            tcp(false, acknowledgedPreRouteFin, peer, 0x11, 230, 3001, 124, 8), fake);
        capture("r8-pre-route-peer-fin-observed-by-client",
            tcp(true, acknowledgedPreRouteFin, fake, 0x10, 235, 124, 3010), peer);
        for (const auto port : {earlierPreRouteFin, laterPreRouteFin}) {
            const auto peerFinBeforeRoute = [&](int64_t timestamp, uint32_t sequence, size_t data = 0) {
                capture("r8-competing-pre-route-fin-uses-original-route",
                    tcp(false, port, peer, 0x11, timestamp, sequence, 124, data), fake);
            };
            int64_t timestamp = 230;
            if (port == earlierPreRouteFin) peerFinBeforeRoute(timestamp++, 3001, 8);
            // Repeated copies must leave room for a distinct endpoint.
            for (int repeat = 0; repeat < 20; ++repeat) peerFinBeforeRoute(timestamp++, 0x40000000);
            if (port == laterPreRouteFin) peerFinBeforeRoute(timestamp++, 3001, 8);
            peerFinBeforeRoute(timestamp++, 3001, 8);
            peerFinBeforeRoute(timestamp++, 0x50000000);
            peerFinBeforeRoute(timestamp++, 0x40000000);
            peerFinBeforeRoute(timestamp++, 0x60000000);
            for (uint32_t extra = 0; extra < 20; ++extra) peerFinBeforeRoute(timestamp++, 0x70000000 + extra);
            peerFinBeforeRoute(timestamp++, 3001, 8);
            capture("r8-local-ack-selects-pre-route-fin",
                tcp(true, port, fake, 0x10, timestamp, 124, 3010), peer);
        }
        for (uint32_t extra = 0; extra < 20; ++extra)
            capture("r8-overflow-candidates-use-original-route",
                tcp(false, overflowPreRouteFin, peer, 0x11, 230 + extra, 0x70000000 + extra, 124), fake);
        capture("r8-fin-beyond-budget-still-uses-original-route",
            tcp(false, overflowPreRouteFin, peer, 0x11, 250, 3101, 124), fake);
        capture("r8-ack-of-unrecorded-fin-still-uses-original-route",
            tcp(true, overflowPreRouteFin, fake, 0x10, 255, 124, 3102), peer);
        capture("r8-client-fin-before-ambiguous-peer-ack",
            tcp(true, ambiguousPreRouteFin, fake, 0x11, 230, 124, 3001), peer);
        capture("r8-first-peer-fin-variant",
            tcp(false, ambiguousPreRouteFin, peer, 0x11, 232, 3001, 125, 8), fake);
        capture("r8-second-peer-fin-variant-same-end",
            tcp(false, ambiguousPreRouteFin, peer, 0x11, 233, 3001, 124, 8), fake);
        capture("r8-local-ack-of-shared-peer-fin-end",
            tcp(true, ambiguousPreRouteFin, fake, 0x10, 235, 125, 3010), peer);
        capture("r8-old-generation-fin-before-replacement",
            tcp(false, replacedPreRouteFin, peer, 0x11, 230, 3001, 124, 8), fake);
        auto newGeneration = tcp(true, replacedPreRouteFin, fake, 0x02, 240, 223, 0);
        owner(newGeneration, "vpn-client.exe", 54900, 239);
        capture("r8-replacement-syn-before-host-route", newGeneration, peer);
        capture("r8-replacement-syn-ack-before-host-route",
            tcp(false, replacedPreRouteFin, peer, 0x12, 241, 3000, 224), fake);
        capture("r8-replacement-handshake-ack-before-host-route",
            tcp(true, replacedPreRouteFin, fake, 0x10, 242, 224, 3001), peer);
        capture("r8-replacement-data-ack-does-not-confirm-old-fin",
            tcp(true, replacedPreRouteFin, fake, 0x10, 249, 224, 3010), peer);
        for (const auto port : {foreignPreRouteFin, foreignPreRouteReset, distantPreRouteFin})
            capture("r8-client-fin-on-original-route", tcp(true, port, fake, 0x11, 240, 124, 3001), peer);
        capture("r8-client-fin-before-pending-crossed-fin",
            tcp(true, pinDuringCrossedClose, fake, 0x11, 225, 124, 3001), peer);
        for (const auto port : {pinBeforePeerFinAck, pinDuringCrossedClose}) {
            capture("r8-fin-before-pin-and-local-ack",
                tcp(false, port, peer, 0x11, 230, 3001, 124, 8), fake);
            capture("r8-distant-fin-before-pin-and-local-ack",
                tcp(false, port, peer, 0x11, 231, 0x40000000, 124), fake);
        }

        TunnelRouteCacheTestAccess::NotifyIpv4HostRoute(routes, index, fake);
        TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {{fake, fake}});
        TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway, fake);
        TunnelRouteCacheTestAccess::SetDnsPolicy(routes);
        check("host-route-present", routes.FakeIpRoute(fake) == true);
        for (const auto port : {foreignPreRouteFin, foreignPreRouteReset, distantPreRouteFin}) {
            capture("r8-foreign-interface-fin-rejected-after-host-route",
                tcp(false, port, peer, 0x11, 245, 3001, 125, 0, 8), 0);
            capture("r8-correct-peer-fin-after-host-route", tcp(false, port, peer, 0x11, 250, 3001, 125), fake);
            capture("r8-client-final-ack-after-host-route", tcp(true, port, fake, 0x10, 260, 125, 3002), peer);
            capture("r8-changed-peer-fin-rejected", tcp(false, port, peer, 0x11, 265, 3001, 124), 0);
            capture("r8-exact-peer-fin-retry", tcp(false, port, peer, 0x11, 270, 3001, 125), fake);
            capture("r8-time-wait-reset-rejected", tcp(false, port, peer, 0x04, 275, 3002, 0), 0);
        }
        capture("r8-acknowledged-pre-route-fin-remains-confirmed",
            tcp(false, acknowledgedPreRouteFin, peer, 0x11, 245, 3010, 124), 0);
        capture("r8-client-fin-after-observed-pre-route-fin",
            tcp(true, acknowledgedPreRouteFin, fake, 0x11, 250, 124, 3010), peer);
        capture("r8-peer-final-ack-after-observed-pre-route-fin",
            tcp(false, acknowledgedPreRouteFin, peer, 0x10, 260, 3010, 125), fake);
        for (const auto port : {earlierPreRouteFin, laterPreRouteFin}) {
            capture("r8-competing-fin-rejected-after-pinning",
                tcp(false, port, peer, 0x11, 280, 3010, 124), 0);
            capture("r8-client-fin-acknowledges-selected-peer-fin",
                tcp(true, port, fake, 0x11, 285, 124, 3010), peer);
            capture("r8-peer-final-ack-matches-selected-fin",
                tcp(false, port, peer, 0x10, 290, 3010, 125), fake);
        }
        for (const auto port : {pinBeforePeerFinAck, pinDuringCrossedClose}) {
            const bool crossed = port == pinDuringCrossedClose;
            capture("r8-pinned-fin-after-unconfirmed-end-is-rejected",
                tcp(false, port, peer, 0x11, 240, 3010, 124), 0);
            capture("r8-pinned-fin-retry-on-wrong-interface-is-rejected",
                tcp(false, port, peer, 0x11, 241, 3001, 124, 8, 8), 0);
            capture("r8-pinned-fin-retry-with-changed-payload-is-rejected", [&] {
                auto changed = tcp(false, port, peer, 0x11, 242, 3001, 124, 8);
                (*changed.bytes)[40] ^= 1;
                return changed;
            }(), 0);
            capture("r8-exact-pinned-fin-retry-while-local-ack-is-pending",
                tcp(false, port, peer, 0x11, 243, 3001, 124, 8), fake);
            capture("r8-local-ack-confirms-fin-after-pin",
                tcp(true, port, fake, 0x10, 245, crossed ? 125 : 124, 3010), peer);
            if (!crossed)
                capture("r8-client-fin-after-confirming-pinned-peer-fin",
                    tcp(true, port, fake, 0x11, 250, 124, 3010), peer);
            capture("r8-peer-acks-client-fin-after-pending-transition",
                tcp(false, port, peer, 0x10, 260, 3010, 125), fake);
            capture("r8-pinned-fin-after-confirmed-end-is-rejected",
                tcp(false, port, peer, 0x11, 265, 3010, 124), 0);
        }
        capture("r8-overflow-does-not-admit-unproven-pinned-fin",
            tcp(false, overflowPreRouteFin, peer, 0x11, 260, 3102, 124), 0);
        capture("r8-overflow-does-not-admit-unproven-pinned-reset",
            tcp(false, overflowPreRouteFin, peer, 0x04, 265, 3102, 0), 0);
        capture("r8-ambiguous-end-still-matches-final-ack",
            tcp(true, ambiguousPreRouteFin, fake, 0x10, 260, 125, 3010), peer);
        capture("r8-ambiguous-first-fin-variant-cannot-be-replayed",
            tcp(false, ambiguousPreRouteFin, peer, 0x11, 265, 3001, 125, 8), 0);
        capture("r8-ambiguous-second-fin-variant-cannot-be-replayed",
            tcp(false, ambiguousPreRouteFin, peer, 0x11, 270, 3001, 124, 8), 0);
        capture("r8-ambiguous-peer-ack-does-not-authorize-reset",
            tcp(false, ambiguousPreRouteFin, peer, 0x04, 275, 3010, 0), 0);
        capture("r8-replacement-can-close-at-a-different-fin-end",
            tcp(false, replacedPreRouteFin, peer, 0x11, 260, 3010, 224), fake);
        capture("r8-replacement-client-fin",
            tcp(true, replacedPreRouteFin, fake, 0x11, 265, 224, 3011), peer);
        capture("r8-replacement-final-ack",
            tcp(false, replacedPreRouteFin, peer, 0x10, 270, 3011, 225), fake);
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

        capture("r2-half-open-bare-reset-rejected", tcp(false, 54501, peer, 0x04, 230, 3001, 0), 0);
        capture("r2-unmapped-tuple-does-not-reverse-translate", tcp(false, bareReset, peer + 1, 0x04, 230, 3001, 0), peer + 1);
        capture("r2-wrong-interface-bare-reset-rejected", tcp(false, bareReset, peer, 0x04, 230, 3001, 0, 0, 8), 0);
        capture("r2-wrong-subinterface-bare-reset-rejected", tcp(false, bareReset, peer, 0x04, 231, 3001, 0, 0, index, 1), 0);
        capture("r2-bare-reset-wrong-sequence-rejected", tcp(false, bareReset, peer, 0x04, 232, 3002, 0), 0);
        capture("r2-bare-reset-with-payload-rejected", tcp(false, bareReset, peer, 0x04, 233, 3001, 0, 1), 0);
        capture("r2-bare-reset-with-fin-rejected", tcp(false, bareReset, peer, 0x05, 234, 3001, 0), 0);
        capture("r2-outbound-bare-reset-rejected", tcp(true, bareReset, fake, 0x04, 235, 124, 0), 0);
        capture("r2-established-bare-reset-translated", tcp(false, bareReset, peer, 0x04, 240, 3001, 0), fake);
        capture("r2-after-bare-reset-data-rejected", tcp(true, bareReset, fake, 0x18, 250, 124, 3001, 8), 0);

        capture("r2-peer-data-translated", tcp(false, advancedReset, peer, 0x18, 230, 3001, 124, 9), fake);
        capture("r2-advanced-client-ack-translated", tcp(true, advancedReset, fake, 0x10, 235, 124, 3010), peer);
        capture("r2-stale-client-ack-translated", tcp(true, advancedReset, fake, 0x10, 237, 124, 3001), peer);
        capture("r2-stale-bare-reset-rejected", tcp(false, advancedReset, peer, 0x04, 238, 3001, 0), 0);
        capture("r2-advanced-bare-reset-translated", tcp(false, advancedReset, peer, 0x04, 240, 3010, 0), fake);
        auto resetReplacement = tcp(true, foreignReset, fake, 0x10, 239, 124, 3001);
        owner(resetReplacement, "blocked.exe", 54816, 230);
        capture("r2-new-owner-bare-reset-rejected", tcp(false, foreignReset, peer, 0x04, 240, 3001, 0), 0);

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

        for (const auto port : {crossedClientFirst, crossedPeerFirst}) {
            const bool clientSentFirst = port == crossedClientFirst;
            const auto firstPeer = clientSentFirst ? fake : peer;
            const auto secondPeer = clientSentFirst ? peer : fake;
            const auto firstWirePeer = clientSentFirst ? peer : fake;
            const auto secondWirePeer = clientSentFirst ? fake : peer;
            const uint32_t firstSequence = clientSentFirst ? 124 : 3001;
            const uint32_t secondSequence = clientSentFirst ? 3001 : 124;
            const size_t payloadLength = clientSentFirst ? 0 : 5;
            const uint32_t firstEnd = firstSequence + static_cast<uint32_t>(payloadLength) + 1;
            const auto firstFin = tcp(clientSentFirst, port, firstPeer, 0x11, 230, firstSequence, secondSequence, payloadLength);
            const auto secondFin = tcp(!clientSentFirst, port, secondPeer, 0x11, 240, secondSequence, firstSequence);
            capture("r3-crossed-first-fin-translated", firstFin, firstWirePeer);
            capture("r3-crossed-second-fin-translated", secondFin, secondWirePeer);
            capture("r3-crossed-ack-of-second-fin-translated",
                tcp(clientSentFirst, port, firstPeer, 0x10, 250, firstEnd, secondSequence + 1), firstWirePeer);

            capture("r3-first-fin-with-changed-ack-rejected",
                tcp(clientSentFirst, port, firstPeer, 0x11, 260, firstSequence, secondSequence + 1, payloadLength), 0);
            capture("r3-first-fin-with-changed-flags-rejected",
                tcp(clientSentFirst, port, firstPeer, 0x19, 261, firstSequence, secondSequence, payloadLength), 0);
            capture("r3-first-fin-with-changed-sequence-rejected",
                tcp(clientSentFirst, port, firstPeer, 0x11, 262, firstSequence + 1, secondSequence, payloadLength), 0);
            capture("r3-first-fin-on-wrong-interface-rejected",
                tcp(clientSentFirst, port, firstPeer, 0x11, 263, firstSequence, secondSequence, payloadLength, 8), 0);
            if (payloadLength) {
                auto changedPayload = tcp(clientSentFirst, port, firstPeer, 0x11, 264, firstSequence, secondSequence, payloadLength);
                (*changedPayload.bytes)[40] ^= 1;
                capture("r3-first-fin-with-changed-data-rejected", changedPayload, 0);
                capture("r3-first-fin-with-trimmed-data-rejected",
                    tcp(clientSentFirst, port, firstPeer, 0x11, 265, firstEnd - 1, secondSequence), 0);
            }
            capture("r3-second-fin-with-changed-ack-rejected",
                tcp(!clientSentFirst, port, secondPeer, 0x11, 266, secondSequence, firstEnd), 0);
            auto secondRetry = secondFin;
            secondRetry.address.Timestamp = 267;
            capture("r3-crossed-second-fin-retry-translated", secondRetry, secondWirePeer);
            auto firstRetry = firstFin;
            firstRetry.address.Timestamp = 268;
            capture(clientSentFirst ? "r3-unacknowledged-client-first-fin-replayed" : "r3-unacknowledged-peer-first-fin-replayed",
                firstRetry, firstWirePeer);
            if (clientSentFirst) {
                capture("r3-crossed-ack-of-first-fin-translated",
                    tcp(false, port, peer, 0x10, 270, secondSequence + 1, firstEnd), fake);
                firstRetry.address.Timestamp = 271;
                capture("r3-acknowledged-first-fin-rejected", firstRetry, 0);
            } else {
                auto replacementAck = tcp(true, port, fake, 0x10, 270, secondSequence + 1, firstEnd);
                owner(replacementAck, "blocked.exe", 54819, 270);
                firstRetry.address.Timestamp = 271;
                capture("r3-other-owner-first-fin-rejected", firstRetry, 0);
            }
        }

        for (const auto port : {closingReset, timeWaitReset, replacedReset}) {
            capture("r4-client-fin-translated", tcp(true, port, fake, 0x11, 230, 124, 3001), peer);
            capture("r4-crossed-peer-fin-translated", tcp(false, port, peer, 0x11, 240, 3001, 124), fake);
            capture("r4-client-ack-translated", tcp(true, port, fake, 0x10, 250, 125, 3002), peer);
            if (port == timeWaitReset) {
                capture("r4-peer-ack-translated", tcp(false, port, peer, 0x10, 260, 3002, 125), fake);
                capture("r4-time-wait-reset-rejected", tcp(false, port, peer, 0x04, 270, 3002, 0), 0);
            } else if (port == replacedReset) {
                const auto replacement = tcp(true, port, fake, 0x10, 260, 125, 3002);
                owner(replacement, "blocked.exe", 54822, 260);
                capture("r4-other-owner-reset-rejected", tcp(false, port, peer, 0x04, 270, 3002, 0), 0);
            } else {
                capture("r4-wrong-interface-reset-rejected", tcp(false, port, peer, 0x04, 260, 3002, 0, 0, 8), 0);
                capture("r4-wrong-sequence-reset-rejected", tcp(false, port, peer, 0x04, 261, 3001, 0), 0);
                capture("r4-closing-exact-reset-translated", tcp(false, port, peer, 0x04, 270, 3002, 0), fake);
            }
        }

        static bool deferNextSend = false;
        static bool rejectNextSend = false;
        runtime->packetIo.reinject.SetApi({[](HANDLE handle, const VOID* bytes, UINT length, UINT* sent, UINT64 flags,
            const WINDIVERT_ADDRESS* addresses, UINT addressLength, OVERLAPPED* operation) -> BOOL {
            const auto record = SendMock(handle, bytes, length, sent, flags, addresses, addressLength, operation);
            if (std::exchange(deferNextSend, false))
                return PendingSend(handle, bytes, length, sent, flags, addresses, addressLength, operation);
            if (std::exchange(rejectNextSend, false)) {
                SetLastError(ERROR_OPERATION_ABORTED);
                return FALSE;
            }
            return record;
        }, SendResult, CancelSend});
        const auto signalOperation = [&](OVERLAPPED* operation, bool success) {
            pendingSends.at(operation).cancelled = !success;
            Check(SetEvent(operation->hEvent), "test send completion event was not signaled");
        };
        const auto signalSend = [&](bool success) {
            Check(pendingSends.size() == 1, "expected one pending FIN or acknowledgment");
            signalOperation(pendingSends.begin()->first, success);
        };
        const auto finishAck = [&](bool success) {
            signalSend(success);
            runtime->packetIo.reinject.Reap();
            Check(pendingSends.empty(), "FIN acknowledgment completion was not reaped");
        };
        for (const auto port : {pendingClientFin, pendingPeerFin, pendingReplacedFin}) {
            const bool clientSentFirst = port != pendingPeerFin;
            const auto firstAddress = clientSentFirst ? fake : peer;
            const auto secondAddress = clientSentFirst ? peer : fake;
            const auto firstSequence = clientSentFirst ? 124u : 3001u;
            const auto secondSequence = clientSentFirst ? 3001u : 124u;
            auto firstFin = tcp(clientSentFirst, port, firstAddress, 0x11, 230, firstSequence, secondSequence);
            const auto secondFin = tcp(!clientSentFirst, port, secondAddress, 0x11, 240, secondSequence, firstSequence);
            auto ack = tcp(!clientSentFirst, port, secondAddress, 0x10, 250, secondSequence + 1, firstSequence + 1);
            capture("r5-first-fin-translated", firstFin, secondAddress);
            capture("r5-crossed-second-fin-translated", secondFin, firstAddress);
            deferNextSend = true;
            capture("r5-fin-ack-submitted", ack, firstAddress);
            Check(pendingSends.size() == 1, "FIN acknowledgment was not pending");
            firstFin.address.Timestamp = 260;
            capture(clientSentFirst ? "r5-client-first-fin-replayed-while-ack-pending" :
                "r5-peer-first-fin-replayed-while-ack-pending", firstFin, secondAddress);
            if (port == pendingReplacedFin) {
                // Reuse the tuple and TCP sequence numbers while the old send is still pending.
                TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {});
                TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway);
                auto syn = tcp(true, port, fake, 2, 310, 123, 0);
                owner(syn, "vpn-client.exe", 54825, 300);
                capture("r5-replacement-syn-translated", syn, peer);
                capture("r5-replacement-syn-ack-translated", tcp(false, port, peer, 0x12, 320, 3000, 124), fake);
                capture("r5-replacement-handshake-confirmed", tcp(true, port, fake, 0x10, 330, 124, 3001), peer);
                TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {{fake, fake}});
                TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway, fake);
                firstFin.address.Timestamp = 340;
                auto nextSecondFin = secondFin;
                nextSecondFin.address.Timestamp = 350;
                capture("r5-replacement-first-fin-translated", firstFin, secondAddress);
                capture("r5-replacement-second-fin-translated", nextSecondFin, firstAddress);
                finishAck(true);
                firstFin.address.Timestamp = 360;
                capture("r5-old-completion-keeps-new-generation-fin-retry", firstFin, secondAddress);
            } else {
                finishAck(false);
                firstFin.address.Timestamp = 270;
                capture(clientSentFirst ? "r5-client-first-fin-replayed-after-ack-failure" :
                    "r5-peer-first-fin-replayed-after-ack-failure", firstFin, secondAddress);
                ack.address.Timestamp = 280;
                deferNextSend = true;
                capture("r5-fin-ack-resubmitted", ack, firstAddress);
                signalSend(true);
                firstFin.address.Timestamp = 290;
                capture(clientSentFirst ? "r5-client-first-fin-rejected-after-ack-success" :
                    "r5-peer-first-fin-rejected-after-ack-success", firstFin, 0);
                runtime->packetIo.reinject.Reap();
                Check(pendingSends.empty(), "first FIN acknowledgment completion was not reaped");
            }
        }

        for (const auto port : {closingPendingAck, closingFailedAck, closingWithoutObservedAck,
            timeWaitBeforeClientAck, timeWaitAfterClientAck}) {
            capture("r6-closing-client-fin-translated", tcp(true, port, fake, 0x11, 230, 124, 3001), peer);
            capture("r6-closing-peer-fin-translated", tcp(false, port, peer, 0x11, 240, 3001, 124), fake);
            if (port == closingWithoutObservedAck) {
                capture("r6-injected-fin-rejects-pre-fin-reset", tcp(false, port, peer, 0x04, 245, 3001, 0), 0);
                capture("r6-wrong-client-ack-sequence-rejected", tcp(true, port, fake, 0x10, 246, 124, 3002), 0);
                capture("r6-unobserved-fin-rejects-post-fin-reset", tcp(false, port, peer, 0x04, 247, 3002, 0), 0);
                continue;
            }
            const auto peerAck = tcp(false, port, peer, 0x10, 250, 3002, 125);
            const auto clientAck = tcp(true, port, fake, 0x10, 251, 125, 3002);
            if (port == timeWaitBeforeClientAck)
                capture("r6-time-wait-peer-ack-first", peerAck, fake);
            deferNextSend = true;
            capture("r6-closing-client-ack-submitted", clientAck, peer);
            Check(pendingSends.size() == 1, "expected pending client acknowledgment");
            if (port == closingFailedAck || port == timeWaitBeforeClientAck) finishAck(false);
            if (port == timeWaitAfterClientAck) {
                auto laterAck = peerAck;
                laterAck.address.Timestamp = 252;
                capture("r6-time-wait-peer-ack-second", laterAck, fake);
            }
            capture("r6-closing-stale-reset-rejected", tcp(false, port, peer, 0x04, 260, 3001, 0), 0);
            capture("r6-closing-advanced-reset-rejected", tcp(false, port, peer, 0x04, 261, 3003, 0), 0);
            capture("r6-closing-foreign-interface-reset-rejected", tcp(false, port, peer, 0x04, 262, 3002, 0, 8), 0);
            const bool closing = port == closingPendingAck || port == closingFailedAck;
            capture(port == closingPendingAck ? "r6-closing-reset-during-client-ack" :
                port == closingFailedAck ? "r6-closing-reset-after-client-ack-failure" : "r6-time-wait-exact-reset-rejected",
                tcp(false, port, peer, 0x04, 270, 3002, 0), closing ? fake : 0);
            if (port == closingPendingAck || port == timeWaitAfterClientAck) finishAck(true);
            if (port == timeWaitAfterClientAck)
                capture("r6-time-wait-after-client-ack-success", tcp(false, port, peer, 0x04, 271, 3002, 0), 0);
        }

        for (const auto port : {finWaitPending, finWaitFailed, finWaitSuccess}) {
            capture("r6-fin-wait-client-fin-translated", tcp(true, port, fake, 0x11, 230, 124, 3001), peer);
            deferNextSend = true;
            capture("r6-fin-wait-peer-fin-ack-submitted", tcp(false, port, peer, 0x11, 240, 3001, 125), fake);
            Check(pendingSends.size() == 1, "expected pending peer FIN+ACK");
            if (port == finWaitFailed) finishAck(false);
            if (port == finWaitSuccess) signalSend(true);
            capture("r6-fin-wait-post-fin-reset-rejected", tcp(false, port, peer, 0x04, 250, 3002, 0), 0);
            capture("r6-fin-wait-wrong-interface-reset-rejected", tcp(false, port, peer, 0x04, 251, 3001, 0, 8), 0);
            capture(port == finWaitPending ? "r6-fin-wait-reset-during-peer-fin-ack" :
                port == finWaitFailed ? "r6-fin-wait-reset-after-peer-fin-ack-failure" : "r6-reset-rejected-after-peer-fin-ack-success",
                tcp(false, port, peer, 0x04, 260, 3001, 0), port == finWaitSuccess ? 0 : fake);
            if (port == finWaitPending) finishAck(false);
            if (port == finWaitSuccess) Check(pendingSends.empty(), "peer FIN+ACK completion was not reaped");
        }

        for (const auto port : {pinnedPeerFirst, pinnedClientFirst, pinnedFailedFin}) {
            const bool clientFirst = port == pinnedClientFirst;
            const auto clientFin = tcp(true, port, fake, 0x11, 242, 137, 3012, 3);
            if (clientFirst) {
                capture("r10-client-data-before-fin",
                    tcp(true, port, fake, 0x18, 231, 124, 3001, 13), peer);
                capture("r10-peer-data-before-client-fin",
                    tcp(false, port, peer, 0x18, 232, 3001, 137, 11), fake);
                capture("r10-client-first-fin", clientFin, peer);
                auto changed = tcp(true, port, fake, 0x11, 243, 137, 3012, 3);
                (*changed.bytes)[40] ^= 1;
                capture("r10-changed-client-fin-before-peer-fin-rejected", changed, 0);
                capture("r10-client-fin-with-changed-ack-before-peer-fin-rejected",
                    tcp(true, port, fake, 0x11, 244, 137, 3011, 3), 0);
                capture("r10-client-fin-with-shorter-payload-rejected",
                    tcp(true, port, fake, 0x11, 245, 137, 3012, 2), 0);
                capture("r10-client-fin-with-longer-payload-rejected",
                    tcp(true, port, fake, 0x11, 246, 137, 3012, 4), 0);
                capture("r10-exact-client-fin-before-peer-fin", clientFin, peer);
                capture("r10-client-data-retry-before-peer-fin",
                    tcp(true, port, fake, 0x18, 245, 124, 3001, 13), peer);
            }
            capture("r10-foreign-pinned-fin-rejected",
                tcp(false, port, peer, 0x11, 246, 3001, 124, 0, 8), 0);
            if (port == pinnedFailedFin) deferNextSend = true;
            capture("r10-distant-fin-on-pinned-route",
                tcp(false, port, peer, 0x11, 247, 0x40000000, clientFirst ? 141 : 124), fake);
            if (port == pinnedFailedFin) finishAck(false);
            if (!clientFirst) {
                capture("r10-client-data-after-unconfirmed-peer-fin",
                    tcp(true, port, fake, 0x18, 248, 124, 3001, 13), peer);
                capture("r10-peer-data-after-unconfirmed-peer-fin",
                    tcp(false, port, peer, 0x18, 249, 3001, 137, 11), fake);
                capture("r10-local-ack-of-ordinary-data",
                    tcp(true, port, fake, 0x10, 250, 137, 3012), peer);
            }
            const auto peerFin = tcp(false, port, peer, 0x11, 251, 3012, clientFirst ? 141 : 137, 8);
            capture("r10-correct-peer-fin-after-distant-pinned-fin", peerFin, fake);
            auto changedPeerFin = tcp(false, port, peer, 0x11, 252, 3012, clientFirst ? 141 : 137, 8);
            (*changedPeerFin.bytes)[40] ^= 1;
            capture("r10-peer-fin-with-changed-data-before-local-ack-rejected", changedPeerFin, 0);
            capture("r10-peer-fin-with-shorter-payload-before-local-ack-rejected",
                tcp(false, port, peer, 0x11, 253, 3012, clientFirst ? 141 : 137, 7), 0);
            capture("r10-peer-fin-with-longer-payload-before-local-ack-rejected",
                tcp(false, port, peer, 0x11, 254, 3012, clientFirst ? 141 : 137, 9), 0);
            capture("r10-peer-fin-with-changed-length-and-ack-before-local-ack-rejected",
                tcp(false, port, peer, 0x11, 255, 3012, clientFirst ? 140 : 136, 10), 0);
            capture("r10-peer-fin-with-changed-length-and-flags-before-local-ack-rejected",
                tcp(false, port, peer, 0x19, 256, 3012, clientFirst ? 141 : 137, 6), 0);
            capture("r10-exact-peer-fin-before-local-ack", peerFin, fake);
            capture("r10-local-ack-confirms-pinned-peer-fin",
                tcp(true, port, fake, 0x10, 257, clientFirst ? 141 : 137, 3021), peer);
            capture("r10-different-peer-fin-end-after-local-ack-rejected",
                tcp(false, port, peer, 0x11, 258, 3021, clientFirst ? 141 : 137), 0);
            if (!clientFirst) {
                capture("r10-changed-peer-fin-after-local-ack-before-client-fin-rejected", changedPeerFin, 0);
                capture("r10-exact-peer-fin-after-local-ack-before-client-fin", peerFin, fake);
                capture("r10-client-fin-after-peer-fin-confirmation",
                    tcp(true, port, fake, 0x11, 259, 137, 3021, 3), peer);
                capture("r10-peer-final-ack", tcp(false, port, peer, 0x10, 260, 3021, 141), fake);
            }
        }

        const auto hostRoute = [&](bool present) {
            if (present) {
                TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {{fake, fake}});
                TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway, fake);
            } else {
                TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {});
                TunnelRouteCacheTestAccess::SetDirectPinPaths(routes, index, gateway);
            }
        };
        for (const auto port : {failedFinDataAck, failedFinBeforeDataAck, failedFinBeforePin, rejectedFinSend}) {
            if (port == failedFinBeforePin) hostRoute(false);
            deferNextSend = port != rejectedFinSend;
            rejectNextSend = port == rejectedFinSend;
            capture("r10-failed-peer-fin-send-at-receive-position",
                tcp(false, port, peer, 0x11, 230, 3001, 124, 7), fake);
            if (port == failedFinBeforeDataAck) finishAck(false);
            if (port == failedFinBeforePin) {
                // Leave the failure ready for the local ACK path to reap.
                signalSend(false);
                hostRoute(true);
            }
            capture("r10-ordinary-data-overlaps-failed-fin-end",
                tcp(false, port, peer, 0x18, 240, 3001, 124, 8), fake);
            capture("r10-local-ack-of-data-overlapping-failed-fin-end",
                tcp(true, port, fake, 0x10, 250, 124, 3009), peer);
            if (port == failedFinDataAck) finishAck(false);
            runtime->packetIo.reinject.Reap();
            Check(pendingSends.empty(), "failed peer FIN completion was not reaped");
            capture("r10-real-peer-fin-after-data-ack-for-failed-fin-end",
                tcp(false, port, peer, 0x11, 260, 3009, 124), fake);
            capture("r10-local-ack-of-real-peer-fin-after-failure",
                tcp(true, port, fake, 0x10, 270, 124, 3010), peer);
            capture("r10-real-peer-fin-end-stays-fixed-after-local-ack",
                tcp(false, port, peer, 0x11, 280, 3010, 124), 0);
        }

        deferNextSend = true;
        capture("r10-first-attempt-before-client-data",
            tcp(false, failedFinRetry, peer, 0x11, 230, 3001, 124, 7), fake);
        finishAck(false);
        capture("r10-client-data-advances-ack-for-peer-fin-retry",
            tcp(true, failedFinRetry, fake, 0x18, 240, 124, 3001, 13), peer);
        capture("r10-peer-fin-retry-with-updated-ack-after-failure",
            tcp(false, failedFinRetry, peer, 0x11, 250, 3001, 137, 7), fake);
        capture("r10-stale-peer-fin-ack-is-rejected-after-retry",
            tcp(false, failedFinRetry, peer, 0x11, 260, 3001, 124, 7), 0);
        capture("r10-local-ack-of-retried-peer-fin",
            tcp(true, failedFinRetry, fake, 0x10, 270, 137, 3009), peer);

        const auto repeatedFin = tcp(false, failedOneFinSend, peer, 0x11, 230, 3001, 124, 7);
        deferNextSend = true;
        capture("r10-first-of-two-identical-fin-sends", repeatedFin, fake);
        Check(pendingSends.size() == 1, "first peer FIN send was not pending");
        const auto failedSend = pendingSends.begin()->first;
        deferNextSend = true;
        capture("r10-second-of-two-identical-fin-sends", repeatedFin, fake);
        Check(pendingSends.size() == 2, "second peer FIN send was not pending");
        pendingSends.at(failedSend).cancelled = true;
        Check(SetEvent(failedSend->hEvent), "first peer FIN completion was not signaled");
        runtime->packetIo.reinject.Reap();
        Check(pendingSends.size() == 1, "failure reaped the wrong peer FIN send");
        capture("r10-surviving-fin-send-still-rejects-changed-end",
            tcp(false, failedOneFinSend, peer, 0x11, 250, 3001, 124, 8), 0);
        finishAck(true);
        capture("r10-local-ack-selects-the-other-fin-send",
            tcp(true, failedOneFinSend, fake, 0x10, 260, 124, 3009), peer);
        capture("r10-other-fin-send-confirms-close-after-one-failure",
            tcp(false, failedOneFinSend, peer, 0x11, 270, 3009, 124), 0);

        deferNextSend = true;
        capture("r10-pending-peer-fin-before-generation-change",
            tcp(false, failedOldFin, peer, 0x11, 230, 3001, 124, 7), fake);
        hostRoute(false);
        const auto replacementSyn = tcp(true, failedOldFin, fake, 0x02, 250, 223, 0);
        owner(replacementSyn, "vpn-client.exe", 54901, 249);
        capture("r10-replacement-syn-before-old-fin-failure", replacementSyn, peer);
        capture("r10-replacement-syn-ack-before-old-fin-failure",
            tcp(false, failedOldFin, peer, 0x12, 251, 3000, 224), fake);
        capture("r10-replacement-handshake-before-old-fin-failure",
            tcp(true, failedOldFin, fake, 0x10, 252, 224, 3001), peer);
        hostRoute(true);
        capture("r10-replacement-peer-fin-at-same-end-as-old-send",
            tcp(false, failedOldFin, peer, 0x11, 260, 3001, 224, 7), fake);
        finishAck(false);
        capture("r10-old-fin-failure-keeps-replacement-candidate",
            tcp(false, failedOldFin, peer, 0x11, 270, 3001, 224, 8), 0);
        capture("r10-local-ack-confirms-replacement-peer-fin",
            tcp(true, failedOldFin, fake, 0x10, 280, 224, 3009), peer);

        for (const auto port : {ackBeforePeerFin, ackDeliveredAfterPeerFin, failedAckBeforePeerFin}) {
            capture("r10-client-fin-before-pending-peer-fin-ack",
                tcp(true, port, fake, 0x11, 230, 124, 3001), peer);
            deferNextSend = true;
            capture("r10-peer-fin-with-payload-pending",
                tcp(false, port, peer, 0x11, 240, 3001, 125, 7), fake);
            Check(pendingSends.size() == 1, "expected pending peer FIN");
            const auto peerSend = pendingSends.begin()->first;
            deferNextSend = true;
            capture("r10-only-local-final-ack-while-peer-fin-is-pending",
                tcp(true, port, fake, 0x10, 250, 125, 3009), peer);
            Check(pendingSends.size() == 2, "expected pending peer FIN and local ACK");
            const auto clientSend = pendingSends.begin()->first == peerSend
                ? std::next(pendingSends.begin())->first : pendingSends.begin()->first;
            if (port == ackDeliveredAfterPeerFin) {
                signalOperation(peerSend, true);
                runtime->packetIo.reinject.Reap();
                Check(pendingSends.contains(clientSend), "local ACK should still be pending");
                capture("r10-peer-fin-payload-cannot-be-omitted-while-local-ack-is-pending",
                    tcp(false, port, peer, 0x11, 255, 3008, 125), 0);
                finishAck(true);
            } else {
                signalOperation(clientSend, port != failedAckBeforePeerFin);
                runtime->packetIo.reinject.Reap();
                Check(pendingSends.contains(peerSend), "peer FIN should still be pending");
                finishAck(true);
            }
            capture("r10-close-without-a-second-local-ack-rejects-peer-fin-at-new-end",
                tcp(false, port, peer, 0x11, 260, 3009, 125), 0);
            capture("r10-delivery-of-local-final-ack-controls-payload-omission",
                tcp(false, port, peer, 0x11, 261, 3008, 125), port == failedAckBeforePeerFin ? 0 : fake);
        }

        deferNextSend = true;
        capture("r10-pending-peer-fin-before-client-fin-with-ack",
            tcp(false, clientFinBeforeCompletion, peer, 0x11, 230, 3001, 124), fake);
        capture("r10-client-fin-acknowledges-pending-peer-fin",
            tcp(true, clientFinBeforeCompletion, fake, 0x11, 240, 124, 3002), peer);
        finishAck(true);
        capture("r10-peer-first-fin-retry-is-rejected-after-delivered-client-fin-ack",
            tcp(false, clientFinBeforeCompletion, peer, 0x11, 250, 3001, 124), 0);
        capture("r10-late-peer-fin-completion-keeps-last-ack-reset-restriction",
            tcp(false, clientFinBeforeCompletion, peer, 0x04, 251, 3002, 0), 0);

        deferNextSend = true;
        capture("r10-peer-fin-pending-before-client-fin-with-payload",
            tcp(false, peerFinalAckBeforeCompletion, peer, 0x11, 230, 3001, 124), fake);
        capture("r10-client-fin-with-payload-acknowledges-pending-peer-fin",
            tcp(true, peerFinalAckBeforeCompletion, fake, 0x11, 240, 124, 3002, 3), peer);
        capture("r10-peer-final-ack-delivered-before-peer-fin-completion",
            tcp(false, peerFinalAckBeforeCompletion, peer, 0x10, 250, 3002, 128), fake);
        finishAck(true);
        capture("r10-peer-final-ack-allows-client-fin-retry-without-payload-after-completion",
            tcp(true, peerFinalAckBeforeCompletion, fake, 0x11, 260, 127, 3002), peer);

        const auto lateFin = tcp(false, lateOneFinSend, peer, 0x11, 230, 3001, 124, 7);
        deferNextSend = true;
        capture("r10-first-fin-attempt-pending-before-local-ack", lateFin, fake);
        Check(pendingSends.size() == 1, "expected first pending peer FIN");
        const auto stillPending = pendingSends.begin()->first;
        deferNextSend = true;
        capture("r10-second-fin-attempt-pending-before-local-ack", lateFin, fake);
        capture("r10-only-local-ack-of-two-pending-fin-attempts",
            tcp(true, lateOneFinSend, fake, 0x10, 240, 124, 3009), peer);
        capture("r10-ordinary-client-data-while-two-fin-attempts-are-pending",
            tcp(true, lateOneFinSend, fake, 0x18, 241, 124, 3009, 4), peer);
        Check(pendingSends.size() == 2, "expected two pending peer FIN attempts");
        const auto successfulSend = pendingSends.begin()->first == stillPending
            ? std::next(pendingSends.begin())->first : pendingSends.begin()->first;
        signalOperation(successfulSend, true);
        runtime->packetIo.reinject.Reap();
        capture("r10-one-successful-fin-confirms-while-another-attempt-remains-pending",
            tcp(false, lateOneFinSend, peer, 0x11, 250, 3009, 128), 0);
        finishAck(false);
        capture("r10-later-fin-send-failure-cannot-undo-confirmed-close",
            tcp(false, lateOneFinSend, peer, 0x11, 260, 3009, 128), 0);

        deferNextSend = true;
        capture("r10-old-peer-fin-pending-with-local-ack",
            tcp(false, replacedPendingPeerFin, peer, 0x11, 230, 3001, 124, 7), fake);
        Check(pendingSends.size() == 1, "expected old pending peer FIN");
        const auto oldPeerSend = pendingSends.begin()->first;
        capture("r10-local-ack-before-replacement",
            tcp(true, replacedPendingPeerFin, fake, 0x10, 240, 124, 3009), peer);
        hostRoute(false);
        const auto newerSyn = tcp(true, replacedPendingPeerFin, fake, 0x02, 250, 223, 0);
        owner(newerSyn, "vpn-client.exe", 54902, 249);
        capture("r10-new-syn-while-acknowledged-old-fin-is-pending", newerSyn, peer);
        capture("r10-new-syn-ack-while-old-fin-is-pending",
            tcp(false, replacedPendingPeerFin, peer, 0x12, 251, 3000, 224), fake);
        capture("r10-new-handshake-while-old-fin-is-pending",
            tcp(true, replacedPendingPeerFin, fake, 0x10, 252, 224, 3001), peer);
        hostRoute(true);
        deferNextSend = true;
        capture("r10-new-pending-peer-fin-at-old-end",
            tcp(false, replacedPendingPeerFin, peer, 0x11, 260, 3001, 224, 7), fake);
        capture("r10-new-generation-data-ack-at-old-end",
            tcp(true, replacedPendingPeerFin, fake, 0x10, 270, 224, 3009), peer);
        Check(pendingSends.size() == 2, "expected old and new pending peer FINs");
        signalOperation(oldPeerSend, true);
        runtime->packetIo.reinject.Reap();
        finishAck(false);
        capture("r10-old-fin-success-cannot-confirm-new-generation-end",
            tcp(false, replacedPendingPeerFin, peer, 0x11, 280, 3009, 224), fake);

        // The two ordinary-path FINs carry the same payload and end. Client data
        // between sends advances the peer's ACK without changing its FIN position.
        // Exercise every ordering of the captured local ACK and the two send results.
        const auto startR11 = [&](uint16_t port) {
            hostRoute(false);
            capture("r11-syn", start(port, fake, port + 200), peer);
            capture("r11-syn-ack", tcp(false, port, peer, 0x12, 210, 3000, 124), fake);
            capture("r11-handshake-ack", tcp(true, port, fake, 0x10, 220, 124, 3001), peer);
        };
        const auto queueR11 = [&](const Packet& packet, OVERLAPPED* earlier = nullptr) {
            const auto queued = pendingSends.size();
            deferNextSend = true;
            capture("r11-queue-peer-fin", packet, fake);
            Check(pendingSends.size() == queued + 1, "expected another pending peer FIN");
            return std::find_if(pendingSends.begin(), pendingSends.end(),
                [earlier](const auto& send) { return send.first != earlier; })->first;
        };
        const auto completeR11 = [&](auto* operation, bool success) {
            signalOperation(operation, success);
            runtime->packetIo.reinject.Reap();
        };
        enum R11Event { LocalAck, EarlierResult, LaterResult };
        const auto competingFinSends = [&](uint16_t port, const std::array<R11Event, 3>& order,
            bool earlierSucceeds, bool laterSucceeds, bool identical) {
            startR11(port);
            const auto earlier = tcp(false, port, peer, 0x11, 230, 3001, 124, 7);
            const auto later = tcp(false, port, peer, 0x11, 250, 3001, identical ? 124 : 137, 7);
            const auto olderSend = queueR11(earlier);
            capture("r11-client-data-between-fin-attempts",
                tcp(true, port, fake, 0x18, 240, 124, 3001, 13), peer);
            const auto newerSend = queueR11(later, olderSend);
            bool ackObserved = false, successObserved = false, resultsPending = true;
            for (size_t i = 0; i < order.size(); ++i) {
                if (order[i] == LocalAck) {
                    const bool olderPending = pendingSends.contains(olderSend);
                    const bool newerPending = pendingSends.contains(newerSend);
                    deferNextSend = true;
                    capture("r11-only-local-ack-of-shared-end",
                        tcp(true, port, fake, 0x10, 260, 137, 3009), peer);
                    const auto ack = std::find_if(pendingSends.begin(), pendingSends.end(), [&](const auto& send) {
                        return (!olderPending || send.first != olderSend) && (!newerPending || send.first != newerSend);
                    });
                    Check(ack != pendingSends.end(), "expected pending outbound ACK");
                    completeR11(ack->first, false);
                    ackObserved = true;
                } else {
                    const bool isEarlier = order[i] == EarlierResult;
                    const bool success = isEarlier ? earlierSucceeds : laterSucceeds;
                    completeR11(isEarlier ? olderSend : newerSend, success);
                    successObserved |= success;
                }
                resultsPending = !pendingSends.empty();
                if (ackObserved && successObserved && resultsPending) {
                    hostRoute(true);
                    capture("r11-close-end-is-fixed-while-another-attempt-is-pending",
                        tcp(false, port, peer, 0x11, 270, 3009, 137), 0);
                    capture("r11-ordinary-data-while-another-attempt-is-pending",
                        tcp(true, port, fake, 0x18, 271, 137, 3008, 4), peer);
                    capture("r11-retry-before-other-result-requires-unambiguous-packet",
                        identical ? earlier : (earlierSucceeds && !laterSucceeds ? earlier : later), identical ? fake : 0);
                }
            }
            Check(!resultsPending, "all FIN completion results should have been reaped");
            hostRoute(true);
            const bool ambiguous = earlierSucceeds && laterSucceeds && !identical;
            capture("r11-earlier-variant-retry-after-results", earlier, !ambiguous && earlierSucceeds ? fake : 0);
            capture("r11-later-variant-retry-after-results", later, !ambiguous && (laterSucceeds || identical) ? fake : 0);
            capture("r11-different-end-rejected-after-results",
                tcp(false, port, peer, 0x11, 280, 3009, 137), 0);
        };
        uint16_t r11Port = 54562;
        std::array<R11Event, 3> order{LocalAck, EarlierResult, LaterResult};
        do {
            competingFinSends(r11Port++, order, false, true, false);
            competingFinSends(r11Port++, order, true, false, false);
            competingFinSends(r11Port++, order, true, true, false);
            competingFinSends(r11Port++, order, true, false, true);
        } while (std::next_permutation(order.begin(), order.end()));

        // An ACK may already have been delivered before the successful FIN's
        // completion. Resolve the variant without losing that final ACK.
        const auto ackedRetryPort = r11Port++;
        startR11(ackedRetryPort);
        capture("r11-client-fin-before-competing-peer-fins",
            tcp(true, ackedRetryPort, fake, 0x11, 225, 124, 3001), peer);
        const auto stale = tcp(false, ackedRetryPort, peer, 0x11, 230, 3001, 124, 7);
        const auto actual = tcp(false, ackedRetryPort, peer, 0x11, 240, 3001, 125, 7);
        const auto staleSend = queueR11(stale);
        const auto actualSend = queueR11(actual, staleSend);
        capture("r11-successful-final-ack-before-fin-completions",
            tcp(true, ackedRetryPort, fake, 0x10, 250, 125, 3009), peer);
        completeR11(actualSend, true);
        hostRoute(true);
        const auto finOnly = tcp(false, ackedRetryPort, peer, 0x11, 260, 3008, 125);
        capture("r11-delivered-final-ack-cannot-disambiguate-the-fin", finOnly, 0);
        completeR11(staleSend, false);
        capture("r11-delivered-final-ack-allows-recovered-retry-without-payload", finOnly, fake);
        capture("r11-recovered-peer-fin-ack-keeps-first-client-fin-closed",
            tcp(true, ackedRetryPort, fake, 0x11, 270, 124, 3001), 0);

        const auto replacedRetryPort = r11Port++;
        startR11(replacedRetryPort);
        const auto retained = queueR11(tcp(false, replacedRetryPort, peer, 0x11, 230, 3001, 124, 7));
        const auto delivered = queueR11(tcp(false, replacedRetryPort, peer, 0x11, 240, 3001, 125, 7), retained);
        capture("r11-local-ack-before-generation-replacement",
            tcp(true, replacedRetryPort, fake, 0x10, 245, 124, 3009), peer);
        completeR11(delivered, true);
        const auto r11Replacement = tcp(true, replacedRetryPort, fake, 0x02, 250, 223, 0);
        owner(r11Replacement, "vpn-client.exe", 54903, 249);
        capture("r11-replacement-syn", r11Replacement, peer);
        capture("r11-replacement-syn-ack", tcp(false, replacedRetryPort, peer, 0x12, 251, 3000, 224), fake);
        capture("r11-replacement-handshake-ack", tcp(true, replacedRetryPort, fake, 0x10, 252, 224, 3001), peer);
        const auto replacementFin = tcp(false, replacedRetryPort, peer, 0x11, 260, 3001, 224, 7);
        const auto replacementSend = queueR11(replacementFin, retained);
        completeR11(retained, false);
        completeR11(replacementSend, true);
        deferNextSend = true;
        capture("r11-only-local-ack-for-replacement",
            tcp(true, replacedRetryPort, fake, 0x10, 270, 224, 3009), peer);
        finishAck(false);
        hostRoute(true);
        capture("r11-old-variant-failure-keeps-replacement-fin-exact", replacementFin, fake);
        capture("r11-old-variant-cannot-authorize-retry-in-replacement",
            tcp(false, replacedRetryPort, peer, 0x11, 280, 3001, 124, 7), 0);

        uint16_t r12Port = 54620;
        const auto startR12 = [&](uint16_t port, bool closing) {
            hostRoute(false);
            capture("r12-syn", start(port, fake, port + 450), peer);
            capture("r12-syn-ack", tcp(false, port, peer, 0x12, 210, 3000, 124), fake);
            capture("r12-handshake-ack", tcp(true, port, fake, 0x10, 220, 124, 3001), peer);
            if (closing) {
                capture("r12-client-fin", tcp(true, port, fake, 0x11, 230, 124, 3001), peer);
                capture("r12-crossed-peer-fin", tcp(false, port, peer, 0x11, 240, 3001, 124), fake);
                capture("r12-local-final-ack", tcp(true, port, fake, 0x10, 250, 125, 3002), peer);
            }
        };
        for (const bool closing : {false, true}) {
            for (const uint8_t flags : {0x04, 0x14}) {
                const bool pinnedResetAllowed = !closing || flags == 0x04;
                for (const bool pinnedFirst : {false, true}) {
                    if (pinnedFirst && !pinnedResetAllowed) continue;
                    for (const bool asynchronousFailure : {false, true}) {
                        const auto port = r12Port++;
                        startR12(port, closing);
                        hostRoute(pinnedFirst);
                        const auto sequence = closing ? 3002u : 3001u;
                        const auto local = closing ? 125u : 124u;
                        const auto ack = flags == 0x14 ? local : 0;
                        const auto reset = [&](int64_t stamp) { return tcp(false, port, peer, flags, stamp, sequence, ack); };
                        const auto probe = [&](int64_t stamp) { return tcp(true, port, fake, 0x10, stamp, local, sequence); };
                        deferNextSend = asynchronousFailure;
                        rejectNextSend = !asynchronousFailure;
                        capture("r12-first-reset-attempt", reset(260), fake);
                        hostRoute(true);
                        if (asynchronousFailure) {
                            capture("r12-pending-reset-keeps-flow-live", probe(270), peer);
                            signalSend(false);
                        }
                        if (!pinnedResetAllowed) {
                            capture("r12-pinned-closing-rst-ack-still-rejected", reset(280), 0);
                            capture("r12-closing-flow-live-after-rst-ack-failure", probe(281), peer);
                            hostRoute(false);
                        }
                        capture("r12-valid-reset-retried-after-failure", reset(290), fake);
                        runtime->packetIo.reinject.Reap();
                        Check(pendingSends.empty(), "reset failure completion was not reaped");
                        hostRoute(true);
                        capture("r12-flow-closed-after-successful-retry", probe(300), 0);
                        capture("r12-no-pinned-reset-after-success", reset(310), 0);
                    }
                }
            }
        }
        enum class ResetFollowUp { Data, Reset, RetryWhilePending, Replacement };
        for (const auto followUp : {ResetFollowUp::Data, ResetFollowUp::Reset, ResetFollowUp::RetryWhilePending,
            ResetFollowUp::Replacement}) {
            const auto port = r12Port++;
            startR12(port, false);
            hostRoute(true);
            deferNextSend = true;
            capture("r12-pinned-reset-submitted", tcp(false, port, peer, 0x14, 260, 3001, 124), fake);
            if (followUp == ResetFollowUp::RetryWhilePending) {
                capture("r12-successful-retry-before-original-reset-completes", tcp(false, port, peer, 0x14, 270, 3001, 124), fake);
                signalSend(false);
                capture("r12-original-reset-failure-cannot-reopen-flow", tcp(true, port, fake, 0x18, 280, 124, 3001, 8), 0);
                runtime->packetIo.reinject.Reap();
                continue;
            }
            if (followUp != ResetFollowUp::Replacement) {
                signalSend(true);
                if (followUp == ResetFollowUp::Data)
                    capture("r12-reap-reset-success-before-ordinary-data", tcp(true, port, fake, 0x18, 270, 124, 3001, 8), 0);
                else
                    capture("r12-reap-success-before-rst-ack-retry", tcp(false, port, peer, 0x14, 270, 3001, 124), 0);
                check("r12-success-is-reaped-before-pin-validation", pendingSends.empty());
                runtime->packetIo.reinject.Reap();
                continue;
            }
            hostRoute(false);
            const auto replacementSyn = tcp(true, port, fake, 0x02, 270, 223, 0);
            owner(replacementSyn, "vpn-client.exe", port + 300, 269);
            capture("r12-new-syn-while-old-reset-is-pending", replacementSyn, peer);
            capture("r12-new-syn-ack", tcp(false, port, peer, 0x12, 280, 3000, 224), fake);
            capture("r12-new-handshake-ack", tcp(true, port, fake, 0x10, 290, 224, 3001), peer);
            signalSend(true);
            hostRoute(true);
            capture("r12-old-reset-success-keeps-new-generation-live", tcp(false, port, peer, 0x04, 300, 3001, 0), fake);
            Check(pendingSends.empty(), "old generation reset completion was not reaped");
        }

        uint16_t r13Port = 54640;
        const auto startR13 = [&](uint16_t port) {
            hostRoute(false);
            capture("r13-syn", start(port, fake, port + 450), peer);
            capture("r13-syn-ack", tcp(false, port, peer, 0x12, 210, 3000, 124), fake);
            capture("r13-handshake-ack", tcp(true, port, fake, 0x10, 220, 124, 3001), peer);
        };
        for (const bool asynchronous : {false, true}) {
            const auto port = r13Port++;
            startR13(port);
            deferNextSend = asynchronous;
            rejectNextSend = !asynchronous;
            capture("r13-client-fin-attempt-before-host-route", tcp(true, port, fake, 0x11, 230, 124, 3001, 8), peer);
            if (asynchronous) finishAck(false);
            capture("r13-crossed-peer-fin", tcp(false, port, peer, 0x11, 240, 3001, 124), fake);
            capture("r13-local-ack-of-peer-fin", tcp(true, port, fake, 0x10, 250, 133, 3002), peer);
            hostRoute(true);
            capture("r13-data-retransmission-while-client-fin-undelivered",
                tcp(true, port, fake, 0x18, 260, 124, 3002, 8), peer);
            capture("r13-retry-with-changed-sequence-rejected", tcp(true, port, fake, 0x11, 261, 125, 3001, 8), 0);
            capture("r13-retry-with-changed-ack-rejected", tcp(true, port, fake, 0x11, 262, 124, 3002, 8), 0);
            capture("r13-retry-with-changed-flags-rejected", tcp(true, port, fake, 0x19, 263, 124, 3001, 8), 0);
            capture("r13-retry-with-trimmed-payload-rejected", tcp(true, port, fake, 0x11, 264, 132, 3001), 0);
            auto changed = tcp(true, port, fake, 0x11, 265, 124, 3001, 8);
            changed.bytes->back() ^= 0x01;
            capture("r13-retry-with-changed-payload-rejected", changed, 0);
            capture("r13-exact-client-fin-retry-after-failed-send", tcp(true, port, fake, 0x11, 270, 124, 3001, 8), peer);
            capture("r13-peer-final-ack", tcp(false, port, peer, 0x10, 280, 3002, 133), fake);
            capture("r13-local-final-ack-retry", tcp(true, port, fake, 0x10, 290, 133, 3002), peer);
            capture("r13-both-fins-delivered-rejects-data", tcp(true, port, fake, 0x18, 300, 124, 3002, 8), 0);
        }
        for (const bool asynchronous : {false, true}) {
            const auto port = r13Port++;
            startR13(port);
            deferNextSend = asynchronous;
            capture("r13-successful-client-fin-attempt", tcp(true, port, fake, 0x11, 230, 124, 3001, 8), peer);
            if (asynchronous) signalSend(true);
            hostRoute(true);
            capture("r13-pin-reaps-client-fin-before-peer-fin-ack",
                tcp(false, port, peer, 0x11, 240, 3001, 133), fake);
            capture("r13-close-after-successful-client-fin", tcp(true, port, fake, 0x10, 250, 133, 3002), peer);
            capture("r13-acknowledged-first-client-fin-rejected", tcp(true, port, fake, 0x11, 260, 124, 3001, 8), 0);
            Check(pendingSends.empty(), "client FIN completion was not reaped");
        }
        {
            const auto port = r13Port++;
            startR13(port);
            deferNextSend = true;
            capture("r13-old-client-fin-awaits-completion", tcp(true, port, fake, 0x11, 230, 124, 3001, 8), peer);
            const auto replacement = tcp(true, port, fake, 0x02, 270, 123, 0);
            owner(replacement, "vpn-client.exe", port + 300, 269);
            capture("r13-replacement-syn", replacement, peer);
            capture("r13-replacement-syn-ack", tcp(false, port, peer, 0x12, 280, 3000, 124), fake);
            capture("r13-replacement-handshake-ack", tcp(true, port, fake, 0x10, 290, 124, 3001), peer);
            finishAck(true);
            capture("r13-replacement-peer-fin", tcp(false, port, peer, 0x11, 300, 3001, 124), fake);
            capture("r13-replacement-local-ack", tcp(true, port, fake, 0x10, 310, 124, 3002), peer);
            hostRoute(true);
            capture("r13-replacement-can-use-different-fin", tcp(true, port, fake, 0x11, 320, 124, 3002, 3), peer);
            capture("r13-replacement-peer-final-ack", tcp(false, port, peer, 0x10, 330, 3002, 128), fake);
        }

        const auto queueR14 = [&](const char* control, const Packet& packet, uint32_t wirePeer) {
            const auto previous = pendingSends;
            deferNextSend = true;
            capture(control, packet, wirePeer);
            const auto queued = std::find_if(pendingSends.begin(), pendingSends.end(),
                [&](const auto& entry) { return !previous.contains(entry.first); });
            Check(queued != pendingSends.end(), "expected a pending send");
            return queued->first;
        };
        for (const bool pinned : {false, true}) {
            for (const bool finAck : {false, true}) {
                for (const bool finFirst : {false, true}) {
                    for (const bool ackSucceeds : {false, true}) {
                        const auto port = r13Port++;
                        startR13(port);
                        hostRoute(pinned);
                        auto clientFin = tcp(true, port, fake, 0x11, 230, 124, 3001, 8);
                        const auto finSend = queueR14("r14-client-fin-submitted", clientFin, peer);
                        const auto crossedFin = tcp(false, port, peer, 0x11, 240, 3001, 124);
                        if (!finAck) {
                            capture("r14-crossed-peer-fin", crossedFin, fake);
                            capture("r14-client-ack-of-crossed-peer-fin",
                                tcp(true, port, fake, 0x10, 245, 133, 3002), peer);
                        }
                        const auto ack = finAck ? tcp(false, port, peer, 0x11, 250, 3001, 133)
                            : tcp(false, port, peer, 0x10, 250, 3002, 133);
                        const auto ackSend = queueR14("r14-early-peer-ack-submitted", ack, fake);
                        if (finFirst) {
                            completeR11(finSend, true);
                            if (!finAck) {
                                hostRoute(true);
                                clientFin.address.Timestamp = 255;
                                capture("r14-first-fin-retry-before-ack-delivery", clientFin, peer);
                                hostRoute(pinned);
                            }
                            completeR11(ackSend, ackSucceeds);
                        } else {
                            completeR11(ackSend, ackSucceeds);
                            if (finAck && ackSucceeds)
                                capture("r14-client-ack-before-client-fin-completion",
                                    tcp(true, port, fake, 0x10, 255, 133, 3002), peer);
                            completeR11(finSend, true);
                        }
                        if (finAck) {
                            if (!ackSucceeds)
                                capture("r14-crossed-peer-fin-after-failed-fin-ack",
                                    tcp(false, port, peer, 0x11, 260, 3001, 124), fake);
                            capture("r14-client-final-ack", tcp(true, port, fake, 0x10, 265, 133, 3002), peer);
                        }
                        hostRoute(true);
                        clientFin.address.Timestamp = 270;
                        capture(ackSucceeds ? "r14-delivered-early-ack-rejects-first-fin-retry"
                            : "r14-failed-early-ack-preserves-exact-first-fin-retry", clientFin, ackSucceeds ? 0 : peer);
                        auto changed = tcp(true, port, fake, 0x11, 275, 124, 3001, 8);
                        changed.bytes->back() ^= 1;
                        capture("r14-changed-retry-still-rejected", changed, 0);
                        Check(pendingSends.empty(), "early FIN and ACK completions were not reaped");
                    }
                }
            }
        }
        for (const bool earlierSucceeds : {false, true}) {
            const auto port = r13Port++;
            startR13(port);
            auto fin = tcp(true, port, fake, 0x11, 230, 124, 3001, 8);
            const auto first = queueR14("r14-first-attempt-awaits-completion", fin, peer);
            capture("r14-ack-before-second-attempt", tcp(false, port, peer, 0x10, 240, 3001, 133), fake);
            fin.address.Timestamp = 245;
            const auto second = queueR14("r14-second-attempt-after-ack", fin, peer);
            capture("r14-crossed-fin-after-second-attempt", tcp(false, port, peer, 0x11, 250, 3001, 124), fake);
            capture("r14-client-ack-of-crossed-fin", tcp(true, port, fake, 0x10, 255, 133, 3002), peer);
            completeR11(second, true);
            completeR11(first, earlierSucceeds);
            hostRoute(true);
            fin.address.Timestamp = 270;
            capture(earlierSucceeds ? "r14-late-success-of-covered-attempt-rejects-retry"
                : "r14-failed-covered-attempt-does-not-acknowledge-later-attempt", fin, earlierSucceeds ? 0 : peer);
            Check(pendingSends.empty(), "competing client FIN completions were not reaped");
        }
        {
            const auto port = r13Port++;
            startR13(port);
            auto fin = tcp(true, port, fake, 0x11, 230, 124, 3001, 8);
            const auto oldFin = queueR14("r14-old-fin-awaits-completion", fin, peer);
            const auto oldAck = queueR14("r14-old-ack-awaits-completion",
                tcp(false, port, peer, 0x10, 240, 3001, 133), fake);
            const auto replacement = tcp(true, port, fake, 0x02, 250, 123, 0);
            owner(replacement, "vpn-client.exe", port + 600, 249);
            capture("r14-replacement-syn", replacement, peer);
            capture("r14-replacement-syn-ack", tcp(false, port, peer, 0x12, 260, 3000, 124), fake);
            capture("r14-replacement-handshake-ack", tcp(true, port, fake, 0x10, 270, 124, 3001), peer);
            fin.address.Timestamp = 280;
            capture("r14-replacement-client-fin", fin, peer);
            capture("r14-replacement-crossed-fin", tcp(false, port, peer, 0x11, 290, 3001, 124), fake);
            capture("r14-replacement-local-ack", tcp(true, port, fake, 0x10, 300, 133, 3002), peer);
            completeR11(oldAck, true);
            completeR11(oldFin, true);
            hostRoute(true);
            fin.address.Timestamp = 310;
            capture("r14-stale-successes-do-not-acknowledge-new-generation", fin, peer);
            Check(pendingSends.empty(), "old generation FIN and ACK completions were not reaped");
        }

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
