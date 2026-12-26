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

void V2Server::Impl::CloseDeviceChannel(const DeviceChannel &channel)
{
    if (const auto *ep = std::get_if<Endpoint3>(&channel))
        Remove3(*ep);
    else
    {
        const auto session = sessions.find(std::get<Id>(channel));
        if (session == sessions.end()) return;
        Close(*session->second);
        sessions.erase(session);
    }
}

void V2Server::Impl::RegisterDeviceChannel(const Id &client, const Key &device, const Id &purpose,
                                         const DeviceChannel &channel, const std::shared_ptr<SessionLease> &lease)
{
    auto [seat, added] = deviceSeats.try_emplace({client, device});
    if (added)
    {
        seat->second.lease = lease;
        AddSlot(client);
    }
    auto &path = seat->second.purposes[purpose];
    const auto superseded = path.pending;
    path.pending = channel;
    if (superseded && !(*superseded == channel)) CloseDeviceChannel(*superseded);
}

void V2Server::Impl::DropDeviceChannel(const Id &client, const Key &device, const Id &purpose, const DeviceChannel &channel)
{
    const auto seat = deviceSeats.find({client, device});
    if (seat == deviceSeats.end()) throw std::logic_error("missing_device_seat");
    const auto path = seat->second.purposes.find(purpose);
    if (path == seat->second.purposes.end()) throw std::logic_error("missing_device_purpose");
    if (path->second.active == channel) path->second.active.reset();
    if (path->second.pending == channel) path->second.pending.reset();
    if (!path->second.active && !path->second.pending) seat->second.purposes.erase(path);
    if (seat->second.purposes.empty())
    {
        deviceSeats.erase(seat);
        ReleaseSlot(client);
    }
}

void V2Server::Impl::ActivateDeviceChannel(const Id &client, const Key &device, const Id &purpose, const DeviceChannel &channel)
{
    auto &path = deviceSeats.at({client, device}).purposes.at(purpose);
    const auto superseded = path.active;
    if (path.pending == channel) path.pending.reset();
    path.active = channel;
    if (superseded && !(*superseded == channel)) CloseDeviceChannel(*superseded);
}

const V2Server::Impl::Session *V2Server::Impl::PreviousDeviceChannel(const Id &client, const Key &device, const Id &purpose) const
{
    const auto seat = deviceSeats.find({client, device});
    if (seat == deviceSeats.end()) return nullptr;
    const auto path = seat->second.purposes.find(purpose);
    if (path == seat->second.purposes.end() || !path->second.active) return nullptr;
    const auto &channel = *path->second.active;
    const auto *ep = std::get_if<Endpoint3>(&channel);
    return sessions.at(ep ? allocations3.at(*ep).path.session : std::get<Id>(channel)).get();
}

uint32_t V2Server::Impl::ReserveReplacementAddress(Session &session, const Session *previous, uint32_t local)
{
    if (previous)
    {
        const auto existing = previous->addresses.find(local);
        if (existing != previous->addresses.end())
        {
            session.replacementAddresses.emplace(local, ReplacementAddress{existing->second, previous->id});
            return existing->second;
        }
    }
    return Address(session, local);
}

