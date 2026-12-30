#include "runtime/SyntheticDnsResolver.h"
#include <sodium/randombytes.h>
#include "LogFormat.h"

namespace miga::runtime {
namespace {
constexpr auto retryDelay = std::chrono::seconds(2);
constexpr auto queryLifetime = std::chrono::seconds(4);
constexpr size_t upstreamUdpSize = 1232;
constexpr size_t maxQueries = 2048;
constexpr size_t maxListeners = 512;
constexpr size_t maxCachedAnswers = 2048;

bool Public(uint32_t address) {
    return address >= 0x01000000 && address < 0xe0000000 && !Local(address) &&
        !SyntheticDnsStore::Contains(address) && (address & 0xffc00000) != 0x64400000;
}

std::span<const uint8_t> Payload(const Packet& packet) {
    const auto offset = packet.view.header;
    const auto* bytes = packet.bytes->data();
    if (packet.view.tuple.protocol != 17 || offset + 8 > packet.view.length) return {};
    const auto length = Read16(bytes + offset + 4);
    if (length < 8 || offset + length > packet.view.length) return {};
    return {bytes + offset + 8, size_t(length) - 8};
}

Packet MakePacket(const PacketContext& address, const SocketTuple& tuple, bool outbound,
    std::span<const uint8_t> payload, PacketBufferPool& buffers, Clock::time_point now) {
    const size_t header = tuple.ipv6 ? 40 : 20;
    const auto udpLength = static_cast<uint16_t>(8 + payload.size());
    std::vector<uint8_t> bytes(header + udpLength);
    if (tuple.ipv6) {
        bytes[0] = 0x60;
        Write16(bytes.data() + 4, udpLength);
        bytes[6] = 17;
        bytes[7] = 64;
        std::copy(tuple.local6.begin(), tuple.local6.end(), bytes.begin() + 8);
        std::copy(tuple.remote6.begin(), tuple.remote6.end(), bytes.begin() + 24);
    } else {
        bytes[0] = 0x45;
        bytes[8] = 64;
        bytes[9] = 17;
        Write16(bytes.data() + 2, static_cast<uint16_t>(bytes.size()));
        Write32(bytes.data() + 12, tuple.localIp);
        Write32(bytes.data() + 16, tuple.remoteIp);
    }
    Write16(bytes.data() + header, tuple.localPort);
    Write16(bytes.data() + header + 2, tuple.remotePort);
    Write16(bytes.data() + header + 4, udpLength);
    std::copy(payload.begin(), payload.end(), bytes.begin() + header + 8);
    Packet packet{buffers.Copy(bytes.data(), bytes.size()), address, {}, now};
    packet.address.Outbound = outbound;
    packet.address.IPv6 = tuple.ipv6;
    packet.address.Loopback = (tuple.localIp >> 24) == 127 && (tuple.remoteIp >> 24) == 127;
    packet.view.Read(bytes.data(), bytes.size());
    return packet;
}

bool Ready(const Configuration& config, size_t id) {
    if (!id) return true;
    const auto server = config.ById(id);
    return server && server->transport->ReadyForDns();
}

bool Qualified(const std::string& name) {
    return name.find('.') != std::string::npos && !name.ends_with(".local") &&
        !name.ends_with(".localhost") && !name.ends_with(".home.arpa");
}
}

size_t SyntheticDnsResolver::KeyHash::operator()(const Key& key) const {
    return key.interfaceIndex ^ std::hash<std::string>{}(key.name) ^ (key.server * 0x9e3779b9) ^
        (size_t(key.upstream) * 0x85ebca6b) ^ (size_t(key.source) * 0xc2b2ae35);
}

SyntheticDnsResolver::~SyntheticDnsResolver() { Stop(); }

void SyntheticDnsResolver::Start() {
    if (Port()) return;
    socket_ = ::socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (socket_ != INVALID_SOCKET) {
        BOOL exclusive = TRUE;
        sockaddr_in local{};
        local.sin_family = AF_INET;
        int length = sizeof(local);
        if (setsockopt(socket_, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, reinterpret_cast<char*>(&exclusive), sizeof(exclusive)) == 0 &&
            bind(socket_, reinterpret_cast<const sockaddr*>(&local), length) == 0 &&
            getsockname(socket_, reinterpret_cast<sockaddr*>(&local), &length) == 0) {
            port_ = ntohs(local.sin_port);
        } else {
            closesocket(socket_);
            socket_ = INVALID_SOCKET;
        }
    }
}

void SyntheticDnsResolver::Stop() {
    if (socket_ != INVALID_SOCKET) closesocket(socket_);
    socket_ = INVALID_SOCKET;
    port_ = 0;
    listeners_ = 0;
    speculative_.clear();
    revision_ = 0;
    dnsPolicyVersion_ = 0;
    retired_.clear();
    retirement_.Clear();
    version_ = 0;
    routes_ = nullptr;
    queries_.clear();
    deadlines_.Clear();
    pending_.clear();
    lookups_.clear();
    cache_.clear();
    contexts_.clear();
    wakeups_.clear();
}

std::optional<uint32_t> SyntheticDnsResolver::Preflight(bool enabled) {
    if (!enabled) return store_.LastAllocated();
    Start();
    return Port() ? std::optional<uint32_t>{0xc613ffff} : std::nullopt;
}

bool SyntheticDnsResolver::Configure(const Configuration& config) {
    const bool enabled = config.dnsResolverEnabled && !config.fullRoutingServerId && Port();
    if (version_ != config.version) {
        version_ = config.version;
        const auto now = Clock::now();
        while (!queries_.empty()) Retire(queries_.begin()->first, now);
        deadlines_.Clear();
        pending_.clear();
        lookups_.clear();
        cache_.clear();
        if (!enabled) contexts_.clear();
        wakeups_.clear();
        listeners_ = 0;
    }
    return enabled;
}

void SyntheticDnsResolver::SetNetworkRevision(TunnelRouteCache& routes) {
    const bool newSource = routes_ && routes_ != &routes;
    routes_ = &routes;
    const auto revision = routes.Revision();
    const auto policy = routes.DnsPolicyVersion();
    if (!newSource && revision_ == revision && dnsPolicyVersion_ == policy) return;
    if (!revision_ || (contexts_.empty() && cache_.empty() && queries_.empty() && lookups_.empty())) {
        revision_ = revision;
        dnsPolicyVersion_ = policy;
        return;
    }
    const auto changes = routes.ChangesSince(newSource ? 0 : revision_);
    const auto currentPolicy = changes.revision != revision_ ? routes.RefreshDnsPolicyVersion() : policy;
    const auto dnsChanges = dnsPolicyVersion_ != currentPolicy ? routes.DnsPolicyChangesSince(dnsPolicyVersion_)
        : TunnelRouteCache::DnsPolicyChanges{};
    revision_ = changes.revision;
    dnsPolicyVersion_ = dnsChanges.version ? dnsChanges.version : currentPolicy;
    const auto affected = [&](const auto& scope) {
        return dnsChanges.Affects(scope.interfaceIndex) || changes.NetworkChanged(scope.interfaceIndex) ||
            changes.RouteChanged(scope.source) || changes.RouteChanged(scope.upstream);
    };
    const auto invalidatePending = [&](const Key& key) {
        return dnsChanges.requireClientQuery || affected(key) || changes.InterfaceNotified(key.interfaceIndex);
    };
    std::erase_if(contexts_, [&](const auto& item) {
        return affected(item.second);
    });
    // Runtime checks the current table before using an issued Fake IP. A
    // host route to just that address does not change its upstream or answer.
    // Require a newer answer when a broader covering route has changed.
    for (auto& [address, context] : contexts_) {
        if (changes.RouteChanged(address, TunnelRouteCache::Changes::Prefixes::ExcludingHost))
            context.minimumAnswerRevision = revision_;
        if (dnsChanges.requireClientQuery) context.requireClientQuery = true;
    }
    std::erase_if(cache_, [&](const auto& item) {
        return affected(item.first) ||
            std::any_of(item.second.addresses.begin(), item.second.addresses.end(),
                [&](uint32_t address) { return changes.RouteChanged(address); });
    });
    std::erase_if(lookups_, [&](const auto& item) {
        if (!invalidatePending(item.first)) return false;
        listeners_ -= item.second.listeners.size();
        return true;
    });
    const auto now = Clock::now();
    for (auto it = queries_.begin(); it != queries_.end();) {
        const auto current = it++;
        if (invalidatePending(current->second.key)) Retire(current->first, now);
    }
}

std::optional<uint32_t> SyntheticDnsResolver::Allocate(const Key& key) {
    if (routes_ && routes_->FakeIpRoute() != false) return std::nullopt;
    const auto scope = ":" + std::to_string(key.upstream) + ":" + std::to_string(key.source) +
        ":" + std::to_string(key.interfaceIndex);
    auto ip = store_.FindOrAllocate(key.name, scope);
    if (ip) {
        const auto context = contexts_.try_emplace(*ip, Context{key.upstream, key.source, key.interfaceIndex}).first;
        // Allocation is reached only for the answer to an observed client query.
        context->second.requireClientQuery = false;
    }
    return ip;
}

void SyntheticDnsResolver::Retire(uint16_t id, Clock::time_point now) {
    speculative_.erase(id);
    pending_.erase(queries_.at(id).key);
    deadlines_.Erase(id);
    queries_.erase(id);
    // Keep late datagrams away from a new transaction on the same socket.
    const auto until = now + queryLifetime;
    retired_[id] = until;
    retirement_.Set(id, until);
}

void SyntheticDnsResolver::Failed(const std::shared_ptr<const Ticket>& ticket, PacketBufferPool& buffers,
    Outputs& outputs, Clock::time_point now) {
    auto found = queries_.find(ticket->id);
    if (found == queries_.end() || found->second.ticket != ticket) return;
    const auto& state = found->second;
    Complete(state.key, nullptr, buffers, outputs);
    if (state.wakeAddress) {
        if (cache_.size() >= maxCachedAnswers) cache_.erase(cache_.begin());
        cache_[state.key] = {now + std::chrono::seconds(1), {}, 0, 2, state.networkRevision};
        wakeups_.push_back(state.wakeAddress);
    }
    Retire(ticket->id, now);
}

void SyntheticDnsResolver::Cleanup(Clock::time_point now, const Configuration& config,
    PacketBufferPool& buffers, Outputs& outputs) {
    if (!Configure(config)) return;
    uint16_t id = 0;
    while (retirement_.PopDue(now, id)) retired_.erase(id);
    if (now >= nextCheck_) {
        nextCheck_ = now + std::chrono::milliseconds(250);
        std::unordered_map<size_t, bool> readiness;
        for (auto it = queries_.begin(); it != queries_.end();) {
            auto current = it++;
            const auto id = current->second.key.server;
            auto [entry, inserted] = readiness.try_emplace(id);
            if (inserted) entry->second = Ready(config, id);
            if (!entry->second)
                Failed(current->second.ticket, buffers, outputs, now);
        }
    }
    while (deadlines_.PopDue(now, id)) {
        const auto found = queries_.find(id);
        if (found == queries_.end()) continue;
        const auto& state = found->second;
        if (now < state.expires && Ready(config, state.key.server)) {
            deadlines_.Set(id, state.expires);
            QueueQuery(state, buffers, now, outputs);
            continue;
        }
        Failed(state.ticket, buffers, outputs, now);
    }
}

bool SyntheticDnsResolver::StartQuery(const Key& key, const Packet& origin, PacketBufferPool& buffers,
    Clock::time_point now, Outputs& outputs, uint32_t wakeAddress, bool clientQuery, uint64_t minimumRevision) {
    if (!key.upstream || !key.source) return false;
    if (const auto pending = pending_.find(key); pending != pending_.end()) {
        auto& state = queries_.at(pending->second);
        if (state.networkRevision >= minimumRevision) {
            speculative_.erase(pending->second);
            if (wakeAddress) state.wakeAddress = wakeAddress;
            return true;
        }
        Retire(pending->second, now);
    }
    // An early positive reply leaves optional work for later connections.
    // Reclaim it before refusing fresh traffic or a route waiting on DNS.
    if (queries_.size() >= maxQueries && !speculative_.empty())
        Retire(*speculative_.begin(), now);
    if (queries_.size() >= maxQueries) return false;
    uint16_t id = 0;
    for (size_t attempt = 0; attempt < 16; ++attempt) {
        randombytes_buf(&id, sizeof(id));
        if (!queries_.contains(id) && !retired_.contains(id)) break;
    }
    if (queries_.contains(id) || retired_.contains(id)) return false;
    auto wire = BuildSyntheticDnsQuery(key.name, 1, id, upstreamUdpSize);
    if (wire.empty()) return false;
    const SocketTuple tuple{17, key.source, Port(), key.upstream, 53};
    QueryState state{key, tuple, origin.address, std::move(wire), now + queryLifetime, wakeAddress};
    const auto routeRevision = !clientQuery || (origin.view.tuple.ipv6 && !key.server) ? revision_ : 0;
    state.ticket = std::make_shared<Ticket>(id, true, state.expires, routeRevision, dnsPolicyVersion_, !clientQuery);
    state.networkRevision = revision_;
    const auto position = queries_.emplace(id, std::move(state)).first;
    pending_.emplace(key, id);
    deadlines_.Set(id, now + retryDelay);
    // Keep an unexpired answer usable while the replacement is in flight.
    if (const auto prior = cache_.find(key); prior != cache_.end() &&
        (prior->second.expires <= now || prior->second.networkRevision < minimumRevision))
        cache_.erase(prior);
    QueueQuery(position->second, buffers, now, outputs);
    if (clientQuery) {
        outputs.back().packet.captured = origin.captured;
        outputs.back().packet.waitedForRoute = origin.waitedForRoute;
    }
    return true;
}

void SyntheticDnsResolver::QueueQuery(const QueryState& state, PacketBufferPool& buffers,
    Clock::time_point now, Outputs& outputs) {
    const auto server = state.key.server;
    const FlowRoute route = server ? FlowRoute{FlowRoute::Kind::Tunnel, server, 0} : FlowRoute{};
    auto address = state.address;
    if (address.IPv6) {
        address.Network.IfIdx = state.key.interfaceIndex;
        address.Network.SubIfIdx = 0;
    }
    outputs.push_back({MakePacket(address, state.tuple, true, state.wire, buffers, now), route, state.ticket});
}

const SyntheticDnsResolver::Answer* SyntheticDnsResolver::Resolve(const Key& key, const Packet& origin,
    PacketBufferPool& buffers, Clock::time_point now, Outputs& outputs, uint32_t wakeAddress, const Configuration& config) {
    static const Answer unavailable{{}, {}, 0, 2};
    static const Answer clientQueryRequired{{}, {}, 0, 2, 0, true};
    const auto context = contexts_.find(wakeAddress);
    const auto minimumRevision = context == contexts_.end() ? 0 : context->second.minimumAnswerRevision;
    const bool requireClientQuery = context != contexts_.end() && context->second.requireClientQuery;
    if (!Ready(config, key.server)) return &unavailable;
    if (const auto answer = cache_.find(key); answer != cache_.end() && now < answer->second.expires &&
        answer->second.networkRevision >= minimumRevision) {
        // Refresh only actively used positive answers, at most eight per second.
        const auto& cached = answer->second;
        if (requireClientQuery) return cached.ttl && !cached.addresses.empty() ? &cached : &clientQueryRequired;
        if (cached.ttl >= 10 && !cached.addresses.empty() && now >= nextRefresh_ &&
            cached.expires - now <= std::chrono::seconds((std::min)(5u, cached.ttl / 5)) &&
            !pending_.contains(key) && queries_.size() < maxQueries / 2) {
            nextRefresh_ = now + std::chrono::milliseconds(125);
            if (StartQuery(key, origin, buffers, now, outputs, 0, false, minimumRevision))
                speculative_.insert(pending_.at(key));
        }
        return &cached;
    }
    if (requireClientQuery) return &clientQueryRequired;
    if (!StartQuery(key, origin, buffers, now, outputs, wakeAddress, false, minimumRevision)) return &unavailable;
    return nullptr;
}

void SyntheticDnsResolver::Reply(const Packet& query, std::span<const uint8_t> wire,
    PacketBufferPool& buffers, Outputs& outputs, bool syntheticAnswer) {
    if (wire.empty()) return;
    outputs.push_back({MakePacket(query.address, query.view.IncomingTuple(),
        false, wire, buffers, Clock::now()), {}});
    if (syntheticAnswer) {
        outputs.back().syntheticAnswerRevision = revision_;
        outputs.back().syntheticPolicyVersion = dnsPolicyVersion_;
    }
}

void SyntheticDnsResolver::FailClient(const Packet& query, PacketBufferPool& buffers, Outputs& outputs) {
    const auto question = ParseSyntheticDnsQuestion(Payload(query));
    if (question) Reply(query, BuildSyntheticDnsAnswer(*question, {}, 2), buffers, outputs);
}

void SyntheticDnsResolver::Complete(const Key& key, const Answer* answer, PacketBufferPool& buffers, Outputs& outputs) {
    // An assigned process and the system resolver can share an upstream
    // transaction, but never the set of exits allowed to answer each client.
    if (key.server) CompleteLookup(key, key, answer, buffers, outputs);
    CompleteLookup({key.name, 0, key.upstream, key.source, key.interfaceIndex}, key, answer, buffers, outputs);
}

void SyntheticDnsResolver::CompleteLookup(const Key& lookupKey, const Key& key, const Answer* answer,
    PacketBufferPool& buffers, Outputs& outputs) {
    auto found = lookups_.find(lookupKey);
    if (found == lookups_.end()) return;
    auto& lookup = found->second;
    if (!lookup.pendingServers.erase(key.server)) return;

    std::optional<uint32_t> address;
    uint32_t ttl = 0;
    if (answer && !answer->addresses.empty()) {
        for (auto server : lookup.pendingServers) {
            if (!server) continue;
            auto helper = key;
            helper.server = server;
            const auto pending = pending_.find(helper);
            if (pending != pending_.end() && !queries_.at(pending->second).wakeAddress && !lookups_.contains(helper))
                speculative_.insert(pending->second);
        }
        address = Allocate(key);
        lookup.responseCode = address ? 0 : 2;
        ttl = answer->ttl;
    } else {
        if (answer) lookup.answered = true;
        if (!answer && !key.server) lookup.responseCode = 2;
        if (answer && answer->responseCode != 0 && answer->responseCode != 3)
            lookup.responseCode = 2;
        else if (answer && answer->responseCode == 0 && lookup.responseCode == 3)
            lookup.responseCode = 0;
        if (!lookup.pendingServers.empty()) return;
        if (!lookup.answered) lookup.responseCode = 2;
    }
    for (const auto& listener : lookup.listeners) {
        const auto question = ParseSyntheticDnsQuestion(Payload(listener));
        if (question) Reply(listener, BuildSyntheticDnsAnswer(*question, address, lookup.responseCode, ttl),
            buffers, outputs, address.has_value());
    }
    listeners_ -= lookup.listeners.size();
    lookups_.erase(found);
}

bool SyntheticDnsResolver::Query(const Packet& packet, const Configuration& config, PacketBufferPool& buffers,
    Clock::time_point now, Outputs& outputs, size_t replyServer, TunnelRouteCache* routes) {
    const auto question = ParseSyntheticDnsQuestion(Payload(packet));
    if (!question || question->requiresPassthrough || !(question->flags & 0x0100) || question->type != 1 ||
        packet.address.Loopback || (packet.view.tuple.remoteIp >> 24) == 127) return false;
    const auto normalized = NormalizeSyntheticDnsName(question->name);
    if (!normalized || !Qualified(*normalized)) return false;
    if (!replyServer && config.BlocksDomain(*normalized)) {
        FailClient(packet, buffers, outputs);
        return true;
    }
    const auto& tuple = packet.view.tuple;
    TunnelRouteCache::Ipv4Dns upstream{tuple.remoteIp, tuple.localIp, packet.address.Network.IfIdx};
    if (tuple.ipv6) {
        if (!routes || config.fullRoutingServerId || !Port()) return false;
        const auto paired = routes->PairedRouterDns(tuple.remote6, packet.address.Network.IfIdx);
        if (!paired) return false;
        upstream = *paired;
    }
    Cleanup(now, config, buffers, outputs);
    if (!Configure(config) || listeners_ >= maxListeners) {
        FailClient(packet, buffers, outputs);
        return true;
    }
    Key key{*normalized, 0, upstream.upstream, upstream.source, upstream.interfaceIndex};
    const auto* domain = config.Domain(*normalized);
    // The actual socket owner may later override this name on its own exit.
    const bool exclusive = replyServer || domain;
    if (exclusive) key.server = replyServer ? replyServer : domain->transport->id;
    const auto [found, inserted] = lookups_.try_emplace(key);
    auto& lookup = found->second;
    if (inserted) {
        const auto start = [&](size_t server) {
            if (!Ready(config, server)) return;
            key.server = server;
            if (StartQuery(key, packet, buffers, now, outputs, 0, true))
                lookup.pendingServers.insert(server);
            else if (!server || exclusive)
                lookup.responseCode = 2;
        };
        if (exclusive) {
            const auto cached = cache_.find(key);
            if (Ready(config, key.server) && cached != cache_.end() && cached->second.ttl && !cached->second.addresses.empty() &&
                cached->second.expires > now) {
                const auto ttl = std::chrono::duration_cast<std::chrono::seconds>(cached->second.expires - now);
                const auto ip = Allocate(key);
                Reply(packet, BuildSyntheticDnsAnswer(*question, ip, ip ? 0 : 2, uint32_t(ttl.count())),
                    buffers, outputs, ip.has_value());
                lookups_.erase(found);
                return true;
            }
            start(key.server);
        } else {
            start(0);
            for (const auto& server : config.servers) {
                // Without a domain assignment the connection owner may still select an exit.
                start(server.transport->id);
            }
        }
        if (lookup.pendingServers.empty()) {
            lookups_.erase(found);
            FailClient(packet, buffers, outputs);
            return true;
        }
    }
    lookup.listeners.push_back(packet);
    ++listeners_;
    return true;
}

void SyntheticDnsResolver::Route(const Packet& packet, const Configuration& config, const std::string& process,
    PacketBufferPool& buffers, Clock::time_point now, RouteDecision& decision, Outputs& outputs,
    std::optional<size_t> serverOverride, const FlowRoute* established) {
    decision.route = {FlowRoute::Kind::Unavailable};
    decision.reason = "synthetic_address_unavailable";
    if (!established) {
        decision.syntheticNetworkRevision = revision_;
        decision.syntheticPolicyVersion = dnsPolicyVersion_;
    }
    if (!Configure(config)) return;
    if (packet.view.tuple.protocol == 6 && !packet.view.syn && !established) return;
    const auto ip = packet.view.tuple.remoteIp;
    const auto name = store_.Lookup(ip);
    if (!name) return;
    decision.evidence = {*name, true};
    const auto context = contexts_.find(ip);
    const bool bound = context != contexts_.end() && context->second.source == packet.view.tuple.localIp &&
        context->second.interfaceIndex == packet.address.Network.IfIdx;
    if (!bound && !established) return;
    const Server* server = nullptr;
    uint32_t policyAddress = established ? established->policyAddress : 0;
    if (serverOverride && *serverOverride) {
        server = config.ById(*serverOverride);
        if (!server) return;
    }
    if (!server && !serverOverride) {
        if (config.BlocksProcess(process)) return;
        server = config.Process(process);
    }
    if (!server && !serverOverride) {
        if (config.BlocksDomain(*name)) return;
        const auto* domain = config.Domain(*name);
        if (!domain && config.NeedsDirectLookup(nullptr)) {
            if (established && established->kind == FlowRoute::Kind::Direct) policyAddress = established->translatedIp;
            if (!policyAddress) {
                if (!bound) return;
                const auto* direct = Resolve({*name, 0, context->second.upstream, packet.view.tuple.localIp, packet.address.Network.IfIdx},
                    packet, buffers, now, outputs, ip, config);
                if (!direct) {decision.resolutionPending = true; return;}
                if (direct->clientQueryRequired) {decision.reason = "synthetic_dns_client_query_required"; return;}
                if (!direct->addresses.empty())
                    policyAddress = direct->addresses[packet.view.tuple.localPort % direct->addresses.size()];
            }
            // The direct DNS candidate controls IP policy even if the VPN resolves a different peer.
            if (Public(policyAddress) && config.BlocksStatic(policyAddress)) return;
            if (Public(policyAddress)) server = config.Static(policyAddress);
        }
        if (!server) server = domain;
    }
    const auto id = server ? server->transport->id : 0;
    if (established) {
        decision.route = {id ? FlowRoute::Kind::Tunnel : FlowRoute::Kind::Direct, id, established->translatedIp, policyAddress};
        decision.reason = "synthetic_tcp_policy_rechecked";
        return;
    }
    const auto* answer = Resolve({*name, id, context->second.upstream, packet.view.tuple.localIp, packet.address.Network.IfIdx},
        packet, buffers, now, outputs, ip, config);
    if (!answer) {decision.resolutionPending = true; return;}
    if (answer->clientQueryRequired) {decision.reason = "synthetic_dns_client_query_required"; return;}
    if (answer->addresses.empty()) {
        decision.negativeDnsAnswer = answer->responseCode == 0 || answer->responseCode == 3;
        if (decision.negativeDnsAnswer) decision.reason = "synthetic_dns_negative";
        return;
    }
    const auto peer = answer->addresses[packet.view.tuple.localPort % answer->addresses.size()];
    decision.route = {id ? FlowRoute::Kind::Tunnel : FlowRoute::Kind::Direct, id, peer, policyAddress};
    decision.reason = "synthetic_address_resolved";
}

void SyntheticDnsResolver::Response(const Packet& packet, size_t server, const Configuration& config,
    PacketBufferPool& buffers, Clock::time_point now, Outputs& outputs, uint32_t& wakeAddress) {
    if (!Configure(config)) return;
    const auto wire = Payload(packet);
    if (wire.size() < 12 || wire.size() > upstreamUdpSize || (Read16(wire.data() + 2) & 0xf800) != 0x8000) return;
    const auto found = queries_.find(Read16(wire.data()));
    if (found == queries_.end()) return;
    auto& state = found->second;
    if (!Ready(config, server) || state.expires <= now || state.key.server != server || !Exact(state.tuple, packet.view.IncomingTuple())) return;
    const auto message = ReadSyntheticDnsResponse(wire);
    if (!message || message->name != state.key.name) return;
    Answer answer;
    answer.networkRevision = state.networkRevision;
    answer.responseCode = message->truncated ? 2 : message->responseCode;
    answer.ttl = message->negativeTtl;
    if (!answer.responseCode) {
        for (const auto& [address, ttl] : message->addresses) {
            if (!Public(address) && (server || !PrivateIpv4(address))) continue;
            answer.ttl = answer.addresses.empty() ? ttl : (std::min)(answer.ttl, ttl);
            answer.addresses.push_back(address);
        }
        if (answer.addresses.empty() && (!message->addresses.empty() || message->referral)) answer.responseCode = 2;
    }
    if (answer.responseCode == 3 && logger_)
        logger_->log(LOGGER_LEVEL_WARNING, "synthetic_dns_nxdomain name=" + LogValue(message->name) +
            " server_id=" + std::to_string(server));
    if (routes_ && state.networkRevision && state.networkRevision != revision_) {
        const auto changes = routes_->ChangesSince(state.networkRevision);
        if (std::any_of(answer.addresses.begin(), answer.addresses.end(),
            [&](uint32_t address) { return changes.RouteChanged(address); })) {
            const auto ticket = state.ticket;
            Failed(ticket, buffers, outputs, now);
            return;
        }
    }
    // Give pending packet retries a bounded handoff for TTL zero. Never replay it to DNS clients.
    if (answer.responseCode != 0 && answer.responseCode != 3) answer.ttl = 0;
    answer.expires = now + std::chrono::seconds((std::max)(1u, answer.ttl));
    // An ordinary direct negative can still be superseded by an early VPN A.
    // Do not make it wait through the full retry cycle of a silent helper.
    if (!server && answer.addresses.empty() && !config.Domain(state.key.name) &&
        (answer.responseCode == 0 || answer.responseCode == 3)) {
        if (auto lookup = lookups_.find(state.key); lookup != lookups_.end()) {
            auto helper = state.key;
            for (auto id : lookup->second.pendingServers) {
                if (!id) continue;
                helper.server = id;
                const auto pending = pending_.find(helper);
                if (pending == pending_.end()) continue;
                auto& other = queries_.at(pending->second);
                if (other.wakeAddress) continue;
                other.expires = (std::min)(other.expires, now + std::chrono::milliseconds(750));
                deadlines_.Set(pending->second, other.expires);
            }
        }
    }
    if (answer.responseCode == 2 && !state.wakeAddress && speculative_.contains(found->first)) {
        const auto old = cache_.find(state.key);
        if (old != cache_.end() && old->second.expires > now && !old->second.addresses.empty()) {
            Retire(found->first, now);
            return;
        }
    }
    Complete(state.key, &answer, buffers, outputs);
    wakeAddress = state.wakeAddress;
    if (cache_.size() >= maxCachedAnswers) cache_.erase(cache_.begin());
    cache_.insert_or_assign(state.key, std::move(answer));
    Retire(found->first, now);
}
}
