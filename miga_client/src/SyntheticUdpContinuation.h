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
    void Track(const Packet& packet, const RouteDecision& decision, const Configuration& config);
    bool Tracks(const SocketTuple& tuple, uint32_t peer);
    void Sent(const SocketTuple& tuple, uint32_t peer);
    void Replied(const SocketTuple& wire, uint32_t fake);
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
    struct Candidate;
    struct Bridge;
    void Protect();

    const WinDivertApi& api_;
    SyntheticDnsResolver& dns_;
    Logger* logger_;
    TunnelRouteCache routes_;
    std::atomic<bool> enabled_{false}, healthy_{false};
    HANDLE stop_ = nullptr, poolReady_ = nullptr, pool_ = INVALID_HANDLE_VALUE;
    std::thread poolThread_;
    std::mutex mutex_;
    std::vector<Candidate> candidates_;
    std::vector<std::unique_ptr<Bridge>> bridges_;
    std::string revision_;
};
}
