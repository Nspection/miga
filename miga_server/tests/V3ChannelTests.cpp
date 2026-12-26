#include "../src/V2ServerInternal.h"
#include "../../miga_client/include/ProtocolV3Session.h"
#include <cassert>
#include <filesystem>

namespace miga::v2
{
struct V2ServerTests
{
    template<class T> static void Add(Bytes &data, const T &t) { data.insert(data.end(), t.begin(), t.end()); }
    static sockaddr_in Bound(int fd)
    {
        sockaddr_in address{};
        socklen_t size = sizeof(address);
        assert(!getsockname(fd, reinterpret_cast<sockaddr *>(&address), &size));
        return address;
    }

    static Bytes Read(int fd, int timeout = 1000)
    {
        pollfd descriptor{fd, POLLIN, 0};
        if (poll(&descriptor, 1, timeout) == 0) return {};
        Bytes result(65536);
        const auto n = recv(fd, result.data(), result.size(), 0);
        assert(n > 0);
        result.resize(size_t(n));
        return result;
    }

    static void DeviceSeats(const std::string &directory, bool transitFirst)
    {
        V2Server server;
        auto &s = *server.impl_;
        s.directory = directory;
        s.listenAddress = htonl(INADDR_LOOPBACK);
        s.maxSessions = 1;
        s.subnet = 0x0a400000;
        s.Start3();
        Random(s.shared.data(), s.shared.size());
        s.schedule = ScheduleKey(s.shared);
        assert(NoiseHandshake::GenerateKeypair(s.privateKey, s.publicKey));
        ClientRecord record;
        record.id[0] = 31;
        record.name = "device seats";
        record.maxConnections = 1;
        Random(record.secret.data(), record.secret.size());
        assert(s.store.Open(directory + (transitFirst ? "/transit-first.db" : "/direct-first.db")) && s.store.Add(record));
        Invitation invitation;
        invitation.serverKey = s.publicKey;
        invitation.serverSecret = s.shared;
        invitation.clientId = record.id;
        invitation.clientSecret = record.secret;
        const auto listener = BindPort(0, 256 * 1024, s.listenAddress);
        assert(listener >= 0);
        s.portStart = s.portEnd = ntohs(Bound(listener).sin_port);
        s.controls.emplace(s.portStart, listener);
        using State = v3::Client::State;
        constexpr uint32_t local = 0x0a000001;
        const Key seed{1}, otherSeed{2};
        const Id transit{1};
        const Id primary = transitFirst ? transit : Id{};
        const Id secondary = transitFirst ? Id{} : transit;
        const auto endpoint = [&](int fd) {
            return V2Server::Impl::Endpoint3{INADDR_LOOPBACK, ntohs(Bound(fd).sin_port), s.portStart};
        };
        const auto onlyAllocation = [&](int fd) {
            const auto [first, last] = s.AllocationsAt3(endpoint(fd));
            assert(first != last && std::next(first) == last);
            return first->first;
        };
        const auto open = [&] {
            const int fd = BindPort(0, 256 * 1024, s.listenAddress);
            assert(fd >= 0);
            return fd;
        };
        const auto send = [&](int fd, const Bytes &wire, bool reply = true) {
            const auto peer = Bound(fd);
            assert(!wire.empty() && Send(fd, Bound(listener), wire) && Read(listener) == wire);
            s.Dispatch3(listener, peer, wire.data(), wire.size());
            return reply ? Read(fd) : Bytes{};
        };
        const auto drive = [&](v3::Client &client, int fd, State until) {
            for (int step = 0; step < 20 && client.Phase() != until; ++step)
            {
                // Keep this lifecycle test independent of the existing token-bucket tests.
                s.clientBuckets.clear();
                s.ipBuckets.clear();
                s.globalBucket = {};
                const auto request = client.Poll(Clock::now());
                const auto wire = send(fd, request);
                Bytes plain;
                if (wire.empty())
                    std::cerr << "device-seat test phase " << int(client.Phase()) << ", expected " << int(until)
                              << ", request bytes " << request.size() << ", allocations " << s.allocations3.size()
                              << ", sessions " << s.sessions.size() << ", error " << client.Error() << '\n';
                assert(!wire.empty());
                client.Receive(wire.data(), wire.size(), Clock::now(), plain);
            }
            assert(client.Phase() == until);
        };
        const auto begin = [&](v3::Client &client, int fd, State until = State::Ready) {
            assert(client.Start(local, 0, Clock::now()));
            drive(client, fd, until);
        };
        auto first = std::make_unique<v3::Client>(invitation, seed, primary);
        auto firstFd = open();
        const auto secondFd = open();
        v3::Client second(invitation, seed, secondary);
        begin(*first, firstFd);
        begin(second, secondFd);
        assert(s.sessions.size() == 2 && s.allocations3.size() == 2);
        assert(s.occupiedSlots == 1 && s.slotsByClient.at(record.id) == 1 && !s.AcquireLease(0));

        const int rejectedFd = open();
        v3::Client other(invitation, otherSeed, primary);
        begin(other, rejectedFd, State::Failed);
        assert(other.Error() == "invitation_limit");
        v3::Client legacy(invitation);
        begin(legacy, rejectedFd, State::Failed);
        assert(legacy.Error() == "invitation_limit");
        close(rejectedFd);

        const auto sibling = second.Current(Clock::now())->path.session;
        // Exercise the real encrypted data path with a live control channel.
        // Drop the data replies only, then lose Close ACK and reconnect one seat.
        {
            using namespace std::chrono_literals;
            const auto start = Clock::now();
            Bytes wire, plain;
            const auto receive = [&](const Bytes &reply, auto now) {
                assert(!reply.empty());
                return first->Receive(reply.data(), reply.size(), now, plain);
            };
            assert(first->CheckDataPath(start, wire));
            assert(receive(send(firstFd, wire), start) == v3::Client::Event::Ignored && plain.empty());
            assert(first->DataPathEchoSupported() && first->LastDataPathReply() == Clock::time_point{});
            // A peer without discovery support must never trigger a reconnect.
            for (int i = 0; i < 6; ++i) {
                assert(second.CheckDataPath(start + i * 5s, wire));
                assert(wire.empty() == (i >= 3));
                assert(second.DataPathDiscoveryExpired(start + i * 5s) == (i >= 3));
                assert(second.LastDataPathReply() == Clock::time_point{});
                assert(!first->DataPathDiscoveryExpired(start + i * 5s));
            }
            assert(first->CheckDataPath(start + 44s, wire) && wire.empty());
            assert(first->CheckDataPath(start + 45s, wire) && !wire.empty());
            const auto late = send(firstFd, wire);
            assert(first->CheckDataPath(start + 50s, wire) && !wire.empty());
            assert(receive(send(firstFd, wire), start + 50s) == v3::Client::Event::Ignored && plain.empty());
            assert(first->LastDataPathReply() == start + 50s);
            auto app = v3::RouteEcho(first->Current(start)->addresses.at(local), Id{9});
            app[21] = 1; // ordinary outgoing UDP, not a reserved probe
            assert(first->Encode(app.data(), app.size(), start + 51s, wire));
            assert(first->CheckDataPath(start + 55s, wire) && wire.empty());
            for (int i = 0; i < 3; ++i) {
                const auto now = start + 56s + i * 5s;
                assert(first->CheckDataPath(now, wire) && !wire.empty());
                assert(!send(firstFd, wire).empty()); // discard actual data response
                if (!i) assert(receive(late, now) == v3::Client::Event::Ignored);
                assert(first->Request(v3::Type::Probe, Id{7}, {}, now));
                assert(receive(send(firstFd, first->Poll(now)), now) == v3::Client::Event::Alive);
                assert(first->LastDataPathReply() == start + 50s);
                assert(first->CheckDataPath(now + 4s, wire) && wire.empty());
            }
            assert(!first->CheckDataPath(start + 71s, wire) && wire.empty());
            assert(first->Request(v3::Type::Close, Id{8}, {}, start + 71s));
            assert(!send(firstFd, first->Poll(start + 71s)).empty());
            first->Poll(start + 76s);
            assert(first->Phase() == State::Closed && s.sessions.count(sibling));
            close(firstFd);
            firstFd = open();
            first = std::make_unique<v3::Client>(invitation, seed, primary);
            begin(*first, firstFd);
            assert(s.occupiedSlots == 1 && s.sessions.count(sibling));
            const auto replacement = Clock::now();
            assert(first->LastDataPathReply() == Clock::time_point{});
            assert(first->CheckDataPath(replacement, wire, true));
            assert(receive(send(firstFd, wire), replacement) == v3::Client::Event::Ignored);
            assert(first->DataPathEchoSupported() && first->LastDataPathReply() == Clock::time_point{});
            assert(first->CheckDataPath(replacement, wire, true) && !wire.empty());
            assert(receive(send(firstFd, wire), replacement + 1ms) == v3::Client::Event::Ignored);
            assert(first->LastDataPathReply() == replacement + 1ms);
            std::cout << "replacement: immediate IP verification, no acknowledgement from control or stale echo\n";
            std::cout << "route echo: live control, 3 dropped data replies, lost Close ACK, sibling preserved\n";
        }
        // A full Close releases the address. Live replacements below must preserve the new one.
        const auto address = first->Current(Clock::now())->addresses.at(local);
        for (int cycle = 0; cycle < 20; ++cycle)
        {
            const int newFd = open();
            auto next = std::make_unique<v3::Client>(invitation, seed, primary);
            begin(*next, newFd, State::Commit);
            assert(s.allocations3.at(onlyAllocation(firstFd)).active && s.occupiedSlots == 1);
            assert(first->Request(v3::Type::Close, Id{1}, {}, Clock::now()));
            const auto lateClose = first->Poll(Clock::now());
            drive(*next, newFd, State::Ready);
            send(firstFd, lateClose, false);
            assert(next->Current(Clock::now())->addresses.at(local) == address);
            assert(s.allocations3.size() == 2 && s.sessions.size() == 2 && s.sessions.count(sibling));
            const auto [oldFirst, oldLast] = s.AllocationsAt3(endpoint(firstFd));
            assert(oldFirst == oldLast && s.occupiedSlots == 1);
            close(firstFd);
            firstFd = newFd;
            first = std::move(next);
        }
        v3::Client delayed(invitation, seed, primary);
        begin(delayed, firstFd, State::Allocate);
        int tun[2];
        assert(socketpair(AF_UNIX, SOCK_DGRAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0, tun) == 0);
        s.tun.Adopt(tun[0]);
        s.dataRunning = true;
        std::thread dataWorker([&] { s.DataLoop(); });
        const auto roundTrip = [&](v3::Client &client, int fd) {
            Bytes packet(20), datagram, plaintext;
            const auto assigned = client.Current(Clock::now())->addresses.at(local);
            Bytes source;
            Put32(source, assigned);
            packet[0] = 0x45;
            packet[3] = 28;
            packet[9] = 17;
            std::copy(source.begin(), source.end(), packet.begin() + 12);
            packet[16] = 8;
            packet.insert(packet.end(), {0, 1, 0, 2, 0, 8, 0, 0});
            assert(client.Encode(packet.data(), packet.size(), Clock::now(), datagram));
            send(fd, datagram, false);
            auto forwarded = Read(tun[1]);
            assert(forwarded.size() == packet.size() && Get32(forwarded.data() + 12) == assigned);
            std::swap_ranges(forwarded.begin() + 12, forwarded.begin() + 16, forwarded.begin() + 16);
            assert(write(tun[1], forwarded.data(), forwarded.size()) == ssize_t(forwarded.size()));
            const auto response = Read(fd);
            assert(client.Receive(response.data(), response.size(), Clock::now(), plaintext) == v3::Client::Event::Data);
            assert(plaintext.size() == packet.size() && Get32(plaintext.data() + 16) == assigned);
        };
        v3::Client interrupted(invitation, seed, primary);
        const auto originalPath = onlyAllocation(firstFd);
        begin(interrupted, firstFd, State::Commit);
        assert(s.allocations3.at(originalPath).active && s.allocations3.size() == 3 && s.occupiedSlots == 1);
        roundTrip(*first, firstFd);
        roundTrip(second, secondFd);
        const auto lostCommit = interrupted.Poll(Clock::now());
        s.Expire3(Clock::now() + std::chrono::seconds(46));
        assert(onlyAllocation(firstFd) == originalPath && s.allocations3.at(originalPath).active);
        send(firstFd, lostCommit, false);
        roundTrip(*first, firstFd);
        roundTrip(second, secondFd);
        for (int cycle = 0; cycle < 20; ++cycle)
        {
            auto next = std::make_unique<v3::Client>(invitation, seed, primary);
            assert(first->Request(v3::Type::Close, Id{3}, {}, Clock::now()));
            const auto lateClose = first->Poll(Clock::now());
            begin(*next, firstFd);
            send(firstFd, lateClose, false);
            assert(next->Current(Clock::now())->addresses.at(local) == address);
            assert(s.allocations3.size() == 2 && s.sessions.size() == 2 && s.sessions.count(sibling));
            assert(s.allocations3.at(onlyAllocation(firstFd)).active && s.occupiedSlots == 1);
            first = std::move(next);
        }
        v3::Stun refused;
        const auto stale = send(firstFd, delayed.Poll(Clock::now()));
        assert(v3::ParseStun(stale, refused) && refused.error == 437);
        v3::Client wrongDevice(invitation, otherSeed, primary);
        begin(wrongDevice, firstFd, State::Allocate);
        assert(v3::ParseStun(send(firstFd, wrongDevice.Poll(Clock::now())), refused) && refused.error == 437);
        v3::Client wrongPurpose(invitation, seed, secondary);
        begin(wrongPurpose, firstFd, State::Allocate);
        assert(v3::ParseStun(send(firstFd, wrongPurpose.Poll(Clock::now())), refused) && refused.error == 437);
        assert(s.sessions.count(first->Current(Clock::now())->path.session) && s.sessions.count(sibling));
        s.Remove3(onlyAllocation(firstFd));
        assert(s.sessions.size() == 1 && s.sessions.count(sibling) && s.occupiedSlots == 1 && !s.AcquireLease(0));
        s.Remove3(onlyAllocation(secondFd));
        assert(s.sessions.empty() && s.occupiedSlots == 0 && s.deviceSeats.empty() && s.AcquireLease(0));
        const int freshFd = open();
        v3::Client fresh(invitation, seed, primary);
        assert(fresh.Recover(*first, false, Clock::now()));
        drive(fresh, freshFd, State::Failed);
        assert(fresh.Error() == "recovery_mismatch" && s.occupiedSlots == 0 && s.AcquireLease(0));
        begin(fresh, freshFd);
        assert(fresh.Request(v3::Type::Probe, Id{2}, {}, Clock::now()));
        const auto probe = send(freshFd, fresh.Poll(Clock::now()));
        Bytes plain;
        assert(fresh.Receive(probe.data(), probe.size(), Clock::now(), plain) == v3::Client::Event::Alive);
        s.Remove3(onlyAllocation(freshFd));
        assert(s.occupiedSlots == 0 && s.deviceSeats.empty());
        close(freshFd);
        close(firstFd);
        close(secondFd);
        s.dataRunning = false;
        dataWorker.join();
        close(tun[1]);
    }

