#pragma once

#include "AsyncTunnelSender.h"
#include "Ipv4Batch.h"
#include "WinDivertPacketContext.h"
#include <deque>
#include <utility>

namespace miga::runtime {
struct WinDivertApi {
    decltype(&WinDivertRecvEx) receive = &WinDivertRecvEx;
    decltype(&GetOverlappedResult) result = &GetOverlappedResult;
    decltype(&CancelIoEx) cancel = &CancelIoEx;
    decltype(&WinDivertOpen) open = &WinDivertOpen;
    decltype(&WinDivertClose) close = &WinDivertClose;
    decltype(&WinDivertShutdown) shutdown = &WinDivertShutdown;
    decltype(&WinDivertSend) send = &WinDivertSend;
};

// Cancellation must complete while the event, addresses and packet bytes
// are still alive. SOCKET observations use the same overlapped lifetime.
struct WinDivertRead {
    explicit WinDivertRead(const WinDivertApi& driver);
    ~WinDivertRead();
    WinDivertRead(const WinDivertRead&) = delete;
    WinDivertRead& operator=(const WinDivertRead&) = delete;
    void Cancel();

    std::array<WINDIVERT_ADDRESS, 64> addresses{};
    OVERLAPPED operation{};
    UINT addressLength = 0;
    bool pending = false;
    HANDLE handle = INVALID_HANDLE_VALUE;
    const WinDivertApi& api;
};

class WinDivertPacketIo {
public:
    using Clock = std::chrono::steady_clock;

    explicit WinDivertPacketIo(const WinDivertApi& api) : api_(api) {}

    class Receive {
    public:
        explicit Receive(const WinDivertPacketIo& io) : read_(io.api_) {}
        HANDLE Event() const { return read_.operation.hEvent; }
        bool Ready() const { return ready_; }
        void Cancel() { read_.Cancel(); }

        struct Batch {
            size_t count = 0;
            size_t parsed = 0;
            const char* invalid = nullptr;
        };
        Batch Validate() const;

        // The caller has validated the prefix and owns each view only until
        // it reissues this receive. Do not copy payloads at the I/O boundary.
        void Visit(size_t parsed, auto&& packet) {
            ready_ = false;
            size_t offset = 0;
            for (size_t i = 0; i < parsed; ++i) {
                const auto length = Ipv4BatchPacketLength(data_.data(), length_, offset);
                packet(data_.data() + offset, length, FromWinDivert(read_.addresses[i]), observed_);
                offset += length;
            }
        }

    private:
        friend class WinDivertPacketIo;
        std::vector<uint8_t> data_ = std::vector<uint8_t>(256 * 1024);
        WinDivertRead read_;
        UINT length_ = 0;
        bool ready_ = false;
        Clock::time_point observed_{};
    };

    bool Issue(Receive& receive, DWORD& error);
    DWORD Poll(Receive& receive);

    size_t ReaderCount() const { return readers_.size(); }
    bool Active() const { return network_ != INVALID_HANDLE_VALUE || !readers_.empty(); }
    bool OpenSend();
    bool OpenCombined(const char* filter);
    bool AddReader(const char* filter);
    bool ShutdownPreviousReader();
    DWORD DiscardLastReader();
    bool AdvanceReader(DWORD& error);
    DWORD CloseSend();
    DWORD Close();

    // Independent queues retain the existing batching, immediate direct
    // flush, submission timing and completion behavior.
    AsyncTunnelSender reinject, tunnel;

    bool SendDirect(const uint8_t* bytes, size_t size, const PacketContext& context,
        const AsyncTunnelSender::Timing* timing = nullptr) {
        return reinject.SendDirect(network_, bytes, size, context, timing);
    }
    bool Reinject(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        const AsyncTunnelSender::Timing* timing = nullptr, bool direct = false) {
        return reinject.Send(network_, bytes, size, contexts, count, timing, direct);
    }
    bool ReinjectObserved(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        AsyncTunnelSender::Completion completion, const AsyncTunnelSender::Timing* timing = nullptr, bool direct = false) {
        return reinject.SendObserved(network_, bytes, size, contexts, count, std::move(completion), timing, direct);
    }
    bool SendTunnel(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        const AsyncTunnelSender::Timing* timing = nullptr) {
        return tunnel.Send(network_, bytes, size, contexts, count, timing);
    }
    bool SendTunnelObserved(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        AsyncTunnelSender::Completion completion, const AsyncTunnelSender::Timing* timing = nullptr) {
        return tunnel.SendObserved(network_, bytes, size, contexts, count, std::move(completion), timing);
    }

private:
    friend struct WinDivertPacketIoTestAccess;
    DWORD CloseHandle(HANDLE& handle);
    const WinDivertApi& api_;
    HANDLE network_ = INVALID_HANDLE_VALUE;
    // Reinjection stays on one handle while old readers drain in order.
    std::deque<HANDLE> readers_;
};
}
