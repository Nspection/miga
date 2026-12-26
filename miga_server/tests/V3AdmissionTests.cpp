#include "../src/V2ServerInternal.h"
#include <cassert>
#include <filesystem>

namespace miga::v2
{
struct V2ServerTests
{
    static void LowerLimit(const std::string &directory)
    {
        V2Server server;
        auto &s = *server.impl_;
        s.directory = directory;
        s.configPath = directory + "/config.json";
        const auto lockPath = directory + "/settings.lock";
        s.settingsUpdateLockPath = lockPath.c_str();
        s.maxSessions = 2;
        s.settings = Json{{"protocol", 2}, {"max_sessions", 2}};
        std::ofstream(s.configPath) << s.settings;
        std::ofstream(directory + "/access.sock").close();
        const auto status = directory + "/access-status.json";
        s.PublishAccessStatus();
        const auto readLimit = [](const std::string &path) {
            return Json::parse(std::ifstream(path)).at("max_sessions").get<unsigned>();
        };
        auto lower = [&] { return s.SettingsCommand(Json{{"max_sessions", 1}}, "set"); };
        const int guard = LockStateDirectory(directory + "/slots", LOCK_EX);
        assert(guard >= 0 && !s.AcquireLease(0));
        close(guard);
        const int reader = LockStateDirectory(directory + "/slots", LOCK_SH);
        assert(reader >= 0 && lower().at("error") == "settings_update_busy");
        close(reader);
        auto low = s.AcquireLease(0);
        auto high = s.AcquireLease(0);
        assert(low && high);
        low.reset();
        assert(lower().at("error") == "active_limit_conflict");
        assert(s.maxSessions == 2 && readLimit(status) == 2 && readLimit(s.configPath) == 2);
        high.reset();
        low = s.AcquireLease(0);
        assert(low && lower().at("max_sessions") == 1);
        assert(readLimit(status) == 1 && readLimit(s.configPath) == 1 && !s.AcquireLease(0));
        assert(s.SettingsCommand(Json{{"max_sessions", 2}}, "set").at("max_sessions") == 2);
        assert(readLimit(status) == 2 && s.AcquireLease(0));
        assert(std::filesystem::create_directory(status + ".new"));
        assert(lower().at("error") == "config_write_failed");
        assert(s.maxSessions == 2 && readLimit(status) == 2 && readLimit(s.configPath) == 2);
        assert(std::filesystem::remove(status + ".new"));
        assert(lower().at("max_sessions") == 1 && readLimit(status) == 1);
    }

