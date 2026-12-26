#include "../src/V2ServerInternal.h"
#include "../../miga_client/include/ProtocolV2Session.h"
#include "../../miga_client/include/ProtocolV3Session.h"
#include <ctime>

#include <cassert>
#include <filesystem>
#include <sqlite3.h>

namespace miga::v2
{
struct V2ServerTests
{
#ifdef MIGA_SSH_FIXTURE
    static auto& ForSsh(V2Server& server) { return *server.impl_; }
#endif
    static bool ReceiveAdmin(ProtocolV2Session &client, int data, bool deliver, size_t budget = MaxAdminDatagram)
    {
        pollfd ready{data, POLLIN, 0};
        if (poll(&ready, 1, 30) != 1)
            return false;
        Bytes datagram(MaxAdminDatagram + 1), plaintext;
        sockaddr_in peer{};
        socklen_t size = sizeof(peer);
        const auto n = recvfrom(data, datagram.data(), datagram.size(), 0,
                                reinterpret_cast<sockaddr *>(&peer), &size);
        const auto state = client.Snapshot();
        if (!state || n <= 0 || size != sizeof(peer) || ntohs(peer.sin_port) != state->port ||
            !DecryptData(state->keys.dataS2C, state->keys.prefixS2C, datagram.data(), static_cast<size_t>(n), plaintext))
            return false;
        assert(static_cast<size_t>(n) <= budget);
        assert(ClassifyDataRecord(plaintext.front()) == DataRecordKind::AdminReply);
        return !deliver || client.ReceiveSessionAdmin(*state, plaintext);
    }

    static std::optional<uint64_t> FragmentCount()
    {
        std::ifstream counters("/proc/net/snmp");
        std::string names, values;
        while (std::getline(counters, names))
        {
            if (names.compare(0, 4, "Ip: ") != 0 || !std::getline(counters, values))
                continue;
            std::istringstream fields(names.substr(4)), counts(values.substr(4));
            std::string field;
            uint64_t count;
            while (fields >> field && counts >> count)
                if (field == "FragCreates")
                    return count;
            return std::nullopt;
        }
        return std::nullopt;
    }

    static std::future<std::string> BeginAdmin(ProtocolV2Session &client, const Id &id, const Json &command,
                                               size_t budget = MaxAdminDatagram)
    {
        return std::async(std::launch::async, [&client, id, budget, text = command.dump()] {
            return client.RequestSessionAdmin(id, Bytes(text.begin(), text.end()), budget);
        });
    }

    static Json CallAdmin(ProtocolV2Session &client, int data, const Id &id, const Json &command,
                          size_t routeBudget, bool loseFirst = false, size_t budget = MaxAdminDatagram)
    {
        auto pending = BeginAdmin(client, id, command, budget);
        unsigned replies = 0;
        const auto deadline = Clock::now() + std::chrono::seconds(6);
        while (Clock::now() < deadline && pending.wait_for(std::chrono::milliseconds(0)) != std::future_status::ready)
            if (ReceiveAdmin(client, data, !loseFirst || replies != 0, std::min(routeBudget, budget)))
                ++replies;
        assert(pending.wait_for(std::chrono::milliseconds(0)) == std::future_status::ready);
        if (loseFirst)
            assert(replies >= 2);
        return Json::parse(pending.get());
    }

    static size_t AdminTestRouteBudget()
    {
        return std::getenv("MIGA_TEST_ADMIN_MTU_1000") ? size_t{972} : MaxAdminDatagram;
    }

    static void CheckReadConflicts(ProtocolV2Session &client, int data, const Id &mutationId)
    {
        for (const auto *operation : {"list", "capabilities"})
        {
            const auto reply = CallAdmin(client, data, mutationId, Json{{"operation", operation}}, AdminTestRouteBudget());
            assert(reply.size() == 1 && reply.value("error", "") == "request_conflict");
        }
    }

