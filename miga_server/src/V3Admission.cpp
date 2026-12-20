#include "V2ServerInternal.h"

namespace miga::v2
{
using std::chrono::seconds;

void V2Server::Impl::Start3()
{
    char address[INET_ADDRSTRLEN]{};
    if (!listenAddress || !inet_ntop(AF_INET, &listenAddress, address, sizeof(address)))
        throw std::invalid_argument("transport_3_host");
    if (realm3.empty()) realm3 = address;
    if (!v3::ValidRealm(realm3)) throw std::invalid_argument("turn_realm");
    Random(boot3.data(), boot3.size());
    started3 = Clock::now();
    enable3 = true;
}

bool V2Server::Impl::Daily3(uint16_t port, uint64_t day) const
{
    return port == DailyPort(schedule, day, portStart, portEnd) ||
           (day && port == DailyPort(schedule, day - 1, portStart, portEnd)) ||
           port == DailyPort(schedule, day + 1, portStart, portEnd);
}

bool V2Server::Impl::InUse3(uint16_t port) const
{
    return std::any_of(allocations3.begin(), allocations3.end(), [port](const auto &pair) {
        return pair.first.listener == port;
    });
}

void V2Server::Impl::Remove3(const Endpoint3 &endpoint)
{
    auto it = allocations3.find(endpoint);
    if (it == allocations3.end()) return;
    const auto session = sessions.find(it->second.path.session);
    if (session != sessions.end() && session->second->transport3 && session->second->client == it->second.client)
    {
        auto &s = *session->second;
        if (it->second.recovering)
        {
            ForgetCandidate3(s);
            return;
        }
        ForgetCandidate3(s);
        Close(s);
        sessions.erase(session);
    }
    Erase3(endpoint);
}

void V2Server::Impl::Erase3(const Endpoint3 &endpoint)
{
    auto it = allocations3.find(endpoint);
    if (it == allocations3.end()) return;
    expiry3.erase({it->second.Deadline(), endpoint});
    relays3.erase(it->second.relay);
    if (!it->second.recovering && !it->second.managementOnly) ReleaseSlot(it->second.client);
    allocations3.erase(it);
}

void V2Server::Impl::Revoke3(const Id &client)
{
    std::vector<Endpoint3> affected;
    for (const auto &item : allocations3)
        if (item.second.client == client) affected.push_back(item.first);
    for (const auto &ep : affected) Remove3(ep);
}

void V2Server::Impl::Expire3(Clock::time_point now)
{
    while (!recoveryExpiry3.empty() && recoveryExpiry3.begin()->first <= now)
    {
        const auto it = sessions.find(recoveryExpiry3.begin()->second);
        recoveryExpiry3.erase(recoveryExpiry3.begin());
        if (it != sessions.end() && it->second->recovery3 && it->second->recoveryUntil3 <= now)
            ForgetCandidate3(*it->second);
    }
    while (!replyExpiry3.empty() && replyExpiry3.begin()->first <= now)
    {
        replies3.erase(replyExpiry3.begin()->second);
        replyExpiry3.erase(replyExpiry3.begin());
    }
    while (!expiry3.empty() && expiry3.begin()->first <= now)
    {
        const auto key = expiry3.begin()->second;
        Remove3(key);
    }
}

bool V2Server::Impl::SessionLease::Disconnected() const
{
    if (mirror < 0) return false;
    char byte;
    const auto count = recv(mirror, &byte, 1, MSG_DONTWAIT | MSG_PEEK);
    return count >= 0 || (errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR);
}

std::unique_ptr<V2Server::Impl::SessionLease> V2Server::Impl::AcquireLease(uint32_t ingress) const
{
    auto lease = std::make_unique<SessionLease>();
    if (directory.empty()) return lease; // In-memory protocol fixtures.
    const auto slots = directory + "/slots";
    if (mkdir(slots.c_str(), 0700) && errno != EEXIST) return {};
    const int dir = LockStateDirectory(slots, LOCK_SH);
    if (dir < 0) return {};
    for (unsigned i = 0; i < maxSessions; ++i)
    {
        const int fd = openat(dir, std::to_string(i).c_str(),
                              O_CREAT | O_RDWR | O_NOFOLLOW | O_CLOEXEC, 0600);
        if (fd < 0) continue;
        if (!flock(fd, LOCK_EX | LOCK_NB))
        {
            lease->local = fd;
            break;
        }
        ::close(fd);
    }
    ::close(dir);
    if (lease->local < 0) return {};
    if (!ingress) return lease;

    // Bound cumulative waits within one dispatch batch. Maintenance refreshes
    // the status consumed by the broker once per second (five-second TTL).
    if (nextMaintenance != Clock::time_point{} && Clock::now() > nextMaintenance + seconds(1)) return {};
    sockaddr_un address{};
    address.sun_family = AF_UNIX;
    const auto path = directory + "/slots.sock";
    if (path.size() >= sizeof(address.sun_path)) return {};
    std::memcpy(address.sun_path, path.c_str(), path.size() + 1);
    const int fd = lease->mirror = socket(AF_UNIX, SOCK_STREAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
    if (fd < 0 || connect(fd, reinterpret_cast<sockaddr *>(&address), sizeof(address))) return {};
    const auto query = "miga " + TextIp(ingress) + "\n";
    if (send(fd, query.data(), query.size(), MSG_NOSIGNAL) != ssize_t(query.size())) return {};
    pollfd reply{fd, POLLIN, 0};
    char granted;
    if (poll(&reply, 1, 1500) != 1 || reply.revents != POLLIN ||
        recv(fd, &granted, 1, 0) != 1 || granted != '1' || lease->Disconnected()) return {};
    return lease;
}

bool V2Server::Impl::Full(const ClientRecord &client, BusyReason &reason) const
{
    const auto it = slotsByClient.find(client.id);
    if (client.maxConnections && it != slotsByClient.end() && it->second >= client.maxConnections)
    {
        reason = BusyReason::InvitationLimit;
        return true;
    }
    if (occupiedSlots < maxSessions) return false;
    reason = BusyReason::ServerLimit;
    return true;
}

Bytes V2Server::Impl::Admit3(const Endpoint3 &ep, const Bytes &wire, Clock::time_point now, uint64_t day)
{
    v3::Stun request;
    if (!enable3 || now < started3 || !v3::ParseStun(wire, request) || request.result != v3::Result::Request)
        return {};
    Expire3(now);
    const bool allocate = request.method == v3::Method::Allocate;
    auto it = allocations3.find(ep);
    const bool exists = it != allocations3.end();
    if (!exists && (!allocate || !Daily3(ep.listener, day))) return {};
    const auto elapsed = uint64_t(std::chrono::duration_cast<seconds>(now - started3).count());
    const v3::Address source{ep.ip, ep.port};
    const bool transit = (ep.ip >> 16) == 0x7f25;
    const std::string realm = transit ? "miga.invalid" : realm3;
    v3::Stun response;
    response.method = request.method;
    response.transaction = request.transaction;
    response.result = v3::Result::Success;
    const auto challenge = [&](uint16_t error, const Key *key) {
        v3::Transaction iv;
        Random(iv.data(), iv.size());
        response.error = error;
        response.result = v3::Result::Error;
        response.realm = realm;
        response.nonce = v3::Nonce(boot3, iv, elapsed, source, ep.listener);
        return v3::EncodeStun(response, key);
    };
    if (request.username.empty())
    {
        if (!allocate || !Daily3(ep.listener, day) || !challenges3.Take(100, 200, now)) return {};
        return challenge(401, nullptr);
    }
    if (request.realm != realm) return {};
    v3::Identity identity;
    if (allocate)
    {
        if (!v3::ReadIdentity(privateKey, publicKey, request, identity)) return {};
    }
    else
    {
        if (!exists || request.username != it->second.username) return {};
        identity.client = it->second.client;
    }
    ClientRecord client;
    if (!store.Get(identity.client, client) || client.revoked || !client.Allows(ep.ip) || client.pendingClaim || ((vpnPaused || TransitPaused(client.ingress)) && client.role != ClientRole::Admin))
        return {};
    struct SigningKey
    {
        Key value;
        ~SigningKey() { sodium_memzero(value.data(), value.size()); }
    } signer{v3::IntegrityKey(client.secret, publicKey, request.username, request.realm)};
    const auto &key = signer.value;
    if (!v3::Authenticate(wire, key, request)) return {};
    const Transaction3 tx{ep, request.transaction};
    const auto cache = replies3.find(tx);
    if (cache != replies3.end())
    {
        const auto &saved = cache->second;
        if (saved.input != wire || (saved.requiresAllocation &&
            (!exists || saved.context != it->second.path.allocation))) return {};
        return saved.output;
    }
    if (!v3::CheckNonce(boot3, request.nonce, elapsed, source, ep.listener, allocate))
        return challenge(438, &key);
    if (replies3.size() >= BusyReplyLimit()) return {};
    const auto save = [&](const Bytes &out, const Key *context) {
        replies3.emplace(tx, Cached3{wire, out, context ? *context : Key{}, context != nullptr});
        replyExpiry3.emplace(now + seconds(120), tx);
        return out;
    };
    const auto failure = [&](uint16_t code) {
        response.result = v3::Result::Error;
        response.error = code;
        return save(v3::EncodeStun(response, &key), nullptr);
    };
    if (allocate)
    {
        if (exists || !Daily3(ep.listener, day)) return failure(437);
        Session *recover = nullptr;
        if (identity.generation)
        {
            const auto existing = sessions.find(identity.session);
            if (existing == sessions.end()) return failure(437);
            auto &s = *existing->second;
            if (!s.transport3 || !s.active || s.client != client.id || s.generation != identity.generation ||
                !v3::VerifyRecovery(s.active->channel3->keys.resume, publicKey, identity, request)) return failure(403);
            if (s.recovery3 || s.pending) return failure(486);
            recover = &s;
        }
        BusyReason reason{};
        const bool full = !recover && Full(client, reason);
        if (full && !AllowManagementOnly(client))
            return failure(reason == BusyReason::InvitationLimit ? 486 : 508);
        if (!globalBucket.Take(std::min(maxSessions, 100u), std::min(maxSessions, 100u), now) ||
            (!clientBuckets.count(client.id) && clientBuckets.size() >= 65536) ||
            !clientBuckets[client.id].Take(1, 4, now)) return {};
        uint16_t relay = 49152;
        while (relays3.count(relay))
        {
            if (relay == UINT16_MAX) return failure(508);
            ++relay;
        }
        response.relayed = {transit ? ep.ip : ntohl(listenAddress), relay};
        response.mapped = source;
        const auto reply = v3::EncodeStun(response, &key);
        Allocation3 slot;
        if (!v3::AllocationContext(reply, request, key, publicKey, client.id, slot.path.allocation))
            return {};
        if (recover)
        {
            slot.recovering = true;
            slot.managementOnly = recover->managementOnly;
            slot.path.session = recover->id;
            slot.path.generation = recover->generation;
            slot.path.attempt = identity.attempt;
        }
        else if (full || !(slot.lease = AcquireLease(client.ingress)))
        {
            if (!AllowManagementOnly(client)) return failure(508);
            slot.managementOnly = true;
        }
        slot.client = client.id;
        slot.username = request.username;
        slot.relay = relay;
        slot.reservedUntil = now + seconds(45);
        slot.expires = now + seconds(600);
        const auto added = allocations3.emplace(ep, std::move(slot));
        if (!added.second) return {};
        const auto &created = added.first->second;
        if (recover)
        {
            recover->recovery3 = identity.attempt;
            recover->recoveryUntil3 = created.reservedUntil;
        }
        else if (!created.managementOnly) AddSlot(created.client);
        relays3.insert(relay);
        expiry3.emplace(created.Deadline(), ep);
        return save(reply, &created.path.allocation);
    }
    auto &slot = it->second;
    if (request.method == v3::Method::ChannelBind)
    {
        if (slot.path.channel && (slot.path.channel != request.channel ||
            slot.peer.ip != request.peer.ip || slot.peer.port != request.peer.port)) return failure(400);
        slot.path.channel = request.channel;
        slot.peer = request.peer;
        slot.boundUntil = now + seconds(600);
    }
    else
    {
        response.lifetime = request.lifetime;
        if (!request.lifetime)
        {
            Remove3(ep);
            return save(v3::EncodeStun(response, &key), nullptr);
        }
        expiry3.erase({slot.Deadline(), ep});
        slot.expires = now + seconds(600);
        expiry3.emplace(slot.Deadline(), ep);
    }
    Sync3(slot);
    return save(v3::EncodeStun(response, &key), &slot.path.allocation);
}

bool V2Server::Impl::Dispatch3(int fd, const sockaddr_in &peer, const uint8_t *data, size_t size)
{
    if (size >= 4 && (data[0] >> 4) == 4 && Get16(data + 2) == size - 4 &&
        ChannelInput3(fd, peer, data, size)) return true;
    if (size < 20 || size > v3::MaxControl || Get32(data + 4) != 0x2112a442 ||
        (Get16(data) != 3 && Get16(data) != 4 && Get16(data) != 9)) return false;
    const auto now = Clock::now();
    if ((!ipBuckets.count(peer.sin_addr.s_addr) && ipBuckets.size() >= 4096) ||
        !ipBuckets[peer.sin_addr.s_addr].Take(10, 20, now)) return true;
    const Endpoint3 endpoint{ntohl(peer.sin_addr.s_addr), ntohs(peer.sin_port), AdmissionPort(fd)};
    const auto response = Admit3(endpoint, Bytes(data, data + size), now, uint64_t(std::time(nullptr)) / 86400);
    if (!response.empty()) Send(fd, peer, response);
    return true;
}
}
