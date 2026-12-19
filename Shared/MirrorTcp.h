#pragma once
#include "MirrorDatagram.h"
#include "InternetChecksum.h"
#include <chrono>
#include <condition_variable>
#include <deque>
#include <mutex>

namespace miga::mirror {
// A single active-open IPv4 stream for SSH. The only I/O is authenticated
// VPN packets. No sockets, routing changes or fallback to the target.
class TcpStream final {
    using Clock = std::chrono::steady_clock;
    using Bytes = std::vector<uint8_t>;
    static constexpr size_t Capacity = 32768;
    static constexpr size_t Mss = 1140;
    const uint32_t src_, dst_;
    const uint16_t local_, remote_;
    std::mutex mutex_;
    std::condition_variable changed_;
    std::deque<uint8_t> outgoing_, incoming_;
    uint32_t base_, next_ = 0;
    size_t sent_ = 0, limit_ = Mss * 2, window_ = 0, segment_ = 536;
    unsigned retries_ = 0;
    bool connected_ = false, stopped_ = false, ack_ = false, eof_ = false;
    Clock::time_point expires_{}, lastAck_{};

    static uint16_t Checksum(const uint8_t* p, size_t n) {
        InternetChecksum sum;
        sum.Add(p+12, 8);
        const uint8_t protocol[]{0, 6, uint8_t((n-20)>>8), uint8_t(n-20)};
        sum.Add(protocol, sizeof(protocol));
        sum.Add(p+20, n-20);
        return sum.Value();
    }
    Bytes Frame(uint8_t flags, size_t offset, size_t length) {
        const size_t header = flags == 2 ? 44 : 40;
        Bytes frame(header+length);
        auto* p = frame.data();
        p[0]=0x45; p[8]=64; p[9]=6;
        Write16(p+2, uint16_t(frame.size()));
        Write16(p+6, 0x4000);
        Write32(p+12,src_); Write32(p+16,dst_);
        InternetChecksum ip;
        ip.Add(p,20);
        auto check = ip.Value();
        std::memcpy(p+10,&check,2);
        Write16(p+20,local_); Write16(p+22,remote_);
        Write32(p+24,base_+uint32_t(offset)); Write32(p+28,next_);
        p[32] = flags == 2 ? 0x60 : 0x50;
        p[33] = flags;
        Write16(p+34,uint16_t(Capacity-incoming_.size()));
        if (flags == 2) {
            p[40]=2; p[41]=4; Write16(p+42,uint16_t(Mss));
        }
        std::copy_n(outgoing_.begin()+offset,length,p+header);
        check = Checksum(p,frame.size());
        std::memcpy(p+36,&check,2);
        ack_=false;
        lastAck_=Clock::now();
        return frame;
    }
    void Fail() {
        stopped_=true;
        changed_.notify_all();
    }
public:
    TcpStream(uint32_t src,uint32_t dst,uint16_t port,uint16_t local,uint32_t sequence)
        : src_(src), dst_(dst), local_(local), remote_(port), base_(sequence) {
        stopped_=!src || !PublicTarget(dst) || src==dst || !port || !local;
    }
    bool Ready() {
        std::lock_guard lock(mutex_);
        return connected_ && !stopped_ && !eof_;
    }
    void Close() {
        std::lock_guard lock(mutex_);
        Fail();
    }
    int Write(const uint8_t* p,size_t n) {
        std::lock_guard lock(mutex_);
        if (!p || stopped_ || eof_) return -1;
        n = (std::min)(Capacity-outgoing_.size(),n);
        outgoing_.insert(outgoing_.end(),p,p+n);
        if (n) changed_.notify_all();
        return int(n);
    }
    int Read(uint8_t* p,size_t n,int timeout) {
        std::unique_lock lock(mutex_);
        changed_.wait_for(lock,std::chrono::milliseconds(std::clamp(timeout,0,100)),
                          [&]{ return stopped_ || eof_ || !incoming_.empty(); });
        if (incoming_.empty()) return stopped_ || eof_ ? -1 : 0;
        n=(std::min)(n,incoming_.size());
        if (incoming_.size() >= Capacity-Mss) ack_=true;
        std::copy_n(incoming_.begin(),n,p);
        incoming_.erase(incoming_.begin(),incoming_.begin()+n);
        changed_.notify_all();
        return int(n);
    }
    Bytes Poll(int timeout) {
        std::unique_lock lock(mutex_);
        const auto end=Clock::now()+std::chrono::milliseconds(std::clamp(timeout,0,100));
        while (!stopped_) {
            const auto now=Clock::now();
            if ((!connected_ || sent_) && now>=expires_) {
                if (++retries_>9) { Fail(); break; }
                expires_=now+std::chrono::milliseconds(400u << (std::min)(retries_-1,3u));
                if (!connected_) return Frame(2,0,0);
                limit_=segment_;
                return Frame(0x18,0,(std::min)(sent_,segment_));
            }
            const auto allowed=(std::min)({outgoing_.size(),window_,limit_});
            if (connected_ && !eof_ && sent_<allowed) {
                const auto count=(std::min)(segment_,allowed-sent_);
                if (!sent_) expires_=now+std::chrono::milliseconds(500);
                auto packet=Frame(0x18,sent_,count);
                sent_+=count;
                return packet;
            }
            if (connected_ && (ack_ || (!window_ && !outgoing_.empty() &&
                now-lastAck_>=std::chrono::seconds(1)))) return Frame(0x10,sent_,0);
            if (now>=end) break;
            changed_.wait_until(lock,end);
        }
        return {};
    }
    bool Accept(const uint8_t* p,size_t n) {
        if (!p || n<40 || n>65535 || p[0]!=0x45 || p[9]!=6 || Read16(p+2)!=n ||
            (Read16(p+6)&0xbfff) || Read32(p+12)!=dst_ || Read32(p+16)!=src_ ||
            Read16(p+20)!=remote_ || Read16(p+22)!=local_ || Checksum(p,n)) return false;
        const size_t header=20+(p[32]>>4)*4;
        if (header<40 || header>n) return false;
        std::lock_guard lock(mutex_);
        if (stopped_) return false;
        const auto flags=p[33];
        const auto seq=Read32(p+24), ack=Read32(p+28);
        if (flags&4) {
            if (connected_ ? seq==next_ : ((flags&16) && ack==base_+1)) Fail();
            return false;
        }
        if (!(flags&16)) return false;
        if (!connected_) {
            if (!(flags&2) || ack!=base_+1 || (flags&1)) return false;
            for (size_t i=40;i<header;) {
                auto kind=p[i++];
                if (!kind) break;
                if (kind==1) continue;
                if (i>=header || p[i]<2 || i+p[i]-1>header) return false;
                if (kind==2 && p[i]==4) segment_=std::clamp<size_t>(Read16(p+i+1),1,Mss);
                i+=p[i]-1;
            }
            connected_=true; base_=ack; next_=seq+1; retries_=0;
            window_=Read16(p+34); ack_=true;
        } else {
            const auto consumed=uint32_t(ack-base_);
            if (seq!=next_ || (flags&2) || consumed>sent_) {
                ack_=true; changed_.notify_all(); return false;
            }
            if (consumed) {
                outgoing_.erase(outgoing_.begin(),outgoing_.begin()+consumed);
                base_=ack; sent_-=consumed; retries_=0;
                limit_=(std::min)(Capacity,limit_+segment_);
                expires_=Clock::now()+std::chrono::milliseconds(500);
            }
            window_=Read16(p+34);
            if (n>header || (flags&1)) {
                ack_=true;
                if (!eof_ && n-header<=Capacity-incoming_.size()) {
                    incoming_.insert(incoming_.end(),p+header,p+n);
                    next_+=uint32_t(n-header);
                    if (flags&1) { ++next_; eof_=true; }
                }
            }
        }
        changed_.notify_all();
        return true;
    }
};
}
