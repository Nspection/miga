#pragma once
#include "ClientProtocol.h"
#include "ProtocolV2Session.h"
#include "ConfigManager.h"
#include <shared_mutex>
#include <ws2tcpip.h>

namespace miga::runtime {
// A profile retains its own session and credentials. Only the outer session
// owns a physical UDP endpoint. The target cannot fall back to that socket.
class MirrorTransport final : public ClientSession {
    mutable std::shared_mutex sessions_;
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
    uint16_t pinned_ = 0;
    SOCKET controlSocket_ = INVALID_SOCKET;
    uint16_t controlLocal_ = 0;
    std::thread receiver_;
    bool Available() const { return pinned_ || (outer_ && outer_->HasAddress(local_)); }
    bool InnerPathAvailable() const { return started_ && Available(); }
    bool StartPinned() {
        controlSocket_=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);
        if(controlSocket_==INVALID_SOCKET) return false;
        sockaddr_in addr{};
        addr.sin_family=AF_INET;
        addr.sin_addr.s_addr=htonl(local_);
        int len=sizeof(addr);
        DWORD timeout=150;
        if(bind(controlSocket_,reinterpret_cast<sockaddr*>(&addr),len) ||
           getsockname(controlSocket_,reinterpret_cast<sockaddr*>(&addr),&len) ||
           setsockopt(controlSocket_,SOL_SOCKET,SO_RCVTIMEO,reinterpret_cast<char*>(&timeout),sizeof(timeout))) return false;
        controlLocal_=ntohs(addr.sin_port);
        receiver_=std::thread([this] {
            Buffer packet(65536);
            while(!stop_) {
                sockaddr_in peer{};
                int length=sizeof(peer);
                int n=recvfrom(controlSocket_,reinterpret_cast<char*>(packet.data()+26),65510,0,
                               reinterpret_cast<sockaddr*>(&peer),&length);
                if(n<=2 || peer.sin_addr.s_addr!=endpoint_ || ntohs(peer.sin_port)!=pinned_) continue;
                const auto logical=mirror::Read16(packet.data()+26);
                mirror::Datagram(packet.data(),size_t(n)+26,ntohl(endpoint_),logical,local_,Control);
                path_->Accept(packet.data(),size_t(n)+26);
            }
        });
        return true;
    }
    bool Write(const Buffer& packet, ClientSession* outer) {
        if(pinned_) {
            if(packet.size()<=28) return false;
            Buffer wire(packet.begin()+26,packet.end());
            wire[0]=packet[22]; wire[1]=packet[23];
            sockaddr_in peer{};
            peer.sin_family=AF_INET;
            peer.sin_addr.s_addr=endpoint_;
            peer.sin_port=htons(pinned_);
            const auto fd=mirror::Read16(packet.data()+20)==Data ? socket_ : controlSocket_;
            return sendto(fd,reinterpret_cast<const char*>(wire.data()),int(wire.size()),0,
                          reinterpret_cast<sockaddr*>(&peer),sizeof(peer))==int(wire.size());
        }
        // Keep the path usable until inner_->Stop() has sent its close packet.
        if (!outer || !outer->HasAddress(local_)) return false;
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
        return !outer->Send(work.data(), work.size(), local_, out, icmp, pending) && !pending && icmp.empty();
    }
    std::shared_ptr<mirror::Path> CreatePath(std::shared_ptr<ClientSession> outer) {
        return std::make_shared<mirror::Path>(local_, ntohl(target_), Control, Data,
            [this, outer = std::move(outer)](const Buffer& packet) { return Write(packet, outer.get()); });
    }
    void RetireChain(bool preserveAddresses = false) {
        std::shared_ptr<ClientSession> outer, inner;
        std::shared_ptr<mirror::Path> path;
        {
            std::unique_lock guard(sessions_);
            started_ = false;
            outer.swap(outer_);
            inner.swap(inner_);
            path.swap(path_);
        }
        // Complete the target's Close while its own transit can still send it.
        if (preserveAddresses && inner) reopenAddresses_ = inner->CaptureMirrorAddresses();
        if (inner) inner->Stop();
        if (path) path->Close();
        if (outer) outer->Stop();
    }
    bool ReopenChain() {
        auto outer = createOuter();
        if (!outer || stop_) return false;
        auto path = CreatePath(outer);
        auto inner = create(path);
        if (!path->Ready() || !inner) return false;
        if (stop_) return false;
        {
            std::shared_lock guard(sessions_);
            if (outerMaximum_) outer->SetMaximumPayload(*outerMaximum_);
        }
        if (!outer->Start(local_)) return false;
        {
            std::unique_lock guard(sessions_);
            if (!stop_) {
                if (outerMaximum_) outer->SetMaximumPayload(*outerMaximum_);
                if (controlPorts_) inner->SetControlPortRange(controlPorts_->first, controlPorts_->second);
                inner->SetMaximumPayload(InnerMaximum(*outer));
                inner->VerifyReopenedMirrorTransit(reopenAddresses_);
                outer_ = std::move(outer);
                path_ = std::move(path);
                inner_ = std::move(inner);
                return true;
            }
        }
        outer->Stop();
        return false;
    }