    static Id CheckAdmin(ProtocolV2Session &client, int data, int tun, const ClientId &adminId,
                         const std::function<void()> &expire)
    {
        const auto routeBudget = AdminTestRouteBudget();
        const bool limitedMtu = routeBudget < MaxAdminDatagram;
        const auto fragmentsBefore = FragmentCount();
        if (limitedMtu)
            assert(fragmentsBefore.has_value());
        unsigned next = 1;
        const auto key = [&] { return Id{static_cast<uint8_t>(next++)}; };
        const auto call = [&](const Id &id, const Json &command, bool loseFirst = false, size_t budget = MaxAdminDatagram) {
            return CallAdmin(client, data, id, command, routeBudget, loseFirst, budget);
        };

        const auto path = client.Snapshot();
        const int otherPeer = BindPort(0, 256 * 1024, htonl(INADDR_LOOPBACK));
        assert(otherPeer >= 0);
        sockaddr_in endpoint{};
        endpoint.sin_family = AF_INET;
        endpoint.sin_port = htons(path->port);
        endpoint.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        sockaddr_in local{};
        socklen_t localSize = sizeof(local);
        assert(getsockname(data, reinterpret_cast<sockaddr *>(&local), &localSize) == 0);
        assert(AdminRouteDatagramLimit(data, ntohs(local.sin_port), endpoint) == routeBudget);
        const auto probe = Json{{"operation", "capabilities"}}.dump();
        Bytes foreignPacket;
        assert(EncryptAdminRecord(path->keys, false, path->wireGeneration, uint64_t{1} << 32,
                                  AdminRecord{key(), Bytes(probe.begin(), probe.end())}, foreignPacket));
        assert(Send(otherPeer, endpoint, foreignPacket));
        assert(!ReceiveAdmin(client, data, false));
        close(otherPeer);

        const auto issueId = key();
        const Json issue{{"operation", "add"}, {"name", "Test device"}, {"limit", 2}};
        assert(call(issueId, issue, false, MinAdminDatagram)["error"] == "response_too_large");
        const auto issued = call(issueId, issue, true);
        Invitation invitation;
        assert(ParseInvitation(issued.at("versioned_invitation").get<std::string>(), invitation) &&
               invitation.controlVersion == ControlVersion::V21);
        assert(call(issueId, issue) == issued);
        auto changed = issue;
        changed["limit"] = 3;
        assert(call(issueId, changed)["error"] == "request_conflict");
        assert(call(issueId, Json{{"operation", "list"}})["error"] == "request_conflict");
        const auto ownId = Base64(adminId.data(), adminId.size());
        assert(call(key(), Json{{"operation", "update"}, {"id", ownId}, {"role", "user"}})["error"] == "permission_denied");
        assert(call(key(), Json{{"operation", "revoke"}, {"id", ownId}})["error"] == "permission_denied");
        const auto updateId = key();
        const Json updateA{{"operation", "update"}, {"id", issued.at("id")}, {"name", "Version A"}};
        const Json updateB{{"operation", "update"}, {"id", issued.at("id")}, {"name", "Version B"}};
        assert(call(updateId, updateA)["ok"] == true);
        assert(call(key(), updateB)["ok"] == true);
        expire();
        CheckReadConflicts(client, data, updateId);
        assert(call(updateId, updateA)["error"] == "operation_outcome_unknown");
        assert(call(updateId, updateB)["error"] == "request_conflict");

        const Id beforeOversized{4};
        Id oversized = beforeOversized;
        oversized.back() = 1;
        const auto afterThird = Base64(beforeOversized.data(), beforeOversized.size());
        const auto oversizedId = Base64(oversized.data(), oversized.size());
        const Json withCursor{{"operation", "list"}, {"after", afterThird}};
        const auto pageId = key();
        assert(call(pageId, withCursor).at("clients").at(0).at("name") == std::string(256, char(1)));
        const auto tiny = call(pageId, withCursor, false, MinAdminDatagram);
        assert(tiny.at("clients").size() == 1 && tiny.at("clients").at(0).at("id") == oversizedId &&
               tiny.at("clients").at(0).at("name_unavailable") == true && tiny.at("next") == oversizedId);

        std::string after;
        std::vector<Bytes> clients;
        bool renamed = false, sawOversized = false, continued = false;
        unsigned pages = 0;
        for (; pages < 10; ++pages)
        {
            Json request{{"operation", "list"}};
            if (!after.empty())
                request["after"] = after;
            const auto page = call(key(), request);
            assert(!page.contains("error") && !page.at("clients").empty());
            for (const auto &row : page.at("clients"))
            {
                Bytes raw;
                assert(Unbase64(row.at("id").get<std::string>(), raw));
                assert(clients.empty() || clients.back() < raw);
                clients.push_back(std::move(raw));
                renamed |= row.at("name") == "Version B";
                if (sawOversized) continued = true;
                if (row.at("id") == oversizedId)
                {
                    assert(row.at("name") == std::string(256, char(1)));
                    sawOversized = true;
                }
            }
            if (page.at("next").is_null())
                break;
            after = page.at("next").get<std::string>();
        }
        assert(pages > 0 && pages < 10 && clients.size() == 9 && renamed && sawOversized && continued);
        if (limitedMtu)
            assert(FragmentCount() == fragmentsBefore);
        assert(call(key(), Json{{"operation", "revoke"}, {"id", issued.at("id")}})["ok"] == true);
        assert(call(issueId, issue)["error"] == "client_revoked");
        const auto removable = call(key(), Json{{"operation", "add"}, {"name", "Removal test"}, {"limit", 1}});
        const Json checkRemoval{{"operation", "delete_status"}, {"id", removable.at("id")}};
        assert(call(key(), checkRemoval)["state"] == "existing");
        const auto deleteId = key();
        const Json remove{{"operation", "delete"}, {"id", removable.at("id")}, {"revision", 0}};
        assert(call(key(), Json{{"operation", "delete"}, {"id", ownId}, {"revision", 0}})["error"] == "permission_denied");
        assert(call(deleteId, remove)["state"] == "removed");
        expire();
        assert(call(deleteId, remove)["state"] == "removed");
        assert(call(key(), checkRemoval)["state"] == "removed");
        pollfd packet{tun, POLLIN, 0};
        assert(poll(&packet, 1, 0) == 0);

        const auto old = client.Snapshot();
        auto pending = BeginAdmin(client, key(), Json{{"operation", "list"}});
        const auto replyDeadline = Clock::now() + std::chrono::seconds(2);
        bool dropped = false;
        while (!dropped && Clock::now() < replyDeadline)
            dropped = ReceiveAdmin(client, data, false);
        assert(dropped);
        client.RequestResume();
        assert(pending.wait_for(std::chrono::seconds(1)) == std::future_status::ready);
        assert(Json::parse(pending.get())["error"] == "session_changed");
        const auto resumeDeadline = Clock::now() + std::chrono::seconds(10);
        while (Clock::now() < resumeDeadline)
        {
            const auto current = client.Snapshot();
            if (current && current->generation != old->generation)
                break;
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }
        const auto resumed = client.Snapshot();
        assert(resumed && resumed->wireGeneration > old->wireGeneration && resumed->admin && resumed->ipv6Supported);
        const auto capabilities = call(key(), Json{{"operation", "capabilities"}});
        assert(capabilities.at("client_roles") && capabilities.at("vpn_control") && capabilities.at("session_self"));
        assert(capabilities.at("client_expiry") == true && capabilities.at("udp_probe_report") == true);
        assert(capabilities.at("udp_probe_port") == true);
        const auto verifyProbe = [&](const Json &prepare) {
            const auto ticket = call(key(), prepare);
            const auto port = ticket.at("port").get<uint16_t>();
            if (prepare.contains("server_low"))
            {
                assert(port >= 1024 && port != path->port);
                if (prepare.at("server_low") != 0)
                    assert(prepare.at("server_low") <= port && port <= prepare.at("server_high"));
            }
            const Json report{{"scope", "udp_probe"}, {"operation", "status"}, {"id", ticket.at("id")}};
            const auto statusId = key();
            assert(call(statusId, report).at("received") == 0);
            Bytes ticketBytes, rawKey, echo(ProbeMinSize);
            assert(Unbase64(ticket.at("id"), ticketBytes) && Unbase64(ticket.at("key"), rawKey));
            Key auth{};
            std::copy(rawKey.begin(), rawKey.end(), auth.begin());
            std::copy(ticketBytes.begin(), ticketBytes.end(), echo.begin());
            const auto tag = ProbeTag(auth, 0, echo.data(), echo.size() - ProbeTagSize);
            std::copy(tag.begin(), tag.end(), echo.end() - ProbeTagSize);
            const auto probeFd = BindPort(0, 256 * 1024, htonl(INADDR_LOOPBACK));
            assert(probeFd >= 0);
            endpoint.sin_port = htons(ticket.at("port").get<uint16_t>());
            echo.back() ^= 1;
            assert(Send(probeFd, endpoint, echo));
            assert(call(key(), report).at("received") == 0);
            echo.back() ^= 1;
            assert(Send(probeFd, endpoint, echo));
            pollfd ready{probeFd, POLLIN, 0};
            assert(poll(&ready, 1, 1500) == 1);
            Bytes response(echo.size());
            assert(recv(probeFd, response.data(), response.size(), 0) == ssize_t(response.size()));
            const auto check = ProbeTag(auth, 1, response.data(), response.size() - ProbeTagSize, &tag);
            assert(std::equal(check.begin(), check.end(), response.end() - ProbeTagSize));
            assert(Send(probeFd, endpoint, echo) && poll(&ready, 1, 100) == 0);
            const auto stats = call(statusId, report);
            assert(stats.at("received") == 1 && stats.at("sent") == 1);
            close(probeFd);
            if (prepare.contains("server_low"))
            {
                const int free = BindPort(port, 32768, htonl(INADDR_LOOPBACK));
                assert(free >= 0);
                close(free);
            }
            return port;
        };
        Json echoRequest{{"scope", "udp_probe"}, {"operation", "prepare"}, {"report", true}};
        verifyProbe(echoRequest);
        echoRequest["server_low"] = 0;
        echoRequest["server_high"] = 0;
        const auto chosen = verifyProbe(echoRequest);
        echoRequest["server_low"] = chosen;
        echoRequest["server_high"] = chosen;
        assert(verifyProbe(echoRequest) == chosen);
        const int held = BindPort(chosen, 32768, htonl(INADDR_LOOPBACK));
        assert(held >= 0);
        assert(call(key(), echoRequest).at("error") == "probe_port_unavailable");
        echoRequest["server_high"] = std::min(65535, chosen + 32);
        assert(verifyProbe(echoRequest) > chosen);
        close(held);
        std::cout << "UDP probe: original, automatic, fixed, occupied and range ports, HMAC and release passed" << std::endl;
        const auto current = capabilities.at("current_session_id");
        const auto rows = call(key(), Json{{"scope", "session"}, {"operation", "list"}}).at("sessions");
        assert(rows.size() == 1 && rows.at(0).at("self") && rows.at(0).at("id") == current);
        assert(call(key(), Json{{"scope", "session"}, {"operation", "disconnect"}, {"id", current}})
                   .at("error") == "permission_denied");
        const Json pause{{"scope", "server"}, {"operation", "pause"}};
        const Json start{{"scope", "server"}, {"operation", "start"}};
        const Json status{{"scope", "server"}, {"operation", "status"}};
        const auto pauseId = key();
        assert(call(pauseId, pause, true).at("vpn_paused") == true);
        assert(call(key(), status).at("vpn_paused") == true);
        assert(call(pauseId, start).at("error") == "request_conflict");
        assert(call(key(), start).at("vpn_paused") == false);
        assert(call(pauseId, pause).at("vpn_paused") == true);
        assert(call(key(), status).at("vpn_paused") == false);
        assert(call(key(), Json{{"scope", "server"}, {"operation", "restart"}}).at("error") == "restart_unavailable");
        const auto network = call(key(), Json{{"scope", "server"}, {"operation", "network"}});
        assert(network.at("udp_sent") > 0 && network.contains("tun_written"));
        const auto time = call(key(), Json{{"scope", "server"}, {"operation", "time"}});
        assert(time.at("unix_time") > 0 && time.contains("ntp_synchronized"));
        assert(call(key(), Json{{"operation", "add"}, {"name", "expired"}, {"limit", 1}, {"expires_at", 1}})
                   .at("error") == "invalid_expiry");
        return updateId;
    }

