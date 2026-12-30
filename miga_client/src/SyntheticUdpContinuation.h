#pragma once

#include "WinDivertPacketIo.h"
#include "runtime/SyntheticDnsResolver.h"
#include <thread>

namespace miga::runtime {

// Service-owned protection. It outlives the transport runtime during control 130/129.
class SyntheticUdpContinuation {
public:
    static constexpr auto PoolFilter = "outbound and ip and ip.DstAddr >= 198.18.0.2 and ip.DstAddr <= 198.19.255.254";
    SyntheticUdpContinuation(const WinDivertApi& api, SyntheticDnsResolver& dns, Logger* logger);
    ~SyntheticUdpContinuation();
    DWORD Start();
    DWORD Stop();
    bool Open() const { return enabled_.load(); }
    bool Ready() const { return healthy_.load(); }
    void Track(const Packet& packet, const RouteDecision& decision, const Configuration& config, uint64_t generation);
    uint64_t Proof(const SocketTuple& tuple, uint32_t peer, int64_t packetQpc = 0,
        uint64_t generation = 0, const OwnerRecord& owner = {});
    void Confirm(const SocketTuple& tuple, uint64_t proof, bool outbound);
    void Handoff(const std::string& revision);
    void CheckRevision(const std::string& revision, bool eligible);
    void Revoke();

    struct Bind {
        uint32_t address = 0, pid = 0;
        int64_t created = 0;
        bool operator==(const Bind&) const = default;
    };
    static bool Revokes(const WINDIVERT_ADDRESS& event, const SocketTuple& tuple,
        uint32_t peer, uint32_t pid, uint64_t endpoint, int64_t observed);

private:
    friend struct SyntheticUdpContinuationTestAccess;
    static constexpr size_t CandidateCapacity = 64;
    static constexpr size_t ActiveBridgeCapacity = 8;
    static constexpr size_t BridgeCapacity = ActiveBridgeCapacity * 2; // Includes closing wire tuples in quarantine.
    struct Candidate {
        SocketTuple tuple;
        uint32_t peer, index, subIndex;
        Bind bind;
        OwnerRecord owner;
        TunnelRouteCache::SyntheticUdpPaths paths;
        uint64_t dnsVersion, proof, generation;
        int64_t bindObservedQpc = 0, verifiedOutboundQpc = 0;
        Clock::time_point created, sent{}, replied{};
        bool ambiguous = false;

        Clock::time_point LastActivity() const { return (std::max)({created, sent, replied}); }
        Clock::time_point LastExchange() const { return (std::min)(sent, replied); }
        bool Closed() const {
            const auto& activity = *owner->activity;
            return !activity.present.load() || activity.closed.load() || activity.cutoff.load();
        }
        bool SameFlow(uint64_t activeGeneration, const OwnerRecord& activeOwner) const {
            return activeGeneration == generation && activeOwner && activeOwner->owner == owner->owner &&
                activeOwner->activity == owner->activity;
        }
        bool ConfirmWitness(int64_t packetQpc, const std::optional<Bind>& current) {
            if (!bindObservedQpc || packetQpc <= bindObservedQpc) return false;
            if (current != bind) {
                ambiguous = true;
                return false;
            }
            verifiedOutboundQpc = packetQpc;
            return true;
        }
    };
    struct Bridge;
    void Protect();
    void ReadPool(bool recovering);
    void PruneCandidates(Clock::time_point now);
    void KeepCandidate(Candidate candidate);
    std::vector<const Candidate*> HandoffCandidates(Clock::time_point now) const;

    const WinDivertApi& api_;
    SyntheticDnsResolver& dns_;
    Logger* logger_;
    TunnelRouteCache routes_;
    std::atomic<bool> enabled_{false}, healthy_{false};
    HANDLE stop_ = nullptr, poolReady_ = nullptr, pool_ = INVALID_HANDLE_VALUE;
    std::thread poolThread_;
    std::mutex guardMutex_;
    std::mutex mutex_;
    std::unordered_map<FlowKey, Candidate, FlowKeyHash> candidates_;
    std::vector<uint64_t> ownerTable_;
    Clock::time_point nextPrune_{};
    uint64_t nextProof_ = 0;
    std::vector<std::unique_ptr<Bridge>> bridges_;
    std::string revision_;
};
}
