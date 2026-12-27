#include "runtime/DnsClassifier.h"

namespace miga::runtime {
bool DnsMessage::Name(const uint8_t* data, size_t size, size_t& offset, std::string& result) {
    size_t cursor = offset, consumed = 0;
    bool jumped = false;
    result.clear();
    for (size_t steps = 0; steps < 128 && cursor < size; ++steps) {
        const auto length = data[cursor++];
        if ((length & 0xc0) == 0xc0) {
            if (cursor >= size) return false;
            const size_t target = (size_t(length & 63) << 8) | data[cursor++];
            if (!jumped) consumed = cursor;
            jumped = true; cursor = target; continue;
        }
        if (length & 0xc0) return false;
        if (!length) { offset = jumped ? consumed : cursor; return true; }
        if (cursor + length > size || result.size() + length + 1 > 255) return false;
        if (!result.empty()) result.push_back('.');
        for (size_t i = 0; i < length; ++i)
            result.push_back(static_cast<char>(std::tolower(static_cast<unsigned char>(data[cursor++]))));
    }
    return false;
}

bool DnsMessage::Read(const uint8_t* packet, const PacketView& view) {
    if (view.tuple.protocol != 17 || view.header + 8 > view.length) return false;
    const auto* udp = packet + view.header;
    const auto length = Read16(udp + 4);
    if (length < 20 || view.header + length > view.length) return false;
    const auto* data = udp + 8;
    const size_t size = length - 8;
    if (Read16(data + 4) != 1) return false;
    id = Read16(data); response = (data[2] & 0x80) != 0;
    size_t offset = 12;
    if (!Name(data, size, offset, question) || offset + 4 > size || Read16(data + offset + 2) != 1) return false;
    type = Read16(data + offset); offset += 4;
    const auto answers = Read16(data + 6);
    const bool read6 = response && (type == 28 || type == 255) && !(data[2] & 2) && !(data[3] & 15);
    struct Answer6 { std::string owner; Ip6 address; uint32_t ttl; };
    std::vector<Answer6> candidates;
    std::unordered_map<std::string, std::pair<std::string, uint32_t>> aliases;
    for (size_t i = 0; i < answers; ++i) {
        std::string name;
        if (!Name(data, size, offset, name) || offset + 10 > size) return false;
        const auto answerType = Read16(data + offset), answerClass = Read16(data + offset + 2);
        const auto ttl = Read32(data + offset + 4);
        const auto bytes = Read16(data + offset + 8);
        offset += 10;
        if (offset + bytes > size) return false;
        if (answerType == 1 && answerClass == 1 && bytes == 4 && (type == 1 || type == 255))
            addresses.emplace_back(Read32(data + offset), ttl);
        if (read6 && answerClass == 1 && answerType == 28) {
            if (bytes != 16) return false;
            if ((data[offset] & 0xe0) == 0x20) {
                Ip6 address{};
                std::copy_n(data + offset, 16, address.begin());
                candidates.push_back({std::move(name), address, ttl});
            }
        }
        if (read6 && answerClass == 1 && answerType == 5) {
            auto cursor = offset;
            std::string target;
            if (!Name(data, size, cursor, target) || cursor != offset + bytes) return false;
            const auto [it, inserted] = aliases.emplace(name, std::make_pair(target, ttl));
            if (!inserted && it->second.first != target) return false;
        }
        offset += bytes;
    }
    if (!candidates.empty()) {
        auto canonical = question;
        uint32_t ttl = UINT32_MAX;
        for (size_t depth = 0; ; ++depth) {
            const auto it = aliases.find(canonical);
            if (it == aliases.end()) break;
            if (depth >= 16) return false;
            canonical = it->second.first;
            ttl = (std::min)(ttl, it->second.second);
        }
        for (const auto& item : candidates) if (item.owner == canonical)
            addresses6.emplace_back(item.address, (std::min)(ttl, item.ttl));
    }
    return true;
}

DnsClassifier::DnsClassifier() { ResetIds(); }

uint64_t DnsClassifier::TakeOverflows() {const auto count = overflows_; overflows_ = 0; return count;}

void DnsClassifier::Reconfigure(const Configuration& config) {
    if (version_ == config.version) return;
    version_ = config.version;
    // Keep ID leases through the original 30 s wire lifetime, even across
    // reload, early success or send failure. A local ticket is not on the wire.
    auxiliaryIds_.clear();
    queries_.clear();
    auto previous = std::move(dynamic_);
    dynamic_.clear();
    dynamicDeadlines_.Clear();
    for (const auto& [key, names] : previous) {
        if (key.ip6 == Ip6{} && !config.LegacyDnsMapping()) continue;
        for (const auto& [name, expires] : names) {
            if (const auto* server = config.Domain(name))
                Remember({key.ip, server->transport->id, key.ip6}, name, expires);
        }
    }
    // Keep the exposed addresses for active domain rules, but never reuse a
    // translation learned through a previous assignment or transport.
    translations_.clear();
    translationDeadlines_.Clear();
}

const Server* DnsClassifier::Select(const Configuration& config, const std::string& process, uint32_t ip,
    Clock::time_point now, const char** reason, std::string* domain) {
    Reconfigure(config);
    if (const auto* server = config.Process(process)) {
        if (reason) *reason = "process_rule";
        return server;
    }
    if (const auto* server = config.Static(ip)) {
        if (reason) *reason = "static_ip_rule";
        return server;
    }
    if (!config.LegacyDnsMapping() || dynamic_.empty()) return nullptr;
    for (const auto& server : config.servers) {
        auto found = dynamic_.find({ip, server.transport->id});
        if (found == dynamic_.end()) continue;
        for (const auto& [name, expires] : found->second) {
            if (expires <= now || config.Domain(name) != &server) continue;
            if (reason) *reason = "dns_rule";
            if (domain) *domain = name;
            return &server;
        }
    }
    return nullptr;
}

const Server* DnsClassifier::Select6(const Configuration& config, const std::string& process, const Ip6& ip,
    Clock::time_point now, const char** reason, std::string* domain) {
    Reconfigure(config);
    if (const auto* server = config.Process(process)) {
        if (reason) *reason = "process_rule";
        return server;
    }
    if (const auto* server = config.Static(ip)) {
        if (reason) *reason = "static_ip_rule";
        return server;
    }
    if (dynamic_.empty()) return nullptr;
    for (const auto& server : config.servers) {
        auto found = dynamic_.find({0, server.transport->id, ip});
        if (found == dynamic_.end()) continue;
        for (const auto& [name, expires] : found->second) {
            if (expires <= now || config.Domain(name) != &server) continue;
            if (reason) *reason = "dns_rule";
            if (domain) *domain = name;
            return &server;
        }
    }
    return nullptr;
}

uint32_t DnsClassifier::Translate(uint32_t ip, size_t server, Clock::time_point now) const {
    auto found = translations_.find({ip, server});
    return found != translations_.end() && found->second.expires > now ? found->second.ip : 0;
}

// Build from the client-side datagram, before ID or Fake IP translation.
Packet DnsClassifier::Failure(Packet packet) {
    packet.bytes = std::make_shared<std::vector<uint8_t>>(*packet.bytes);
    auto bytes = packet.bytes->data();
    if (packet.view.tuple.ipv6) std::swap_ranges(bytes + 8, bytes + 24, bytes + 24);
    else std::swap_ranges(bytes + 12, bytes + 16, bytes + 16);
    auto udp = bytes + packet.view.header;
    std::swap_ranges(udp, udp + 2, udp + 2);
    Write16(udp + 10, uint16_t((Read16(udp + 10) & 0x7910) | 0x8082));
    packet.address.Outbound = false;
    packet.view.tuple = packet.view.IncomingTuple();
    return packet;
}

std::optional<Packet> DnsClassifier::Failed(const std::shared_ptr<const Ticket>& ticket) {
    auto it = queries_.find(ticket->id);
    if (it == queries_.end() || it->second.ticket != ticket) return {};
    auto group = it->second.group;
    const bool primary = it->second.server == group->primary;
    auxiliaryIds_.erase(it->first);
    queries_.erase(it);
    if (!primary) return {};
    return Failure(group->client);
}

void DnsClassifier::Poll(const Configuration& config, Clock::time_point now, std::vector<Output>& out) {
    Reconfigure(config);
    std::unordered_map<size_t, bool> readiness;
    for (auto it = queries_.begin(); it != queries_.end();) {
        auto current = it++;
        const auto id = current->second.server;
        auto [entry, inserted] = readiness.try_emplace(id);
        if (inserted) {
            const auto server = config.ById(id);
            entry->second = server && server->transport->ReadyForDns();
        }
        if (now < current->second.group->expires && entry->second) continue;
        if (auto reply = Failed(current->second.ticket)) out.push_back({std::move(*reply), {}});
    }
}

std::vector<DnsClassifier::Output> DnsClassifier::Query(const Packet& packet, const Configuration& config, const std::string& process,
    PacketBufferPool& pool, Clock::time_point now, std::optional<FlowRoute> passthrough) {
    Reconfigure(config);
    DnsMessage message;
    const auto* primary = passthrough ? config.ById(passthrough->serverId) : config.Process(process);
    if (!passthrough && config.HasBlocks() && config.BlocksProcess(process)) return {};
    const bool blockedResolver = !primary && config.HasBlocks() && (packet.view.tuple.ipv6 ?
        config.BlocksStatic(packet.view.tuple.remote6) : config.BlocksStatic(packet.view.tuple.remoteIp));
    if (!message.Read(packet) || message.response) {
        if (blockedResolver) return {};
        if (passthrough) return {{packet, *passthrough}};
        if (PrivateIpv4(packet.view.tuple.remoteIp)) return {{packet, {}}};
        const auto* target = packet.view.tuple.ipv6 ? Select6(config, process, packet.view.tuple.remote6, now, nullptr)
            : Select(config, process, packet.view.tuple.remoteIp, now);
        return {{packet, target ? FlowRoute{FlowRoute::Kind::Tunnel, target->transport->id, 0} : FlowRoute{}}};
    }
    if (passthrough && !primary) return {};
    // IPv6 has no synthetic addresses. Keep the resolver's IP route ahead
    // of the question, without allowing a denied name through that resolver.
    if (!primary && config.HasBlocks() && config.BlocksDomain(message.question))
        return {{Failure(packet), {}}};
    if (!primary && packet.view.tuple.ipv6) {
        if (blockedResolver) return {{Failure(packet), {}}};
        primary = config.Static(packet.view.tuple.remote6);
    }
    const bool domainDecision = !primary;
    if (domainDecision) primary = config.Domain(message.question);
    // A synthetic A query has already been handled by SyntheticDnsResolver.
    // For mandatory names never expose an unbound address on fallback.
    if (domainDecision && primary && !config.LegacyDnsMapping() &&
        (message.type == 1 || message.type == 255 ||
         message.type == 64 || message.type == 65)) return {{Failure(packet), {}}};
    if (!primary && blockedResolver) return {{Failure(packet), {}}};
    if (!primary && packet.view.tuple.ipv6)
        primary = Select6(config, {}, packet.view.tuple.remote6, now, nullptr);
    if (!primary) return {{packet, {}}};
    auto group = std::make_shared<Group>();
    group->client = packet;
    group->original = message.id; group->question = message.question; group->tuple = packet.view.tuple;
    group->expires = now + std::chrono::seconds(30);
    group->primary = primary->transport->id;
    group->version = config.version;
    group->type = message.type;
    if (passthrough) {
        group->passthrough = true;
        if (passthrough->translatedIp) {
            group->originalResolver = group->tuple.remoteIp;
            group->tuple.remoteIp = passthrough->translatedIp;
        }
    }
    std::vector<Output> result;
    const auto append = [&](const Server& server) {
        const bool auxiliary = server.transport->id != group->primary;
        const auto id = Allocate(now, auxiliary);
        if (!id) return;
        auto copy = packet;
        copy.bytes = pool.Copy(packet.bytes->data(), packet.view.length);
        Write16(copy.bytes->data() + copy.view.header + 8, *id);
        auto ticket = std::make_shared<Ticket>(*id, false, group->expires);
        queries_[*id] = {group, server.transport->id, ticket};
        if (auxiliary) auxiliaryIds_.insert(*id);
        queryDeadlines_.Set(*id, group->expires);
        result.push_back({std::move(copy), {FlowRoute::Kind::Tunnel, server.transport->id, 0}, ticket});
    };
    if (primary->transport->ReadyForDns()) append(*primary);
    if (result.empty()) return {{Failure(packet), {}}};
    if (passthrough) {
        result.front().route = *passthrough;
        return result;
    }
    // Only IPv4 translations can require auxiliary answers.
    if (config.LegacyDnsMapping() && domainDecision && message.type == 1 && config.NeedsDirectLookup(primary)) {
        for (const auto& server : config.servers)
            if (server.transport->id != group->primary && !server.rules.staticIPRule.ipRanges.empty() &&
                server.transport->ReadyForDns()) append(server);
    }
    return result;
}

std::optional<Packet> DnsClassifier::Response(Packet packet, size_t serverId, const Configuration& config, Clock::time_point now) {
    Reconfigure(config);
    DnsMessage message;
    if (!message.Read(packet) || !message.response) return packet;
    if (serverId) {
        // Once Cleanup retires a rewritten ID, its reply must never become a direct DNS observation.
        const auto found = queries_.find(message.id);
        if (found == queries_.end()) return {};
        const auto query = found->second;
        auto& group = *query.group;
        const auto reversed = packet.view.IncomingTuple();
        if (group.expires <= now || query.server != serverId || !Exact(group.tuple, reversed) ||
            group.version != config.version || message.type != group.type || message.question != group.question ||
            group.answers.contains(serverId)) return {};
        const auto server = config.ById(serverId);
        if (!server || !server->transport->ReadyForDns()) return {};
        auxiliaryIds_.erase(found->first);
        queries_.erase(found);
        group.answers[serverId] = {message.addresses, now};
        if (group.passthrough) {
            message.addresses.clear();
            Write16(packet.bytes->data() + packet.view.header + 8, group.original);
            if (group.originalResolver) {
                Write32(packet.bytes->data() + 12, group.originalResolver);
                packet.view.tuple.localIp = group.originalResolver;
            }
        } else {
            const auto actual = group.answers.find(group.primary);
            if (actual != group.answers.end()) {
                for (const auto& answer : group.answers) {
                    if (!config.ById(answer.first) || answer.second.addresses.empty()) continue;
                    for (size_t i = 0; i < actual->second.addresses.size(); ++i) {
                        const auto original = actual->second.addresses[i];
                        const auto translated = answer.second.addresses[i % answer.second.addresses.size()];
                        const MappingKey key{original.first, answer.first};
                        const auto expires = (std::min)(actual->second.received + std::chrono::seconds(original.second),
                            answer.second.received + std::chrono::seconds(translated.second));
                        if (translations_.size() < 65536 || translations_.count(key)) {
                            translations_[key] = {translated.first, expires};
                            translationDeadlines_.Set(key, expires);
                        } else ++overflows_;
                    }
                }
            }
            if (serverId != group.primary) return {};
            Write16(packet.bytes->data() + packet.view.header + 8, group.original);
        }
    }
    if (const auto* domain = config.Domain(message.question)) {
        for (const auto& address : message.addresses6) {
            const MappingKey key{0, domain->transport->id, address.first};
            // A zero TTL still permits the caller to connect with this answer.
            const auto expires = now + std::chrono::seconds(address.second ? address.second : 5u);
            if (!Remember(key, message.question, expires)) return {};
        }
        if (!config.LegacyDnsMapping()) return packet;
        for (const auto& address : message.addresses) {
            const MappingKey key{address.first, domain->transport->id};
            const auto expires = now + std::chrono::seconds(address.second);
            Remember(key, message.question, expires);
        }
    }
    return packet;
}

bool DnsClassifier::Remember(const MappingKey& key, const std::string& question, Clock::time_point expires) {
    auto found = dynamic_.find(key);
    if (dynamicDeadlines_.Size() >= 65536 && (found == dynamic_.end() || !found->second.contains(question))) {
        ++overflows_;
        return false;
    }
    auto& current = dynamic_[key][question];
    // Clients may still hold the earlier answer for its full TTL.
    current = (std::max)(current, expires);
    dynamicDeadlines_.Set({key, question}, current);
    return true;
}

void DnsClassifier::Cleanup(Clock::time_point now) {
    uint16_t query = 0;
    for (size_t i = 0; i < 128 && queryDeadlines_.PopDue(now, query); ++i) {
        auxiliaryIds_.erase(query);
        queries_.erase(query);
        freeIds_.push_back(query);
    }
    MappingKey key{};
    for (size_t i = 0; i < 128 && translationDeadlines_.PopDue(now, key); ++i) translations_.erase(key);
    Lease lease{};
    for (size_t i = 0; i < 128 && dynamicDeadlines_.PopDue(now, lease); ++i) {
        auto found = dynamic_.find(lease.mapping);
        if (found == dynamic_.end()) continue;
        found->second.erase(lease.name);
        if (found->second.empty()) dynamic_.erase(found);
    }
}

void DnsClassifier::Clear() {
    auxiliaryIds_.clear();
    queries_.clear(); dynamic_.clear(); translations_.clear();
    queryDeadlines_.Clear(); translationDeadlines_.Clear(); dynamicDeadlines_.Clear();
    ResetIds(); overflows_ = 0; version_ = 0;
}

bool DnsClassifier::MappingKey::operator==(const MappingKey& other) const { return ip == other.ip && server == other.server && ip6 == other.ip6; }

size_t DnsClassifier::MappingHash::operator()(const MappingKey& key) const {
    size_t hash = size_t(key.ip) ^ (key.server * 0x9e3779b9);
    if (!key.ip) for (auto byte : key.ip6) hash = (hash ^ byte) * 16777619u;
    return hash;
}

std::optional<uint16_t> DnsClassifier::Allocate(Clock::time_point now, bool auxiliary) {
    constexpr size_t capacity = 8192;
    // Reserve enough wire IDs for a full batch of primary requests. Evicting
    // an optional translation frees its slot but never shortens its ID lease.
    if (queries_.size() >= capacity || freeIds_.size() <= capacity) Cleanup(now);
    if (auxiliary && (queries_.size() >= capacity || freeIds_.size() <= capacity)) return {};
    if (freeIds_.empty()) { ++overflows_; return {}; }
    if (queries_.size() >= capacity) {
        if (auxiliaryIds_.empty()) { ++overflows_; return {}; }
        auto victim = auxiliaryIds_.begin();
        queries_.erase(*victim);
        auxiliaryIds_.erase(victim);
    }
    const auto id = freeIds_.front(); freeIds_.pop_front(); return id;
}

void DnsClassifier::ResetIds() {freeIds_.clear(); for (uint32_t i = 0; i < 65536; ++i) freeIds_.push_back(static_cast<uint16_t>(i));}

}