void V2Server::Impl::TakeReplacementAddresses(Session &session)
{
    for (const auto &[local, replacement] : session.replacementAddresses)
    {
        const auto retired = std::find_if(retiredAddresses.begin(), retiredAddresses.end(),
            [&](const auto &entry) {
                return entry.address == replacement.address && entry.previousSession == replacement.previousSession;
            });
        if (retired == retiredAddresses.end()) throw std::logic_error("missing_replaced_address");
        retiredAddresses.erase(retired);
        session.addresses.emplace(local, replacement.address);
        destinations[replacement.address] = &session;
    }
    session.replacementAddresses.clear();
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
    const auto &slot = it->second;
    for (auto reply = replies3.lower_bound({endpoint, {}});
         reply != replies3.end() && reply->first.first == endpoint;)
    {
        auto &saved = reply->second;
        if (!saved.requiresAllocation || saved.context != slot.path.allocation)
        {
            ++reply;
            continue;
        }
        if (saved.allocation)
        {
            // The old nonce can still be presented. Keep its transaction as
            // a tombstone, without an Allocate reply for the retired path.
            Bytes{}.swap(saved.input);
            Bytes{}.swap(saved.output);
            ++reply;
        }
        else
        {
            replyExpiry3.erase({saved.until, reply->first});
            reply = replies3.erase(reply);
        }
    }
    if (!slot.recovering && !slot.managementOnly)
    {
        if (slot.device == Key{}) ReleaseSlot(slot.client);
        else DropDeviceChannel(slot.client, slot.device, slot.purpose, endpoint);
    }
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
        response.nonce = v3::Nonce(boot3, iv, elapsed, source, ep.listener, true, ++challengeSequence3);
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
    uint64_t nonceSequence = 0;
    if (!v3::CheckNonce(boot3, request.nonce, elapsed, source, ep.listener, allocate, &nonceSequence))
        return challenge(438, &key);
    const auto replyLimit = std::min<size_t>(65536, std::max<size_t>(512, size_t(maxSessions) * 256));
    const auto controlLimit = replyLimit - (std::min<size_t>(100, maxSessions) * 96 + 64);
    const bool setup = allocate || (request.method == v3::Method::ChannelBind && !it->second.path.channel);
    const auto save = [&](const Bytes &out, const Key *context, bool denied = false) {
        const auto limit = denied ? BusyReplyLimit() : setup ? replyLimit : controlLimit;
        if (replies3.size() >= limit) return out;
        const auto until = now + seconds(allocate ? 60 : 120);
        replies3.emplace(tx, Cached3{wire, out, context ? *context : Key{}, context != nullptr, allocate, until});
        replyExpiry3.emplace(until, tx);
        return out;
    };
    const auto failure = [&](uint16_t code) {
        response.result = v3::Result::Error;
        response.error = code;
        return save(v3::EncodeStun(response, &key), nullptr, true);
    };
    const bool close = request.method == v3::Method::Refresh && !request.lifetime;
    if (!close && replies3.size() >= (setup ? replyLimit : controlLimit)) return {};
    if (allocate)
    {
        const bool replaceEndpoint = exists && identity.device != Key{} && !identity.generation &&
            !it->second.recovering && it->second.client == client.id && it->second.device == identity.device &&
            it->second.purpose == identity.purpose && nonceSequence > it->second.admissionSequence;
        if ((exists && !replaceEndpoint) || !Daily3(ep.listener, day)) return failure(437);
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
        auto seat = identity.device == Key{} ? deviceSeats.end() : deviceSeats.find({client.id, identity.device});
        if (seat != deviceSeats.end())
        {
            if (seat->second.lease->Disconnected()) return failure(508);
            const auto purpose = seat->second.purposes.find(identity.purpose);
            if (purpose == seat->second.purposes.end())
            {
                if (seat->second.purposes.size() >= DevicePurposeLimit(client)) return failure(508);
            }
        }
        BusyReason reason{};
        const bool full = !recover && seat == deviceSeats.end() && Full(client, reason);
        if (full && !AllowManagementOnly(client))
            return failure(reason == BusyReason::InvitationLimit ? 486 : 508);
        if (!globalBucket.Take(std::min(maxSessions, 100u), std::min(maxSessions, 100u), now) ||
            (!clientBuckets.count(client.id) && clientBuckets.size() >= 65536) ||
            !clientBuckets[client.id].Take(1, 4, now)) return {};
        uint16_t relay = replaceEndpoint ? it->second.relay : 49152;
        while (!replaceEndpoint && relays3.count(relay))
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
        else if (seat != deviceSeats.end()) slot.lease = seat->second.lease;
        else if (full || !(slot.lease = AcquireLease(client.ingress)))
        {
            if (!AllowManagementOnly(client)) return failure(508);
            slot.managementOnly = true;
        }
        slot.client = client.id;
        slot.device = identity.device;
        slot.purpose = identity.purpose;
        slot.admissionSequence = nonceSequence;
        if (slot.device != Key{}) slot.path.attempt = identity.attempt;
        slot.username = request.username;
        slot.relay = relay;
        slot.reservedUntil = now + seconds(45);
        slot.expires = now + seconds(600);
        if (replaceEndpoint)
        {
            auto &old = it->second;
            slot.reusableAddresses = std::move(old.reusableAddresses);
            const auto session = sessions.find(old.path.session);
            if (session != sessions.end())
            {
                auto &s = *session->second;
                ForgetCandidate3(s);
                if (s.active)
                    for (const auto &[local, address] : s.addresses)
                        slot.reusableAddresses.insert_or_assign(local, ReplacementAddress{address, s.id});
                slot.reusableAddresses.insert(s.replacementAddresses.begin(), s.replacementAddresses.end());
                Close(s);
                sessions.erase(session);
                Publish();
            }
            // The new allocation uses the same lease. Remove the retired endpoint
            // without releasing its shared device seat.
            if (!old.managementOnly)
            {
                auto &purpose = seat->second.purposes.at(old.purpose);
                const DeviceChannel retired = ep;
                if (purpose.active == retired) purpose.active.reset();
                if (purpose.pending == retired) purpose.pending.reset();
                old.recovering = true;
            }
            Erase3(ep);
        }
        const auto added = allocations3.emplace(ep, std::move(slot));
        if (!added.second) return {};
        const auto &created = added.first->second;
        if (recover)
        {
            recover->recovery3 = identity.attempt;
            recover->recoveryUntil3 = created.reservedUntil;
        }
        else if (!created.managementOnly)
        {
            if (created.device == Key{}) AddSlot(created.client);
            else RegisterDeviceChannel(created.client, created.device, created.purpose, ep, created.lease);
        }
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