    static std::shared_ptr<const SessionSnapshot> Connect(ProtocolV2Session &client)
    {
        assert(client.Start(0xc0a80102));
        const auto deadline = Clock::now() + std::chrono::seconds(12);
        while (!client.Snapshot() && Clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
        return client.Snapshot();
    }

    static int PrepareServer(V2Server::Impl &impl, const char *directory, const Key &privateKey,
                             const Invitation &invitation)
    {
        impl.logger.setLevel(LOGGER_LEVEL_NONE);
        impl.firewall = true;
        impl.bindSessionPort = [](uint16_t port, int, uint32_t address) {
            return BindPort(port, 256 * 1024, address);
        };
        impl.directory = directory;
        impl.listenAddress = htonl(INADDR_LOOPBACK);
        impl.host = invitation.host;
        impl.subnet = 0x0a400000;
        impl.maxSessions = 1;
        impl.adminBound = true;
        impl.portStart = invitation.portStart;
        impl.portEnd = invitation.portEnd;
        int tun[2];
        assert(socketpair(AF_UNIX, SOCK_DGRAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0, tun) == 0);
        impl.tun.Adopt(tun[0]);
        impl.privateKey = privateKey;
        impl.publicKey = invitation.serverKey;
        impl.shared = invitation.serverSecret;
        impl.envelope = EnvelopeKey(impl.shared);
        impl.schedule = ScheduleKey(impl.shared);
        assert(impl.store.Open(std::string(directory) + "/clients.sqlite3"));
        assert(impl.StartServiceClock("00000000-0000-4000-8000-000000000000"));
        std::vector<uint32_t> retiredAddresses;
        std::vector<uint16_t> retiredPorts;
        assert(impl.store.ReservedAddresses(retiredAddresses) && impl.store.ReservedPorts(retiredPorts));
        for (const auto address : retiredAddresses)
        {
            impl.allocated.insert(address);
            impl.retiredAddresses.push_back({address, Clock::now() + std::chrono::minutes(2), false});
        }
        for (const auto port : retiredPorts)
            assert(impl.RestoreRetiredPort(port));
        impl.Maintain();
        assert(impl.controls.count(impl.portStart) == 1);
        return tun[1];
    }

    enum class Pending { Probe, Renewal, Admin };
    static void CheckClosePriority(const char *directory, const Key &privateKey, const Invitation &issued,
                                   Pending pending)
    {
        using namespace std::chrono;
        using Event = v3::Client::Event;
        V2Server server;
        auto &impl = *server.impl_;
        const int tun = PrepareServer(impl, directory, privateKey, issued);
        impl.Start3();
        assert(impl.maxSessions == 1);
        const int data = BindPort(0, 256 * 1024, impl.listenAddress);
        assert(data >= 0);
        std::atomic<bool> running{true};
        std::thread worker([&] { impl.Run(running); });
        unsigned packets = 0;
        const auto readPacket = [&](int fd) {
            pollfd ready{fd, POLLIN, 0};
            const auto readyCount = poll(&ready, 1, 2000);
            if (readyCount != 1)
                std::cerr << "close priority timeout after " << packets << " packets, UDP sends="
                          << impl.udpSent.load() << " pending=" << int(pending) << std::endl;
            assert(readyCount == 1);
            ++packets;
            Bytes packet(4096);
            const auto size = recv(fd, packet.data(), packet.size(), 0);
            assert(size > 0);
            packet.resize(size_t(size));
            return packet;
        };
        v3::Client client(issued);
        auto now = Clock::now();
        sockaddr_in peer{};
        peer.sin_family = AF_INET;
        peer.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        peer.sin_port = htons(client.EntryPort(uint64_t(std::time(nullptr)) / 86400));
        const auto exchange = [&] {
            const auto request = client.Poll(now);
            assert(!request.empty() && Send(data, peer, request));
            return readPacket(data);
        };
        Bytes plain;
        assert(client.Start(0xc0a80102, v3::Administration, now));
        for (unsigned step = 0; step < 12 && !client.Ready(now); ++step)
        {
            auto reply = exchange();
            assert(client.Receive(reply.data(), reply.size(), now, plain) != Event::Ignored);
        }
        assert(client.Ready(now));
        if (pending == Pending::Renewal)
            now += seconds(270); // after both renewal timers, before either lease expires
        else if (pending == Pending::Admin)
        {
            Id id{};
            Random(id.data(), id.size());
            const std::string command = R"({"operation":"capabilities"})";
            assert(client.Request(v3::Type::AdminRequest, id, Bytes(command.begin(), command.end()), now));
        }
        else
            assert(client.Request(v3::Type::Probe, Id{1}, {}, now));
        auto held = exchange();
        const auto until = Clock::now() + seconds(2);
        assert(!client.Request(v3::Type::Probe, Id{2}, {}, now));
        assert(client.Request(v3::Type::Close, Id{3}, {}, now));
        assert(client.Closing() && !client.Ready(now));
        auto closed = exchange();
        assert(client.Receive(closed.data(), closed.size(), now, plain) == Event::Closed);

        // Same socket, invitation and running server. No 3.0 offer means "Only 2.x".
        ProtocolV2Session legacy(issued, impl.listenAddress, data);
        const auto active = Connect(legacy);
        assert(active && active->version == ControlVersion::V21);
        peer.sin_port = htons(active->port);
        Bytes packet{0x45,0,0,28,0,0,0,0,64,17,0,0};
        Put32(packet, active->addresses.at(0xc0a80102));
        packet.insert(packet.end(), {8,0,0,1,0,1,0,2,0,8,0,1});
        Bytes cipher;
        assert(EncryptData(active->keys.dataC2S, active->keys.prefixC2S, packet.data(), packet.size(), cipher));
        assert(Send(data, peer, cipher) && readPacket(tun) == packet);
        std::swap_ranges(packet.begin() + 12, packet.begin() + 16, packet.begin() + 16);
        assert(write(tun, packet.data(), packet.size()) == ssize_t(packet.size()));
        cipher = readPacket(data);
        assert(DecryptData(active->keys.dataS2C, active->keys.prefixS2C, cipher.data(), cipher.size(), plain));
        assert(plain == packet);
        std::this_thread::sleep_until(until);
        assert(client.Receive(held.data(), held.size(), now + seconds(2), plain) == Event::Ignored);
        running.store(false);
        worker.join();
        assert(impl.allocations3.empty() && impl.sessions.size() == 1 && impl.occupiedSlots == 1);
        assert(!impl.sessions.begin()->second->transport3 && impl.slotsByClient.at(issued.clientId) == 1);
        legacy.Stop();
        close(data);
        close(tun);
        std::cout << (pending == Pending::Renewal ? "Renewal" : pending == Pending::Admin ? "Admin" : "Probe")
                  << " delayed 2s: Closed, no v3 allocation, only 2.1 in slot 1/1, UDP roundtrip passed" << std::endl;
    }

    static void CheckMirrorSession(const std::filesystem::path &fixture, Invitation outer, Key key, bool outer3, bool inner3, bool force20 = false, bool pinned = false)
    {
        // Two independent servers. Only this test's virtual NAT maps the public
        // target to the second loopback listener. Run with --network none.
        using namespace std::chrono_literals;
        constexpr uint32_t target = 0x08080808;
        constexpr uint16_t controlPort = 30001, dataPort = 30002;
        Invitation inner = outer;
        inner.clientId = Id{19};
        inner.portStart = 27200;
        inner.portEnd = 27263;
        inner.host = "8.8.8.8";
        Key innerKey{};
        assert(NoiseHandshake::GenerateKeypair(innerKey, inner.serverKey));
        Random(inner.serverSecret.data(), inner.serverSecret.size());
        Random(inner.clientSecret.data(), inner.clientSecret.size());
        V2Server first, last;
        auto &a = *first.impl_, &b = *last.impl_;
        const auto setup = [&](auto &server, const char *name, const Key &secret, const Invitation &inv) {
            auto dir = fixture / (std::string(name)+std::to_string(outer3)+std::to_string(inner3)+std::to_string(force20)+std::to_string(pinned));
            std::filesystem::create_directory(dir);
            auto tun = PrepareServer(server, dir.c_str(), secret, inv);
            assert(server.store.Add(ClientRecord{inv.clientId,inv.clientSecret,name,1,false,ClientRole::User}));
            assert(!server.store.IsActiveAdmin(inv.clientId));
            return tun;
        };
        const int firstTun = setup(a, "outer", key, outer), lastTun = setup(b, "inner", innerKey, inner);
        constexpr uint32_t ingress = 0x7f250002; // 127.37.0.2, dedicated egress of the target relay
        std::atomic<bool> run{true};
        std::thread broker;
        if (pinned)
        {
            sqlite3 *db = nullptr;
            assert(sqlite3_open((b.directory + "/clients.sqlite3").c_str(), &db) == SQLITE_OK);
            const auto query = "UPDATE clients SET ingress=" + std::to_string(ingress) +
                               ",route_secret=secret,secret=randomblob(32)";
            assert(sqlite3_exec(db, query.c_str(), nullptr, nullptr, nullptr) == SQLITE_OK);
            assert(sqlite3_close(db) == SQLITE_OK);
            ClientRecord row;
            assert(b.store.Get(inner.clientId, row) && row.Allows(ingress) && !row.Allows(INADDR_LOOPBACK));
            const int listener = socket(AF_UNIX, SOCK_STREAM, 0);
            sockaddr_un addr{};
            addr.sun_family = AF_UNIX;
            const auto path = b.directory + "/slots.sock";
            assert(path.size() < sizeof(addr.sun_path));
            std::memcpy(addr.sun_path, path.c_str(), path.size() + 1);
            assert(listener >= 0 && !bind(listener, reinterpret_cast<sockaddr *>(&addr), sizeof(addr)));
            assert(!listen(listener, 4));
            broker = std::thread([listener, &run] {
                std::vector<int> clients;
                pollfd pending{listener, POLLIN, 0};
                while (run)
                {
                    if (poll(&pending, 1, 50) <= 0) continue;
                    int client = accept(listener, nullptr, nullptr);
                    const std::string expected = "miga 127.37.0.2\n";
                    std::string line(expected.size(), ' ');
                    assert(recv(client, line.data(), line.size(), MSG_WAITALL) == ssize_t(line.size()));
                    assert(line == expected && send(client, "1", 1, MSG_NOSIGNAL) == 1);
                    clients.push_back(client);
                }
                assert(!clients.empty());
                for (int client : clients) close(client);
                close(listener);
            });
        }
        if (outer3) a.Start3();
        if (inner3) b.Start3();

        std::thread one([&]{ a.Run(run); }), two([&]{ b.Run(run); });
        auto local = [&] { const int fd = BindPort(0, 256*1024, a.listenAddress); assert(fd>=0); return fd; };
        auto egress = [&] { return pinned ? BindPort(0, 256 * 1024, htonl(ingress)) : local(); };
        const int fd = local(), natControl = egress(), natData = egress(), reserved = local();
        assert(natControl >= 0 && natData >= 0);
        if (pinned)
        {
            ProtocolV2Session denied(inner, b.listenAddress, reserved);
            assert(denied.Start(0xc0a80102));
            std::this_thread::sleep_for(500ms);
            assert(!denied.Snapshot());
            denied.Stop();
        }
        ProtocolV2Session entry(outer, a.listenAddress, fd);
        const Key device{1};
        v3::Client first3(outer, device, v3::ChannelPurpose("vpn-transit", &inner)), last3(inner, device);
        const auto day = uint64_t(std::time(nullptr)) / 86400;
        auto start3 = [](v3::Client &client, auto exchange) {
            assert(client.Start(0xc0a80102,v3::Administration,Clock::now()));
            const auto until = Clock::now() + 12s;
            while (!client.Ready(Clock::now()) && Clock::now()<until) {
                const auto request = client.Poll(Clock::now());
                Bytes reply = exchange(request), plain;
                if (!reply.empty()) client.Receive(reply.data(),reply.size(),Clock::now(),plain);
                if (client.Phase()==v3::Client::State::Failed) break;
            }
            if (!client.Ready(Clock::now())) std::cerr << "3.0 phase=" << int(client.Phase()) << " reason=" << client.Error() << std::endl;
            assert(client.Ready(Clock::now()));
        };
        sockaddr_in peer{};
        peer.sin_family = AF_INET;
        peer.sin_addr.s_addr = a.listenAddress;
        peer.sin_port = htons(first3.EntryPort(day));
        const auto expected = force20 ? ControlVersion::V20 : ControlVersion::V21;
        auto negotiate = [=](ProtocolV2Session &session, bool expect3) {
            if (force20) session.LimitToV20();
            auto upgraded = std::make_shared<std::atomic<bool>>(false);
            session.SetTransportOffer(v3::Revision, [upgraded](uint32_t){ upgraded->store(true); });
            assert(session.Start(0xc0a80102));
            const auto until = Clock::now() + 12s;
            while (!upgraded->load() && !session.Snapshot() && Clock::now()<until)
                std::this_thread::sleep_for(10ms);
            assert(upgraded->load()==expect3);
            auto state = session.Snapshot();
            if (expect3) {
                assert(!state);
                session.Stop();
            } else assert(state && state->version==expected);
            return state;
        };
        const auto state = negotiate(entry,outer3);
        if (outer3) start3(first3,[&](const Bytes &request) {
            if (!request.empty()) assert(Send(fd,peer,request));
            pollfd p{fd,POLLIN,0};
            if (poll(&p,1,50)!=1) return Bytes{};
            Bytes reply(4096);
            auto n=recv(fd,reply.data(),reply.size(),0);
            assert(n>0);
            reply.resize(size_t(n));
            return reply;
        });
        if (outer3)
        {
            const int directFd = local();
            ProtocolV2Session bootstrap(outer, a.listenAddress, directFd, ProtocolV2Session::LoginMode::Challenge);
            assert(!negotiate(bootstrap, true)); // The user invitation already has its only slot occupied.
            v3::Client direct(outer, device);
            const auto directExchange = [&](const Bytes &request) {
                if (!request.empty()) assert(Send(directFd, peer, request));
                pollfd ready{directFd, POLLIN, 0};
                if (poll(&ready, 1, 50) != 1) return Bytes{};
                Bytes reply(4096);
                const auto count = recv(directFd, reply.data(), reply.size(), 0);
                assert(count > 0);
                reply.resize(size_t(count));
                return reply;
            };
            start3(direct, directExchange);
            const auto respond = [&](v3::Type type, v3::Client::Event expected) {
                assert(direct.Request(type, Id{2}, {}, Clock::now()));
                const auto reply = directExchange(direct.Poll(Clock::now()));
                Bytes plain;
                assert(direct.Receive(reply.data(), reply.size(), Clock::now(), plain) == expected);
            };
            respond(v3::Type::Probe, v3::Client::Event::Alive);
            respond(v3::Type::Close, v3::Client::Event::Closed);
            close(directFd);
        }
        assert(outer3 || state);
        const auto source = outer3 ? first3.Current(Clock::now())->addresses.at(0xc0a80102)
                                   : state->addresses.at(0xc0a80102);
        if (!outer3) peer.sin_port = htons(state->port);
        std::mutex outerLock;
        auto sendOuter = [&](const Bytes &plain) {
            Bytes wire;
            std::lock_guard<std::mutex> guard(outerLock);
            return (outer3 ? first3.Encode(plain.data(),plain.size(),Clock::now(),wire)
                           : EncryptData(state->keys.dataC2S,state->keys.prefixC2S,plain.data(),plain.size(),wire)) &&
                Send(fd,peer,wire);
        };
        auto path = std::make_shared<mirror::Path>(source,target,controlPort,dataPort,sendOuter);
        std::thread network([&] {
            pollfd fds[] = {{fd,POLLIN,0},{firstTun,POLLIN,0},{natControl,POLLIN,0},{natData,POLLIN,0}};
            while (run) {
                if (poll(fds,4,20)<=0) continue;
                for (int i=0;i<4;++i) {
                    if (!(fds[i].revents & POLLIN)) continue;
                    sockaddr_in endpoint{};
                    socklen_t len=sizeof(endpoint);
                    Bytes packet(65536);
                    const auto n=recvfrom(fds[i].fd,packet.data(),packet.size(),0,
                                          reinterpret_cast<sockaddr*>(&endpoint),&len);
                    assert(n>0);
                    packet.resize(size_t(n));
                    if (i==0) {
                        Bytes plain;
                        std::lock_guard<std::mutex> guard(outerLock);
                        if (outer3 ? first3.Receive(packet.data(),packet.size(),Clock::now(),plain)==v3::Client::Event::Data
                                   : DecryptData(state->keys.dataS2C,state->keys.prefixS2C,packet.data(),packet.size(),plain))
                            path->Accept(plain.data(),plain.size());
                    } else if (i==1) {
                        assert(n>=28 && Get32(packet.data()+16)==target && Get32(packet.data()+12)==source);
                        endpoint = peer;
                        endpoint.sin_port=htons(Get16(packet.data()+22));
                        assert(Send(Get16(packet.data()+20)==controlPort ? natControl : natData,
                                    endpoint,Bytes(packet.begin()+28,packet.end())));
                    } else {
                        Bytes back(packet.size()+28);
                        mirror::Datagram(back.data(),back.size(),target,ntohs(endpoint.sin_port),
                                         source,i==2 ? controlPort : dataPort);
                        std::copy(packet.begin(),packet.end(),back.begin()+28);
                        assert(write(firstTun,back.data(),back.size())==ssize_t(back.size()));
                    }
                }
            }
        });
        assert(path->Ready());
        ProtocolV2Session client(inner,htonl(target),reserved,ProtocolV2Session::LoginMode::Challenge,
                                 false,0,1000,0,150,0,path);
        const auto entryPort = last3.EntryPort(day);
        const auto active = negotiate(client,inner3);
        if (inner3) start3(last3,[&](const Bytes &request) {
            if (!request.empty()) assert(path->Transmit(true,entryPort,request));
            Bytes reply(4096);
            uint16_t port=0;
            int count=path->Receive(true,reply.data(),reply.size(),port,50);
            if (!count || port!=entryPort) return Bytes{};
            reply.resize(size_t(count));
            return reply;
        });
        assert(inner3 || (active && active->version==expected));
        const auto innerSource = inner3 ? last3.Current(Clock::now())->addresses.at(0xc0a80102)
                                        : active->addresses.at(0xc0a80102);
        const auto dataTarget = inner3 ? entryPort : active->port;
        auto roundTrip = [&](uint8_t marker) {
            Bytes packet(1280,marker),wire;
            mirror::Datagram(packet.data(),packet.size(),innerSource,3456,0x08080404,4567);
            assert(inner3 ? last3.Encode(packet.data(),packet.size(),Clock::now(),wire)
                          : EncryptData(active->keys.dataC2S,active->keys.prefixC2S,packet.data(),packet.size(),wire));
            assert(path->Transmit(true,dataTarget,wire));
            pollfd arrived{lastTun,POLLIN,0};
            assert(poll(&arrived,1,2000)==1);
            Bytes received(2048);
            auto n=read(lastTun,received.data(),received.size());
            assert(n==ssize_t(packet.size()) && std::equal(packet.begin(),packet.end(),received.begin()));
            mirror::Datagram(packet.data(),packet.size(),0x08080404,4567,innerSource,3456);
            assert(write(lastTun,packet.data(),packet.size())==ssize_t(packet.size()));
            uint16_t port=0;
            Bytes answer;
            for(int i=0;i<10 && answer!=packet;++i) {
                int count=path->Receive(true,received.data(),received.size(),port,250);
                if (count && port==dataTarget && inner3)
                    last3.Receive(received.data(),count,Clock::now(),answer);
                else if (count && port==dataTarget)
                    DecryptData(active->keys.dataS2C,active->keys.prefixS2C,received.data(),count,answer);
            }
            assert(answer==packet);
        };
        const auto begin = Clock::now();
        for (int i=0; i<32; ++i) roundTrip(uint8_t(i+1));
        const auto elapsed = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now()-begin).count();
        client.Stop();
        path->Close();
        assert(!path->Transmit(true,dataTarget,Bytes{1}));
        run=false;
        network.join(); one.join(); two.join();
        if (broker.joinable()) broker.join();
        entry.Stop();
        for (int sock : {fd,natControl,natData,reserved,firstTun,lastTun}) close(sock);
        const char* v2 = force20 ? "2.0" : "2.1";
        std::cout << "PASS " << (outer3 ? "3.0" : v2) << "/" << (inner3 ? "3.0" : v2)
                  << (force20 ? " strict" : " Auto") << " fresh session and 32 x 1280-byte roundtrip via virtual NAT in "
                  << elapsed << " ms" << std::endl;
    }

