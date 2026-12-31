#pragma once

#include "SocketDirectory.h"
#include "../TunnelRouteCache.h"
#include <span>

namespace miga::runtime {
class FlowTable {
    struct Flow;
public:
    enum class Action { Send, Classify, Wait, Drop };
    enum class ReplyConflict { None, Generation, Policy };
    enum class Observation { Observe, Defer };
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
    Decision Lookup(const PacketView& packet, int64_t timestamp, Clock::time_point now,
        Observation observation = Observation::Observe);
    struct PinnedDirect {
        uint64_t generation = 0;
        uint64_t revision = 0;
        uint32_t peer = 0;
        TunnelRouteCache::Ipv4Path path;
    };
    using FinDigest = std::array<uint8_t, 32>;
    struct FinPayload {
        std::span<const uint8_t> bytes;
        bool (*hash)(std::span<const uint8_t>, FinDigest&) = nullptr;
    };
    void TrackSyntheticDirectSyn(const PacketView& packet, const PacketContext& address,
        const TunnelRouteCache::SyntheticDirectPath& path, uint64_t policyEpoch);
    struct SyntheticDirectSend {
    private:
        friend class FlowTable;
        // Used only during the send on the network thread. Completions keep the key and generation.
        Flow* flow = nullptr;
        bool pendingPeerFin = false;
        bool deferredPeerReset = false;
    };
    struct SyntheticDirectDelivery {
        struct PeerFinInjection {
            uint32_t receivePosition;
            uint64_t id;
        };
        struct PeerFinSend {
            uint32_t end;
            uint64_t id;
        };
        struct ClientFinSend {
            TcpPacketState packet;
            uint64_t id;
            std::optional<FinDigest> digest;
        };
        FlowKey key;
        uint64_t generation;
        std::optional<uint32_t> acknowledgedEnd;
        std::optional<PeerFinInjection> peerFinInjection;
        bool incoming;
        bool finalAck;
        std::optional<PeerFinSend> peerFinSend;
        uint64_t peerFinAckThrough = 0;
        std::optional<uint32_t> pendingPeerFinalAckSequence;
        bool peerReset = false;
        std::optional<ClientFinSend> clientFinSend;
        uint64_t clientFinAckThrough = 0;
    };
    SyntheticDirectSend PrepareSyntheticDirectSend(const SocketTuple& tuple, const PacketView& packet,
        const PacketContext& address, const FinPayload& payload, uint64_t deferredGeneration, bool pinned,
        std::optional<SyntheticDirectDelivery>& delivery);
    void CompleteSyntheticDirectDelivery(const SyntheticDirectDelivery& delivery, bool success);
    bool HasPendingPeerFin(const SocketTuple& tuple) const;
    bool HasPendingClientFin(const SocketTuple& tuple) const;
    bool HasPendingPeerReset(const SocketTuple& tuple) const;
    void ConfirmSyntheticDirectPacket(SyntheticDirectSend send, const SocketTuple& tuple, const PacketView& packet,
        const PacketContext& address, bool deferred);
    void RejectEarlierSyntheticHandshake(const PacketView& packet);
    std::optional<PinnedDirect> SyntheticDirectPin(const PacketView& packet, const PacketContext& address,
        uint32_t fake, uint64_t policyEpoch, Clock::time_point now, const FinPayload& payload);
    void ConfirmSyntheticDirectPath(const SocketTuple& tuple, uint64_t generation, uint64_t revision);
    bool Commit(const PacketView& packet, int64_t timestamp, const RouteDecision& decision, Clock::time_point now, const char** failure = nullptr);
    Decision Expire(const PacketView& packet, int64_t timestamp, Clock::time_point now);
    std::optional<uint32_t> Inbound(const PacketView& packet, int64_t timestamp, size_t server,
        Clock::time_point now, bool reverse = false, ReplyConflict* conflict = nullptr,
        uint64_t* deferredSyntheticGeneration = nullptr);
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
    struct Fin {
        TcpPacketState packet;
        FinDigest digest{};
        bool Matches(const TcpPacketState& tcp, const FinPayload& payload, bool mayOmitPayload = false) const;
        uint32_t End() const { return packet.sequence + packet.payloadLength + 1u; }
    };
    struct PendingPeerFin {
        Fin fin;
        uint64_t firstSend;
        uint64_t clientFinAckThrough = 0;
        bool ambiguous = false;
        void Merge(const PendingPeerFin& other);
    };
    struct PeerFinEndpoint {
        uint32_t end;
        struct Attempt {
            uint64_t id;
            PendingPeerFin candidate;
        };
        std::optional<PendingPeerFin> injected;
        std::vector<Attempt> inFlight;
        uint64_t firstSuccessfulSend = 0;
        struct LocalAck {
            SocketTuple tuple;
            int64_t timestamp;
            uint64_t through;
            bool beforeClientFin;
            uint64_t deliveredThrough = 0;
            uint64_t finalDeliveredThrough = 0;
            std::unordered_map<uint32_t, uint64_t> deliveredPeerFinalAcks;
        };
        std::optional<LocalAck> localAck;
        PendingPeerFin Candidate() const;
        bool Complete(uint64_t id, bool success);
    };
    struct PendingPeerFins {
        static constexpr size_t MaximumCandidates = 8;
        std::vector<PeerFinEndpoint> endpoints;
        PeerFinEndpoint* Find(uint32_t end);
        bool Register(Fin fin, uint64_t id, uint64_t clientFinAckThrough);
    };
    struct ClientFinEndpoint {
        std::vector<uint64_t> inFlight;
        uint64_t acknowledgedThrough = 0;
        uint64_t finalAcknowledgedThrough = 0;
    };
    struct SyntheticDirectHandshake {
        TunnelRouteCache::Ipv4Path path;
        uint64_t revision;
        uint64_t policyEpoch;
        uint32_t subInterface;
        std::optional<uint32_t> peerSyn, peerNext;
        std::optional<uint32_t> clientFinEnd, peerFinEnd;
        size_t clientFinsInFlight = 0;
        uint64_t clientFinConfirmedSend = 0;
        uint64_t peerFinConfirmedSend = 0;
        uint64_t peerFinFirstPossibleSend = 0;
        std::optional<SyntheticDirectDelivery::PeerFinInjection> peerFinInjection;
        bool established = false;
        bool clientFinAcknowledged = false;
        bool clientFinPayloadAcknowledged = false;
        bool peerFinAcknowledged = false;
        bool peerFinPayloadAcknowledged = false;
        bool peerFinObservedByClient = false;
        bool peerFinAmbiguous = false;
        bool pendingPeerFinOverflow = false;
        size_t peerFinOverflowInFlight = 0;
        std::optional<bool> clientFinAfterPeerFin;
        bool SameInterface(const PacketContext& address) const;
    };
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
        std::optional<SyntheticDirectHandshake> syntheticDirect;
        size_t peerResetsInFlight = 0;
        bool finOut = false, finIn = false, reset = false;
        bool seeded = false;
        bool recheck = false;
        bool policyRejected = false;
        bool ownerIndependent = false;
    };
    static Clock::time_point Due(const Flow& flow, uint8_t protocol);
    bool ConfirmPeerFin(Flow& flow, const PeerFinEndpoint& endpoint);
    void UpdateConfirmedPeerFin(Flow& flow, const PeerFinEndpoint& endpoint);
    uint64_t ClientFinAckThrough(const Flow& flow, const TcpPacketState& packet) const;
    bool IsClientFinEndpoint(const Flow& flow, uint32_t end) const;
    void RecordClientFinAck(Flow& flow, uint32_t end, uint64_t through, bool finalAck);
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
    std::unordered_map<uint64_t, Fin> clientFins_, peerFins_;
    std::unordered_map<uint64_t, PendingPeerFins> pendingPeerFins_;
    std::unordered_map<uint64_t, std::unordered_map<uint32_t, ClientFinEndpoint>> pendingClientFins_;
    DeadlineIndex<FlowKey, FlowKeyHash> deadlines_;
    uint64_t nextId_ = 0;
    uint64_t nextFinSendId_ = 0;
    std::unordered_map<ReverseKey, FlowKey, ReverseHash> reverse_;
    std::unordered_map<ReverseKey, Clock::time_point, ReverseHash> retiredTunnelUdpWires_;
    std::unordered_map<FlowKey, Clock::time_point, FlowKeyHash> retiredDirectUdpWires_;
    DeadlineIndex<ReverseKey, ReverseHash> retiredUdpDeadlines_;
    ProbeHandler probe_;
};
}