    size_t InnerMaximum(const ClientSession& outer) const {
        if (!outerMaximum_) return maximum_;
        const size_t cost = outer.Overhead() + mirror::Header;
        return *outerMaximum_ > cost ? *outerMaximum_ - cost : 0;
    }
public:
    MirrorTransport(std::shared_ptr<ClientSession> outer, SOCKET socket, uint32_t endpoint,
                    uint32_t target, uint16_t port, uint16_t pinned=0)
        : outer_(std::move(outer)), socket_(socket), endpoint_(endpoint), target_(target), probePort_(port), pinned_(pinned) {}
    ~MirrorTransport() override { Stop(); }
    using Factory = std::function<std::shared_ptr<ClientSession>(std::shared_ptr<mirror::Path>)>;
    Factory create;
    std::function<std::shared_ptr<ClientSession>()> createOuter;
    bool Start(uint32_t local) override {
        std::unique_lock guard(sessions_);
        if (!local || !create || stop_ || startup_.joinable()) return false;
        local_ = local;
        path_ = CreatePath(outer_);
        inner_ = create(path_);
        if (!probePort_ || !path_->Ready() || !inner_ || !(pinned_ ? StartPinned() : outer_ && outer_->Start(local))) return false;
        inner_->SetMaximumPayload(maximum_);
        startup_ = std::thread([this] {
            using namespace std::chrono_literals;
            // Keep the published session object stable for concurrent status and
            // route readers. A temporary socket failure must not strand this link.
            auto retry = 250ms;
            while (!stop_) {
                try {
                    if (started_) {
                        if (!createOuter) return;
                        if (inner_->NeedsMirrorTransitRecovery()) RetireChain(true);
                        else {
                            std::this_thread::sleep_for(100ms);
                            continue;
                        }
                    }
                    if (!outer_ && !pinned_ && !ReopenChain()) {
                        failed_ = true;
                    } else if (!Available()) {
                        std::this_thread::sleep_for(50ms);
                        continue;
                    } else if (!stop_ && inner_->Start(local_)) {
                        std::shared_lock guard(sessions_);
                        // Starting a 2.x session resets its administration flag.
                        if (adminDisabled_) inner_->DisableSessionAdmin();
                        failed_ = false;
                        started_ = true;
                        retry = 250ms;
                        continue;
                    }
                } catch (...) { /* Start rolls back its resources on failure. */ }
                failed_ = true;
                for (auto left = retry; !stop_ && left > 0ms; left -= 50ms)
                    std::this_thread::sleep_for(50ms);
                retry = (std::min)(retry * 2, 5000ms);
            }
        });
        return true;
    }
    void Stop() override {
        if (stop_.exchange(true)) return;
        if (startup_.joinable()) startup_.join();
        if(receiver_.joinable()) receiver_.join();
        RetireChain();
        if(controlSocket_!=INVALID_SOCKET) closesocket(controlSocket_);
    }
    void RequestResume() override {
        std::shared_lock guard(sessions_);
        if(outer_) outer_->RequestResume();
        if (started_) inner_->RequestResume();
    }
    void SetMaximumPayload(size_t n) override {
        std::unique_lock guard(sessions_);
        outerMaximum_ = n;
        if(outer_) outer_->SetMaximumPayload(n);
        if (pinned_) maximum_ = n > 2 ? n - 2 : 0;
        else if (outer_) maximum_ = InnerMaximum(*outer_);
        if (inner_) inner_->SetMaximumPayload(maximum_);
    }
    uint32_t Overhead() const override {
        std::shared_lock guard(sessions_);
        return (pinned_ ? 2u : (outer_ ? outer_->Overhead() : 64u) + uint32_t(mirror::Header - 28)) +
            (inner_ ? inner_->Overhead() : 64u);
    }
    bool HasAddress(uint32_t ip) const override {
        std::shared_lock guard(sessions_);
        return InnerPathAvailable() && inner_->HasAddress(ip);
    }
    bool HasAddress6(const std::array<uint8_t,16>& ip) const override {
        std::shared_lock guard(sessions_);
        return InnerPathAvailable() && inner_->HasAddress6(ip);
    }
    bool AcceptsPort(uint16_t port) const override {
        std::shared_lock guard(sessions_);
        return pinned_ ? port==pinned_ : outer_ && outer_->AcceptsPort(port);
    }
    bool IsControlTuple(uint32_t ip,uint16_t remote,uint16_t local,bool outbound) const override {
        std::shared_lock guard(sessions_);
        return pinned_ ? ip==ntohl(endpoint_) && remote==pinned_ && local==controlLocal_ :
            outer_ && outer_->IsControlTuple(ip,remote,local,outbound);
    }
    const char* Send(uint8_t* p,size_t n,uint32_t ip,DatagramOutput& out,Buffer& icmp,bool& pending) override {
        std::shared_lock guard(sessions_);
        if (!InnerPathAvailable()) { pending=true; return nullptr; }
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
        std::shared_lock guard(sessions_);
        if(pinned_) {
            if(port!=pinned_ || n<=2 || !inner_) return {};
            return inner_->Decode(p+2,n-2,mirror::Read16(p),adminOnly,decoded,context);
        }
        if (!outer_) return {};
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
        std::shared_lock guard(sessions_);
        if (InnerPathAvailable()) {
            auto status = inner_->Details();
            if (adminDisabled_) status.adminReady = false;
            return status;
        }
        auto status=outer_ ? outer_->Details() : SessionStatus{"recovering", "mirror_transit_reconnecting"};
        if(pinned_) status.state="ready";
        if (status.state=="ready") {
            status.state=failed_ ? "error" : "connecting";
            status.reason=failed_ ? "mirror_unavailable" : "mirror_connecting";
        }
        status.adminReady=false;
        return status;
    }
    std::string Status() const override { return Details().state; }
    bool HasNegotiatedUpgrade() const override {
        std::shared_lock guard(sessions_);
        return started_ && inner_->HasNegotiatedUpgrade();
    }
    bool RememberUpgrade(const std::string& id) const override {
        std::shared_lock guard(sessions_);
        return started_ && inner_->RememberUpgrade(id);
    }
    void SetControlPortRange(uint16_t first,uint16_t last) override {
        std::unique_lock guard(sessions_);
        controlPorts_ = std::pair{first, last};
        if(inner_) inner_->SetControlPortRange(first,last);
    }
    void DisableSessionAdmin() override {
        adminDisabled_.store(true);
        std::shared_lock guard(sessions_);
        if(inner_) inner_->DisableSessionAdmin();
    }
    bool MatchesAdminIdentity(const Fingerprint& k,const OperationId& id) const override {
        std::shared_lock guard(sessions_);
        return started_ && !adminDisabled_ && inner_->MatchesAdminIdentity(k,id);
    }
    std::string RequestSessionAdmin(const OperationId& id,const Buffer& command) override {
        std::shared_lock guard(sessions_);
        return started_ && !adminDisabled_ ? inner_->RequestSessionAdmin(id,command) :
            ClientSession::RequestSessionAdmin(id,command);
    }
private:
    size_t maximum_=1300;
    std::optional<size_t> outerMaximum_;
    std::optional<std::pair<uint16_t, uint16_t>> controlPorts_;
    std::atomic<bool> adminDisabled_{false};
    MirrorAddressReplay reopenAddresses_;
};
}
