    static void RouteChangeTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->config->dnsResolverReservedThrough = 0;
        runtime->config->servers[0].rules.processRules = {"chrome.exe", "blocked.exe", "steady.exe"};
        runtime->config->Index();
        const auto transportA = runtime->config->ById(1)->transport;
        const auto transportB = runtime->config->ById(2)->transport;
        const auto liveSessionA = transportA->session;
        const auto initialSubmissions = submissions.size();
        const auto receive = [&](const Packet& packet) { Receive(*runtime, packet); Pump(*runtime); };
        const auto reply = [&](const Packet& flow, size_t server, uint32_t wirePeer, bool allowed) {
            auto packet = MakePacket(true, flow.view.tuple.remotePort, flow.view.tuple.localPort);
            Write32(packet.bytes->data() + 12, wirePeer);
            Write32(packet.bytes->data() + 16, flow.view.tuple.localIp);
            (*packet.bytes)[33] = 0x10;
            packet.address.Outbound = 0;
            packet.address.Timestamp = 211;
            assert(packet.view.Read(packet.bytes->data(), packet.bytes->size()));
            const auto sent = submissions.size();
            if (server) runtime->Deliver(runtime->config->ById(server), {packet.bytes->data(), packet.bytes->size()},
                {}, packet.address, Clock::now());
            else receive(packet);
            assert(submissions.size() == sent + (allowed ? 1 : 0));
            if (allowed) assert(!lastSubmissionOutbound && Read32(submissions.back().data() + 12) == flow.view.tuple.remoteIp);
        };
        const auto start = [&](uint16_t port, const char* name) {
            auto syn = MakePacket(true, port);
            runtime->directory.Observe(syn.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{Identity(port, name), port, 100}), Clock::now());
            const auto sent = submissions.size();
            receive(syn);
            assert(submissions.size() == sent + 1 && lastSubmissionOutbound);
            assert(Read32(submissions.back().data() + 16) == ntohl(transportA->destination));
            auto ack = MakePacket(true, port);
            ack.address.Timestamp = 210;
            (*ack.bytes)[33] = 0x10;
            assert(ack.view.Read(ack.bytes->data(), ack.bytes->size()));
            return ack;
        };
        const auto moved = start(54001, "chrome.exe");
        const auto blocked = start(54002, "blocked.exe");
        const auto steady = start(54003, "steady.exe");
        const auto steadyGeneration = runtime->flows.Lookup(steady.view, steady.address.Timestamp, Clock::now()).generation;
        const auto observe = [&](const Packet& packet, const char* name) {
            const auto port = packet.view.tuple.localPort;
            return runtime->directory.Observe(packet.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{Identity(port, name), port, 100}), Clock::now());
        };
        auto udpRoute = MakePacket(false, 54005), udpSession = MakePacket(false, 54006);
        observe(udpRoute, "steady.exe");
        observe(udpSession, "steady.exe");
        receive(udpRoute);
        receive(udpSession);
        auto direct = MakePacket(true, 54007);
        receive(direct);
        assert(runtime->pendingPackets == 1);
        observe(direct, "direct.exe");
        runtime->RetryPort(PortKey(direct.view.tuple));
        Pump(*runtime);
        assert(!runtime->pendingPackets);

        const auto reloadWith = [&](auto edit, const auto& routes) {
            Impl::Prepared reload;
            reload.config = std::make_shared<Configuration>(*runtime->config);
            ++reload.config->version;
            edit(*reload.config);
            reload.config->Index();
            reload.routes = routes;
            runtime->prepared.emplace(std::move(reload));
            runtime->ApplyPrepared();
            runtime->DrainSessions();
            Pump(*runtime);
            assert(!runtime->prepared);
        };

        const auto readyRoutes = runtime->routes;
        runtime->routes[1] = {};
        const auto beforeReload = submissions.size();
        receive(moved);
        receive(udpRoute);
        assert(runtime->routeWaiting.size() == 2);
        runtime->routes = readyRoutes;
        transportA->session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{},
            transportA->destination, INVALID_SOCKET);
        // Queue a second flow as if the interface had recovered but its session had not.
        runtime->Transmit(blocked.bytes->data(), blocked.view, blocked.address,
            {FlowRoute::Kind::Tunnel, 1}, false, *runtime->config->ById(1), readyRoutes.at(1), {});
        runtime->Transmit(udpSession.bytes->data(), udpSession.view, udpSession.address,
            {FlowRoute::Kind::Tunnel, 1}, false, *runtime->config->ById(1), readyRoutes.at(1), {});
        assert(runtime->sessionWaiting.size() == 2 && submissions.size() == beforeReload);
        transportA->session = liveSessionA;

        auto pendingRoutes = readyRoutes;
        pendingRoutes.at(1).mtu = 0;
        reloadWith([](Configuration&) {}, pendingRoutes);
        assert(runtime->routeWaiting.size() == 2 && runtime->sessionWaiting.size() == 2 && submissions.size() == beforeReload);
        reply(moved, 1, moved.view.tuple.remoteIp, true);

        reloadWith([](Configuration& config) {
            config.servers[0].rules.processRules = {"steady.exe"};
            config.servers[1].rules.processRules = {"chrome.exe"};
            config.blockedRoutes.processRules = {"blocked.exe", "direct.exe"};
        }, readyRoutes);
        assert(submissions.size() == beforeReload + 3);
        assert(runtime->routeWaiting.empty() && runtime->routePendingServers.empty() && !runtime->routePendingBytes);
        assert(runtime->sessionWaiting.empty() && runtime->sessionQueues.empty() && !runtime->sessionWaitingBytes);
        reply(moved, 1, moved.view.tuple.remoteIp, false);
        reply(blocked, 1, blocked.view.tuple.remoteIp, false);
        reply(steady, 1, steady.view.tuple.remoteIp, true);
        reply(direct, 0, direct.view.tuple.remoteIp, false);

        for (const auto& packet : {moved, blocked}) {
            const auto sent = submissions.size();
            receive(packet);
            assert(submissions.size() == sent + 1 && !lastSubmissionOutbound && submissions.back()[33] == 4);
            receive(packet);
            assert(submissions.size() == sent + 1);
            reply(packet, 1, packet.view.tuple.remoteIp, false);
        }
        const auto sent = submissions.size();
        receive(steady);
        assert(submissions.size() == sent + 1 && lastSubmissionOutbound);
        assert(Read32(submissions.back().data() + 16) == ntohl(transportA->destination));
        const auto stillSteady = runtime->flows.Lookup(steady.view, steady.address.Timestamp, Clock::now());
        assert(stillSteady.generation == steadyGeneration && stillSteady.route.serverId == 1);

        auto fresh = MakePacket(true, 54004);
        runtime->directory.Observe(fresh.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(54004, "chrome.exe"), 54004, 100}), Clock::now());
        receive(fresh);
        assert(submissions.size() == sent + 2 && lastSubmissionOutbound);
        assert(Read32(submissions.back().data() + 16) == ntohl(transportB->destination));
        submissions.resize(initialSubmissions);
        RouteChangeFakeIpTests(logger, source);
    }

    static void RouteChangeFakeIpTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        // Only the resolver's readiness is needed for the preloaded Fake IP routes.
        SyntheticDnsResolverTestAccess::SetMockPort(runtime->syntheticDns, 59901);
        runtime->config->dnsResolverEnabled = true;
        runtime->config->dnsResolverReserveRange = true;
        runtime->config->servers[0].rules.domainRules = {"moved.example", "steady.example"};
        runtime->config->Index();
        const auto initial = submissions.size();
        constexpr uint32_t wirePeer = 0xcb007184;
        const auto seed = [&](uint16_t port, const char* domain, size_t server) {
            const auto ip = SyntheticDnsResolverTestAccess::Allocate(runtime->syntheticDns, domain);
            assert(ip);
            auto packet = MakePacket(true, port);
            packet.address.Network.IfIdx = 7;
            Write32(packet.bytes->data() + 16, *ip);
            assert(packet.view.Read(packet.bytes->data(), packet.bytes->size()));
            RouteDecision decision;
            decision.owner = runtime->directory.Observe(packet.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{Identity(port, "browser.exe"), port, 100}), Clock::now());
            decision.route = {server ? FlowRoute::Kind::Tunnel : FlowRoute::Kind::Direct, server, wirePeer};
            decision.evidence = {domain, true};
            assert(runtime->flows.Commit(packet.view, 200, decision, Clock::now()));
            packet.address.Timestamp = 220;
            (*packet.bytes)[33] = 0x10;
            assert(packet.view.Read(packet.bytes->data(), packet.bytes->size()));
            return packet;
        };
        const auto moved = seed(54101, "moved.example", 1);
        const auto steady = seed(54102, "steady.example", 1);
        const auto direct = seed(54103, "direct.example", 0);
        Impl::Prepared reload;
        reload.config = std::make_shared<Configuration>(*runtime->config);
        ++reload.config->version;
        reload.config->servers[0].rules.domainRules = {"steady.example"};
        reload.config->servers[1].rules.domainRules = {"moved.example"};
        reload.config->blockedRoutes.domainRules = {"direct.example"};
        reload.config->Index();
        reload.routes = runtime->routes;
        runtime->prepared.emplace(std::move(reload));
        runtime->ApplyPrepared();
        const auto reply = [&](const Packet& sent, size_t server, bool allowed) {
            auto packet = MakePacket(true, 443, sent.view.tuple.localPort);
            Write32(packet.bytes->data() + 12, wirePeer);
            Write32(packet.bytes->data() + 16, sent.view.tuple.localIp);
            (*packet.bytes)[33] = 0x10;
            packet.address.Outbound = 0;
            packet.address.Timestamp = 221;
            packet.address.Network.IfIdx = 7;
            const auto count = submissions.size();
            if (server) runtime->Deliver(runtime->config->ById(server), {packet.bytes->data(), packet.bytes->size()},
                {}, packet.address, Clock::now());
            else Receive(*runtime, packet);
            assert(submissions.size() == count + (allowed ? 1 : 0));
            if (allowed) assert(Read32(submissions.back().data() + 12) == sent.view.tuple.remoteIp);
        };
        for (unsigned i = 0; i < 2; ++i) {
            reply(moved, 1, false);
            reply(steady, 1, true);
            reply(direct, 0, false);
            if (i == 0) for (const auto& packet : {moved, direct}) {
                const auto count = submissions.size();
                Receive(*runtime, packet);
                Pump(*runtime);
                assert(submissions.size() == count + 1 && !lastSubmissionOutbound && submissions.back()[33] == 4);
            }
        }
        submissions.resize(initial);
    }
