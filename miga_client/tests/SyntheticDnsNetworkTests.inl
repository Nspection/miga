    static void SyntheticDnsNetworkTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->config->dnsResolverEnabled = true;
        runtime->config->dnsResolverReserveRange = true;
        runtime->config->servers[0].rules.processRules.clear();
        runtime->config->servers[1].rules.processRules.clear();
        runtime->config->Index();
        const auto resolver = uint32_t(0xc0a80001);
        const auto shared = uint32_t(0xcb007125);
        const auto directName = "example.com";
        const auto tunnelName = "example.net";

        WSADATA winsock{};
        assert(WSAStartup(MAKEWORD(2, 2), &winsock) == 0);
        SyntheticDnsResolverTestAccess::StartResolver(runtime->syntheticDns);
        const auto port = runtime->syntheticDns.Port();
        assert(port != 0);
        const auto readPacket = [](Packet& packet) {
            auto& bytes = *packet.bytes;
            Write16(bytes.data() + 2, static_cast<uint16_t>(bytes.size()));
            if (bytes[9] == 17) Write16(bytes.data() + 24, static_cast<uint16_t>(bytes.size() - 20));
            assert(packet.view.Read(bytes.data(), bytes.size()));
        };
        const auto dns = [&](std::span<const uint8_t> wire, const SocketTuple& tuple, bool outbound) {
            auto packet = MakePacket(false, tuple.localPort, tuple.remotePort);
            auto& bytes = *packet.bytes;
            bytes.resize(28);
            bytes.insert(bytes.end(), wire.begin(), wire.end());
            Write32(bytes.data() + 12, tuple.localIp);
            Write32(bytes.data() + 16, tuple.remoteIp);
            packet.address.Outbound = outbound;
            readPacket(packet);
            return packet;
        };
        const auto answer = [&](const std::vector<uint8_t>& query, std::optional<uint32_t> address,
            uint32_t ttl = 60, uint8_t code = 0) {
            const auto question = ParseSyntheticDnsQuestion(std::span<const uint8_t>(query).subspan(28));
            assert(question);
            const auto wire = BuildSyntheticDnsAnswer(*question, address, code, ttl);
            return dns(wire, {17, Read32(query.data() + 16), 53, Read32(query.data() + 12),
                Read16(query.data() + 20)}, false);
        };
        const auto unwrap = [&](const std::vector<uint8_t>& outer, size_t serverId) {
            const auto& transport = runtime->config->ById(serverId)->transport;
            assert(Read32(outer.data() + 16) == ntohl(transport->destination));
            const auto state = Native(transport->session).Snapshot();
            miga::v2::Bytes result;
            assert(miga::v2::DecryptData(state->keys.dataC2S, state->keys.prefixC2S,
                outer.data() + 28, outer.size() - 28, result));
            return result;
        };
        const auto fromServer = [&](Packet response, size_t serverId) {
            const auto& transport = runtime->config->ById(serverId)->transport;
            const auto state = Native(transport->session).Snapshot();
            miga::v2::Bytes encrypted;
            const auto localIp = state->addresses.begin()->first;
            assert(miga::v2::EncryptData(state->keys.dataS2C, state->keys.prefixS2C,
                response.bytes->data(), response.bytes->size(), encrypted));
            TunnelDatagram wrapper;
            assert(wrapper.Build(encrypted.data(), encrypted.size(), transport->destination, htonl(localIp),
                state->port, transport->localPort, 1, 1500, [&](const uint8_t* data, size_t length, size_t count, bool) {
                    assert(count == 1);
                    response.bytes = std::make_shared<std::vector<uint8_t>>(data, data + length);
                    Receive(*runtime, response);
                    return true;
                }));
            Pump(*runtime);
        };
        const auto receive = [&](Packet packet) {Receive(*runtime, packet); Pump(*runtime);};
        const auto observe = [&](const Packet& packet, uint64_t endpoint, const char* name) {
            runtime->directory.Observe(packet.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{Identity(1200, name), endpoint, 100}), Clock::now());
        };
        const auto dnsAddress = [&](uint16_t id, uint16_t port = 53000, uint32_t ttl = 60) {
            const auto& result = submissions.back();
            PacketView view;
            DnsMessage message;
            assert(Read16(result.data() + 28) == id);
            assert(Read32(result.data() + 12) == resolver && Read16(result.data() + 22) == port);
            assert(view.Read(result.data(), result.size()) && message.Read(result.data(), view));
            assert(message.addresses.size() == 1 && message.addresses.front().second == ttl);
            const auto address = message.addresses.front().first;
            assert(SyntheticDnsStore::Contains(address));
            return address;
        };
        const auto learn = [&](const char* name, uint16_t id) {
            const auto wire = BuildSyntheticDnsQuery(name, 1, id);
            auto query = dns(wire, {17, 0xc0000201, 53000, resolver, 53}, true);
            if (id == 1000) observe(query, 100, "unrelated.exe");
            const auto before = submissions.size();
            receive(query);
            assert(submissions.size() == before + 3);
            const auto directQuery = submissions[before];
            const auto firstQuery = unwrap(submissions[before + 1], 1);
            const auto secondQuery = unwrap(submissions[before + 2], 2);
            receive(query);
            assert(submissions.size() == before + 3);
            fromServer(answer(secondQuery, shared), 2);
            assert(submissions.size() == before + 5);
            receive(answer(directQuery, shared));
            assert(submissions.size() == before + 5);
            fromServer(answer(firstQuery, shared), 1);
            assert(submissions.size() == before + 5);
            return dnsAddress(id);
        };

        {
            using namespace std::chrono_literals;
            auto cfg = *runtime->config;
            cfg.version += 100;
            TunnelRouteCache notifications;
            TunnelRouteCacheTestAccess::SetFakeIpRoutes(notifications);
            runtime->syntheticDns.SetNetworkRevision(notifications);
            cfg.servers[0].rules.domainRules = {"zone.example"};
            cfg.Index();
            auto& r = runtime->syntheticDns;
            auto& pool = runtime->buffers;
            SyntheticDnsResolver::Outputs out;
            const auto now = Clock::now();
            uint32_t wake = 0;
            auto request = [&](uint32_t upstream, const char* name = "zone.example") {
                out.clear();
                auto client = dns(BuildSyntheticDnsQuery(name, 1, 321), {17, 0xc0000201, 53000, upstream, 53}, true);
                client.address.Network.IfIdx = 7;
                assert(r.Query(client, cfg, pool, now, out));
            };
            auto issue = [&](uint32_t upstream, uint32_t ip) {
                request(upstream);
                assert(out.size() == 1 && out.front().route.serverId == 1);
                r.Response(answer(*out.front().packet.bytes, ip, 1), 1, cfg, pool, now, out, wake);
                DnsMessage learned;
                assert(learned.Read(out.back().packet) && !learned.addresses.empty());
                return learned.addresses.front().first;
            };
            const auto x = issue(resolver, shared);
            const auto y = issue(resolver + 1, shared + 1);
            auto connect = [&](uint32_t fake, int second) {
                out.clear();
                auto syn = MakePacket(true, uint16_t(53210 + second));
                syn.address.Network.IfIdx = 7;
                Write32(syn.bytes->data() + 16, fake);
                readPacket(syn);
                RouteDecision decision;
                r.Route(syn, cfg, "", pool, now + std::chrono::seconds(second), decision, out);
                return decision.route.translatedIp;
            };
            const auto target = connect(x, 0);
            connect(x, 2);
            assert(out.size() == 1);
            auto error = answer(*out.front().packet.bytes, {}, 0, 2);
            const uint8_t soa[] = {0xc0, 12, 0, 6, 0, 1, 0, 0, 0, 90, 0, 24,
                0xc0, 12, 0xc0, 12, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 4, 0, 0, 0, 30};
            (*error.bytes)[37] = 1;
            error.bytes->insert(error.bytes->end(), std::begin(soa), std::end(soa));
            readPacket(error);
            r.Response(error, 1, cfg, pool, now + 2s, out, wake);
            connect(x, 5);
            const auto retries = out.size();
            assert(retries == 1 && out.front().route.serverId == 1 && out.front().packet.view.tuple.remoteIp == resolver);
            r.Response(answer(*out.front().packet.bytes, shared, 60), 1, cfg, pool, now + 5s, out, wake);
            assert(connect(x, 6) == shared && connect(x, 33) == shared);
            cfg.servers[1].rules.processRules = {"other.exe"};
            cfg.Index();
            auto saved = cfg.servers;
            for (auto& server : cfg.servers) {
                server.transport = std::make_shared<Transport>();
                server.transport->id = &server - cfg.servers.data() + 1;
                server.transport->session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, 0, INVALID_SOCKET);
            }
            request(resolver, "ordinary.example");
            fprintf(stderr, "MIGA-28 distinct=%d correctTarget=%d retriesAt5s=%zu branchesAllDown=%zu\n",
                int(x != y), int(target == shared), retries, out.size());
            assert(x != y && target == shared && retries == 1 && out.size() == 1);
            assert(out.front().route.serverId == 0);
            r.Response(answer(*out.front().packet.bytes, {}, 0, 3), 0, cfg, pool, now, out, wake);
            assert(out.size() == 2 && (out.back().packet.bytes->at(31) & 15) == 3);
            request(resolver, "nested.example");
            assert(out.size() == 1 && out.front().route.serverId == 0);
            r.Response(answer(*out.front().packet.bytes, 0xc6130002), 0, cfg, pool, now, out, wake);
            assert(out.size() == 2 && (out.back().packet.bytes->at(31) & 15) == 2);
            fprintf(stderr, "MIGA-28 upstream synthetic A 198.19.0.2 rejected with SERVFAIL\n");
            request(resolver + 2);
            assert(out.size() == 1 && !out.front().packet.address.Outbound && (out.front().packet.bytes->at(31) & 15) == 2);
            cfg.servers[0] = saved[0];
            request(resolver + 2);
            assert(out.size() == 1 && out.front().route.serverId == 1);
            const auto stale = answer(*out.front().packet.bytes, shared);
            const auto oldTicket = out.front().ticket;
            out.clear();
            r.Failed(oldTicket, pool, out, now);
            assert(out.size() == 1 && (out.front().packet.bytes->at(31) & 15) == 2);
            request(resolver + 2);
            r.Response(stale, 1, cfg, pool, now, out, wake);
            r.Failed(oldTicket, pool, out, now);
            assert(out.size() == 1 && out.front().packet.address.Outbound);
            cfg.servers[0].transport = std::make_shared<Transport>();
            cfg.servers[0].transport->id = 1;
            r.Cleanup(now + 500ms, cfg, pool, out);
            assert(out.size() == 2 && (out.back().packet.bytes->at(31) & 15) == 2);
            cfg.servers[0] = saved[0];
            request(resolver, "silent.example");
            assert(out.size() == 2 && out.back().route.serverId == 1);
            r.Response(answer(*out.front().packet.bytes, {}, 0, 3), 0, cfg, pool, now, out, wake);
            r.Cleanup(now + 800ms, cfg, pool, out);
            assert(out.size() == 3 && (out.back().packet.bytes->at(31) & 15) == 3);
            cfg.servers = saved;
            ++cfg.version;
            TunnelRouteCacheTestAccess::Change(notifications, 8);
            r.SetNetworkRevision(notifications);
            connect(x, 34);
            assert(out.size() == 1 && out.front().packet.view.tuple.remoteIp == resolver && out.front().route.serverId == 1);
            auto delayed = answer(*out.front().packet.bytes, shared);
            TunnelRouteCacheTestAccess::Change(notifications, 7);
            r.SetNetworkRevision(notifications);
            out.clear();
            r.Response(delayed, 1, cfg, pool, now + 34s, out, wake);
            assert(out.empty());
            assert(connect(x, 34) == 0 && out.empty());
            // Saturate the listener limit with one coalesced transaction.
            for (int i = 0; i < 512; ++i) {
                request(resolver);
                assert(out.size() == (i ? 0 : 1));
            }
            request(resolver);
            assert(out.size() == 1 && !out.front().packet.address.Outbound && (out.front().packet.bytes->at(31) & 15) == 2);
            out.clear();
            r.Cleanup(now + 5s, cfg, pool, out);
            assert(out.size() == 512 && !r.Pending());
            request(resolver);
            assert(out.size() == 1 && out.front().route.serverId == 1);
        }

        {
            using namespace std::chrono_literals;
            auto cfg = *runtime->config;
            cfg.version += 110;
            for (int id : {3, 4}) {
                Server extra;
                extra.transport = std::make_shared<Transport>();
                extra.transport->id = id;
                extra.transport->session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, 0, INVALID_SOCKET);
                miga::v2::ProtocolV2SessionTestAccess::Ready(Native(extra.transport->session), uint16_t(20000 + id));
                cfg.servers.push_back(extra);
            }
            cfg.Index();
            auto& r = runtime->syntheticDns;
            auto& pool = runtime->buffers;
            SyntheticDnsResolver::Outputs out;
            const auto now = Clock::now();
            for (int i = 0; i < 411; ++i) {
                out.clear();
                const auto name = "cap" + std::to_string(i) + ".example";
                auto request = dns(BuildSyntheticDnsQuery(name, 1, 456), {17, 0xc0000201, 53000, resolver, 53}, true);
                assert(r.Query(request, cfg, pool, now, out));
            }
            assert(SyntheticDnsResolverTestAccess::Pending(r) == 2048);
            assert(out.size() == 1 && !out.front().packet.address.Outbound && (out.front().packet.bytes->at(31) & 15) == 2);
            out.clear();
            r.Cleanup(now + 5s, cfg, pool, out);
            assert(!r.Pending() && out.size() == 410);
            ++cfg.version;
            Server fifth;
            fifth.transport = std::make_shared<Transport>();
            fifth.transport->id = 5;
            fifth.transport->session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, 0, INVALID_SOCKET);
            miga::v2::ProtocolV2SessionTestAccess::Ready(Native(fifth.transport->session), 20005);
            cfg.servers.push_back(fifth);
            cfg.Index();
            for (int i = 0; i < 1024; ++i) {
                out.clear();
                auto request = dns(BuildSyntheticDnsQuery("direct" + std::to_string(i) + ".example", 1, 789),
                    {17, 0xc0000201, 53000, resolver, 53}, true);
                assert(r.Query(request, cfg, pool, now, out));
                assert(out.front().packet.address.Outbound && !out.front().route.serverId);
                uint32_t wake = 0;
                r.Response(answer(*out.front().packet.bytes, shared), 0, cfg, pool, now, out, wake);
                DnsMessage response;
                assert(response.Read(out.back().packet) && response.response && !response.addresses.empty());
            }
            out.clear();
            r.Cleanup(now + 5s, cfg, pool, out);
            assert(!r.Pending() && out.empty());
            fprintf(stderr, "MIGA-28 1024 direct A with four silent helpers passed\n");
            fprintf(stderr, "MIGA-28 synthetic 2048 and listeners 512 drained, 750ms auxiliary deadline passed\n");
        }

        {
            auto& cfg = *runtime->config;
            auto& session = cfg.servers[0].transport->session;
            auto request = dns(BuildSyntheticDnsQuery("send.example", 1, 654), {17, 0xc0000201, 53000, resolver, 53}, true);
            cfg.servers[0].rules.domainRules.push_back("send.example");
            cfg.Index();
            SyntheticDnsResolver::Outputs out;
            assert(runtime->syntheticDns.Query(request, cfg, runtime->buffers, Clock::now(), out));
            assert(out.size() == 1 && out.front().route.serverId == 1);
            const auto before = submissions.size();
            auto saved = std::exchange(session, {});
            runtime->SendDns(out.front());
            Pump(*runtime);
            session = saved;
            assert(runtime->sessionWaiting.empty() && runtime->routeWaiting.empty());
            assert(submissions.size() == before + 1 && Read16(submissions.back().data() + 28) == 654 &&
                (submissions.back()[31] & 15) == 2);
            cfg.servers[0].rules.domainRules.clear();
            cfg.Index();
        }

        // Drop direct DNS. A same-owner static interval cannot change a domain route.
        for (int scenario = 0; scenario < 3; ++scenario) {
            auto cfg = *runtime->config;
            cfg.version += 10 + scenario;
            cfg.servers[0].rules.wildcardDomainSuffixes = {"discord.com"};
            if (scenario == 2) {
                Server unrelated;
                unrelated.transport = std::make_shared<Transport>();
                unrelated.transport->id = 3;
                unrelated.transport->session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, 0, INVALID_SOCKET);
                miga::v2::ProtocolV2SessionTestAccess::Ready(Native(unrelated.transport->session), 20003);
                unrelated.rules.processRules = {"third.exe"};
                cfg.servers.push_back(unrelated);
            }
            if (scenario) cfg.servers[scenario - 1].rules.staticIPRule.ipRanges = {{shared, shared}};
            cfg.Index();
            auto& resolverUnderTest = runtime->syntheticDns;
            auto& pool = runtime->buffers;
            SyntheticDnsResolver::Outputs out;
            const auto now = Clock::now();
            auto request = dns(BuildSyntheticDnsQuery("discord.com", 1, 123), {17, 0xc0000201, 53000, resolver, 53}, true);
            assert(resolverUnderTest.Query(request, cfg, pool, now, out));
            auto vpn = std::find_if(out.begin(), out.end(), [](const auto& item) {return item.route.serverId == 1;});
            assert(vpn != out.end());
            auto reply = answer(*vpn->packet.bytes, shared);
            uint32_t wake = 0;
            if (scenario == 2) {
                // The domain lookup must exclude a healthy but unrelated exit.
                // An independent process may legitimately query that exit for
                // the same name and tuple, without completing the domain lookup.
                const auto branches = out.size();
                auto assigned = dns(BuildSyntheticDnsQuery("discord.com", 1, 124), {17, 0xc0000201, 53000, resolver, 53}, true);
                SyntheticDnsResolver::Outputs extra;
                assert(resolverUnderTest.Query(assigned, cfg, pool, now, extra, 3));
                const auto& third = extra.empty() ? out.back() : extra.front();
                assert(third.route.serverId == 3);
                SyntheticDnsResolver::Outputs delivered;
                resolverUnderTest.Response(answer(*third.packet.bytes, shared + 2), 3, cfg, pool, now, delivered, wake);
                fprintf(stderr, "MIGA-28 competing IP domain branches=%zu third exit deliveries=%zu\n", branches, delivered.size());
                assert(branches == 3 && !out[0].route.serverId && out[1].route.serverId == 1 && out[2].route.serverId == 2);
                assert(extra.size() == 1 && delivered.size() == 1 && Read16(delivered[0].packet.bytes->data() + 28) == 124);
                resolverUnderTest.Response(reply, 3, cfg, pool, now, delivered, wake);
                assert(delivered.size() == 1);
            }
            resolverUnderTest.Response(reply, 1, cfg, pool, now, out, wake);
            DnsMessage learned;
            assert(learned.Read(out.back().packet) && !learned.addresses.empty());
            auto syn = MakePacket(true, 53210);
            Write32(syn.bytes->data() + 16, learned.addresses.front().first);
            readPacket(syn);
            RouteDecision decision;
            resolverUnderTest.Route(syn, cfg, "", pool, now, decision, out);
            fprintf(stderr, "scenario=%d pending=%d owner=%zu\n", scenario, int(decision.resolutionPending), decision.route.serverId);
            assert(scenario == 2 ? decision.resolutionPending : decision.route.serverId == 1);
            using namespace std::chrono_literals;
            out.clear();
            if (scenario != 2) {
                assert(resolverUnderTest.Query(request, cfg, pool, now + 10s, out));
                DnsMessage cached;
                assert(out.size() == 1 && cached.Read(out.front().packet) && cached.response);
                assert(cached.addresses.size() == 1 && cached.addresses[0].second == 50);
                out.clear();
                RouteDecision stale;
                resolverUnderTest.Route(syn, cfg, "", pool, now + 60s, stale, out);
                assert(stale.resolutionPending && out.size() == 1 && out.front().route.serverId == 1);
            } else {
                resolverUnderTest.Cleanup(now + 2s, cfg, pool, out);
                assert(out.size() == 2); // direct and the other VPS have not answered
                auto helper = std::find_if(out.begin(), out.end(), [](const auto& item) { return !item.route.serverId; });
                assert(helper != out.end());
                resolverUnderTest.Response(answer(*helper->packet.bytes, shared), 0, cfg, pool, now + 2s, out, wake);
                RouteDecision selected;
                resolverUnderTest.Route(syn, cfg, "", pool, now + 2s, selected, out);
                assert(selected.resolutionPending);
                auto other = std::find_if(out.begin(), out.end(), [](const auto& item) { return item.route.serverId == 2; });
                assert(other != out.end());
                resolverUnderTest.Response(answer(*other->packet.bytes, shared + 1), 2, cfg, pool, now + 2s, out, wake);
                RouteDecision routed;
                resolverUnderTest.Route(syn, cfg, "", pool, now + 2s, routed, out);
                assert(routed.route.serverId == 2 && routed.route.translatedIp == shared + 1);
                out.clear();
                auto ordinary = dns(BuildSyntheticDnsQuery("ordinary.example", 1, 125),
                    {17, 0xc0000201, 53000, resolver, 53}, true);
                assert(resolverUnderTest.Query(ordinary, cfg, pool, now + 2s, out));
                assert(out.size() == 4 && !out[0].route.serverId && out[1].route.serverId == 1 &&
                    out[2].route.serverId == 2 && out[3].route.serverId == 3);
            }
        }

        const auto directIp = learn(directName, 1000);
        auto before = submissions.size();
        const auto repeated = BuildSyntheticDnsQuery(directName, 1, 1002);
        receive(dns(repeated, {17, 0xc0000201, 53000, resolver, 53}, true));
        assert(submissions.size() == before + 3);
        receive(answer(submissions[before], shared));
        assert(submissions.size() == before + 4 && dnsAddress(1002) == directIp);

        auto direct = MakePacket(true, 53200);
        Write32(direct.bytes->data() + 16, directIp);
        readPacket(direct);
        observe(direct, 101, "unrelated.exe");
        before = submissions.size();
        receive(direct);
        assert(submissions.size() == before + 1);
        assert(Read32(submissions.back().data() + 16) == shared);
        const auto tcpReply = [&](uint16_t destinationPort, uint32_t localIp) {
            auto packet = MakePacket(true, 443, destinationPort);
            Write32(packet.bytes->data() + 12, shared);
            Write32(packet.bytes->data() + 16, localIp);
            (*packet.bytes)[33] = 0x12;
            packet.address.Outbound = 0;
            packet.address.Timestamp = 210;
            readPacket(packet);
            return packet;
        };
        auto directReply = tcpReply(53200, direct.view.tuple.localIp);
        assert(WinDivertHelperCalcChecksums(directReply.bytes->data(), static_cast<UINT>(directReply.bytes->size()), &directReply.address, 0));
        assert(directReply.address.IPChecksum && directReply.address.TCPChecksum);
        auto expectedReply = *directReply.bytes;
        Write32(expectedReply.data() + 12, directIp);
        assert(WinDivertHelperCalcChecksums(expectedReply.data(), static_cast<UINT>(expectedReply.size()), nullptr, 0));
        receive(directReply);
        assert(submissions.back() == expectedReply);
        assert(submissions.size() == before + 2);
        assert(Read32(submissions.back().data() + 12) == directIp);

        // Use distinct established streams so a reset never becomes the next case's input.
        for (uint16_t i = 1; i <= 3; ++i) {
            auto syn = MakePacket(true, static_cast<uint16_t>(53220 + i));
            Write32(syn.bytes->data() + 16, directIp);
            readPacket(syn);
            observe(syn, 200 + i, "unrelated.exe");
            receive(syn);
            assert(lastSubmissionOutbound && Read32(submissions.back().data() + 16) == shared);
        }
        const auto ackFor = [&](uint16_t localPort) {
            auto ack = MakePacket(true, localPort);
            Write32(ack.bytes->data() + 16, directIp);
            (*ack.bytes)[33] = 0x10;
            Write32(ack.bytes->data() + 28, 8765);
            readPacket(ack);
            return ack;
        };
        const auto reloadRules = [&](auto edit) {
            auto next = std::make_shared<Configuration>(*runtime->config);
            ++next->version;
            edit(*next);
            next->Index();
            runtime->config = next;
            runtime->published.store(next);
            runtime->flows.RecheckRoutes();
        };
        reloadRules([](Configuration& cfg) {cfg.servers[0].rules.processRules = {"different.exe"};});
        before = submissions.size();
        receive(ackFor(53200));
        assert(submissions.size() == before + 1 && lastSubmissionOutbound &&
            Read32(submissions.back().data() + 16) == shared && submissions.back()[33] == 0x10);
        receive(directReply);
        assert(submissions.size() == before + 2 && submissions.back() == expectedReply);
        const auto expectReset = [&](uint16_t localPort) {
            const auto count = submissions.size();
            receive(ackFor(localPort));
            assert(submissions.size() == count + 1 && !lastSubmissionOutbound);
            const auto& rst = submissions.back();
            assert(rst.size() == 40 && rst[33] == 4 && Read32(rst.data() + 12) == directIp &&
                Read16(rst.data() + 22) == localPort && Read32(rst.data() + 24) == 8765);
        };
        reloadRules([](Configuration& cfg) {cfg.servers[0].rules.processRules = {"unrelated.exe"};});
        expectReset(53221);
        reloadRules([&](Configuration& cfg) {
            cfg.servers[0].rules.processRules.clear();
            cfg.servers[0].rules.domainRules = {directName};
        });
        expectReset(53222);
        reloadRules([](Configuration& cfg) {
            cfg.servers[0].rules.domainRules.clear();
            cfg.dnsResolverEnabled = false;
        });
        before = submissions.size();
        receive(ackFor(53223));
        assert(submissions.size() == before);
        reloadRules([&](Configuration& cfg) {
            cfg.dnsResolverEnabled = true;
            cfg.servers[0].rules.staticIPRule.ipRanges = {{shared, shared}};
        });
        expectReset(53223);
        reloadRules([](Configuration& cfg) {cfg.servers[0].rules.staticIPRule.ipRanges.clear();});

        auto split = std::make_shared<Configuration>(*runtime->config);
        ++split->version;
        split->servers[0].rules.processRules = {"chrome.exe"};
        split->servers[1].rules.processRules = {"late.exe"};
        split->Index();
        runtime->config = split;
        runtime->published.store(split);
        before = submissions.size();
        {
            const Ip6 router{0xfe, 0x80, 0, 0, 0, 0, 0, 0, 0x52, 0xff, 0x20, 0xff, 0xfe, 0xe8, 0xa0, 0xa9};
            const Ip6 client{0xfe, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2};
            MIB_IPNET_ROW2 neighbor4{};
            const std::array<uint8_t, 6> mac{0x50, 0xff, 0x20, 0xe8, 0xa0, 0xa9};
            std::copy(mac.begin(), mac.end(), neighbor4.PhysicalAddress);
            neighbor4.PhysicalAddressLength = static_cast<ULONG>(mac.size());
            neighbor4.State = NlnsReachable;
            auto neighbor6 = neighbor4;
            assert(TunnelRouteCacheTestAccess::SameRouter(neighbor4, &neighbor6, router));
            assert(TunnelRouteCacheTestAccess::SameRouter(neighbor4, nullptr, router));
            assert(!TunnelRouteCacheTestAccess::SameRouter(neighbor4, nullptr, client));
            ++neighbor6.PhysicalAddress[0];
            assert(!TunnelRouteCacheTestAccess::SameRouter(neighbor4, &neighbor6, router));
            auto unknownNeighbor = neighbor4;
            unknownNeighbor.State = NlnsIncomplete;
            assert(!TunnelRouteCacheTestAccess::SameRouter(unknownNeighbor, &neighbor4, router));
            assert(!TunnelRouteCacheTestAccess::SameRouter(neighbor4, &unknownNeighbor, router));
            const auto request = [&](uint16_t id, const char* name = "dual-stack.example",
                uint16_t type = 1, uint32_t index = 7, bool unknown = false) {
                const auto wire = BuildSyntheticDnsQuery(name, type, id);
                Packet packet{};
                packet.bytes = std::make_shared<std::vector<uint8_t>>(48 + wire.size());
                auto& bytes = *packet.bytes;
                bytes[0] = 0x60;
                Write16(bytes.data() + 4, static_cast<uint16_t>(wire.size() + 8));
                bytes[6] = 17;
                bytes[7] = 64;
                std::copy(client.begin(), client.end(), bytes.begin() + 8);
                std::copy(router.begin(), router.end(), bytes.begin() + 24);
                if (unknown) ++bytes[39];
                Write16(bytes.data() + 40, 53300);
                Write16(bytes.data() + 42, 53);
                Write16(bytes.data() + 44, static_cast<uint16_t>(wire.size() + 8));
                std::copy(wire.begin(), wire.end(), bytes.begin() + 48);
                packet.address.Outbound = packet.address.IPv6 = 1;
                packet.address.Timestamp = 200;
                packet.address.Network.IfIdx = index;
                packet.address.Network.SubIfIdx = 3;
                assert(packet.view.Read(bytes.data(), bytes.size()));
                return packet;
            };
            auto& routes = runtime->windowsRoutes;
            TunnelRouteCacheTestAccess::SetPairedDns(routes, router, 7, {resolver, 0xc0000201, 7});
            const auto lookup = [&](Packet packet) {
                observe(packet, 111, "chrome.exe");
                const auto count = submissions.size();
                receive(packet);
                assert(submissions.size() == count + 1 && lastSubmissionOutbound);
                return unwrap(submissions.back(), 1);
            };
            const auto expectResponse = [&](uint16_t id) {
                const auto& reply = submissions.back();
                assert(!lastSubmissionOutbound && lastSubmissionAddress.IPv6 && lastSubmissionAddress.UDPChecksum &&
                    lastSubmissionAddress.Network.IfIdx == 7 && lastSubmissionAddress.Network.SubIfIdx == 3);
                PacketView view;
                assert(view.Read(reply.data(), reply.size()));
                assert(view.tuple.ipv6 && view.tuple.local6 == router && view.tuple.remote6 == client &&
                    view.tuple.localPort == 53 && view.tuple.remotePort == 53300);
                const auto wire = std::span<const uint8_t>(reply).subspan(48);
                const auto message = ReadSyntheticDnsResponse(wire);
                assert(Read16(wire.data()) == id && message && message->addresses.size() == 1);
                const auto ip = message->addresses.front().first;
                assert(SyntheticDnsStore::Contains(ip));
                return ip;
            };
            const auto upstream = lookup(request(2001));
            assert(Read32(upstream.data() + 16) == resolver);
            const auto count = submissions.size();
            fromServer(answer(upstream, shared, 120), 1);
            assert(submissions.size() == count + 1);
            const auto firstIp = expectResponse(2001);

            receive(request(2002));
            assert(submissions.size() == count + 2 && expectResponse(2002) == firstIp);

            const auto passthrough = [&](Packet packet) {
                const auto count = submissions.size();
                receive(packet);
                assert(submissions.size() == count + 1 && lastSubmissionOutbound &&
                    submissions.back() == *packet.bytes);
            };
            passthrough(request(2003, "dual-stack.example", 28));
            passthrough(request(2004, "nas.home.arpa"));
            passthrough(request(2005, "nas"));
            passthrough(request(2006, "dual-stack.example", 1, 8));
            passthrough(request(2007, "dual-stack.example", 1, 7, true));
            split->dnsResolverEnabled = false;
            passthrough(request(2008));
            split->dnsResolverEnabled = true;

            auto directRequest = request(2010, "dual-stack-direct.example");
            Write16(directRequest.bytes->data() + 40, 53301);
            assert(directRequest.view.Read(directRequest.bytes->data(), directRequest.bytes->size()));
            const auto directCount = submissions.size();
            receive(directRequest);
            assert(submissions.size() == directCount + 3);
            const auto helper = submissions[directCount];
            assert(Read32(helper.data() + 12) == 0xc0000201 && Read32(helper.data() + 16) == resolver);
            receive(answer(helper, shared));
            assert(submissions.size() == directCount + 4 && !lastSubmissionOutbound);
            const auto& directReply = submissions.back();
            assert(Read16(directReply.data() + 42) == 53301 && Read16(directReply.data() + 48) == 2010);
            assert(lastSubmissionAddress.Network.IfIdx == 7 && lastSubmissionAddress.IPv6);

            SyntheticDnsResolver::Outputs retry;
            auto delayed = request(2011, "dual-stack-route-change.example");
            const auto now = Clock::now();
            auto& dnsResolver = runtime->syntheticDns;
            assert(dnsResolver.Query(delayed, *split, runtime->buffers, now, retry, 0, &routes));
            const auto directTicket = retry.front().ticket;
            assert(directTicket->networkRevision == routes.Revision());
            retry.clear();
            // A more specific route can appear on an unrelated interface.
            TunnelRouteCacheTestAccess::Change(routes, 8);
            TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes);
            TunnelRouteCacheTestAccess::SetDnsPolicy(routes);
            dnsResolver.SetNetworkRevision(routes);
            dnsResolver.Cleanup(now + std::chrono::seconds(2), *split, runtime->buffers, retry);
            const auto retryDirect = std::find_if(retry.begin(), retry.end(), [&](const auto& item) {
                return item.ticket == directTicket;
            });
            assert(retryDirect != retry.end());
            const auto retryCount = submissions.size();
            runtime->SendDns(*retryDirect);
            assert(submissions.size() == retryCount);
            Pump(*runtime);

            TunnelRouteCacheTestAccess::Change(routes, 7);
            TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes);
            TunnelRouteCacheTestAccess::SetDnsPolicy(routes);
            const auto changedResolver = uint32_t(0xc0a80301);
            TunnelRouteCacheTestAccess::SetPairedDns(routes, router, 7, {changedResolver, 0xc0000201, 7});
            for (auto& [id, route] : runtime->routes) route.revision = routes.Revision();
            const auto changed = lookup(request(2009));
            assert(Read32(changed.data() + 16) == changedResolver);
            fromServer(answer(changed, shared + 1, 120), 1);
            assert(expectResponse(2009) != firstIp);
        }
        before = submissions.size();
        auto tunnelDns = dns(BuildSyntheticDnsQuery(tunnelName, 1, 1001), {17, 0xc0000201, 53001, resolver, 53}, true);
        observe(tunnelDns, 110, "chrome.exe");
        auto& assignedSession = split->servers[0].transport->session;
        auto savedSession = std::exchange(assignedSession, {});
        receive(tunnelDns);
        assert(submissions.size() == before + 1 && !lastSubmissionOutbound &&
            (submissions.back()[31] & 15) == 2 && Read16(submissions.back().data() + 28) == 1001);
        assignedSession = savedSession;
        before = submissions.size();
        receive(tunnelDns);
        assert(submissions.size() == before + 1);
        const auto firstQuery = unwrap(submissions[before], 1);
        fromServer(answer(firstQuery, shared), 2);
        assert(submissions.size() == before + 1);
        fromServer(answer(firstQuery, shared, 120), 1);
        assert(submissions.size() == before + 2);
        const auto tunnelIp = dnsAddress(1001, 53001, 120);

        // A separate unassigned client can learn the direct answer independently.
        before = submissions.size();
        receive(dns(BuildSyntheticDnsQuery(tunnelName, 1, 1002), {17, 0xc0000201, 53002, resolver, 53}, true));
        assert(submissions.size() == before + 3);
        const auto directQuery = submissions[before];
        const auto lateQuery = unwrap(submissions[before + 2], 2);
        receive(answer(directQuery, 0xcb007180, 20));
        assert(submissions.size() == before + 4 && dnsAddress(1002, 53002, 20) == tunnelIp);
        fromServer(answer(unwrap(submissions[before + 1], 1), shared, 120), 1);
        assert(directIp != tunnelIp);

        const uint32_t local = 0xc0000201, real = 0xcb007180;
        const auto other = [&](uint8_t protocol, uint32_t src, uint32_t dst, uint8_t type, uint16_t seq) {
            Packet packet{};
            packet.bytes = std::make_shared<std::vector<uint8_t>>(28);
            auto* data = packet.bytes->data();
            data[0] = 0x45; data[8] = 64; data[9] = protocol;
            Write16(data + 2, 28); Write32(data + 12, src); Write32(data + 16, dst);
            data[20] = type; Write16(data + 24, 1234); Write16(data + 26, seq);
            packet.address.Outbound = src == local;
            WinDivertHelperCalcChecksums(data, 28, &packet.address, 0);
            return packet;
        };
        const auto captured = [](const Packet& packet) {
            return WinDivertHelperEvalFilter(DirectIp::Filter, packet.bytes->data(),
                static_cast<UINT>(packet.bytes->size()), &packet.address);
        };
        auto echo = other(1, local, tunnelIp, 8, 10);
        assert(captured(echo) && captured(other(1, local, real, 8, 10)));
        before = submissions.size();
        receive(echo);
        assert(submissions.size() == before); // ICMP owner cannot be attributed to either application.
        split->processes.clear();
        receive(echo);
        assert(submissions.size() == before + 1 && submissions.back() == *other(1, local, real, 8, 10).bytes);
        const auto reply = other(1, real, local, 0, 10);
        assert(captured(reply));
        auto unrelated = other(1, real, local, 0, 11);
        receive(unrelated);
        assert(submissions.back() == *unrelated.bytes);
        auto damaged = other(1, real, local, 0, 10);
        (*damaged.bytes)[22] ^= 1;
        receive(damaged);
        assert(submissions.back() == *damaged.bytes);
        receive(reply);
        assert(submissions.back() == *other(1, tunnelIp, local, 0, 10).bytes);
        receive(reply);
        assert(submissions.back() == *reply.bytes);
        receive(other(1, local, tunnelIp, 8, 12));
        const auto expiredHop = [&](const std::vector<uint8_t>& original) {
            auto error = other(1, 0xcb007110, local, 11, 0);
            auto& data = *error.bytes;
            data.insert(data.end(), original.begin(), original.end());
            Write16(data.data() + 2, static_cast<uint16_t>(data.size()));
            assert(WinDivertHelperCalcChecksums(data.data(), static_cast<UINT>(data.size()), nullptr, 0));
            return error;
        };
        receive(expiredHop(submissions.back()));
        assert(submissions.back() == *expiredHop(*other(1, local, tunnelIp, 8, 12).bytes).bytes);
        auto generic = other(47, local, tunnelIp, 0, 0);
        assert(!captured(generic));
        before = submissions.size();
        receive(other(1, local, 0xc613fffe, 8, 13));
        assert(submissions.size() == before);

        auto pendingDns = dns(BuildSyntheticDnsQuery("pending.example", 1, 1007),
            {17, local, 53001, resolver, 53}, true);
        receive(pendingDns);
        assert(submissions.size() == before + 3);
        const auto pendingDirect = submissions[before];
        fromServer(answer(unwrap(submissions[before + 1], 1), shared), 1);
        const auto pendingIp = dnsAddress(1007, 53001);
        receive(other(1, local, pendingIp, 8, 14));
        assert(submissions.size() == before + 4);
        receive(answer(pendingDirect, real));
        assert(submissions.size() == before + 5 && submissions.back() == *other(1, local, real, 8, 14).bytes);
        receive(other(1, local, tunnelIp, 8, 15));
        receive(other(1, real, local, 0, 15));
        assert(submissions.back() == *other(1, tunnelIp, local, 0, 15).bytes);
        receive(other(1, real, local, 0, 14));
        assert(submissions.back() == *other(1, pendingIp, local, 0, 14).bytes);
        before = submissions.size();
        auto& rules = split->servers[0].rules;
        const auto previousRules = rules;
        rules.staticIPRule.ipRanges = {{real, real}};
        split->Index(); split->processes.clear();
        receive(other(1, local, real, 8, 101));
        assert(submissions.size() == before);
        rules.staticIPRule.ipRanges.clear();
        split->Index(); split->processes.clear();
        receive(other(1, local, real, 8, 102));
        assert(submissions.size() == before + 1);
        Packet echo6{};
        echo6.address.Outbound = 1;
        echo6.address.IPv6 = 1;
        echo6.bytes = std::make_shared<std::vector<uint8_t>>(48);
        auto* data6 = echo6.bytes->data();
        data6[0] = 0x60; data6[5] = 8; data6[6] = 58; data6[7] = 64;
        data6[8] = 0x20; data6[23] = 1; data6[24] = 0x20; data6[39] = 2;
        data6[40] = 128;
        assert(WinDivertHelperCalcChecksums(data6, 48, &echo6.address, 0));
        assert(captured(echo6));
        Ip6 ip6{};
        std::copy_n(data6 + 24, 16, ip6.begin());
        rules.staticIPRule.ranges6 = {{ip6, ip6}};
        split->Index(); split->processes.clear();
        receive(echo6);
        assert(submissions.size() == before + 1);
        rules.staticIPRule.ranges6.clear();
        split->Index(); split->processes.clear();
        receive(echo6);
        assert(submissions.size() == before + 2);
        rules = previousRules;
        split->Index();

        auto tunnel = MakePacket(true, 53201);
        Write32(tunnel.bytes->data() + 16, tunnelIp);
        readPacket(tunnel);
        observe(tunnel, 102, "chrome.exe");
        before = submissions.size();
        receive(tunnel);
        assert(submissions.size() == before + 1);
        const auto outgoing = unwrap(submissions.back(), 1);
        assert(Read32(outgoing.data() + 16) == shared && Read16(outgoing.data() + 20) == 53201);
        fromServer(tcpReply(53201, Read32(outgoing.data() + 12)), 1);
        assert(submissions.size() == before + 2);
        assert(Read32(submissions.back().data() + 12) == tunnelIp);
        receive(tunnel);
        assert(submissions.size() == before + 3);
        assert(Read32(unwrap(submissions.back(), 1).data() + 16) == shared);

        auto directSameName = MakePacket(true, 53206);
        Write32(directSameName.bytes->data() + 16, tunnelIp);
        readPacket(directSameName);
        observe(directSameName, 106, "unrelated.exe");
        receive(directSameName);
        assert(submissions.size() == before + 4 && Read32(submissions.back().data() + 16) == 0xcb007180);
        auto late = MakePacket(true, 53207);
        Write32(late.bytes->data() + 16, tunnelIp);
        readPacket(late);
        observe(late, 107, "late.exe");
        receive(late);
        assert(submissions.size() == before + 4);
        fromServer(answer(lateQuery, 0xcb007155), 2);
        assert(submissions.size() == before + 5 && Read32(unwrap(submissions.back(), 2).data() + 16) == 0xcb007155);

        const auto checkUdpChecksums = [](const std::vector<uint8_t>& datagram) {
            assert(datagram[9] == 17 && Read16(datagram.data() + 10) && Read16(datagram.data() + 26));
            auto recalculated = datagram;
            Write16(recalculated.data() + 10, 0);
            Write16(recalculated.data() + 26, 0);
            assert(WinDivertHelperCalcChecksums(recalculated.data(), static_cast<UINT>(recalculated.size()), nullptr, 0));
            assert(recalculated == datagram);
        };
        auto udp = MakePacket(false, 53205, 443);
        Write32(udp.bytes->data() + 16, tunnelIp);
        readPacket(udp);
        observe(udp, 105, "chrome.exe");
        before = submissions.size();
        receive(udp);
        assert(submissions.size() == before + 1);
        const auto outgoingUdp = unwrap(submissions.back(), 1);
        assert(Read32(outgoingUdp.data() + 16) == shared);
        checkUdpChecksums(outgoingUdp);

        auto udpReply = MakePacket(false, 443, 53205);
        Write32(udpReply.bytes->data() + 12, shared);
        Write32(udpReply.bytes->data() + 16, Read32(outgoingUdp.data() + 12));
        udpReply.address.Outbound = 0;
        udpReply.address.Timestamp = 210;
        readPacket(udpReply);
        fromServer(udpReply, 1);
        assert(submissions.size() == before + 2);
        assert(Read32(submissions.back().data() + 12) == tunnelIp);
        checkUdpChecksums(submissions.back());

        auto unknown = MakePacket(true, 53202);
        Write32(unknown.bytes->data() + 16, 0xc613ffff);
        readPacket(unknown);
        observe(unknown, 103, "unrelated.exe");
        before = submissions.size();
        receive(unknown);
        assert(submissions.size() == before);

        const auto queryName = [&](const char* name, uint16_t id) {
            receive(dns(BuildSyntheticDnsQuery(name, 1, id), {17, local, 53000, resolver, 53}, true));
        };
        const auto negative = [&](const std::vector<uint8_t>& query, uint8_t code) {
            return answer(query, std::nullopt, 0, code);
        };
        const auto checkNegative = [&](size_t index, uint16_t id, uint8_t code) {
            const auto& reply = submissions.at(index);
            assert(Read16(reply.data() + 28) == id);
            const auto parsed = ReadSyntheticDnsResponse(std::span<const uint8_t>(reply).subspan(28));
            assert(parsed && parsed->responseCode == code && parsed->addresses.empty());
        };

        queryName("wpad.example", 1004);
        assert(submissions.size() == before + 3);
        receive(negative(submissions[before], 3));
        queryName("wpad.example", 1008);
        fromServer(negative(unwrap(submissions[before + 2], 2), 3), 2);
        assert(submissions.size() == before + 3);
        fromServer(negative(unwrap(submissions[before + 1], 1), 3), 1);
        assert(submissions.size() == before + 5);
        checkNegative(before + 3, 1004, 3);
        checkNegative(before + 4, 1008, 3);

        for (const uint8_t code : {0, 2}) {
            before = submissions.size();
            queryName("empty.example", 1009);
            fromServer(negative(unwrap(submissions[before + 1], 1), code), 1);
            receive(negative(submissions[before], 3));
            assert(submissions.size() == before + 3);
            fromServer(negative(unwrap(submissions[before + 2], 2), 0), 2);
            assert(submissions.size() == before + 4);
            checkNegative(before + 3, 1009, code);
        }

        before = submissions.size();
        queryName("split.example", 1010);
        receive(negative(submissions[before], 3));
        assert(submissions.size() == before + 3);
        fromServer(answer(unwrap(submissions[before + 1], 1), shared), 1);
        assert(submissions.size() == before + 4);
        const auto splitIp = dnsAddress(1010);
        const auto connectToSplit = [&](Packet packet, uint64_t endpoint, const char* process) {
            Write32(packet.bytes->data() + 16, splitIp);
            readPacket(packet);
            observe(packet, endpoint, process);
            receive(packet);
            return packet;
        };
        const auto checkLocalError = [&](size_t length, uint8_t protocol) {
            const auto& reply = submissions.back();
            assert(!lastSubmissionOutbound && reply.size() == length && reply[9] == protocol);
            assert(Read32(reply.data() + 12) == splitIp && Read32(reply.data() + 16) == local);
            auto recalculated = reply;
            assert(WinDivertHelperCalcChecksums(recalculated.data(), static_cast<UINT>(length), nullptr, 0));
            assert(reply == recalculated);
        };
        connectToSplit(MakePacket(true, 53208, 80), 111, "unrelated.exe");
        assert(submissions.size() == before + 5);
        checkLocalError(40, 6);
        const auto& reset = submissions.back();
        assert(Read16(reset.data() + 20) == 80 && Read16(reset.data() + 22) == 53208);
        assert(reset[33] == 0x14 && Read32(reset.data() + 28) == 124);
        auto invalidSyn = MakePacket(true, 53210);
        (*invalidSyn.bytes)[33] = 0x12;
        connectToSplit(invalidSyn, 113, "unrelated.exe");
        assert(submissions.size() == before + 5);
        const auto deniedUdp = connectToSplit(MakePacket(false, 53209), 112, "late.exe");
        assert(submissions.size() == before + 5);
        fromServer(negative(unwrap(submissions[before + 2], 2), 0), 2);
        assert(submissions.size() == before + 6);
        checkLocalError(56, 1);
        const auto& unreachable = submissions.back();
        assert(unreachable[20] == 3 && unreachable[21] == 1);
        assert(std::equal(deniedUdp.bytes->begin(), deniedUdp.bytes->begin() + 28, unreachable.begin() + 28));
        connectToSplit(MakePacket(true, 53211), 114, "chrome.exe");
        assert(submissions.size() == before + 7 && Read32(unwrap(submissions.back(), 1).data() + 16) == shared);

        before = submissions.size();
        queryName("partial.example", 1011);
        fromServer(negative(unwrap(submissions[before + 1], 1), 2), 1);
        assert(submissions.size() == before + 3);
        receive(answer(submissions[before], shared));
        assert(submissions.size() == before + 4);
        const auto partialIp = dnsAddress(1011);
        auto failed = MakePacket(true, 53212);
        Write32(failed.bytes->data() + 16, partialIp);
        readPacket(failed);
        observe(failed, 115, "chrome.exe");
        receive(failed);
        assert(submissions.size() == before + 4);
        fromServer(negative(unwrap(submissions[before + 2], 2), 3), 2);
        assert(submissions.size() == before + 4);

        before = submissions.size();
        queryName("timeout.example", 1005);
        assert(submissions.size() == before + 3);
        const auto firstTimeoutQuery = submissions[before];
        fromServer(negative(unwrap(submissions[before + 1], 1), 3), 1);
        fromServer(negative(unwrap(submissions[before + 2], 2), 3), 2);
        assert(submissions.size() == before + 3);
        SyntheticDnsResolver::Outputs retries;
        const auto retryTime = Clock::now() + std::chrono::milliseconds(2100);
        runtime->syntheticDns.Cleanup(retryTime, *runtime->config, runtime->buffers, retries);
        const auto retried = std::find_if(retries.begin(), retries.end(), [&](const auto& item) {
            return item.route.kind == FlowRoute::Kind::Direct &&
                std::equal(item.packet.bytes->begin() + 28, item.packet.bytes->end(),
                    firstTimeoutQuery.begin() + 28, firstTimeoutQuery.end());
        });
        assert(retried != retries.end() && retried->packet.address.Outbound);
        assert(Read16(retried->packet.bytes->data() + 20) == port);
        retries.clear();
        runtime->syntheticDns.Cleanup(retryTime + std::chrono::milliseconds(500), *runtime->config, runtime->buffers, retries);
        assert(retries.empty());
        SyntheticDnsResolver::Outputs expired;
        runtime->syntheticDns.Cleanup(Clock::now() + std::chrono::seconds(4), *runtime->config, runtime->buffers, expired);
        assert(expired.size() == 1);
        const auto& failure = *expired.front().packet.bytes;
        assert(Read16(failure.data() + 28) == 1005 && (failure[31] & 15) == 2);

        before = submissions.size();
        auto full = std::make_shared<Configuration>(*runtime->config);
        ++full->version;
        full->fullRoutingServerId = 2;
        full->dnsResolverEnabled = false;
        runtime->config = full;
        runtime->published.store(full);
        receive(echo);
        receive(echo6);
        receive(other(1, local, real, 8, 103));
        assert(submissions.size() == before);
        receive(dns(BuildSyntheticDnsQuery(tunnelName, 1, 1003), {17, 0xc0000201, 53000, resolver, 53}, true));
        assert(submissions.size() == before + 1);
        const auto fullQuery = unwrap(submissions.back(), 2);
        assert(Read16(fullQuery.data() + 20) == 53000);
        assert(Read16(fullQuery.data() + 28) == 1003);

        runtime->Stop();
        assert(runtime->syntheticDns.Port() == 0);
        WSACleanup();
    }
