#pragma once
#include "V2Transport.h"
#include "ProtocolV3Session.h"
#include "MirrorRouteRecovery.h"

namespace miga::v3 {
class Transport final : public runtime::ClientSession {
public:
    Transport(const v2::Invitation&, uint32_t, SOCKET, std::string, std::shared_ptr<v2::V2Transport>,
              bool strict = false, Id purpose = {}, bool monitorMirrorData = false);
    ~Transport() override;
    bool Start(uint32_t local) override;
    void Stop() override;
    void RequestResume() override;
    bool NeedsMirrorTransitRecovery() const override { return needsTransit_.load(); }
    runtime::MirrorAddressReplay CaptureMirrorAddresses() const override;
    void VerifyReopenedMirrorTransit(const runtime::MirrorAddressReplay& addresses) override;
    void SetMaximumPayload(size_t payload) override;
    uint32_t Overhead() const override;
    bool HasAddress(uint32_t local) const override;
    bool HasAddress6(const v2::Address6& local) const override;
    bool AcceptsPort(uint16_t port) const override;
    bool IsControlTuple(uint32_t ip, uint16_t remote, uint16_t local, bool outbound) const override;
    const char* Send(uint8_t*, size_t, uint32_t, runtime::DatagramOutput&, Bytes&, bool&) override;
    runtime::DecodedPacket Decode(const uint8_t*, size_t, uint16_t, bool, Bytes&, std::string&) override;
    std::string Status() const override;
    runtime::SessionStatus Details() const override;
    bool HasNegotiatedUpgrade() const override;
    bool MatchesUpgrade(const ServerConfig& rules) const override;
    bool RememberUpgrade(const std::string& id) const override;
    runtime::DiagnosticAccess OpenDiagnostics() override;
    std::string CompatibilityAction() const override;
    bool RequestCompatibility() override;
    void SetControlPortRange(uint16_t first, uint16_t last) override;
    void DisableSessionAdmin() override;
    bool MatchesAdminIdentity(const Key& key, const Id& id) const override;
    std::string RequestSessionAdmin(const Id& operation, const Bytes& command) override;
private:
    using Clock = Client::Clock;
    static constexpr uint32_t Local6 = 0xf0000000;
    v2::Invitation invitation_;
    Key device_{};
    Id purpose_{};
    uint32_t server_;
    SOCKET socket_;
    std::string profile_;
    std::atomic<bool> incompatible_{false};
    std::shared_ptr<v2::V2Transport> legacy_;
    const bool monitorMirrorData_;
    std::atomic<bool> active_{false}, stop_{false}, admin_{true};
    std::atomic<uint16_t> port_{0}, localPort_{0};
    std::atomic<size_t> maximum_{1472};
    std::atomic<int> lastSendError_{0};
    mutable std::mutex lock_;
    std::condition_variable wake_;
    std::thread worker_;
    std::unique_ptr<Client> client_, candidate_;
    std::vector<v2::Address6> local6_;
    std::deque<uint32_t> missing_;
    std::deque<uint32_t> recoveryAddresses_;
    Bytes response_, output_;
    std::optional<Client::Event> awaiting_;
    uint32_t local_ = 0;
    bool recover_ = false, saved_ = false, changedPath_ = false, verifyOldPath_ = false;
    MirrorRecovery mirrorRecovery_;
    bool verifyReopenedTransit_ = false;
    std::atomic<bool> needsTransit_{false};
    Clock::time_point nextProbe_{}, probeUntil_{}, retry_{}, saveAfter_{};
    bool Legacy() const { return legacy_ && !active_.load(); }
    bool Start3(uint32_t local);
    void Run();
    void CheckMirrorDataPath(Clock::time_point now, Bytes& outgoing, Bytes& probe);
    void RestartMirrorTarget(Clock::time_point now, Bytes& outgoing);
    void Transmit(const Bytes& bytes);
    bool Suspended() const;
    std::optional<Bytes> Exchange(Type type, Client::Event event, const Id& id, const Bytes& argument);
};
}
