#pragma once

#include "SocketDirectory.h"

namespace miga::runtime {
class FlowTable {
public:
    enum class Action { Send, Classify, Wait, Drop };
    enum class ReplyConflict { None, Generation, Policy };
    struct Decision {
        Action action = Action::Classify;
        FlowRoute route;
        uint64_t generation = 0;
        OwnerRecord owner;
        const char* reason = "new_flow";
        const char* detail = nullptr;
    };
    explicit FlowTable(SocketDirectory& sockets);
    static constexpr char TcpPolicyChanged[] = "tcp_policy_changed";
    static constexpr size_t MaximumRetiredUdpWires = 65536;
    struct Probe { FlowKey key; uint64_t id; Clock::time_point activity; OwnerRecord owner; uint64_t version; };
    using ProbeHandler = std::function<bool(std::vector<Probe>)>;
    void SetProbeHandler(ProbeHandler handler);
    void Seed(const SocketTuple& tuple, int64_t timestamp, Clock::time_point now, bool verifyIpv4 = false);
    Decision Lookup(const PacketView& packet, int64_t timestamp, Clock::time_point now);
    bool Commit(const PacketView& packet, int64_t timestamp, const RouteDecision& decision, Clock::time_point now, const char** failure = nullptr);
    Decision Expire(const PacketView& packet, int64_t timestamp, Clock::time_point now);
    std::optional<uint32_t> Inbound(const PacketView& packet, int64_t timestamp, size_t server,
        Clock::time_point now, bool reverse = false, ReplyConflict* conflict = nullptr);
    using KeepRoute = std::function<bool(const FlowKey&, const FlowRoute&, const OwnerRecord&, const RouteEvidence&)>;
    void RecheckRoutes(const KeepRoute& keep = {});
    bool StillRouted(const Packet& packet, const FlowRoute& route, Clock::time_point now);
    std::optional<FlowRoute> RouteToRecheck(const FlowKey& key) const;
    void Servers(const std::unordered_set<size_t>& live);
    void Cleanup(Clock::time_point now, size_t budget = 128);
    void Probed(const Probe& probe, std::optional<bool> present, Clock::time_point now);
    std::optional<uint32_t> Reverse(const SocketTuple& wire, size_t server, int64_t timestamp, Clock::time_point now) const;
    size_t Size() const;
    size_t RetiredDirectReplyCount() const { return retiredDirectUdpWires_.size(); }
    // The network thread owns this index, including mappings retained across reloads.
    template<class Visitor> void DirectReplyEndpoints(Visitor visit) const {
        for (const auto& entry : reverse_) {
            const auto& key = entry.first;
            if (!key.server && !visit(key.flow)) return;
        }
        for (const auto& entry : retiredDirectUdpWires_) {
            if (!visit(entry.first)) return;
        }
    }
    void Clear();
private:
    struct Flow {
        uint64_t id = 0;
        uint64_t socketVersion = 0;
        uint64_t probeVersion = 0;
        int64_t first = 0;
        Clock::time_point lastSeen;
        FlowRoute route;
        RouteEvidence evidence;
        OwnerRecord owner, successor;
        std::optional<uint32_t> syn;
        bool finOut = false, finIn = false, reset = false;
        bool seeded = false;
        bool recheck = false;
        bool policyRejected = false;
        bool ownerIndependent = false;
    };
    static Clock::time_point Due(const Flow& flow, uint8_t protocol);
    bool CanProbe(const Flow& flow, uint8_t protocol) const;
    void RefreshSuccessor(Flow& flow, const SocketTuple& tuple, Clock::time_point now);
    bool Usable(const Flow& flow, uint8_t protocol, Clock::time_point now) const;
    struct ReverseKey {
        FlowKey flow; size_t server;
        bool operator==(const ReverseKey& other) const;
    };
    struct ReverseHash {
        size_t operator()(const ReverseKey& key) const;
    };
    void RemoveReverse(const FlowKey& key, const Flow& flow);
    bool RetireUdpWire(const FlowKey& key, const FlowRoute& old, const FlowRoute& next, Clock::time_point now);
    void ExpireRetiredUdpWires(Clock::time_point now, size_t budget);
    void Touch(Flow& flow, const SocketTuple& tuple, int64_t timestamp, Clock::time_point now,
        const TcpPacketState* tcp, bool incoming);
    SocketDirectory& sockets_;
    std::unordered_map<FlowKey, Flow, FlowKeyHash> flows_;
    DeadlineIndex<FlowKey, FlowKeyHash> deadlines_;
    uint64_t nextId_ = 0;
    std::unordered_map<ReverseKey, FlowKey, ReverseHash> reverse_;
    std::unordered_map<ReverseKey, Clock::time_point, ReverseHash> retiredTunnelUdpWires_;
    std::unordered_map<FlowKey, Clock::time_point, FlowKeyHash> retiredDirectUdpWires_;
    DeadlineIndex<ReverseKey, ReverseHash> retiredUdpDeadlines_;
    ProbeHandler probe_;
};
}