    static void ChannelTest(const std::string &directory, bool ipv6, bool full = false)
    {
        V2Server server;
        auto &s = *server.impl_;
        s.directory = directory;
        s.logger.setLevel(LOGGER_LEVEL_NONE);
        s.listenAddress = htonl(INADDR_LOOPBACK);
        s.maxSessions = 2;
        s.ipv6 = ipv6;
        s.subnet = 0x0a400000;
        s.Start3();
        Random(s.shared.data(), s.shared.size());
        s.schedule = ScheduleKey(s.shared);
        assert(NoiseHandshake::GenerateKeypair(s.privateKey, s.publicKey));
        ClientRecord client;
        client.id[0] = 11;
        client.name = "channel";
        Random(client.secret.data(), client.secret.size());
        std::unique_ptr<V2Server::Impl::SessionLease> firstLease, secondLease;
        if (full)
        {
            client.role = ClientRole::Admin;
            firstLease = s.AcquireLease(0);
            secondLease = s.AcquireLease(0);
            assert(firstLease && secondLease && !s.AcquireLease(0));
        }
        const auto database = full ? "/admin.sqlite3" : (ipv6 ? "/v6.sqlite3" : "/v4.sqlite3");
        assert(s.store.Open(directory + database) && s.store.Add(client));
        Invitation inv;
        inv.serverKey = s.publicKey;
        inv.serverSecret = s.shared;
        inv.clientId = client.id;
        inv.clientSecret = client.secret;
        int pair[2];
        assert(socketpair(AF_UNIX, SOCK_DGRAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0, pair) == 0);
        s.tun.Adopt(pair[0]);
        const auto listener = BindPort(0, 256 * 1024, s.listenAddress);
        auto remote = BindPort(0, 256 * 1024, s.listenAddress);
        assert(listener >= 0 && remote >= 0);
        s.portStart = s.portEnd = ntohs(Bound(listener).sin_port);
        s.controls.emplace(s.portStart, listener);
        auto exchange = [&](const Bytes &request, bool reply = true) {
            assert(Send(remote, Bound(listener), request));
            const auto incoming = Read(listener);
            assert(incoming == request);
            assert(s.Dispatch3(listener, Bound(remote), incoming.data(), incoming.size()));
            return reply ? Read(remote) : Bytes{};
        };
        v3::Stun request, response;
        Random(request.transaction.data(), request.transaction.size());
        assert(v3::ReadResponse(exchange(v3::EncodeStun(request, nullptr)), request, nullptr, response));
        v3::Identity id;
        id.client = client.id;
        request.nonce = response.nonce;
        request.realm = response.realm;
        Random(request.transaction.data(), request.transaction.size());
        request.username = v3::Username(inv, request, id, nullptr);
        auto key = v3::IntegrityKey(inv.clientSecret, inv.serverKey, request.username, request.realm);
        v3::Path path;
        path.channel = 0x4123;
        Random(path.attempt.data(), path.attempt.size());
        auto allocation = exchange(v3::EncodeStun(request, &key));
        assert(v3::AllocationContext(allocation, request, key, inv.serverKey, client.id, path.allocation));
        request.method = v3::Method::ChannelBind;
        request.channel = path.channel;
        request.peer = {0x08080808, 45678};
        Random(request.transaction.data(), request.transaction.size());
        assert(v3::ReadResponse(exchange(v3::EncodeStun(request, &key)), request, &key, response) && !response.error);
        v3::NoisePayload body;
        body.client = client.id;
        body.context = path.allocation;
        body.attempt = path.attempt;
        body.capabilities = 7;
        body.addresses.emplace_back(0x0a000001, 0);
        NoiseHandshake noise;
        v3::Greeting hello, reply;
        hello.attempt = path.attempt;
        assert(noise.Start(true, inv.serverKey));
        assert(noise.Write(v3::EncodeNoisePayload(hello.stage, body), hello.noise));
        Id salt{};
        Random(salt.data(), salt.size());
        const auto initial = v3::SealGreeting(inv, path, hello, salt, nullptr);
        const auto result = exchange(initial);
        assert(!result.empty() && exchange(initial) == result);
        assert(v3::ReadGreeting(inv, path, v3::Direction::ToClient, result, nullptr, reply));
        Bytes payload;
        Key hash{};
        assert(noise.Read(reply.noise, payload) && noise.Hash(hash));
        assert(v3::ReadNoisePayload(reply.stage, payload, body));
        assert(body.attempt == path.attempt && body.generation == 1 && body.addresses.size() == 1);
        assert(bool(body.capabilities & v3::Ipv6) == ipv6);
        path.session = body.session;
        path.generation = body.generation;
        auto keys = v3::DeriveKeys(body.secret, hash, client.id, path);
        uint32_t seq = 0;
        v3::ReplayWindow replay;
        const auto seal = [&](const Bytes &plain) {
            Bytes frame;
            assert(v3::SealPacket(keys.toServer, path, v3::Direction::ToServer, ++seq, plain.data(), plain.size(), frame));
            return frame;
        };
        const auto open = [&](const Bytes &wire) {
            Bytes plain;
            assert(v3::OpenPacket(keys.toClient, path, v3::Direction::ToClient, wire.data(), wire.size(), replay, plain));
            return plain;
        };
        auto control = [&](v3::Type type) {
            Bytes out{uint8_t(type)};
            Add(out, path.attempt);
            Put64(out, path.generation);
            return out;
        };
        auto bind = control(v3::Type::Bind);
        Add(bind, body.challenge);
        assert(open(exchange(seal(bind))) == control(v3::Type::Prepared));
        const auto address = body.addresses.front().second;
        auto datagram = [&](bool v6, uint32_t ip) {
            Bytes pkt(v6 ? 40 : 20);
            pkt[0] = v6 ? 0x60 : 0x45;
            pkt[v6 ? 5 : 3] = v6 ? 8 : 28;
            pkt[v6 ? 6 : 9] = 17;
            pkt.insert(pkt.end(), {0, 1, 0, 2, 0, 8, 0, 1});
            const auto local = Virtual6(ip);
            if (v6)
            {
                std::copy(local.begin(), local.end(), pkt.begin() + 8);
                pkt[24] = 0x20;
                pkt[25] = 1;
            }
            else
            {
                std::copy(local.end() - 4, local.end(), pkt.begin() + 12);
                pkt[16] = 8;
            }
            return pkt;
        };
        exchange(seal(datagram(false, address)), false);
        assert(Read(pair[1], 25).empty() && s.dataSnapshot->routes.empty());
        auto probe = control(v3::Type::Probe);
        Id token{};
        Random(token.data(), token.size());
        Add(probe, token);
        auto confirmed = open(exchange(seal(probe)));
        assert(confirmed.size() == 57 && confirmed[0] == uint8_t(v3::Type::ProbeReply));
        confirmed[0] = uint8_t(v3::Type::Commit);
        auto forged = confirmed;
        forged.back() ^= 1;
        exchange(seal(forged), false);
        assert(Read(remote, 20).empty() && s.dataSnapshot->routes.empty());
        const auto commit = seal(confirmed);
        const auto committed = exchange(commit);
        assert(open(committed)[0] == uint8_t(v3::Type::Committed));
        assert(exchange(commit) == committed);
        assert(s.sessions.size() == 1 && s.allocations3.size() == 1 && s.dataSnapshot->routes.count(address));
        auto status = control(v3::Type::Status);
        status.insert(status.begin() + 1, token.begin(), token.end());
        assert(open(exchange(seal(status))).at(41) == 2);
        if (full)
        {
            auto &session = *s.sessions.begin()->second;
            assert(session.managementOnly && session.active->transitPaused && !s.occupiedSlots);
            assert(!s.allocations3.begin()->second.lease && !s.AcquireLease(0));
            Bytes admin{uint8_t(v3::Type::AdminRequest)};
            Add(admin, token);
            Put16(admin, 512);
            Put16(admin, 2);
            admin.push_back('{');
            admin.push_back('}');
            exchange(seal(admin), false);
            assert(s.adminQueue.size() == 1);
            for (bool v6 : {false, true}) exchange(seal(datagram(v6, address)), false);
            assert(Read(pair[1], 100).empty());
            firstLease.reset();
            assert(s.AcquireLease(0));
            s.PublishAccessStatus();
            assert(session.active->transitPaused);
            exchange(seal(datagram(false, address)), false);
            assert(Read(pair[1], 100).empty());
            close(remote);
            close(pair[1]);
            return;
        }
        auto legacy = std::make_unique<V2Server::Impl::Session>();
        legacy->client[0] = 12;
        legacy->id[0] = 12;
        legacy->active = std::make_shared<V2Server::Impl::Socket>();
        auto legacySocket = legacy->active;
        legacySocket->fd = BindPort(0, 256 * 1024, s.listenAddress);
        const auto legacyClient = BindPort(0, 256 * 1024, s.listenAddress);
        assert(legacySocket->fd >= 0 && legacyClient >= 0);
        legacySocket->peer = Bound(legacyClient);
        Random(legacySocket->keys.dataC2S.data(), 32);
        Random(legacySocket->keys.dataS2C.data(), 32);
        legacySocket->bound = true;
        legacySocket->enabled = true;
        const auto legacyAddress = s.Address(*legacy, 0x0a000002);
        assert(legacyAddress && legacyAddress != address);
        const auto legacyId = legacy->id;
        s.RegisterLegacy(std::move(legacy));
        assert(s.occupiedSlots == 2);
        s.Publish();
        s.dataRunning = true;
        std::thread worker([&] { s.DataLoop(); });
        auto legacyData = datagram(false, legacyAddress);
        Bytes encoded;
        assert(EncryptData(legacySocket->keys.dataC2S, legacySocket->keys.prefixC2S, legacyData.data(), legacyData.size(), encoded));
        assert(Send(legacyClient, Bound(legacySocket->fd), encoded));
        assert(Read(pair[1]) == legacyData);
        s.vpnPaused = true;
        assert(Send(legacyClient, Bound(legacySocket->fd), encoded));
        exchange(seal(datagram(false, address)), false);
        assert(Read(pair[1], 100).empty());
        auto pausedReply = datagram(false, address);
        std::swap_ranges(pausedReply.begin() + 12, pausedReply.begin() + 16, pausedReply.begin() + 16);
        assert(write(pair[1], pausedReply.data(), pausedReply.size()) == ssize_t(pausedReply.size()));
        assert(Read(remote, 100).empty());
        assert(open(exchange(seal(status))).at(41) == 2);
        s.vpnPaused = false;
        std::swap_ranges(legacyData.begin() + 12, legacyData.begin() + 16, legacyData.begin() + 16);
        assert(write(pair[1], legacyData.data(), legacyData.size()) == ssize_t(legacyData.size()));
        const auto back = Read(legacyClient);
        assert(DecryptData(legacySocket->keys.dataS2C, legacySocket->keys.prefixS2C, back.data(), back.size(), encoded));
        assert(encoded == legacyData);
        for (bool v6 : {false, true})
        {
            exchange(seal(datagram(v6, legacyAddress)), false);
            assert(Read(pair[1], 25).empty());
            auto data = datagram(v6, address);
            if (v6)
            {
                const auto local = Virtual6(0x0a000001);
                const auto assigned = Virtual6(address);
                assert(Translate6(data.data(), data.size(), assigned, local, false) == false);
                assert(Translate6(data.data(), data.size(), assigned, local, true, false));
                assert(Translate6(data.data(), data.size(), local, assigned, true, false));
                assert((data[0] >> 4) == 6);
            }
            auto ciphertext = seal(data);
            exchange(ciphertext, false);
            if (v6 && !ipv6)
            {
                assert(Read(pair[1], 25).empty());
                continue;
            }
            assert(Read(pair[1]) == data);
            exchange(ciphertext, false);
            assert(Read(pair[1], 25).empty());
            const auto source = data.begin() + (v6 ? 8 : 12);
            const auto dest = data.begin() + (v6 ? 24 : 16);
            std::swap_ranges(source, dest, dest);
            assert(write(pair[1], data.data(), data.size()) == ssize_t(data.size()));
            assert(open(Read(remote)) == data);
        }
        const auto previous = std::atomic_load(&s.dataSnapshot);
        s.Disconnect3(path.session);
        assert(!previous->routes.at(address).socket->enabled && !std::atomic_load(&s.dataSnapshot)->routes.count(address));
        assert(s.allocations3.empty() && s.relays3.empty() && s.expiry3.empty());
        s.Close(*s.sessions.at(legacyId));
        s.sessions.clear();
        s.Publish();
        v3::Client client3(inv);
        auto now = Clock::now();
        Bytes output;
        const auto drive = [&](v3::Client &candidate, bool loseConfirmation, bool newPath = false) {
            using State = v3::Client::State;
            using Event = v3::Client::Event;
            Bytes held;
            for (unsigned step = 0; step < 24 && !candidate.Ready(now); ++step)
            {
                auto wire = candidate.Poll(now);
                assert(!wire.empty() && !candidate.Current(now));
                const auto phase = candidate.Phase();
                auto early = candidate.EarlyChannelBind();
                if (phase == State::Allocate && newPath)
                {
                    assert(!early.empty() && candidate.EarlyChannelBind().empty());
                    auto allocationReply = exchange(wire);
                    auto bindingReply = exchange(early);
                    auto forged = bindingReply;
                    forged.back() ^= 1;
                    assert(candidate.Receive(forged.data(), forged.size(), now, output) == Event::Ignored);
                    if (ipv6)
                        assert(candidate.Receive(bindingReply.data(), bindingReply.size(), now, output) == Event::Ignored);
                    assert(candidate.Phase() == State::Allocate && !candidate.Ready(now));
                    assert(candidate.Receive(allocationReply.data(), allocationReply.size(), now, output) == Event::Control);
                    if (!ipv6)
                    {
                        assert(candidate.Phase() == State::BindChannel && candidate.Poll(now).empty());
                        now += std::chrono::milliseconds(150);
                        assert(candidate.Poll(now) == early && exchange(early) == bindingReply);
                        assert(candidate.Receive(bindingReply.data(), bindingReply.size(), now, output) == Event::Control);
                    }
                    assert(candidate.Phase() == State::Noise && !candidate.Ready(now));
                    continue;
                }
                assert(early.empty());
                const auto response3 = exchange(wire);
                assert(!response3.empty());
                if (phase == State::Probe && held.empty())
                {
                    held = response3;
                    auto wrong = held;
                    wrong.back() ^= 1;
                    assert(candidate.Receive(wrong.data(), wrong.size(), now, output) == Event::Ignored);
                    assert(!candidate.Ready(now));
                    now += std::chrono::seconds(1);
                    assert(candidate.Poll(now) == wire && exchange(wire) == held);
                }
                if (phase == State::Commit && loseConfirmation)
                {
                    assert(candidate.Receive(held.data(), held.size(), now, output) == Event::Ignored);
                    now += std::chrono::seconds(3);
                    continue;
                }
                if (loseConfirmation && phase == State::Status) loseConfirmation = false;
                const auto event = candidate.Receive(response3.data(), response3.size(), now, output);
                assert(event == Event::Control || event == Event::Ready);
            }
            assert(!loseConfirmation && candidate.Current(now));
        };
        assert(client3.Start(0x0a000003, 7, now));
        drive(client3, true);
        const auto assigned = client3.Current(now)->addresses.at(0x0a000003);
        auto packet = datagram(false, assigned);
        Bytes frame;
        assert(client3.Encode(packet.data(), packet.size(), now, frame));
        exchange(frame, false);
        assert(Read(pair[1]) == packet);
        Id operation{};
        Random(operation.data(), operation.size());
        assert(client3.Request(v3::Type::AddAddress, operation, Bytes{10,0,0,4}, now));
        auto addressResult = exchange(client3.Poll(now));
        assert(client3.Receive(addressResult.data(), addressResult.size(), now, output) == v3::Client::Event::Address);
        assert(client3.Current(now)->addresses.count(0x0a000004));
        Random(operation.data(), operation.size());
        assert(client3.Request(v3::Type::Probe, operation, {}, now));
        auto ping = exchange(client3.Poll(now));
        assert(client3.Receive(ping.data(), ping.size(), now, output) == v3::Client::Event::Alive);
        assert(client3.Receive(nullptr, 0, now, output) == v3::Client::Event::Ignored);
        using Phase = v3::Client::State;
        const auto original = *client3.Current(now);
        const auto previousRoute = std::atomic_load(&s.dataSnapshot)->routes.at(assigned).socket;
        const auto *held = s.allocations3.begin()->second.lease.get();
        assert(held && held->local >= 0);
        auto oldRemote = remote;
        auto newRemote = BindPort(0, 256 * 1024, s.listenAddress);
        assert(newRemote >= 0 && s.sessions.size() == 1 && client.maxConnections == 1);
        const auto resetRates = [&] {
            s.globalBucket = {};
            s.clientBuckets.clear();
            s.ipBuckets.clear();
        };
        auto verifyOld = [&] {
            remote = oldRemote;
            assert(client3.Encode(packet.data(), packet.size(), now, frame));
            exchange(frame, false);
            assert(Read(pair[1]) == packet);
            auto reverse = packet;
            std::swap_ranges(reverse.begin() + 12, reverse.begin() + 16, reverse.begin() + 16);
            assert(write(pair[1], reverse.data(), reverse.size()) == ssize_t(reverse.size()));
            auto received = Read(remote);
            assert(client3.Receive(received.data(), received.size(), now, output) == v3::Client::Event::Data);
            assert(output == reverse);
            remote = newRemote;
        };
        resetRates();
        remote = newRemote;
        v3::Client copied(inv);
        assert(copied.Start(0x0a000003, 7, now));
        for (int i = 0; i < 2; ++i)
        {
            auto received = exchange(copied.Poll(now));
            copied.Receive(received.data(), received.size(), now, output);
        }
        assert(copied.Phase() == Phase::Failed && copied.Error() == "invitation_limit");
        v3::Client lost(inv);
        assert(lost.Recover(client3, false, now));
        while (lost.Phase() != Phase::Probe)
        {
            auto received = exchange(lost.Poll(now));
            assert(lost.Receive(received.data(), received.size(), now, output) == v3::Client::Event::Control);
        }
        auto lostProbe = lost.Poll(now);
        assert(!exchange(lostProbe).empty());
        assert(!lost.Ready(now));
        verifyOld();
        assert(s.sessions.size() == 1 && s.allocations3.size() == 2);
        const int concurrent = BindPort(0, 256 * 1024, s.listenAddress);
        assert(concurrent >= 0);
        remote = concurrent;
        v3::Client second(inv);
        assert(second.Recover(client3, false, now));
        for (int i = 0; i < 2; ++i)
        {
            auto received = exchange(second.Poll(now));
            second.Receive(received.data(), received.size(), now, output);
        }
        assert(second.Phase() == Phase::Failed && s.sessions.size() == 1);
        close(concurrent);
        lost.Cancel();
        s.Expire3(Clock::now() + std::chrono::seconds(46));
        assert(s.allocations3.size() == 1 && !s.sessions.begin()->second->pending);
        verifyOld();
        resetRates();
        v3::Client recovered(inv);
        assert(recovered.Recover(client3, false, now));
        drive(recovered, true, true);
        assert(s.occupiedSlots == 1 && s.slotsByClient.at(client.id) == 1 && s.recoveryExpiry3.empty());
        assert(s.sessions.size() == 1 && s.allocations3.size() == 1 && s.relays3.size() == 1);
        assert(s.allocations3.begin()->second.lease.get() == held);
        assert(!previousRoute->enabled && recovered.Current(now)->path.session == original.path.session &&
               recovered.Current(now)->path.generation == 2 && recovered.Current(now)->addresses == original.addresses);
        assert(!s.Dispatch3(listener, Bound(oldRemote), frame.data(), frame.size()));
        assert(Read(pair[1], 30).empty());
        client3.Cancel();
        close(oldRemote);
        resetRates();
        const size_t header = ipv6 ? 40 : 20;
        auto ack = datagram(ipv6, assigned);
        ack.resize(header + 20);
        ack[ipv6 ? 5 : 3] = ipv6 ? 20 : 40;
        ack[ipv6 ? 6 : 9] = 6;
        std::fill(ack.begin() + header + 4, ack.end(), 0);
        ack[header + 12] = 0x50;
        ack[header + 13] = 0x10;
        auto segment = ack;
        const auto src = segment.begin() + (ipv6 ? 8 : 12);
        const auto dst = segment.begin() + (ipv6 ? 24 : 16);
        std::swap_ranges(src, dst, dst);
        std::swap(segment[header + 1], segment[header + 3]);
        segment.push_back(42);
        ++segment[ipv6 ? 5 : 3];
        const auto deliver = [&] {
            assert(write(pair[1], segment.data(), segment.size()) == ssize_t(segment.size()));
            const auto received = Read(remote);
            assert(recovered.Receive(received.data(), received.size(), now, output) == v3::Client::Event::Data);
            assert(output == segment);
        };
        std::fill_n(segment.begin() + header + 4, 4, 0xff);
        deliver();
        assert(recovered.Encode(ack.data(), ack.size(), now, frame));
        exchange(frame, false);
        assert(Read(pair[1]) == ack);
        std::fill_n(segment.begin() + header + 4, 4, 0);
        segment.back() = 43;
        deliver();
        {
            TcpHandover history;
            v3::TrafficKeys testKeys;
            Random(testKeys.packet.data(), testKeys.packet.size());
            Random(testKeys.hp.data(), testKeys.hp.size());
            for (unsigned i = 1; i <= 17; ++i)
            {
                auto item = segment;
                item[header + 7] = uint8_t(i);
                Bytes wire;
                assert(v3::SealPacket(testKeys, path, v3::Direction::ToClient, i, item.data(), item.size(), wire));
                assert(TcpHandover::Tracks(item.data(), item.size()));
                history.Remember(wire, now);
            }
            const auto check = [&](TcpHandover cache, Clock::time_point at, unsigned expected) {
                unsigned count = 0;
                cache.Recover(testKeys, path, at, [&](const Bytes &p) {
                    assert(p[header + 7] == count + 2);
                    ++count;
                });
                assert(count == expected);
                cache.Recover(testKeys, path, at, [](const Bytes &) { assert(false); });
            };
            check(history, now + std::chrono::seconds(12), 0);
            auto reset = ack;
            reset[header + 13] = 4;
            ++reset[header + 1];
            history.Received(reset, now);
            check(history, now, 16);
            --reset[header + 1];
            history.Received(reset, now);
            check(history, now, 0);
        }
        v3::Client rotated(inv);
        assert(rotated.Recover(recovered, true, now));
        drive(rotated, false);
        assert(s.occupiedSlots == 1 && s.slotsByClient.at(client.id) == 1 && s.recoveryExpiry3.empty());
        const auto replayed = Read(remote);
        assert(rotated.Receive(replayed.data(), replayed.size(), now, output) == v3::Client::Event::Data);
        assert(output == segment && Read(remote, 30).empty());
        assert(rotated.Receive(replayed.data(), replayed.size(), now, output) == v3::Client::Event::Ignored);
        assert(s.allocations3.size() == 1 && s.sessions.size() == 1);
        assert(rotated.Current(now)->path.generation == 3 && rotated.Current(now)->addresses == original.addresses);
        assert(rotated.Encode(packet.data(), packet.size(), now, frame));
        exchange(frame, false);
        assert(Read(pair[1]) == packet);
        assert(recovered.Encode(packet.data(), packet.size(), now, frame));
        exchange(frame, false);
        assert(Read(pair[1], 25).empty());
        auto reversed = packet;
        std::swap_ranges(reversed.begin() + 12, reversed.begin() + 16, reversed.begin() + 16);
        assert(write(pair[1], reversed.data(), reversed.size()) == ssize_t(reversed.size()));
        const auto returned = Read(remote);
        assert(rotated.Receive(returned.data(), returned.size(), now, output) == v3::Client::Event::Data && output == reversed);
        now += std::chrono::seconds(270);
        for (int i = 0; i < 2; ++i)
        {
            auto renewal = rotated.Poll(now);
            assert(!renewal.empty());
            auto received = exchange(renewal);
            v3::Stun renewalReply;
            assert(v3::ParseStun(received, renewalReply) && renewalReply.result == v3::Result::Success);
            assert(rotated.Receive(received.data(), received.size(), now, output) == v3::Client::Event::Control);
        }
        assert(rotated.Ready(now));
        Random(operation.data(), operation.size());
        assert(rotated.Request(v3::Type::Close, operation, {}, now));
        assert(!rotated.Ready(now));
        auto closed = exchange(rotated.Poll(now));
        assert(rotated.Receive(closed.data(), closed.size(), now, output) == v3::Client::Event::Closed);
        assert(s.allocations3.empty() && rotated.Poll(now).empty());
        assert(!s.occupiedSlots && s.slotsByClient.empty() && s.recoveryExpiry3.empty());
        assert(s.sessions.empty() && s.destinations.empty() && s.relays3.empty() && s.expiry3.empty());
        assert(std::atomic_load(&s.dataSnapshot)->routes.empty());
        assert(client3.Start(0x0a000003, 7, now));
        auto stale = exchange(client3.Poll(now));
        client3.Cancel();
        assert(client3.Receive(stale.data(), stale.size(), now, output) == v3::Client::Event::Ignored);
        assert(!client3.Ready(now) && client3.Poll(now).empty());
        assert(client3.Start(0x0a000003, 7, now));
        assert(!client3.Poll(now + std::chrono::milliseconds(29999)).empty());
        assert(client3.Phase() == Phase::Challenge);
        assert(client3.Poll(now + std::chrono::seconds(30)).empty());
        assert(client3.Phase() == v3::Client::State::Failed);
        s.dataRunning = false;
        worker.join();
        close(legacyClient);
        close(remote);
        close(pair[1]);
    }
};
}

int main()
{
    assert(miga::v2::Initialize());
    char directory[] = "channel-test-XXXXXX";
    assert(mkdtemp(directory));
    miga::v2::V2ServerTests::ChannelTest(directory, false);
    miga::v2::V2ServerTests::ChannelTest(directory, true);
    miga::v2::V2ServerTests::ChannelTest(directory, true, true);
    miga::v2::V2ServerTests::DeviceSeats(directory, false);
    miga::v2::V2ServerTests::DeviceSeats(directory, true);
    std::filesystem::remove_all(directory);
    std::cout << "3.0 UDP admission, Noise, Commit, dual stack, isolated v2 routes and teardown passed\n";
}
