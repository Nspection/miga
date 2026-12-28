#pragma once

#include "WinDivertPacketIo.h"
#include "WinpkPacketIo.h"
#include <atomic>

namespace miga::runtime {
class NetworkPacketIo : public WinDivertPacketIo {
public:
    using WinDivertPacketIo::WinDivertPacketIo;
    ~NetworkPacketIo() {
        reinject.SetCompletionFlag(nullptr);
        tunnel.SetCompletionFlag(nullptr);
    }

    bool UsingWinpk() const { return enabled_; }
    bool Active() const { return enabled_ || WinDivertPacketIo::Active(); }
    bool Failed() const { return failed_.load(std::memory_order_acquire); }
    bool Receiving() const { return receiving_.load(std::memory_order_acquire); }
    bool Sending() const { return sending_.load(std::memory_order_acquire); }

    const char* OpenWinpk(bool fullRouting, HANDLE stop) {
        enabled_ = true;
        return winpk.Open(false, fullRouting, stop);
    }

    void ResetStatus() {
        receivedOnce_ = sentWinpkOnce_ = false;
        receiving_ = sending_ = failed_ = false;
        reinject.SetCompletionFlag(&sending_);
        tunnel.SetCompletionFlag(&sending_);
    }

    void Fail() {
        if (!failed_.exchange(true, std::memory_order_acq_rel) && captureLost) captureLost();
    }

    DWORD Close() {
        auto error = winpk.Close();
        if (error == ERROR_SUCCESS) {
            enabled_ = false;
            error = WinDivertPacketIo::Close();
        }
        return error;
    }

    bool ReadWinpk(auto&& packet) {
        bool received = false;
        const auto ok = winpk.Read(std::forward<decltype(packet)>(packet), received);
        if (received) RecordReceive();
        RecordWinpkSend();
        if (!ok) Fail();
        return ok;
    }

    void RecordReceive() {
        if (receivedOnce_) return;
        receivedOnce_ = true;
        receiving_.store(true, std::memory_order_release);
    }

    bool SendDirect(const uint8_t* bytes, size_t size, const PacketContext& context,
        const AsyncTunnelSender::Timing* timing = nullptr) {
        if (!enabled_) return WinDivertPacketIo::SendDirect(bytes, size, context, timing);
        if (timing) return SendWinpk(bytes, size, &context, 1, timing, {});
        return QueueWinpk(bytes, size, context);
    }

    bool SendDirectConfirmed(const uint8_t* bytes, size_t size, const PacketContext& context) {
        if (!enabled_) return WinDivertPacketIo::SendDirect(bytes, size, context);
        return SendWinpk(bytes, size, &context, 1, nullptr, {});
    }

    bool Reinject(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        const AsyncTunnelSender::Timing* timing = nullptr, bool direct = false) {
        if (!enabled_) return WinDivertPacketIo::Reinject(bytes, size, contexts, count, timing, direct);
        if (!timing && count == 1) return QueueWinpk(bytes, size, contexts[0]);
        return SendWinpk(bytes, size, contexts, count, timing, {});
    }

    bool ReinjectObserved(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        AsyncTunnelSender::Completion completion, const AsyncTunnelSender::Timing* timing = nullptr, bool direct = false) {
        if (!enabled_)
            return WinDivertPacketIo::ReinjectObserved(bytes, size, contexts, count, std::move(completion), timing, direct);
        return SendWinpk(bytes, size, contexts, count, timing, std::move(completion));
    }

    bool SendTunnel(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        const AsyncTunnelSender::Timing* timing = nullptr) {
        if (!enabled_) return WinDivertPacketIo::SendTunnel(bytes, size, contexts, count, timing);
        return SendWinpk(bytes, size, contexts, count, timing, {}, true);
    }

    bool SendTunnelObserved(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        AsyncTunnelSender::Completion completion, const AsyncTunnelSender::Timing* timing = nullptr) {
        if (!enabled_)
            return WinDivertPacketIo::SendTunnelObserved(bytes, size, contexts, count, std::move(completion), timing);
        return SendWinpk(bytes, size, contexts, count, timing, std::move(completion), true);
    }

    WinpkPacketIo winpk;
    std::function<void()> captureLost;
    AsyncTunnelSender::Submission winpkOutbound, winpkInbound;

private:
    void RecordWinpkSend() {
        if (sentWinpkOnce_ || !winpk.Sent()) return;
        sentWinpkOnce_ = true;
        sending_.store(true, std::memory_order_release);
    }

    bool QueueWinpk(const uint8_t* bytes, size_t size, const PacketContext& context) {
        if (Failed()) return false;
        const auto result = winpk.Queue(bytes, size, context);
        if (result != WinpkPacketIo::SendResult::Queued) RecordWinpkSend();
        if (result == WinpkPacketIo::SendResult::Failed) Fail();
        return result == WinpkPacketIo::SendResult::Queued || result == WinpkPacketIo::SendResult::Sent;
    }

    bool SendWinpk(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        const AsyncTunnelSender::Timing* timing, AsyncTunnelSender::Completion completion, bool tunnel = false) {
        auto result = WinpkPacketIo::SendResult::Rejected;
        if (!Failed()) {
            AsyncTunnelSender::Clock::time_point began{};
            result = winpk.Send(bytes, size, contexts, count, timing ? &began : nullptr);
            RecordWinpkSend();
            if (result == WinpkPacketIo::SendResult::Sent) {
                if (timing) {
                    auto& submission = tunnel ? winpkOutbound : winpkInbound;
                    if (submission) submission({timing, 1}, began);
                }
            } else if (result == WinpkPacketIo::SendResult::Failed) Fail();
        }
        const bool success = result == WinpkPacketIo::SendResult::Sent;
        if (completion) completion(success);
        return success;
    }

    bool enabled_ = false, receivedOnce_ = false, sentWinpkOnce_ = false;
    std::atomic<bool> failed_{false}, receiving_{false}, sending_{false};
};
}
