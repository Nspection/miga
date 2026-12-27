    static void RouteChangeTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->config->servers[0].rules.processRules = {"chrome.exe", "blocked.exe", "steady.exe"};
        runtime->config->Index();
        const auto transportA = runtime->config->ById(1)->transport;
        const auto transportB = runtime->config->ById(2)->transport;
        const auto liveSessionA = transportA->session;
        const auto initialSubmissions = submissions.size();
        const auto receive = [&](const Packet& packet) { Receive(*runtime, packet); Pump(*runtime); };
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

        const auto readyRoutes = runtime->routes;
        runtime->routes[1] = {};
        const auto beforeReload = submissions.size();
        receive(moved);
        assert(runtime->routeWaiting.size() == 1);
        runtime->routes = readyRoutes;
        transportA->session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{},
            transportA->destination, INVALID_SOCKET);
        // Queue a second flow as if the interface had recovered but its session had not.
        runtime->Transmit(blocked.bytes->data(), blocked.view, blocked.address,
            {FlowRoute::Kind::Tunnel, 1}, false, *runtime->config->ById(1), readyRoutes.at(1), {});
        assert(runtime->sessionWaiting.size() == 1 && submissions.size() == beforeReload);
        transportA->session = liveSessionA;

        Impl::Prepared reload;
        reload.config = std::make_shared<Configuration>(*runtime->config);
        ++reload.config->version;
        reload.config->servers[0].rules.processRules = {"steady.exe"};
        reload.config->servers[1].rules.processRules = {"chrome.exe"};
        reload.config->blockedRoutes.processRules = {"blocked.exe"};
        reload.config->Index();
        reload.routes = readyRoutes;
        runtime->prepared.emplace(std::move(reload));
        runtime->ApplyPrepared();
        runtime->DrainSessions();
        Pump(*runtime);
        assert(!runtime->prepared && submissions.size() == beforeReload);
        assert(runtime->routeWaiting.empty() && runtime->routePendingServers.empty() && !runtime->routePendingBytes);
        assert(runtime->sessionWaiting.empty() && runtime->sessionQueues.empty() && !runtime->sessionWaitingBytes);

        for (const auto& packet : {moved, blocked}) {
            const auto sent = submissions.size();
            receive(packet);
            assert(submissions.size() == sent + 1 && !lastSubmissionOutbound && submissions.back()[33] == 4);
            receive(packet);
            assert(submissions.size() == sent + 1);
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
    }
