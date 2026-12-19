#pragma once
#include "MirrorDatagram.h"
#include <chrono>
#include <condition_variable>
#include <deque>
#include <functional>
#include <mutex>
#include <utility>

namespace miga::mirror {
// One instance per target and outer connection. Never reuse a path across
// authentication epochs. The owner supplies the *outer* data session only.
class Path final {
public:
    using Packet = std::vector<uint8_t>;
    using Output = std::function<bool(const Packet &)>;
    Path(uint32_t source, uint32_t target, uint16_t control, uint16_t data, Output send)
        : source_(source), target_(target), control_(control), data_(data), output_(std::move(send)) {}

    bool Ready() const {
        std::lock_guard<std::mutex> lock(mutex_);
        return !closed_ && source_ && control_ && data_ && control_ != data_ &&
            PublicTarget(target_) && source_ != target_ && output_;
    }
    bool Transmit(bool data, uint16_t port, const Packet &bytes) {
        if (!Ready()) return false;
        if (!port || bytes.empty() || bytes.size() > 65499 - Header) return false;
        Packet packet(Header + bytes.size());
        Datagram(packet.data(), packet.size(), source_, data ? data_ : control_, target_, port);
        std::copy(bytes.begin(), bytes.end(), packet.begin()+Header);
        return output_(packet);
    }
    // Called only for packets authenticated by the outer session.
    bool Accept(const uint8_t *p, size_t n) {
        if (!p || n < 28 || n > 65499 || p[0] != 0x45 || p[9] != 17 ||
            Read16(p+2) != n || (Read16(p+6) & 0xbfff) || Read16(p+24) != n-20 ||
            Read32(p+16) != source_) return false;
        const auto from = Read16(p+20), to = Read16(p+22);
        if (to != control_ && to != data_) return false;
        std::lock_guard<std::mutex> lock(mutex_);
        if (closed_) return false;
        if (Read32(p+12)!=target_ || !from || n==28) return false;
        auto &queue = to == data_ ? dataQueue_ : controlQueue_;
        if (queue.size() >= 128 || queued_+n-28 > 512*1024) return false;
        queue.emplace_back(from,Packet(p+28,p+n));
        queued_ += n-28;
        event_.notify_all();
        return true;
    }
    int Receive(bool data, uint8_t *p, size_t capacity, uint16_t &port, int timeoutMs) {
        std::unique_lock<std::mutex> lock(mutex_);
        auto &queue = data ? dataQueue_ : controlQueue_;
        event_.wait_for(lock,std::chrono::milliseconds(timeoutMs),[&]{ return closed_ || !queue.empty(); });
        if (closed_ || queue.empty()) return 0;
        auto item = std::move(queue.front());
        queue.pop_front();
        queued_ -= item.second.size();
        if (!p || item.second.size()>capacity) return 0;
        port = item.first;
        std::copy(item.second.begin(), item.second.end(), p);
        return int(item.second.size());
    }
    void Close() {
        std::lock_guard<std::mutex> lock(mutex_);
        closed_=true;
        dataQueue_.clear();
        controlQueue_.clear();
        queued_=0;
        event_.notify_all();
    }
private:
    const uint32_t source_, target_;
    const uint16_t control_, data_;
    const Output output_;
    mutable std::mutex mutex_;
    std::condition_variable event_;
    bool closed_=false;
    size_t queued_=0;
    std::deque<std::pair<uint16_t,Packet>> controlQueue_, dataQueue_;
};
}
