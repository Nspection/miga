    static bool SyntheticDnsVirtualAdapterTests(Logger& logger, ConfigManager& source, bool hostRouteRemovalOnly = false) {
        constexpr uint32_t sourceIp = 0xc0000201, replacementSource = 0xc0000202, peer = 0xcb007125;
        constexpr uint16_t resolverPort = 59901, peerPort = 51820;
        enum class Change { None, Upstream, Suffix, Nrpt, Source, PhysicalIpv6Dns, VirtualIpv4Dns };
        struct Scenario {
            const char* name;
            bool notify;
            bool addAdapter;
            Change change = Change::None;
            bool ipv6OnlyDns = false;
            uint8_t removedPrefix = 0;
        };
        size_t failures = 0;
        for (const auto& scenario : {
            Scenario{"no-event", false, false},
            Scenario{"foreign-notifications-only", true, false},
            Scenario{"virtual-adapter-without-dns", true, true},
            Scenario{"virtual-adapter-with-ipv6-dns", true, true, Change::None, true},
            Scenario{"virtual-adapter-after-fake-host-route-removal", true, true, Change::None, true, 32},
            Scenario{"virtual-adapter-after-broad-fake-route-removal", true, true, Change::None, true, 24},
            Scenario{"changed-upstream-after-fake-host-route-removal", true, true, Change::Upstream, true, 32},
            Scenario{"virtual-adapter-and-physical-dns-change", true, true, Change::Upstream},
            Scenario{"virtual-adapter-and-dns-suffix", true, true, Change::Suffix},
            Scenario{"virtual-adapter-and-nrpt", true, true, Change::Nrpt},
            Scenario{"virtual-adapter-and-source-loss", true, true, Change::Source},
            Scenario{"applicable-ipv6-dns-on-physical-interface", true, false, Change::PhysicalIpv6Dns},
            Scenario{"virtual-adapter-with-ipv4-dns", true, true, Change::VirtualIpv4Dns},
        }) {
            if (bool(scenario.removedPrefix) != hostRouteRemovalOnly) continue;
            VirtualAdapterFixture adapters;
            virtualAdapterFixture = &adapters;
            auto runtime = Fixture(logger, source);
            auto& routes = runtime->windowsRoutes;
            auto& config = *runtime->config;
            config.servers.clear();
            config.blockedRoutes.processRules = {"blocked.exe"};
            config.dnsResolverEnabled = true;
            config.dnsResolverReserveRange = true;
            config.dnsResolverReservedThrough = SyntheticDnsStore::LastAddress;
            config.Index();
            SyntheticDnsResolverTestAccess::SetMockPort(runtime->syntheticDns, resolverPort);
            TunnelRouteCacheTestAccess::ForceDnsPolicyRefresh(routes);
            const auto initial = submissions.size();
            const auto check = [&](const char* control, bool success) {
                fprintf(stderr, "MIGA-61 virtual-adapter %s %s %s\n", scenario.name, control, success ? "PASS" : "FAIL");
                failures += !success;
            };
            const auto receive = [&](Packet packet) {
                packet.address.Network.IfIdx = physicalInterface;
                Receive(*runtime, std::move(packet));
                Pump(*runtime);
            };
            const auto parse = [](Packet& packet) {
                assert(packet.view.Read(packet.bytes->data(), packet.bytes->size()));
            };
            const auto own = [&](const Packet& packet, const char* name, uint64_t endpoint = 0, int64_t timestamp = 100) {
                const auto port = packet.view.tuple.localPort;
                runtime->directory.Observe(packet.view.tuple,
                    std::make_shared<const SocketOwner>(SocketOwner{Identity(port, name), endpoint ? endpoint : port,
                        timestamp}), Clock::now());
            };
            const auto query = [&](uint16_t id, uint16_t port, uint32_t upstream, uint32_t client, bool synthetic) {
                auto request = DnsPacket(id, false);
                Write32(request.bytes->data() + 12, client);
                Write32(request.bytes->data() + 16, upstream);
                Write16(request.bytes->data() + 20, port);
                parse(request);
                own(request, "dns.exe");
                const auto sent = submissions.size();
                receive(request);
                const bool sentQuery = submissions.size() == sent + 1 && lastSubmissionOutbound &&
                    Read32(submissions.back().data() + 16) == upstream &&
                    Read16(submissions.back().data() + 20) == (synthetic ? resolverPort : port);
                check(synthetic ? "sent-synthetic-upstream-query" : "sent-windows-dns-query", sentQuery);
                auto answer = DnsPacket(sentQuery ? Read16(submissions.back().data() + 28) : 0, true, {peer});
                Write32(answer.bytes->data() + 12, upstream);
                Write32(answer.bytes->data() + 16, client);
                Write16(answer.bytes->data() + 22, synthetic ? resolverPort : port);
                parse(answer);
                const auto before = submissions.size();
                receive(answer);
                DnsMessage message;
                PacketView view;
                const bool received = submissions.size() == before + 1 && !lastSubmissionOutbound &&
                    view.Read(submissions.back().data(), submissions.back().size()) &&
                    message.Read(submissions.back().data(), view) && message.addresses.size() == 1 &&
                    message.addresses.front().second == 60;
                const auto address = received ? message.addresses.front().first : 0;
                if (synthetic) check("fake-answer-issued-with-positive-ttl", address && runtime->syntheticDns.Issued(address));
                else check("windows-dns-answer-reaches-client", address == peer && !runtime->syntheticDns.Issued(address));
                return address;
            };
            const auto fake = query(6200, 53100, originalDns, sourceIp, true);
            const auto packet = [&](uint16_t port, uint32_t address, const char* process = "vpn-client.exe", uint32_t client = 0) {
                auto datagram = MakePacket(false, port, peerPort);
                auto& data = *datagram.bytes;
                data.resize(20 + 8 + 148, 0x5a);
                Write16(data.data() + 2, static_cast<uint16_t>(data.size()));
                Write16(data.data() + 24, static_cast<uint16_t>(data.size() - 20));
                if (client) Write32(data.data() + 12, client);
                Write32(data.data() + 16, address);
                parse(datagram);
                own(datagram, process);
                return datagram;
            };
            const auto reply = [&](uint16_t port) {
                auto datagram = MakePacket(false, peerPort, port);
                auto* data = datagram.bytes->data();
                Write32(data + 12, peer);
                Write32(data + 16, sourceIp);
                datagram.address.Outbound = 0;
                datagram.address.Timestamp = 240;
                parse(datagram);
                return datagram;
            };
            const auto capture = [&](const char* control, const Packet& datagram, uint32_t expected) {
                const auto before = submissions.size();
                receive(datagram);
                const auto count = submissions.size() - before;
                const auto wirePeer = count ? Read32(submissions.back().data() + (lastSubmissionOutbound ? 16 : 12)) : 0;
                fprintf(stderr, "MIGA-61 virtual-adapter %s %s sent=%zu peer=%08x\n",
                    scenario.name, control, count, unsigned(wirePeer));
                check(control, expected ? count == 1 && lastSubmissionOutbound == datagram.address.Outbound &&
                    wirePeer == expected && submissions.back()[9] == 17 &&
                    submissions.back().size() == datagram.bytes->size() : count == 0);
            };
            const auto existing = packet(54600, fake);
            capture("existing-udp-before-event-translated", existing, peer);
            if (scenario.removedPrefix) {
                const auto mask = ~uint32_t{0} << (32 - scenario.removedPrefix);
                const auto network = fake & mask;
                TunnelRouteCacheTestAccess::NotifyIpv4Route(routes, physicalInterface, network, scenario.removedPrefix);
                TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes, {{network, network | ~mask}});
                runtime->syntheticDns.SetNetworkRevision(routes);
                check("temporary-fake-route-present", routes.FakeIpRoute(fake) == true);
                capture("new-udp-blocked-while-fake-route-active", packet(54607, fake), 0);
                TunnelRouteCacheTestAccess::NotifyIpv4Route(routes, physicalInterface, network,
                    scenario.removedPrefix, MibDeleteInstance);
                TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes);
                check("temporary-fake-route-removed", routes.FakeIpRoute(fake) == false);
            }
            const auto revision = routes.Revision();
            const auto policy = routes.DnsPolicyVersion();
            if (scenario.notify) {
                TunnelRouteCacheTestAccess::NotifyVirtualAdapter(routes, virtualInterface);
                if (scenario.change == Change::Source)
                    TunnelRouteCacheTestAccess::NotifySourceLoss(routes, physicalInterface, sourceIp);
                TunnelRouteCacheTestAccess::SetFakeIpRoutes(routes);
                const auto changes = routes.ChangesSince(revision);
                check("interface-events-recorded", changes.complete && changes.NetworkChanged(virtualInterface) &&
                    changes.NetworkChanged(physicalInterface) == (scenario.change == Change::Source));
                check("foreign-route-affects-no-endpoint", !changes.RouteChanged(sourceIp) &&
                    !changes.RouteChanged(originalDns) && !changes.RouteChanged(peer) && !changes.RouteChanged(fake));
            }
            adapters.added = scenario.addAdapter;
            adapters.ipv6OnlyDns = scenario.ipv6OnlyDns;
            adapters.physicalIpv6Dns = scenario.change == Change::PhysicalIpv6Dns;
            adapters.virtualIpv4Dns = scenario.change == Change::VirtualIpv4Dns;
            if (scenario.change == Change::Upstream) adapters.upstream = replacementDns;
            if (scenario.change == Change::Suffix) adapters.suffix = L"example.com";
            adapters.nrpt = scenario.change == Change::Nrpt;
            const bool systemDns = scenario.change == Change::Suffix || scenario.change == Change::Nrpt;
            const auto client = scenario.change == Change::Source ? replacementSource : sourceIp;
            const auto updatedPolicy = routes.RefreshDnsPolicyVersion();
            fprintf(stderr, "MIGA-61 virtual-adapter %s revision=%llu->%llu DNS-policy=%llu->%llu fake=%08x\n",
                scenario.name, static_cast<unsigned long long>(revision), static_cast<unsigned long long>(routes.Revision()),
                static_cast<unsigned long long>(policy), static_cast<unsigned long long>(updatedPolicy), unsigned(fake));
            check("new-interface-dns-policy-visible", routes.PreserveSystemDns("example.com", {virtualInterface, originalDns},
                false, false) == scenario.addAdapter);
            check("physical-interface-dns-policy-enforced", routes.PreserveSystemDns("example.com", {physicalInterface,
                adapters.upstream}, false, false) == systemDns);
            check("issued-history-intact", runtime->syntheticDns.Issued(fake) && routes.FakeIpRoute(fake) == false);

            const auto first = packet(54601, fake, "vpn-client.exe", client);
            const bool warmAvailable = scenario.change == Change::None &&
                (!scenario.removedPrefix || scenario.removedPrefix == 32);
            capture("first-new-udp-without-fresh-dns", first, warmAvailable ? peer : 0);
            if (warmAvailable)
                capture("first-new-udp-reply-translated", reply(54601), fake);
            if (scenario.change != Change::Source) {
                capture("existing-udp-after-event-translated", existing, peer);
                capture("existing-udp-reply-translated", reply(54600), fake);
            } else capture("old-source-fake-rejected-for-new-flow", packet(54604, fake), 0);
            capture("neighbor-to-real-peer-blocked", packet(54602, peer, "blocked.exe"), 0);
            if (scenario.removedPrefix) capture("other-process-blocked-on-fake", packet(54608, fake, "blocked.exe"), 0);
            if (scenario.ipv6OnlyDns && warmAvailable) {
                using namespace std::chrono_literals;
                auto& resolver = runtime->syntheticDns;
                check("retained-answer-can-approach-expiry", SyntheticDnsResolverTestAccess::SetDirectAnswerExpiry(
                    resolver, "example.com", originalDns, sourceIp, physicalInterface, Clock::now() + 1s));
                capture("warm-new-flow-no-speculative-dns", packet(54605, fake), peer);
                check("retained-answer-can-expire", SyntheticDnsResolverTestAccess::SetDirectAnswerExpiry(
                    resolver, "example.com", originalDns, sourceIp, physicalInterface, Clock::now() - 1s));
                capture("same-endpoint-rekey-after-ttl-translated", first, peer);
                capture("same-endpoint-reply-after-ttl-translated", reply(54601), fake);
                capture("new-port-after-ttl-sends-no-old-resolver-query", packet(54606, fake), 0);
                auto reopened = first;
                reopened.address.Timestamp = 310;
                own(reopened, "vpn-client.exe", 64601, 300);
                capture("reopened-port-after-ttl-sends-no-old-resolver-query", reopened, 0);
            }
            const auto fresh = query(6201, 53101, adapters.upstream, client, !systemDns);
            const bool scopeChanged = scenario.change == Change::Upstream || scenario.change == Change::Source || systemDns;
            check("fresh-query-uses-current-dns-scope", scopeChanged ? fresh && fresh != fake : fresh == fake);
            capture("udp-after-fresh-dns", packet(54603, fresh ? fresh : fake, "vpn-client.exe", client), peer);
            submissions.resize(initial);
            virtualAdapterFixture = nullptr;
        }
        fprintf(stderr, "MIGA-61 virtual-adapter failures=%zu\n", failures);
        return failures == 0;
    }