    static void CheckDeviceSeatVersions(const std::filesystem::path &fixture, const Invitation &invitation,
                                        const Key &privateKey, bool force20)
    {
        using namespace std::chrono_literals;
        const auto directory = fixture / (force20 ? "device-20" : "device-21");
        assert(std::filesystem::create_directory(directory));
        V2Server server;
        auto &s = *server.impl_;
        const int tun = PrepareServer(s, directory.c_str(), privateKey, invitation);
        assert(s.store.Add(ClientRecord{invitation.clientId, invitation.clientSecret, "device-seat", 1, false, ClientRole::User}));
        s.Start3();
        std::atomic<bool> running{true};
        std::thread worker([&] { s.Run(running); });
        const Key seed{9};
        constexpr uint32_t local = 0xc0a80102;
        const Id own{}, transit{1};
        const auto socket = [&] {
            const int fd = BindPort(0, 256 * 1024, s.listenAddress);
            assert(fd >= 0);
            return fd;
        };
        const auto firstFd = socket(), secondFd = socket(), legacyFd = socket(), v3Fd = socket(), replacementFd = socket();
        const auto start2 = [&](ProtocolV2Session &client, const Id &purpose, const Key &installation) {
            if (installation != Key{}) client.SetDeviceSeat(installation, purpose);
            if (force20) client.LimitToV20();
            assert(client.Start(local));
            const auto until = Clock::now() + (force20 && installation == Key{} ? 1200ms : 12000ms);
            while (Clock::now() < until && !client.Snapshot() && !client.LastRefusal().present)
                std::this_thread::sleep_for(10ms);
            return client.Snapshot();
        };
        ProtocolV2Session first(invitation, s.listenAddress, firstFd), second(invitation, s.listenAddress, secondFd);
        const auto original = start2(first, own, seed);
        assert(original && original->version == (force20 ? ControlVersion::V20 : ControlVersion::V21));
        std::this_thread::sleep_for(1s);
        const auto sibling = start2(second, transit, seed);
        assert(sibling);
        const auto probe2 = [&](int fd, const SessionSnapshot &state) {
            sockaddr_in target{};
            target.sin_family = AF_INET;
            target.sin_addr.s_addr = s.listenAddress;
            target.sin_port = htons(state.port);
            Id sent{}, observed{};
            Random(sent.data(), sent.size());
            Bytes wire, plain;
            assert(EncryptDataProbe(state.keys.dataC2S, state.keys.prefixC2S, sent, false, wire) && Send(fd, target, wire));
            pollfd pending{fd, POLLIN, 0};
            assert(poll(&pending, 1, 1000) == 1);
            wire.resize(4096);
            const auto len = recv(fd, wire.data(), wire.size(), 0);
            assert(len > 0 && DecryptData(state.keys.dataS2C, state.keys.prefixS2C, wire.data(), size_t(len), plain) &&
                   ReadDataProbe(state.keys.dataS2C, plain, true, observed) && observed == sent);
        };
        probe2(firstFd, *original);
        probe2(secondFd, *sibling);
        ProtocolV2Session other(invitation, s.listenAddress, legacyFd);
        assert(!start2(other, own, Key{13}) && other.LastRefusal().present);
        other.Stop();
        ProtocolV2Session legacy(invitation, s.listenAddress, legacyFd);
        assert(!start2(legacy, own, {})); // Released clients retain per-session accounting.
        if (!force20) assert(legacy.LastRefusal().present);
        legacy.Stop();

        v3::Client upgraded(invitation, seed, own);
        assert(upgraded.Start(local, 0, Clock::now()));
        sockaddr_in peer{};
        peer.sin_family = AF_INET;
        peer.sin_addr.s_addr = s.listenAddress;
        peer.sin_port = htons(upgraded.EntryPort(uint64_t(std::time(nullptr)) / 86400));
        const auto exchange = [&](const Bytes &request) {
            if (!request.empty()) assert(Send(v3Fd, peer, request));
            pollfd pending{v3Fd, POLLIN, 0};
            if (poll(&pending, 1, 30) != 1) return Bytes{};
            Bytes reply(4096);
            const auto count = recv(v3Fd, reply.data(), reply.size(), 0);
            assert(count > 0);
            reply.resize(size_t(count));
            return reply;
        };
        const auto until = Clock::now() + 12s;
        while (Clock::now() < until && !upgraded.Ready(Clock::now()))
        {
            auto reply = exchange(upgraded.Poll(Clock::now()));
            Bytes plain;
            if (!reply.empty()) upgraded.Receive(reply.data(), reply.size(), Clock::now(), plain);
        }
        const auto address = original->addresses.at(local);
        assert(upgraded.Ready(Clock::now()) && upgraded.Current(Clock::now())->addresses.at(local) == address);
        first.Stop(); // Late Close for the retired 2.x path must leave 3.0 and the other purpose working.
        assert(upgraded.Request(v3::Type::Probe, Id{1}, {}, Clock::now()));
        auto response = exchange(upgraded.Poll(Clock::now()));
        Bytes plain;
        assert(upgraded.Receive(response.data(), response.size(), Clock::now(), plain) == v3::Client::Event::Alive);
        probe2(secondFd, *sibling);

        std::this_thread::sleep_for(1s);
        ProtocolV2Session replacement(invitation, s.listenAddress, replacementFd);
        const auto restored = start2(replacement, own, seed);
        assert(restored && restored->addresses.at(local) == address);
        assert(upgraded.Request(v3::Type::Close, Id{2}, {}, Clock::now()));
        assert(exchange(upgraded.Poll(Clock::now())).empty());
        probe2(replacementFd, *restored);
        probe2(secondFd, *sibling);
        replacement.Stop();
        second.Stop();
        running = false;
        worker.join();
        assert(s.occupiedSlots == 0 && s.deviceSeats.empty());
        for (int fd : {firstFd, secondFd, legacyFd, v3Fd, replacementFd, tun}) close(fd);
        std::cout << "PASS " << (force20 ? "2.0" : "2.1")
                  << " device seat, legacy refusal, isolated sibling and replacement through 3.0" << std::endl;
    }

