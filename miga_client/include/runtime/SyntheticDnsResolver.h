#pragma once

#include "DnsClassifier.h"
#include <utility>
#include "SyntheticDnsStore.h"
#include "SyntheticDnsWire.h"

namespace miga::runtime {
class SyntheticDnsResolver {
public:
    using Ticket = DnsClassifier::Ticket;
    using Output = DnsClassifier::Output;
    using Outputs = std::vector<Output>;
    static bool Contains(const Configuration& config, uint32_t ip) {
        return config.dnsResolverReserveRange && SyntheticDnsStore::Contains(ip) &&
            ip != SyntheticDnsStore::DiagnosticEchoAddress &&
            (config.dnsResolverReservedThrough == 0xc613ffff ||
                (ip != 0xc6120000 && ip <= config.dnsResolverReservedThrough));
    }
    explicit SyntheticDnsResolver(Logger* logger = nullptr) : logger_(logger) {}
    ~SyntheticDnsResolver();
    void EnableServiceHistory() { store_.EnableServiceHistory(); }
    std::optional<uint32_t> Preflight(bool enabled);
    bool Issued(uint32_t ip) const { return store_.Issued(ip); }
    bool HistoryUnknown() const { return store_.HistoryUnknown(); }
    uint32_t LastAllocated() const { return store_.LastAllocated(); }
    void Stop();
    void SetNetworkRevision(TunnelRouteCache& routes);
    void Failed(const std::shared_ptr<const Ticket>& ticket, PacketBufferPool& buffers, Outputs& outputs,
        Clock::time_point now);
    std::vector<uint32_t> TakeWakeups() { return std::exchange(wakeups_, {}); }
    bool Pending() const { return !queries_.empty(); }
    Clock::time_point NextDeadline() const { return deadlines_.Next((Clock::time_point::max)()); }
    uint16_t Port() const { return port_.load(std::memory_order_relaxed); }
    void Cleanup(Clock::time_point now, const Configuration& config, PacketBufferPool& buffers, Outputs& outputs);
    bool Query(const Packet& packet, const Configuration& config, PacketBufferPool& buffers,
        Clock::time_point now, Outputs& outputs, size_t replyServer = 0, TunnelRouteCache* routes = nullptr);
    void Route(const Packet& packet, const Configuration& config, const std::string& process,
        PacketBufferPool& buffers, Clock::time_point now, RouteDecision& decision, Outputs& outputs,
        std::optional<size_t> serverOverride = std::nullopt, const FlowRoute* established = nullptr);
    void Response(const Packet& packet, size_t server, const Configuration& config, PacketBufferPool& buffers,
        Clock::time_point now, Outputs& outputs, uint32_t& wakeAddress);
private:
    friend struct SyntheticDnsResolverTestAccess;
    struct Key {
        std::string name;
        size_t server = 0;
        uint32_t upstream = 0;
        uint32_t source = 0;
        uint32_t interfaceIndex = 0;
        bool operator==(const Key&) const = default;
    };
    struct KeyHash {
        size_t operator()(const Key& key) const;
    };
    struct QueryState {
        Key key;
        SocketTuple tuple;
        PacketContext address;
        std::vector<uint8_t> wire;
        Clock::time_point expires;
        uint32_t wakeAddress = 0;
        std::shared_ptr<const Ticket> ticket;
        uint64_t networkRevision = 0;
    };
    struct Lookup {
        std::vector<Packet> listeners;
        std::unordered_set<size_t> pendingServers;
        uint8_t responseCode = 3;
        bool answered = false;
    };
    struct Answer {
        Clock::time_point expires;
        std::vector<uint32_t> addresses;
        uint32_t ttl = 0;
        uint16_t responseCode = 0;
        uint64_t networkRevision = 0;
        bool clientQueryRequired = false;
    };
    bool StartQuery(const Key& key, const Packet& origin, PacketBufferPool& buffers,
        Clock::time_point now, Outputs& outputs, uint32_t wakeAddress = 0, bool clientQuery = false,
        uint64_t minimumRevision = 0);
    static void QueueQuery(const QueryState& state, PacketBufferPool& buffers, Clock::time_point now, Outputs& outputs);
    const Answer* Resolve(const Key& key, const Packet& origin, PacketBufferPool& buffers,
        Clock::time_point now, Outputs& outputs, uint32_t wakeAddress, const Configuration& config);
    void Reply(const Packet& query, std::span<const uint8_t> wire, PacketBufferPool& buffers, Outputs& outputs,
        bool syntheticAnswer = false);
    void FailClient(const Packet& query, PacketBufferPool& buffers, Outputs& outputs);
    void Complete(const Key& key, const Answer* answer, PacketBufferPool& buffers, Outputs& outputs);
    void CompleteLookup(const Key& lookupKey, const Key& key, const Answer* answer, PacketBufferPool& buffers, Outputs& outputs);
    void Retire(uint16_t id, Clock::time_point now);
    bool Configure(const Configuration& config);
    void Start();
    Logger* logger_;
    SyntheticDnsStore store_;
    std::unordered_map<uint16_t, QueryState> queries_;
    DeadlineIndex<uint16_t> deadlines_;
    std::unordered_set<uint16_t> speculative_;
    std::unordered_map<Key, uint16_t, KeyHash> pending_;
    std::unordered_map<Key, Lookup, KeyHash> lookups_;
    std::unordered_map<Key, Answer, KeyHash> cache_;
    struct Context {
        uint32_t upstream, source, interfaceIndex;
        uint64_t minimumAnswerRevision = 0;
        bool requireClientQuery = false;
    };
    std::unordered_map<uint32_t, Context> contexts_;
    std::optional<uint32_t> Allocate(const Key& key);
    std::vector<uint32_t> wakeups_;
    std::unordered_map<uint16_t, Clock::time_point> retired_;
    DeadlineIndex<uint16_t> retirement_;
    Clock::time_point nextCheck_{};
    Clock::time_point nextRefresh_{};
    uint64_t revision_ = 0;
    uint64_t dnsPolicyVersion_ = 0;
    const TunnelRouteCache* routes_ = nullptr;
    SOCKET socket_ = INVALID_SOCKET;
    std::atomic<uint16_t> port_{0};
    uint64_t version_ = 0;
    size_t listeners_ = 0;
};
}