    static void Admission3(const std::string &directory)
    {
        using namespace std::chrono;
        V2Server server;
        auto &s = *server.impl_;
        s.directory = directory;
        s.maxSessions = 1;
        assert(!s.AcquireLease(0x7f250002)); // No broker: fail closed, release local slot.
        auto held = s.AcquireLease(0);
        assert(held && held->local >= 0 && !held->Disconnected());
        int pair[2];
        assert(socketpair(AF_UNIX, SOCK_STREAM, 0, pair) == 0);
        held->mirror = pair[0];
        assert(!held->Disconnected());
        close(pair[1]);
        assert(held->Disconnected());
        assert(!s.AcquireLease(0));
        held.reset();
        assert(s.AcquireLease(0));
        s.maxSessions = 2;
        s.listenAddress = htonl(0xc0000201);
        Random(s.shared.data(), s.shared.size());
        s.schedule = ScheduleKey(s.shared);
        assert(NoiseHandshake::GenerateKeypair(s.privateKey, s.publicKey));
        s.realm3 = "turn.example.org";
        s.Start3();
        const auto now = s.started3 + seconds(1);
        const uint64_t day = 18000;
        const auto port = DailyPort(s.schedule, day, s.portStart, s.portEnd);
        const V2Server::Impl::Endpoint3 first{0xc6336402, 50000, port}, other{0xc6336402, 50001, port};
        ClientRecord client;
        client.name = "synthetic";
        assert(!s.AllowManagementOnly(client));
        client.role = ClientRole::Admin;
        assert(s.AllowManagementOnly(client));
        client.revoked = true;
        assert(!s.AllowManagementOnly(client));
        client.revoked = false;
        for (unsigned i = 0; i < 2; ++i)
        {
            auto session = std::make_unique<V2Server::Impl::Session>();
            session->id[0] = uint8_t(i + 1);
            session->client = client.id;
            session->managementOnly = true;
            s.RegisterLegacy(std::move(session));
        }
        assert(!s.AllowManagementOnly(client) && s.occupiedSlots == 0 && s.slotsByClient.empty());
        for (auto &entry : s.sessions) s.Close(*entry.second);
        s.sessions.clear();
        client.role = ClientRole::User;
        client.id[0] = 1;
        Random(client.secret.data(), client.secret.size());
        Invitation inv;
        inv.serverSecret = s.shared;
        inv.serverKey = s.publicKey;
        inv.clientId = client.id;
        inv.clientSecret = client.secret;
        v3::Identity id;
        id.client = client.id;
        auto request = [&](const auto &ep, Clock::time_point at, uint64_t d,
                           const Key* seed = nullptr, const Id &purpose = {}) {
            v3::Stun q, response;
            Random(q.transaction.data(), q.transaction.size());
            const auto challenge = s.Admit3(ep, v3::EncodeStun(q, nullptr), at, d);
            assert(v3::ReadResponse(challenge, q, nullptr, response) && response.error == 401);
            q.realm = response.realm;
            q.nonce = response.nonce;
            Random(q.transaction.data(), q.transaction.size());
            auto identity = id;
            identity.purpose = purpose;
            q.username = v3::Username(inv, q, identity, nullptr, seed);
            const auto key = v3::IntegrityKey(inv.clientSecret, inv.serverKey, q.username, q.realm);
            return std::make_pair(q, key);
        };
        auto [q, key] = request(first, now, day);
        auto [competing, key2] = request(other, now, day);
        const auto allocate = v3::EncodeStun(q, &key);
        assert(s.allocations3.empty());
        assert(s.store.Open(directory + "/clients.sqlite3"));
        assert(s.Admit3(first, allocate, now, day).empty());
        assert(s.store.Add(client));
        auto tamper = allocate;
        tamper.back() ^= 1;
        assert(s.Admit3(first, tamper, now, day).empty() && s.allocations3.empty());
        const int otherProtocol = open((directory + "/slots/0").c_str(), O_RDWR);
        assert(otherProtocol >= 0 && !flock(otherProtocol, LOCK_EX | LOCK_NB));
        auto reply = s.Admit3(first, allocate, now, day);
        assert(!s.AcquireLease(0));
        close(otherProtocol);
        v3::Stun answer;
        assert(v3::ReadResponse(reply, q, &key, answer) && !answer.error);
        assert(answer.relayed.ip == ntohl(s.listenAddress) && answer.mapped.port == first.port);
        assert(s.Admit3(first, allocate, now + seconds(1), day) == reply);
        BusyReason reason{};
        assert(s.Full(client, reason) && reason == BusyReason::InvitationLimit);
        assert(v3::ReadResponse(s.Admit3(other, v3::EncodeStun(competing, &key2), now + seconds(1), day),
                                competing, &key2, answer) && answer.error == 486);
        assert(s.allocations3.size() == 1 && s.relays3.size() == 1);
        auto bind = q;
        bind.method = v3::Method::ChannelBind;
        bind.channel = 0x4180;
        bind.peer = {0x08080808, 35000};
        assert(s.Admit3(first, v3::EncodeStun(bind, &key), now + seconds(2), day).empty());
        Random(bind.transaction.data(), bind.transaction.size());
        auto bound = s.Admit3(first, v3::EncodeStun(bind, &key), now + seconds(2), day);
        assert(v3::ReadResponse(bound, bind, &key, answer) && !answer.error);
        Random(bind.transaction.data(), bind.transaction.size());
        ++bind.peer.port;
        assert(v3::ReadResponse(s.Admit3(first, v3::EncodeStun(bind, &key), now + seconds(3), day),
                                bind, &key, answer) && answer.error == 400);
        s.Expire3(now + seconds(45) - std::chrono::milliseconds(1));
        assert(s.allocations3.size() == 1 && s.relays3.size() == 1);
        s.Expire3(now + seconds(45));
        assert(s.AcquireLease(0));
        assert(s.allocations3.empty() && s.relays3.empty() && s.expiry3.empty());
        assert(s.Admit3(first, allocate, now + seconds(46), day).empty());
        auto session = std::make_unique<V2Server::Impl::Session>();
        session->client = id.client;
        session->active = std::make_shared<V2Server::Impl::Socket>();
        s.RegisterLegacy(std::move(session));
        auto [blocked, blockedKey] = request(first, now + seconds(47), day);
        assert(v3::ReadResponse(s.Admit3(first, v3::EncodeStun(blocked, &blockedKey), now + seconds(47), day),
                                blocked, &blockedKey, answer) && answer.error == 486);
        s.Close(*s.sessions.begin()->second);
        s.sessions.clear();
        auto legacy = std::make_unique<V2Server::Impl::Session>();
        legacy->client = id.client;
        legacy->client[0] = 2;
        legacy->active = std::make_shared<V2Server::Impl::Socket>();
        s.RegisterLegacy(std::move(legacy));
        auto [fresh, freshKey] = request(first, now + seconds(48), day);
        auto freshWire = v3::EncodeStun(fresh, &freshKey);
        assert(v3::ReadResponse(s.Admit3(first, freshWire, now + seconds(48), day), fresh, &freshKey, answer) &&
               !answer.error);
        const auto firstKey = s.AllocationsAt3(first).first->first;
        auto &slot = s.allocations3.at(firstKey);
        s.expiry3.erase({slot.Deadline(), firstKey});
        slot.active = true;
        s.expiry3.emplace(slot.Deadline(), firstKey);
        s.Expire3(now + seconds(110));
        assert(s.InUse3(port));
        auto refresh = fresh;
        refresh.method = v3::Method::Refresh;
        Random(refresh.transaction.data(), refresh.transaction.size());
        assert(v3::ReadResponse(s.Admit3(first, v3::EncodeStun(refresh, &freshKey), now + seconds(111), day + 3),
                                refresh, &freshKey, answer) && !answer.error);
        refresh.nonce.back() = refresh.nonce.back() == 'A' ? 'B' : 'A';
        Random(refresh.transaction.data(), refresh.transaction.size());
        assert(v3::ReadResponse(s.Admit3(first, v3::EncodeStun(refresh, &freshKey), now + seconds(111), day + 3),
                                refresh, &freshKey, answer) && answer.error == 438);
        refresh.nonce = answer.nonce;
        Random(refresh.transaction.data(), refresh.transaction.size());
        assert(v3::ReadResponse(s.Admit3(first, v3::EncodeStun(refresh, &freshKey), now + seconds(112), day + 3),
                                refresh, &freshKey, answer) && !answer.error);
        assert(slot.expires == now + seconds(712) && s.expiry3.size() == 1);
        s.Expire3(now + seconds(712) - std::chrono::milliseconds(1));
        assert(s.InUse3(port) && s.allocations3.size() == 1);
        s.Expire3(now + seconds(712));
        assert(!s.InUse3(port) && s.expiry3.empty() && s.relays3.empty());
        auto [again, againKey] = request(first, now + seconds(713), day);
        auto nextWire = v3::EncodeStun(again, &againKey);
        assert(v3::ReadResponse(s.Admit3(first, nextWire, now + seconds(713), day), again, &againKey, answer) &&
               !answer.error && s.InUse3(port));
        assert(s.store.Revoke(client.id));
        assert(s.Admit3(first, nextWire, now + seconds(714), day).empty());
        s.Revoke3(id.client);
        s.Close(*s.sessions.begin()->second);
        s.sessions.clear();
        assert(s.slotsByClient.empty() && !s.occupiedSlots);
        s.Expire3(now + seconds(1000));
        assert(!s.InUse3(port) && s.replies3.empty() && s.replyExpiry3.empty() && s.relays3.empty());

        client.id[0] = 4;
        client.maxConnections = 2;
        Random(client.secret.data(), client.secret.size());
        inv.clientId = id.client = client.id;
        inv.clientSecret = client.secret;
        assert(s.store.Add(client));
        const V2Server::Impl::Endpoint3 third{first.ip, 50002, port}, sibling{first.ip, 50003, port};
        auto deviceTime = now + seconds(1001);
        const auto attempt = [&](const auto &ep, const Key &seed, const Id &purpose = {}) {
            auto [q, key] = request(ep, deviceTime, day, &seed, purpose);
            const auto reply = s.Admit3(ep, v3::EncodeStun(q, &key), deviceTime, day);
            assert(v3::ReadResponse(reply, q, &key, answer));
            deviceTime += seconds(1);
            return answer.error;
        };
        assert(!attempt(first, Key{1}) && !attempt(other, Key{2}));
        assert(attempt(third, Key{3}) == 486 && !s.AcquireLease(0));
        assert(!attempt(sibling, Key{1}, Id{1}) && s.occupiedSlots == 2);
        s.Remove3(s.AllocationsAt3(first).first->first);
        assert(attempt(third, Key{3}) == 486);
        s.Remove3(s.AllocationsAt3(other).first->first);
        assert(!attempt(third, Key{3}) && s.slotsByClient.at(client.id) == 2);
        s.Expire3(deviceTime + seconds(45));
        assert(s.deviceSeats.empty() && s.slotsByClient.empty() && s.occupiedSlots == 0);

        // Reconnect with every user slot held by legacy sessions. Neither an
        // explicit close nor expiry of an unbound allocation may consume a slot.
        client.id[0] = 3;
        client.maxConnections = 1;
        client.role = ClientRole::Admin;
        Random(client.secret.data(), client.secret.size());
        inv.clientId = id.client = client.id;
        inv.clientSecret = client.secret;
        assert(s.store.Add(client));
        auto at = deviceTime + seconds(46);
        for (unsigned limit : {1u, 2u})
        {
            s.maxSessions = limit;
            for (unsigned i = 0; i < limit; ++i)
            {
                auto user = std::make_unique<V2Server::Impl::Session>();
                user->id[0] = uint8_t(i + 1);
                user->client[0] = uint8_t(10 + i);
                s.RegisterLegacy(std::move(user));
            }
            const auto occupied = s.slotsByClient;
            for (unsigned cycle = 0; cycle < 10; ++cycle)
            {
                auto [admin, adminKey] = request(first, at, day);
                const auto wire = v3::EncodeStun(admin, &adminKey);
                const auto result = s.Admit3(first, wire, at, day);
                assert(v3::ReadResponse(result, admin, &adminKey, answer) && !answer.error);
                assert(s.Admit3(first, wire, at, day) == result);
                const auto &allocation = *s.AllocationsAt3(first).first;
                assert(s.allocations3.size() == 1 && allocation.second.managementOnly);
                assert(!allocation.second.lease);
                assert(s.occupiedSlots == limit && s.slotsByClient == occupied);
                if (cycle % 2 == 0) s.Remove3(allocation.first);
                at += seconds(46);
                s.Expire3(at);
                assert(s.allocations3.empty() && s.relays3.empty() && s.expiry3.empty());
                assert(s.occupiedSlots == limit && s.slotsByClient == occupied);
            }
            for (auto &entry : s.sessions) s.Close(*entry.second);
            s.sessions.clear();
            assert(!s.occupiedSlots && s.slotsByClient.empty());
        }
    }
};
}

int main()
{
    assert(miga::v2::Initialize());
    char directory[] = "admission-test-XXXXXX";
    assert(mkdtemp(directory));
    miga::v2::V2ServerTests::LowerLimit(directory);
    miga::v2::V2ServerTests::Admission3(directory);
    std::filesystem::remove_all(directory);
    std::cout << "MIGA 3.0 allocation, shared limits, renewal, expiry and revocation passed\n";
}