    static void CheckNegotiation()
    {
        assert(Initialize());
        std::filesystem::create_directories("Build/.work");
        char directory[] = "Build/.work/miga-negotiation-XXXXXX";
        assert(mkdtemp(directory));
        const auto fixture = std::filesystem::absolute(directory);
        for (const auto *name : {"iptables", "conntrack"})
        {
            const auto script = fixture / name;
            std::ofstream(script) << "#!/bin/sh\nexit 0\n";
            assert(chmod(script.c_str(), 0700) == 0);
        }
        const char *priorPath = std::getenv("PATH");
        const std::string originalPath = priorPath ? priorPath : "";
        assert(setenv("PATH", (fixture.string() + ":" + originalPath).c_str(), 1) == 0);
        Invitation issued;
        issued.host = "127.0.0.1";
        issued.portStart = 26100;
        issued.portEnd = 26163;
        issued.clientId = Id{8};
        Key privateKey{};
        assert(NoiseHandshake::GenerateKeypair(privateKey, issued.serverKey));
        Random(issued.serverSecret.data(), issued.serverSecret.size());
        Random(issued.clientSecret.data(), issued.clientSecret.size());
        for (bool force20 : {false, true})
            CheckDeviceSeatVersions(fixture, issued, privateKey, force20);
        for (bool outer3 : {false,true})
            for (bool inner3 : {false,true})
                CheckMirrorSession(fixture, issued, privateKey, outer3, inner3);
        CheckMirrorSession(fixture, issued, privateKey, false, false, true);
        for (bool inner3 : {false, true})
            CheckMirrorSession(fixture, issued, privateKey, false, inner3, false, true);
        std::cout << "Pinned ingress checks passed for MIGA 2.1 and 3.0" << std::endl;
        Id mutationId{};
        {
            V2Server server;
            auto &impl = *server.impl_;
            const auto tun = PrepareServer(impl, directory, privateKey, issued);
            ClientRecord record{issued.clientId, issued.clientSecret, "Negotiation fixture", 1, false,
                                ClientRole::Admin};
            assert(impl.store.Add(record));
            for (uint8_t index = 1; index <= 7; ++index)
            {
                ClientRecord row;
                row.id = Id{index == 3 ? uint8_t{4} : index};
                if (index == 4)
                {
                    row.id.back() = 1;
                    row.name.assign(256, char(1));
                }
                else
                    row.name.assign(240, 'x');
                assert(impl.store.Add(row));
            }

            impl.ipv6 = true;
            Invitation old;
            assert(ParseInvitation(FormatInvitation(issued), old) && !old.controlVersion);

            const int data = BindPort(0, 256 * 1024, impl.listenAddress);
            assert(data >= 0);
            ProtocolV2Session client(old, impl.listenAddress, data, ProtocolV2Session::LoginMode::LegacyUtc);
            client.SetTransportOffer(v3::Revision, [](uint32_t) { assert(false); });
            std::atomic<bool> running{true};
            std::thread worker([&] { impl.Run(running); });
            const auto active = Connect(client);
            assert(active && active->admin && active->dataProbeSupported && active->ipv6Supported && active->wireGeneration == 1);
            mutationId = CheckAdmin(client, data, tun, record.id, [&] {
                running.store(false);
                worker.join();
                impl.PollSessionAdmin(Clock::now() + SessionAdminRetention + std::chrono::seconds(1));
                running.store(true);
                worker = std::thread([&] { impl.Run(running); });
            });
            running.store(false);
            worker.join();
            if (!active || !active->upgraded || active->version != ControlVersion::V21) {
                std::cerr << "Negotiation status=" << client.Status() << " replies=" << impl.firstReplies.size()
                          << " sessions=" << impl.sessions.size() << " released=" << impl.quarantine.size() << std::endl;
            }
            assert(active && active->upgraded && active->version == ControlVersion::V21);
            assert(impl.sessions.size() == 1 && impl.sessions.begin()->second->version == ControlVersion::V21);
            assert(!impl.quarantine.empty());
            client.Stop();
            close(data);
            close(tun);
        }
        {
            V2Server upgrade;
            auto &impl = *upgrade.impl_;
            const auto tun = PrepareServer(impl, directory, privateKey, issued);
            // Reuse one identity, including a rollback. Strict 3.0 must never publish a 2.x session.
            for (bool enabled : {false, true, false, true})
            {
                if (enabled) impl.Start3();
                else impl.enable3 = false;
                const auto data = BindPort(0, 256 * 1024, impl.listenAddress);
                assert(data >= 0);
                ProtocolV2Session client(issued, impl.listenAddress, data);
                std::promise<bool> outcome;
                auto result = outcome.get_future();
                client.SetTransportOffer(v3::Revision,
                    [&](uint32_t) { outcome.set_value(true); },
                    [&] { outcome.set_value(false); });
                std::atomic<bool> running{true};
                std::thread worker([&] { impl.Run(running); });
                assert(client.Start(0xc0a80102));
                assert(result.wait_for(std::chrono::seconds(12)) == std::future_status::ready);
                assert(result.get() == enabled && !client.Snapshot());
                client.Stop();
                running.store(false);
                worker.join();
                assert(impl.sessions.empty());
                close(data);
            }
            std::cout << "Strict 3.0: rejected, transferred, rejected, transferred without v2 data" << std::endl;
            for (bool versioned : {false, true})
            {
                Invitation profile = issued;
                if (versioned) profile.controlVersion = ControlVersion::V21;
                const auto data = BindPort(0, 256 * 1024, impl.listenAddress);
                assert(data >= 0);
                ProtocolV2Session client(profile, impl.listenAddress, data);
                std::promise<uint32_t> transferred;
                auto result = transferred.get_future();
                client.SetTransportOffer(v3::Revision, [&](uint32_t ip) { transferred.set_value(ip); });
                std::atomic<bool> running{true};
                std::thread worker([&] { impl.Run(running); });
                assert(client.Start(0xc0a80102));
                assert(result.wait_for(std::chrono::seconds(12)) == std::future_status::ready);
                assert(result.get() == 0xc0a80102 && !client.Snapshot());
                client.Stop();
                running.store(false);
                worker.join();
                assert(impl.sessions.empty());
                close(data);
            }
            close(tun);
        }
        {
            V2Server server;
            auto &impl = *server.impl_;
            // Keep the claim fixture's quarantined addresses out of the single-slot negotiation fixture.
            const auto claimDirectory = fixture / "claim";
            std::filesystem::create_directory(claimDirectory);
            const auto tun = PrepareServer(impl, claimDirectory.c_str(), privateKey, issued);
            impl.maxSessions = 2;
            const Json once{{"scope", "client"}, {"operation", "add"}, {"role", "admin"}, {"limit", 2},
                            {"name", "Claim"}, {"one_time", true}, {"request_id", std::string(32, 'd')}};
            const auto response = impl.AdminCommand(once, geteuid());
            Invitation pending;
            assert(ParseInvitation(response.at("versioned_invitation"), pending) &&
                   pending.controlVersion == ControlVersion::V21 &&
                   std::equal(pending.clientId.begin(), pending.clientId.begin() + 6, "MIGA16"));
            assert(!impl.store.IsActiveAdmin(pending.clientId) && impl.AdminCommand(once, geteuid()) == response);
            const int data = BindPort(0, 256 * 1024, impl.listenAddress);
            const int other = BindPort(0, 256 * 1024, impl.listenAddress);
            assert(data >= 0 && other >= 0);
            ProtocolV2Session client(pending, impl.listenAddress, data);
            ProtocolV2Session competitor(pending, impl.listenAddress, other);
            std::atomic<bool> running{true};
            std::thread worker([&] { impl.Run(running); });
            const auto active = Connect(client);
            assert(active && active->admin && Connect(competitor));
            const Json caps{{"operation", "capabilities"}};
            assert(CallAdmin(client, data, Id{1}, caps, AdminTestRouteBudget()).at("error") == "permission_denied");
            const Json claim{{"scope", "client"}, {"operation", "claim"}, {"id", std::string(32, 'a')},
                             {"secret", std::string(64, 'b')}};
            assert(CallAdmin(client, data, Id{2}, claim, AdminTestRouteBudget()).at("claimed") == true);
            running = false;
            worker.join();
            assert(impl.sessions.empty());
            client.Stop();
            competitor.Stop();
            close(data);
            close(other);
            assert(impl.AdminCommand(once, geteuid()).at("error") == "client_revoked");
            auto device = pending;
            device.clientId.fill(0xaa);
            device.clientSecret.fill(0xbb);
            assert(!impl.store.ClaimInvitation(pending.clientId, Id{197}, AccessSecret{123}));
            assert(!impl.store.IsActiveAdmin(pending.clientId) && impl.store.IsActiveAdmin(device.clientId));
            const int bound = BindPort(0, 256 * 1024, impl.listenAddress);
            ProtocolV2Session authorized(device, impl.listenAddress, bound);
            running = true;
            worker = std::thread([&] { impl.Run(running); });
            assert(Connect(authorized));
            assert(CallAdmin(authorized, bound, Id{3}, caps, AdminTestRouteBudget()).at("admin_claim") == true);
            running = false;
            worker.join();
            authorized.Stop();
            close(bound);
            close(tun);
            std::cout << "2.1 one-time admin claim, competing session shutdown and bound login passed" << std::endl;
        }
        {
            V2Server server;
            auto &impl = *server.impl_;
            auto user = issued;
            user.controlVersion = ControlVersion::V21;
            user.clientId = Id{196};
            Random(user.clientSecret.data(), user.clientSecret.size());
            const auto expiryDirectory = fixture / "expiry";
            std::filesystem::create_directory(expiryDirectory);
            const auto tun = PrepareServer(impl, expiryDirectory.c_str(), privateKey, user);
            assert(impl.store.Add(ClientRecord{user.clientId, user.clientSecret, "VPN user", 1, false, ClientRole::User}));
            const auto data = BindPort(0, 256 * 1024, impl.listenAddress);
            assert(data >= 0);
            const std::string token(64, 'a'), receiptId(32, 'b');
            const Json prepare{{"scope", "lifecycle"}, {"operation", "prepare"}, {"token", token}};
            const Json commit{{"scope", "lifecycle"}, {"operation", "commit"}, {"token", token}, {"id", receiptId}};
            const Json receipt{{"id", receiptId}, {"key", std::string(64, 'c')}, {"port", 19000}};
            const Json update{{"scope", "vpn"}, {"operation", "update"}, {"id", receiptId},
                              {"channel", "stable"}, {"sha256", token}, {"site_only", true}};
            const Json poll{{"scope", "vpn"}, {"operation", "update_status"}, {"id", receiptId}};
            unsigned updates = 0;
            impl.updateCapture = [&](const std::vector<std::string> &argv, std::string &output) {
                const bool submit = ++updates == 1;
                std::vector<std::string> expected{"/usr/bin/python3", "-I", "-B", "/usr/local/libexec/miga-vpn-update.py",
                    submit ? "update" : "update_status", "c3" + std::string(30, '0'), receiptId};
                if (submit) expected.insert(expected.end(), {"stable", token, "site"});
                assert(argv == expected);
                output = Json{{"state", submit ? "accepted" : "running"}}.dump();
                return true;
            };
            unsigned invocations = 0;
            impl.receiptCapture = [&](const std::vector<std::string> &argv, std::string &output) {
                const bool committing = ++invocations == 2;
                std::vector<std::string> expected{"/usr/bin/python3", "-I", "-B", "/usr/local/libexec/miga-lifecycle.py",
                    committing ? "commit-receipt" : "prepare-receipt", token, "c3" + std::string(30, '0')};
                if (committing) expected.push_back(receiptId);
                assert(argv == expected);
                if (invocations == 3)
                {
                    output = Json{{"error", "sensitive_message"}, {"key", token}}.dump();
                    return false;
                }
                output = committing ? Json{{"accepted", true}}.dump() : receipt.dump();
                return true;
            };
            assert(impl.AdminCommand(prepare, geteuid()).at("error") == "permission_denied");
            assert(impl.AdminCommand(commit, geteuid()).at("error") == "permission_denied");
            ProtocolV2Session deniedClient(user, impl.listenAddress, data);
            auto administrator = user;
            administrator.clientId = Id{195};
            Random(administrator.clientSecret.data(), administrator.clientSecret.size());
            assert(impl.store.Add(ClientRecord{administrator.clientId, administrator.clientSecret, "Owner", 1,
                                              false, ClientRole::Admin}));
            ProtocolV2Session client(administrator, impl.listenAddress, data);
            std::atomic<bool> running{true};
            std::thread worker([&] { impl.Run(running); });
            const auto active = Connect(deniedClient);
            assert(active && active->admin && active->version == ControlVersion::V21);
            const Json capabilities{{"operation", "capabilities"}};
            const auto call = [&](uint8_t id, const Json &command) {
                return CallAdmin(client, data, Id{id}, command, AdminTestRouteBudget());
            };
            const std::vector<Json> denied{
                update, poll, prepare, commit, capabilities, {{"scope", "server"}, {"operation", "pause"}},
                {{"scope", "server"}, {"operation", "start"}}, {{"scope", "server"}, {"operation", "restart"}},
                {{"scope", "site"}, {"operation", "status"}}, {{"scope", "site"}, {"operation", "open"}},
                {{"scope", "lifecycle"}, {"operation", "preview"}},
                {{"scope", "session"}, {"operation", "list"}},
                {{"operation", "add"}, {"name", "forbidden"}, {"limit", 1}, {"role", "admin"}, {"expires_at", 0}}};
            uint8_t request = 170;
            for (const auto &command : denied)
                assert(CallAdmin(deniedClient, data, Id{request++}, command, AdminTestRouteBudget()).at("error") ==
                       "permission_denied");
            deniedClient.Stop();
            running = false;
            worker.join();
            assert(!impl.vpnPaused && invocations == 0);
            assert(!impl.store.Update(user.clientId, {}, {}, ClientRole::Admin));
            impl.maxSessions = 2;
            running = true;
            worker = std::thread([&] { impl.Run(running); });
            assert(Connect(client));
            assert(call(request++, capabilities).contains("removal_receipt"));
            assert(call(request++, Json{{"operation", "add"}, {"role", "admin"}, {"name", "No claim"}, {"limit", 1}})
                   .at("error") == "admin_claim_required");
            auto invalid = prepare;
            invalid["token"] = std::string(64, 'A');
            assert(call(request++, invalid).at("error") == "invalid_request");
            invalid = commit;
            invalid["id"] = "bad";
            assert(call(request++, invalid).at("error") == "invalid_request");
            invalid = prepare;
            invalid["actor"] = receiptId;
            assert(call(request++, invalid).at("error") == "invalid_request");
            invalid = update;
            invalid["channel"] = "other";
            assert(call(request++, invalid).at("error") == "invalid_request");
            invalid = update;
            invalid["url"] = "forbidden";
            assert(call(request++, invalid).at("error") == "invalid_request");
            const auto updateId = request++;
            assert(call(updateId, update).at("state") == "accepted");
            assert(call(updateId, update).at("state") == "accepted");
            assert(call(request++, poll).at("state") == "running");
            const auto prepareId = request++;
            assert(call(prepareId, prepare) == receipt && call(prepareId, prepare) == receipt);
            assert(call(prepareId, commit).at("error") == "request_conflict");
            const auto commitId = request++;
            assert(call(commitId, commit).at("accepted") == true && call(commitId, commit).at("accepted") == true);
            const auto error = call(request++, prepare);
            assert(error.size() == 1 && error.at("error") == "receipt_unavailable");
            running = false;
            worker.join();
            assert(invocations == 3 && updates == 2);
            std::cout << "2.1 lifecycle mock: strict fields, actor binding, replay, conflict, filtered errors passed" << std::endl;
            const auto expires = std::time(nullptr) + 4;
            assert(impl.store.Update(administrator.clientId, {}, {}, {}, {}, expires));
            running = true;
            worker = std::thread([&] { impl.Run(running); });
            assert(call(request, capabilities).at("vpn_control") == true);
            running = false;
            worker.join();
            auto &session = *std::find_if(impl.sessions.begin(), impl.sessions.end(), [&](const auto &item) {
                return item.second->client == administrator.clientId;
            })->second;
            // Leave the authenticated socket intact until the real clock crosses the deadline.
            std::this_thread::sleep_until(std::chrono::system_clock::from_time_t(expires + 1));
            const Id previousRequest{request};
            assert(impl.SessionAdminCommand(session, *session.active, capabilities, {}, MaxAdminPayload,
                                            &previousRequest).at("error") == "permission_denied");
            const Id expiredPrepare{prepareId};
            assert(impl.SessionAdminCommand(session, *session.active, prepare, {}, MaxAdminPayload,
                                            &expiredPrepare).at("error") == "permission_denied");
            assert(invocations == 3 && updates == 2);
            impl.Maintain();
            assert(!impl.store.IsActiveAdmin(administrator.clientId) && std::none_of(impl.sessions.begin(), impl.sessions.end(), [&](const auto &item) { return item.second->client == administrator.clientId; }));
            client.Stop();
            close(data);
            close(tun);
            std::cout << "2.1 VPN-only denial, expiry on active socket and session removal passed" << std::endl;
        }
        {
            for (auto pending : {Pending::Probe, Pending::Renewal, Pending::Admin})
                CheckClosePriority(directory, privateKey, issued, pending);
            V2Server restarted;
            auto &impl = *restarted.impl_;
            const auto tun = PrepareServer(impl, directory, privateKey, issued);
            assert(impl.adminResults.empty());
            issued.controlVersion = ControlVersion::V21;
            const auto data = BindPort(0, 256 * 1024, impl.listenAddress);
            assert(data >= 0);
            ProtocolV2Session client(issued, impl.listenAddress, data);
            std::atomic<bool> running{true};
            std::thread worker([&] { impl.Run(running); });
            const auto active = Connect(client);
            assert(active && active->admin && !active->ipv6Supported && active->wireGeneration == 1);
            CheckReadConflicts(client, data, mutationId);
            const std::array freshReads{std::make_pair(Id{100}, Json{{"operation", "capabilities"}}),
                                        std::make_pair(Id{101}, Json{{"operation", "list"}})};
            assert(CallAdmin(client, data, freshReads[0].first, freshReads[0].second,
                             AdminTestRouteBudget()).value("client_roles", false));
            assert(CallAdmin(client, data, freshReads[1].first, freshReads[1].second,
                             AdminTestRouteBudget()).contains("clients"));
            running.store(false);
            worker.join();
            sqlite3 *fault = nullptr;
            assert(sqlite3_open((std::string(directory) + "/clients.sqlite3").c_str(), &fault) == SQLITE_OK);
            assert(sqlite3_exec(fault, "DROP TABLE session_admin_mutations", nullptr, nullptr, nullptr) == SQLITE_OK);
            assert(sqlite3_close(fault) == SQLITE_OK);
            running.store(true);
            worker = std::thread([&] { impl.Run(running); });
            for (const auto &[request, command] : freshReads)
            {
                const auto result = CallAdmin(client, data, request, command, AdminTestRouteBudget());
                assert(result.size() == 1 && result.value("error", "") == "database_unavailable");
            }
            running.store(false);
            worker.join();
            client.Stop();
            close(data);
            close(tun);
        }
        assert(priorPath ? setenv("PATH", originalPath.c_str(), 1) == 0 : unsetenv("PATH") == 0);
        std::filesystem::remove_all(fixture);
        std::cout << "Linux negotiation and protected invitation administration passed" << std::endl;
    }
};
}

#ifndef MIGA_SSH_FIXTURE
int main()
{
    miga::v2::V2ServerTests::CheckNegotiation();
}
#endif
