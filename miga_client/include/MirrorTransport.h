#pragma once
#include "ClientProtocol.h"
#include "ProtocolV2Session.h"
#include "ConfigManager.h"
#include <ws2tcpip.h>

namespace miga::runtime {
// A profile retains its own session and credentials. Only the outer session
// owns a physical UDP endpoint. The target cannot fall back to that socket.
class MirrorTransport final : public ClientSession {
    std::shared_ptr<ClientSession> outer_, inner_;
    std::shared_ptr<mirror::Path> path_;
    const SOCKET socket_;
    const uint32_t endpoint_, target_;
    const uint16_t probePort_;
    uint32_t local_ = 0;
    std::atomic<bool> stop_{false}, started_{false}, failed_{false};
    std::thread startup_;
    Buffer outerPacket_;
    static constexpr uint16_t Control = 30001, Data = 30002;
    bool Write(const Buffer& packet) {
        // Keep the path usable until inner_->Stop() has sent its close packet.
        if (!outer_->HasAddress(local_)) return false;
        TunnelDatagram builder;
        Buffer work = packet, icmp;
        bool pending = false;
        uint16_t id = 0;
        DatagramOutput out{builder, htonl(local_), endpoint_, Data, id, 65535, true, this,
            [](void*) {}, [](void* ctx, const uint8_t* p, size_t n, size_t count, bool) {
                if (count != 1 || n <= 28) return false;
                auto& self = *static_cast<MirrorTransport*>(ctx);
                sockaddr_in peer{};
                peer.sin_family = AF_INET;
                peer.sin_addr.s_addr = self.endpoint_;
                peer.sin_port = htons(mirror::Read16(p+22));
                return sendto(self.socket_, reinterpret_cast<const char*>(p+28), int(n-28), 0,
                              reinterpret_cast<sockaddr*>(&peer), sizeof(peer)) == int(n-28);
            }};
        return !outer_->Send(work.data(), work.size(), local_, out, icmp, pending) && !pending && icmp.empty();
    }
public:
    MirrorTransport(std::shared_ptr<ClientSession> outer, SOCKET socket, uint32_t endpoint,
                    uint32_t target, uint16_t port)
        : outer_(std::move(outer)), socket_(socket), endpoint_(endpoint), target_(target), probePort_(port) {}
    ~MirrorTransport() override { Stop(); }
    using Factory = std::function<std::shared_ptr<ClientSession>(std::shared_ptr<mirror::Path>)>;
    Factory create;
    bool Start(uint32_t local) override {
        if (!local || !create || stop_ || startup_.joinable()) return false;
        local_ = local;
        path_ = std::make_shared<mirror::Path>(local,ntohl(target_),Control,Data,
            [this](const Buffer& packet){ return Write(packet); });
        inner_ = create(path_);
        if (!inner_ || !outer_->Start(local)) return false;
        inner_->SetMaximumPayload(maximum_);
        startup_ = std::thread([this] {
            using namespace std::chrono_literals;
            try {
                while (!stop_ && !outer_->HasAddress(local_)) std::this_thread::sleep_for(50ms);
                v2::Id nonce{};
                v2::Random(nonce.data(),nonce.size());
                for (int i=0; !stop_ && !path_->Ready(); ++i) {
                    if (i%20==0) path_->Probe(probePort_,nonce);
                    if (i>=100) failed_=true;
                    std::this_thread::sleep_for(50ms);
                }
                if (!stop_) {
                    started_=inner_->Start(local_);
                    failed_=!started_;
                }
            } catch (...) { failed_=true; }
        });
        return true;
    }
    void Stop() override {
        if (stop_.exchange(true)) return;
        if (startup_.joinable()) startup_.join();
        if (inner_) inner_->Stop();
        if (path_) path_->Close();
        outer_->Stop();
    }
    void RequestResume() override {
        outer_->RequestResume();
        if (started_) inner_->RequestResume();
    }
    void SetMaximumPayload(size_t n) override {
        outer_->SetMaximumPayload(n);
        const size_t cost = outer_->Overhead() + mirror::Header;
        maximum_ = n > cost ? n - cost : 0;
        if (inner_) inner_->SetMaximumPayload(maximum_);
    }
    uint32_t Overhead() const override {
        return outer_->Overhead() + uint32_t(mirror::Header - 28) + (inner_ ? inner_->Overhead() : 64u);
    }
    bool HasAddress(uint32_t ip) const override { return started_ && inner_->HasAddress(ip); }
    bool HasAddress6(const std::array<uint8_t,16>& ip) const override { return started_ && inner_->HasAddress6(ip); }
    bool AcceptsPort(uint16_t port) const override { return outer_->AcceptsPort(port); }
    bool IsControlTuple(uint32_t ip,uint16_t remote,uint16_t local,bool outbound) const override {
        return outer_->IsControlTuple(ip,remote,local,outbound);
    }
    const char* Send(uint8_t* p,size_t n,uint32_t ip,DatagramOutput& out,Buffer& icmp,bool& pending) override {
        if (!started_ || !outer_->HasAddress(local_)) { pending=true; return nullptr; }
        TunnelDatagram builder;
        struct Context { MirrorTransport* self; DatagramOutput& original; } ctx{this,out};
        DatagramOutput wrapped{builder,out.source,target_,Data,out.packetId,65535,true,&ctx,
            [](void* c) { auto& o=static_cast<Context*>(c)->original; o.prepare(o.context); },
            [](void* c,const uint8_t* bytes,size_t size,size_t count,bool) {
                if (count!=1 || size<=28) return false;
                auto& self=*static_cast<Context*>(c)->self;
                return self.path_->Transmit(true,mirror::Read16(bytes+22),Buffer(bytes+28,bytes+size));
            }};
        return inner_->Send(p,n,ip,wrapped,icmp,pending);
    }
    DecodedPacket Decode(const uint8_t* p,size_t n,uint16_t port,bool adminOnly,Buffer& decoded,std::string& context) override {
        auto packet=outer_->Decode(p,n,port,false,outerPacket_,context);
        if (!packet.bytes) return packet;
        auto* b=packet.bytes;
        if (packet.length<28 || b[0]!=0x45 || b[9]!=17 || mirror::Read32(b+16)!=local_ ||
            mirror::Read16(b+2)!=packet.length || (mirror::Read16(b+6)&0xbfff) ||
            mirror::Read16(b+24)!=packet.length-20) return {};
        if (mirror::Read16(b+22)==Control) { path_->Accept(b,packet.length); return {}; }
        if (mirror::Read16(b+22)!=Data || mirror::Read32(b+12)!=ntohl(target_)) return {};
        context.clear();
        return inner_->Decode(b+28,packet.length-28,mirror::Read16(b+20),adminOnly,decoded,context);
    }
    SessionStatus Details() const override {
        if (started_ && outer_->HasAddress(local_)) return inner_->Details();
        auto status=outer_->Details();
        if (status.state=="ready") {
            status.state=failed_ ? "error" : "connecting";
            status.reason=failed_ ? "mirror_unavailable" : "mirror_probe";
        }
        status.adminReady=false;
        return status;
    }
    std::string Status() const override { return Details().state; }
    bool HasNegotiatedUpgrade() const override { return started_ && inner_->HasNegotiatedUpgrade(); }
    bool RememberUpgrade(const std::string& id) const override { return started_ && inner_->RememberUpgrade(id); }
    void SetControlPortRange(uint16_t first,uint16_t last) override { if(inner_) inner_->SetControlPortRange(first,last); }
    void DisableSessionAdmin() override { if(inner_) inner_->DisableSessionAdmin(); }
    bool MatchesAdminIdentity(const Fingerprint& k,const OperationId& id) const override {
        return started_ && inner_->MatchesAdminIdentity(k,id);
    }
    std::string RequestSessionAdmin(const OperationId& id,const Buffer& command) override {
        return started_ ? inner_->RequestSessionAdmin(id,command) : ClientSession::RequestSessionAdmin(id,command);
    }
private:
    size_t maximum_=1300;
};
}
