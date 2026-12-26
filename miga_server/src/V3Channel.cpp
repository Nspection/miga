#include "V2ServerInternal.h"

namespace miga::v2
{
namespace
{
template<class T> void Append3(Bytes &out, const T &value)
{
    out.insert(out.end(), value.begin(), value.end());
}
}

void V2Server::Impl::ForgetCandidate3(Session &s)
{
    if (!s.recovery3) return;
    Retire(s.pending);
    recoveryExpiry3.erase({s.recoveryUntil3, s.id});
    s.recovery3.reset();
    for (const auto &entry : allocations3)
        if (entry.second.recovering && entry.second.path.session == s.id)
        {
            Erase3(entry.first);
            break;
        }
}

bool V2Server::Impl::Resume3(Allocation3 &slot, Session &s, int fd, const sockaddr_in &peer, const Bytes &input)
{
    if (!s.active || s.pending || s.generation == UINT64_MAX || (!slot.active && !slot.recovering)) return false;
    const auto now = Clock::now();
    if (slot.recovering != bool(s.recovery3) || (s.recovery3 && now >= s.recoveryUntil3)) return false;
    ClientRecord client;
    if (!store.Get(slot.client, client) || client.revoked || !client.Allows(ntohl(peer.sin_addr.s_addr)) || client.pendingClaim || ((vpnPaused || TransitPaused(client.ingress)) && client.role != ClientRole::Admin))
        return false;
    Invitation inv;
    inv.serverKey = publicKey;
    inv.clientId = slot.client;
    inv.clientSecret = client.secret;
    v3::Greeting request;
    auto &active = *s.active->channel3;
    if (!v3::ReadGreeting(inv, slot.path, v3::Direction::ToServer, input, &active.keys.resume, request) ||
        request.stage != v3::Stage::Resume || (s.recovery3 && request.attempt != *s.recovery3) ||
        request.attempt == active.path.attempt) return false;
    NoiseHandshake noise;
    v3::NoisePayload info;
    Bytes payload;
    if (!noise.Start(false, publicKey, &privateKey) || !noise.Read(request.noise, payload) ||
        !v3::ReadNoisePayload(request.stage, payload, info) || info.client != s.client ||
        info.context != slot.path.allocation || info.session != s.id || info.attempt != request.attempt ||
        info.generation != s.generation) return false;
    auto pending = std::make_shared<Socket>();
    pending->fd = fcntl(fd, F_DUPFD_CLOEXEC, 0);
    if (pending->fd < 0) return false;
    pending->port = AdmissionPort(fd);
    pending->peer = peer;
    pending->transitPaused = s.managementOnly || TransitPaused(client.ingress);
    pending->channel3 = std::make_unique<Channel3>();
    auto &candidate = *pending->channel3;
    candidate.hello = input;
    candidate.path = slot.path;
    candidate.path.generation = s.generation + 1;
    candidate.path.attempt = request.attempt;
    v3::NoisePayload reply;
    reply.session = s.id;
    reply.generation = candidate.path.generation;
    reply.attempt = request.attempt;
    reply.capabilities = info.capabilities & (v3::Diagnostics | v3::Administration | (ipv6 ? v3::Ipv6 : 0));
    candidate.capabilities = reply.capabilities;
    Random(reply.secret.data(), reply.secret.size());
    Random(reply.challenge.data(), reply.challenge.size());
    pending->challenge = reply.challenge;
    reply.addresses.assign(s.addresses.begin(), s.addresses.end());
    v3::Greeting response;
    response.stage = v3::Stage::OpenReply;
    response.attempt = request.attempt;
    Bytes encoded = v3::EncodeNoisePayload(response.stage, reply);
    Key hash{};
    const bool ok = !encoded.empty() && noise.Write(encoded, response.noise) && noise.Hash(hash);
    sodium_memzero(encoded.data(), encoded.size());
    if (!ok) return false;
    candidate.keys = v3::DeriveKeys(reply.secret, hash, s.client, candidate.path);
    Id salt{};
    Random(salt.data(), salt.size());
    candidate.helloReply = v3::SealGreeting(inv, candidate.path, response, salt, nullptr);
    if (candidate.helloReply.empty()) return false;
    if (!s.recovery3)
    {
        s.recovery3 = request.attempt;
        s.recoveryUntil3 = now + std::chrono::seconds(45);
        recoveryExpiry3.emplace(s.recoveryUntil3, s.id);
    }
    candidate.until = std::min({s.recoveryUntil3, slot.Deadline(), slot.boundUntil}).time_since_epoch().count();
    s.pending = pending;
    return Send(fd, peer, candidate.helloReply);
}

void V2Server::Impl::Disconnect3(const Id &id)
{
    for (const auto &entry : allocations3)
        if (!entry.second.recovering && entry.second.path.session == id)
        {
            Remove3(entry.first);
            Publish();
            return;
        }
}

void V2Server::Impl::Sync3(Allocation3 &slot)
{
    const auto found = sessions.find(slot.path.session);
    if (found == sessions.end() || !found->second->transport3) return;
    auto &s = *found->second;
    auto socket = slot.active ? s.active : s.pending;
    if (socket && socket->channel3 && socket->channel3->path.allocation == slot.path.allocation)
        socket->channel3->until = std::min(slot.boundUntil, slot.Deadline()).time_since_epoch().count();
}

void V2Server::Impl::Activate3(const AllocationKey3 &ep, Allocation3 &slot, Session &s)
{
    expiry3.erase({slot.Deadline(), ep});
    if (slot.recovering)
    {
        const auto old = std::find_if(allocations3.begin(), allocations3.end(), [&](const auto &item) {
            return item.second.path.session == s.id && item.second.active;
        });
        if (old == allocations3.end()) throw std::logic_error("missing_recovery_slot");
        slot.lease = std::move(old->second.lease);
        slot.device = old->second.device;
        slot.purpose = old->second.purpose;
        old->second.recovering = true; // Erase the old path without releasing the transferred slot.
        Erase3(old->first);
        slot.recovering = false;
    }
    if (!slot.managementOnly && slot.device != Key{})
        ActivateDeviceChannel(slot.client, slot.device, slot.purpose, ep);
    if (slot.managementPredecessor != Id{})
    {
        const auto old = std::find_if(allocations3.begin(), allocations3.end(), [&](const auto &entry) {
            return entry.second.active && entry.second.path.session == slot.managementPredecessor;
        });
        if (old != allocations3.end()) Remove3(old->first);
    }
    TakeReplacementAddresses(s);
    if (!s.active) s.diagnosticIdentity = slot.diagnosticIdentity;
    slot.path = s.pending->channel3->path;
    recoveryExpiry3.erase({s.recoveryUntil3, s.id});
    s.recovery3.reset();
    slot.active = true;
    expiry3.emplace(slot.Deadline(), ep);
    if (s.active && s.diagnosticIdentity) diagnostics.Revoke(s.diagnosticIdentity);
    Retire(s.active);
    s.active = std::move(s.pending);
    auto &socket = *s.active;
    s.generation = slot.path.generation;
    socket.diagnosticIdentity = s.diagnosticIdentity;
    socket.adminSession = s.id;
    socket.adminGeneration = s.generation;
    socket.bound = true;
    Sync3(slot);
    socket.enabled = true;
    dataSnapshotDirty = true;
    Publish();
}

bool V2Server::Impl::Output3(Socket &socket, const uint8_t *data, size_t size, Bytes &wire)
{
    return Seal3(socket, data, size, wire) && SendDataToClient(socket, wire);
}

bool V2Server::Impl::Seal3(Socket &socket, const uint8_t *data, size_t size, Bytes &wire)
{
    auto &channel = *socket.channel3;
    if (Clock::now().time_since_epoch().count() >= channel.until.load()) return false;
    auto number = channel.output.load();
    do
    {
        if (number == UINT32_MAX) return false;
    } while (!channel.output.compare_exchange_weak(number, number + 1));
    return v3::SealPacket(channel.keys.toClient, channel.path, v3::Direction::ToClient, number + 1,
                          data, size, wire);
}

bool V2Server::Impl::Hello3(Allocation3 &slot, int fd, const sockaddr_in &peer, const Bytes &input)
{
    Invitation inv;
    ClientRecord client;
    if (!store.Get(slot.client, client) || client.revoked || !client.Allows(ntohl(peer.sin_addr.s_addr)) || client.pendingClaim || ((vpnPaused || TransitPaused(client.ingress)) && client.role != ClientRole::Admin))
        return false;
    inv.serverKey = publicKey;
    inv.clientId = client.id;
    inv.clientSecret = client.secret;
    v3::Greeting hello;
    const auto *device = slot.device == Key{} ? nullptr : &slot.device;
    if (!v3::ReadGreeting(inv, slot.path, v3::Direction::ToServer, input, nullptr, hello, device) ||
        hello.stage != v3::Stage::Hello || (device && hello.attempt != slot.path.attempt)) return false;
    NoiseHandshake noise;
    v3::NoisePayload request;
    Bytes payload;
    if (!noise.Start(false, publicKey, &privateKey) || !noise.Read(hello.noise, payload) ||
        !v3::ReadNoisePayload(hello.stage, payload, request) || request.client != slot.client ||
        request.context != slot.path.allocation || request.attempt != hello.attempt) return false;
    auto session = std::make_unique<Session>();
    auto &s = *session;
    Random(s.id.data(), s.id.size());
    if (sessions.count(s.id) || s.id == Id{}) return false;
    s.transport3 = true;
    s.managementOnly = slot.managementOnly;
    s.client = slot.client;
    if (!slot.managementOnly) s.deviceKey = slot.device;
    s.ingress = client.ingress;
    s.pending = std::make_shared<Socket>();
    auto &socket = *s.pending;
    socket.fd = fcntl(fd, F_DUPFD_CLOEXEC, 0);
    if (socket.fd < 0) return false;
    socket.peer = peer;
    socket.transitPaused = s.managementOnly || TransitPaused(client.ingress);
    socket.port = AdmissionPort(fd);
    socket.channel3 = std::make_unique<Channel3>();
    auto &channel = *socket.channel3;
    auto path = slot.path;
    path.session = s.id;
    path.generation = 1;
    path.attempt = request.attempt;
    channel.path = path;
    channel.hello = input;
    v3::NoisePayload reply;
    reply.session = s.id;
    reply.generation = path.generation;
    reply.attempt = path.attempt;
    reply.capabilities = request.capabilities & (v3::Diagnostics | v3::Administration | (ipv6 ? v3::Ipv6 : 0));
    channel.capabilities = reply.capabilities;
    Random(reply.secret.data(), reply.secret.size());
    Random(reply.challenge.data(), reply.challenge.size());
    socket.challenge = reply.challenge;
    const auto *previous = s.deviceKey == Key{} ? nullptr : PreviousDeviceChannel(s.client, slot.device, slot.purpose);
    if (!previous && slot.managementPredecessor != Id{})
    {
        const auto old = sessions.find(slot.managementPredecessor);
        if (old != sessions.end()) previous = old->second.get();
    }
    for (const auto &address : request.addresses)
    {
        const auto assigned = ReserveReplacementAddress(s, previous, address.first);
        if (!assigned)
        {
            Close(s);
            return false;
        }
        reply.addresses.emplace_back(address.first, assigned);
    }
    slot.diagnosticIdentity = reply.addresses.front().second;
    v3::Greeting response;
    response.stage = v3::Stage::HelloReply;
    response.attempt = path.attempt;
    Bytes encoded = v3::EncodeNoisePayload(response.stage, reply);
    const bool complete = !encoded.empty() && noise.Write(encoded, response.noise) && noise.Hash(s.handshake);
    sodium_memzero(encoded.data(), encoded.size());
    if (!complete)
    {
        Close(s);
        return false;
    }
    channel.keys = v3::DeriveKeys(reply.secret, s.handshake, s.client, path);
    Id salt{};
    Random(salt.data(), salt.size());
    channel.helloReply = v3::SealGreeting(inv, path, response, salt, nullptr);
    if (channel.helloReply.empty())
    {
        Close(s);
        return false;
    }
    slot.path = path;
    sessions.emplace(path.session, std::move(session));
    Sync3(slot);
    return Send(fd, peer, channel.helloReply);
}

void V2Server::Impl::FromClient3(Socket &socket, Bytes &plain)
{
    if (vpnPaused || socket.transitPaused || !socket.enabled.load()) return;
    const bool v6 = (plain.front() >> 4) == 6;
    const auto id = Get32(plain.data() + (v6 ? 20 : 12));
    const auto owner = destinations.find(id);
    if (owner == destinations.end() || owner->second->active.get() != &socket) return;
    if (v6)
    {
        const auto source = Virtual6(id);
        if (!ipv6 || !(socket.channel3->capabilities & v3::Ipv6) || (plain[24] & 0xe0) != 0x20 ||
            !std::equal(source.begin(), source.end(), plain.begin() + 8)) return;
    }
    if (v3::IsRouteEcho(plain)) {
        Bytes wire;
        Output3(socket, plain.data(), plain.size(), wire);
        return;
    }
    const auto received = Clock::now();
    socket.channel3->tcp.Received(plain, received);
    socket.received.store(received.time_since_epoch().count(), std::memory_order_relaxed);
    socket.accepted.fetch_add(1, std::memory_order_relaxed);
    if (v6 || (!diagnostics.active.load(std::memory_order_relaxed) &&
               !diagnostics.load.enabled.load(std::memory_order_relaxed)))
    {
        tun.Write(plain.data(), plain.size());
        return;
    }
    const auto identity = socket.diagnosticIdentity;
    if (diagnostics.Echo(plain.data(), plain.size(), identity, [&](uint8_t *p, size_t n) {
        Bytes wire;
        return Output3(socket, p, n, wire);
    })) return;
    diagnostics.LoadPacket(miga::diagnostics::LoadCounters::ServerReceived, plain.data(), plain.size(), identity);
    const auto watch = diagnostics.Outbound(plain.data(), plain.size(), identity);
    if (watch && !(Get16(plain.data() + 6) & 0x1fff))
        diagnostics.TunMapped(watch, Get16(plain.data() + (plain[0] & 15) * 4));
    const bool written = tun.Write(plain.data(), plain.size());
    diagnostics.TunWritten(watch, written, plain.data(), plain.size());
    diagnostics.LoadPacket(miga::diagnostics::LoadCounters::TunWritten, plain.data(), plain.size(), identity, written);
}

void V2Server::Impl::Control3(const AllocationKey3 &ep, Allocation3 &slot, Session &s,
                              const std::shared_ptr<Socket> &sock, const Bytes &input, const Bytes &plain)
{
    auto &socket = *sock;
    auto &channel = *socket.channel3;
    const bool active = s.active == sock;
    const auto type = v3::Type(plain.front());
    Bytes out, wire;
    const auto reply = [&](v3::Type code, size_t count) {
        out.push_back(uint8_t(code));
        out.insert(out.end(), plain.begin() + 1, plain.begin() + 1 + count);
    };
    switch (type)
    {
    case v3::Type::EchoSupport:
        if (!active) return;
        reply(v3::Type::EchoSupported, 16);
        break;
    case v3::Type::Bind:
        if (active || channel.prepared || sodium_memcmp(socket.challenge.data(), plain.data() + 25, 32)) return;
        reply(v3::Type::Prepared, 24);
        channel.prepared = true;
        channel.binding = input;
        Output3(socket, out.data(), out.size(), channel.preparedReply);
        return;
    case v3::Type::Probe:
        if (!channel.prepared) return;
        std::copy_n(plain.data() + 25, 16, channel.token.data());
        Random(channel.receipt.data(), 16);
        channel.probed = true;
        reply(v3::Type::ProbeReply, 40);
        Append3(out, channel.receipt);
        channel.probe = input;
        Output3(socket, out.data(), out.size(), channel.probeReply);
        return;
    case v3::Type::Commit: {
        if (active || !channel.probed || s.pending != sock || s.generation + 1 != channel.path.generation ||
            (s.recovery3 && (*s.recovery3 != channel.path.attempt || Clock::now() >= s.recoveryUntil3)) ||
            sodium_memcmp(channel.token.data(), plain.data() + 25, 16) ||
            sodium_memcmp(channel.receipt.data(), plain.data() + 41, 16)) return;
        ClientRecord client;
        if (!store.Get(s.client, client) || client.revoked || client.pendingClaim ||
            !client.Allows(ep.endpoint.ip) || ((vpnPaused || TransitPaused(client.ingress)) && client.role != ClientRole::Admin) ||
            (slot.lease && slot.lease->Disconnected()) || Clock::now() >= slot.Deadline()) return;
        const auto previous = s.active;
        Activate3(ep, slot, s);
        channel.commit = input;
        reply(v3::Type::Committed, 24);
        Put16(out, channel.capabilities);
        if (Output3(socket, out.data(), out.size(), channel.committed) && !vpnPaused && !socket.transitPaused && previous && previous->channel3)
        {
            auto &old = *previous->channel3;
            old.tcp.Recover(old.keys.toClient, old.path, Clock::now(), [&](const Bytes &packet) {
                const bool v6 = (packet.front() >> 4) == 6;
                if (v6 && !(channel.capabilities & v3::Ipv6)) return;
                const auto route = destinations.find(Get32(packet.data() + (v6 ? 36 : 16)));
                if (route != destinations.end() && route->second->active == sock)
                    Output3(socket, packet.data(), packet.size(), wire);
            });
        }
        return;
    }
    case v3::Type::Status:
        if (!channel.prepared) return;
        reply(v3::Type::StatusReply, 40);
        out.push_back(active ? 2 : 1);
        Put16(out, channel.capabilities);
        break;
    case v3::Type::Close:
        reply(v3::Type::Closed, 16);
        Output3(socket, out.data(), out.size(), wire);
        if (!active && s.recovery3) ForgetCandidate3(s);
        else Remove3(ep);
        Publish();
        return;
    case v3::Type::AddAddress: {
        if (!active || s.recovery3) return;
        const auto address = Address(s, Get32(plain.data() + 17));
        if (!address) return;
        reply(v3::Type::AddressReply, 20);
        Put32(out, address);
        Publish();
        break;
    }
    case v3::Type::DiagnosticOpen: {
        if (!active || !(channel.capabilities & v3::Diagnostics)) return;
        auto grant = diagnostics.Authorize(s.diagnosticIdentity);
        if (grant.empty()) return;
        reply(v3::Type::DiagnosticReply, 16);
        Append3(out, grant);
        break;
    }
    case v3::Type::AdminRequest: {
        if (!active || !(channel.capabilities & v3::Administration)) return;
        const auto now = Clock::now();
        if (!socket.adminRate.Take(12, 16, now)) return;
        AdminRecord request;
        std::copy_n(plain.data() + 1, 16, request.operation.data());
        request.replyBudget = Get16(plain.data() + 17);
        request.payload.assign(plain.begin() + 21, plain.end());
        std::unique_lock lock(adminQueueMutex, std::try_to_lock);
        if (lock && adminQueue.size() < SessionAdminQueueLimit)
            adminQueue.push_back({sock, std::move(request), now});
        return;
    }
    default: return;
    }
    Output3(socket, out.data(), out.size(), wire);
}

bool V2Server::Impl::ChannelInput3(int fd, const sockaddr_in &peer, const uint8_t *data, size_t size)
{
    const Endpoint3 ep{ntohl(peer.sin_addr.s_addr), ntohs(peer.sin_port), AdmissionPort(fd)};
    const auto channel = Get16(data);
    bool matched = false;
    // Try protected records on both paths before spending a handshake token.
    // The client can pick the same channel number on the same UDP endpoint.
    for (bool greetingOnly : {false, true})
    {
        if (greetingOnly && (!matched || size > v3::MaxControl)) break;
        auto allocation = allocations3.lower_bound({ep, 0});
        while (allocation != allocations3.end() && allocation->first.endpoint == ep)
        {
            const auto key = allocation->first;
            if (channel == allocation->second.path.channel)
            {
                matched = true;
                if (AllocationInput3(key, allocation->second, fd, peer, data, size, greetingOnly)) return true;
            }
            allocation = allocations3.upper_bound(key);
        }
    }
    return matched;
}

bool V2Server::Impl::AllocationInput3(const AllocationKey3 &ep, Allocation3 &slot, int fd,
                                      const sockaddr_in &peer, const uint8_t *data, size_t size, bool greetingOnly)
{
    const auto now = Clock::now();
    if (now >= slot.Deadline() || now >= slot.boundUntil) return false;
    const auto found = sessions.find(slot.path.session);
    if (found == sessions.end())
    {
        return greetingOnly && !slot.path.generation && clientBuckets[slot.client].Take(2, 8, now) &&
            Hello3(slot, fd, peer, Bytes(data, data + size));
    }
    auto &session = *found->second;
    if (!session.transport3 || session.client != slot.client) return false;
    if (session.recovery3 && now >= session.recoveryUntil3)
    {
        const bool wasCandidate = slot.recovering;
        ForgetCandidate3(session);
        if (wasCandidate) return false;
    }
    if (greetingOnly)
        return !session.pending && size >= 135 && clientBuckets[slot.client].Take(2, 8, now) &&
            Resume3(slot, session, fd, peer, Bytes(data, data + size));
    const auto receive = [&](const std::shared_ptr<Socket> &socket) {
        if (!socket || !socket->channel3 || slot.path.allocation != socket->channel3->path.allocation) return false;
        auto &channel = *socket->channel3;
        const auto duplicate = [&](const Bytes &input, const Bytes &reply) {
            if (input.size() != size || !std::equal(input.begin(), input.end(), data)) return false;
            if (!reply.empty()) Send(fd, peer, reply);
            return true;
        };
        if (size <= v3::MaxControl &&
            ((socket == session.pending && (duplicate(channel.hello, channel.helloReply) ||
                                            duplicate(channel.binding, channel.preparedReply))) ||
             duplicate(channel.probe, channel.probeReply) || duplicate(channel.commit, channel.committed))) return true;
        auto &plain = incoming3;
        if (!v3::OpenPacket(channel.keys.toServer, channel.path, v3::Direction::ToServer, data, size,
                            channel.replay, plain)) return false;
        if ((plain[0] >> 4) == 4 || (plain[0] >> 4) == 6)
        {
            if (socket == session.active) FromClient3(*socket, plain);
        }
        else
        {
            auto held = socket;
            Control3(ep, slot, session, held, Bytes(data, data + size), plain);
        }
        return true;
    };
    return receive(session.active) || receive(session.pending);
}
}
