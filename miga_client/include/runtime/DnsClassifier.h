#pragma once

#include "RuntimeConfig.h"
#include <unordered_set>
#include "../PacketBufferPool.h"

namespace miga::runtime {
struct DnsMessage {
    std::string question;
    uint16_t id = 0, type = 0;
    bool response = false;
    std::vector<std::pair<uint32_t, uint32_t>> addresses;
    std::vector<std::pair<Ip6, uint32_t>> addresses6;
    static bool Name(const uint8_t* data, size_t size, size_t& offset, std::string& result);
    bool Read(const Packet& packet) { return Read(packet.bytes->data(), packet.view); }
    bool Read(const uint8_t* bytes, const PacketView& view);
};
class DnsClassifier {
public:
    DnsClassifier();
    uint64_t TakeOverflows();
    void Reconfigure(const Configuration& config);
    // Only registered DNS sends have a ticket. Never infer ownership from port 53.
    struct Ticket {
        uint16_t id;
        bool synthetic;
        Clock::time_point expires;
        uint64_t networkRevision = 0;
        uint64_t syntheticPolicyVersion = 0;
        bool syntheticInternal = false;
    };
    struct Output {
        Packet packet;
        FlowRoute route;
        std::shared_ptr<const Ticket> ticket{};
        uint64_t syntheticAnswerRevision = 0;
        uint64_t syntheticPolicyVersion = 0;
    };
    static Packet Failure(Packet packet);
    std::optional<Packet> Failed(const std::shared_ptr<const Ticket>& ticket);
    void Poll(const Configuration& config, Clock::time_point now, std::vector<Output>& out);
    bool Pending() const { return !queries_.empty(); }
    const Server* Select(const Configuration& config, const std::string& process, uint32_t ip, Clock::time_point now,
        const char** reason = nullptr, std::string* domain = nullptr);
    const Server* Select6(const Configuration& config, const std::string& process, const Ip6& ip, Clock::time_point now,
        const char** reason, std::string* domain = nullptr);
    uint32_t Translate(uint32_t ip, size_t server, Clock::time_point now) const;
    std::vector<Output> Query(const Packet& packet, const Configuration& config, const std::string& process,
        PacketBufferPool& pool, Clock::time_point now, std::optional<FlowRoute> passthrough = {});
    std::optional<Packet> Response(Packet packet, size_t serverId, const Configuration& config, Clock::time_point now);
    void Cleanup(Clock::time_point now);
    void Clear();
private:
    struct MappingKey {
        uint32_t ip = 0; size_t server = 0; Ip6 ip6{};
        bool operator==(const MappingKey& other) const;
    };
    struct MappingHash { size_t operator()(const MappingKey& key) const; };
    struct Group {
        struct Answer {std::vector<std::pair<uint32_t, uint32_t>> addresses; Clock::time_point received;};
        Packet client;
        uint16_t original = 0, type = 0;
        uint64_t version = 0;
        size_t primary = 0;
        bool passthrough = false;
        uint32_t originalResolver = 0;
        std::string question;
        SocketTuple tuple;
        Clock::time_point expires;
        std::unordered_map<size_t, Answer> answers;
    };
    struct QueryState { std::shared_ptr<Group> group; size_t server; std::shared_ptr<const Ticket> ticket; };
    struct Translation { uint32_t ip; Clock::time_point expires; };
    struct Lease {
        MappingKey mapping;
        std::string name;
        bool operator==(const Lease&) const = default;
    };
    struct LeaseHash {
        size_t operator()(const Lease& key) const {
            return MappingHash{}(key.mapping) ^ std::hash<std::string>{}(key.name);
        }
    };
    using Dynamic = std::unordered_map<std::string, Clock::time_point>;
    bool Remember(const MappingKey&, const std::string&, Clock::time_point);
    std::optional<uint16_t> Allocate(Clock::time_point now, bool auxiliary);
    std::unordered_set<uint16_t> auxiliaryIds_;
    void ResetIds();
    std::deque<uint16_t> freeIds_;
    uint64_t overflows_ = 0;
    uint64_t version_ = 0;
    std::unordered_map<uint16_t, QueryState> queries_;
    std::unordered_map<MappingKey, Translation, MappingHash> translations_;
    std::unordered_map<MappingKey, Dynamic, MappingHash> dynamic_;
    DeadlineIndex<uint16_t> queryDeadlines_;
    DeadlineIndex<MappingKey, MappingHash> translationDeadlines_;
    DeadlineIndex<Lease, LeaseHash> dynamicDeadlines_;
};
}
