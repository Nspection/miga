#pragma once
#include "MirrorTcp.h"
#include "V2Transport.h"
#include "ProtocolProfiles.h"
#include "V3Transport.h"
#include "TunnelRouteCache.h"
#include <iphlpapi.h>
#include <map>
#include <sodium.h>
#include <iostream>

namespace miga::v2 {
namespace sshvpn {
struct Socket {
    SOCKET value = INVALID_SOCKET;
    ~Socket() { if (value!=INVALID_SOCKET) closesocket(value); }
    Socket(const Socket&) = delete;
    explicit Socket(SOCKET s) : value(s) {}
};
inline bool OwnedBy(const sockaddr_in& remote, uint16_t bound, DWORD owner) {
    ULONG size=0;
    if (GetExtendedTcpTable(nullptr,&size,FALSE,AF_INET,TCP_TABLE_OWNER_PID_ALL,0)!=ERROR_INSUFFICIENT_BUFFER) return false;
    std::vector<uint8_t> storage(size);
    auto table=reinterpret_cast<PMIB_TCPTABLE_OWNER_PID>(storage.data());
    if (GetExtendedTcpTable(table,&size,FALSE,AF_INET,TCP_TABLE_OWNER_PID_ALL,0)!=NO_ERROR) return false;
    for (DWORD i=0; i<table->dwNumEntries; ++i) {
        const auto& row=table->table[i];
        if (row.dwOwningPid==owner && row.dwLocalPort==remote.sin_port && row.dwRemotePort==bound &&
            row.dwLocalAddr==htonl(INADDR_LOOPBACK) && row.dwRemoteAddr==row.dwLocalAddr &&
            row.dwState==MIB_TCP_STATE_ESTAB) return true;
    }
    return false;
}
struct Flow {
    Socket socket;
    mirror::TcpStream tcp;
    Bytes backlog, pending;
    Flow(SOCKET fd,uint32_t local,uint32_t target,uint16_t port,uint16_t source)
        : socket(fd), tcp(local,target,port,source,randombytes_random()) {}
    bool Pump() {
        char b[8192];
        if (pending.empty()) {
            int n=recv(socket.value,b,sizeof(b),0);
            if (!n || (n<0 && WSAGetLastError()!=WSAEWOULDBLOCK)) return false;
            if (n>0) pending.assign(b,b+n);
        }
        if (!pending.empty()) {
            int n=tcp.Write(pending.data(),pending.size());
            if (n<0) return false;
            pending.erase(pending.begin(),pending.begin()+n);
        }
        if (backlog.empty()) {
            int n=tcp.Read(reinterpret_cast<uint8_t*>(b),sizeof(b),0);
            if (n<0) return false;
            backlog.assign(b,b+n);
        }
        if (!backlog.empty()) {
            int n=send(socket.value,reinterpret_cast<const char*>(backlog.data()),int(backlog.size()),0);
            if (n<0 && WSAGetLastError()!=WSAEWOULDBLOCK) return false;
            if (n>0) backlog.erase(backlog.begin(),backlog.begin()+n);
        }
        return true;
    }
};
inline int Run(const char* encoded,const char* host,int port,DWORD parent,const std::string& mode) {
    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2,2),&wsa)!=0) return 1;
    struct Cleanup { ~Cleanup(){ WSACleanup(); } } cleanup;
    Invitation via;
    in_addr target{},ip{};
    if (!Initialize() || !ParseInvitation(encoded,via) || !parent || port<1 || port>65535 ||
        InetPtonA(AF_INET,host,&target)!=1 || !mirror::PublicTarget(ntohl(target.s_addr))) return 1;
    if (InetPtonA(AF_INET,via.host.c_str(),&ip)!=1) {
        addrinfo hints{}, *addresses=nullptr;
        hints.ai_family=AF_INET; hints.ai_socktype=SOCK_DGRAM;
        if (getaddrinfo(via.host.c_str(),nullptr,&hints,&addresses)!=0 || !addresses) return 1;
        ip=reinterpret_cast<sockaddr_in*>(addresses->ai_addr)->sin_addr;
        freeaddrinfo(addresses);
    }
    TunnelRouteCache router;
    TunnelRouteCache::Route path;
    if (ip.s_addr==target.s_addr || router.Resolve(ip.s_addr,path)!=NO_ERROR) return 1;
    Socket data(socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP)), listener(socket(AF_INET,SOCK_STREAM,IPPROTO_TCP));
    sockaddr_in bindTo{};
    bindTo.sin_family=AF_INET;
    bindTo.sin_addr.s_addr=path.path.source;
    const auto local=ntohl(path.path.source);
    if (bind(data.value,reinterpret_cast<sockaddr*>(&bindTo),sizeof(bindTo))) return 1;
    bindTo.sin_addr.s_addr=htonl(INADDR_LOOPBACK);
    int addrSize=sizeof(bindTo);
    u_long enabled=1;
    if (bind(listener.value,reinterpret_cast<sockaddr*>(&bindTo),sizeof(bindTo)) ||
        getsockname(listener.value,reinterpret_cast<sockaddr*>(&bindTo),&addrSize) ||
        listen(listener.value,4) || ioctlsocket(listener.value,FIONBIO,&enabled)) return 1;
    auto entry=std::make_shared<V2Transport>(via,ip.s_addr,data.value,V2Transport::MirrorLogin(via,mode));
    const auto purpose = v3::ChannelPurpose(std::string("ssh-transit/") + host + "/" + std::to_string(port));
    entry->native.SetDeviceSeat(ProtocolProfiles::DeviceKey(), purpose);
    std::shared_ptr<runtime::ClientSession> session=entry;
    if (mode=="3.0" || mode=="auto")
        session=std::make_shared<v3::Transport>(via,ip.s_addr,data.value,"",entry,mode=="3.0",
                                              purpose);
    else if (mode=="2.0") entry->native.LimitToV20();
    else if (mode!="2.1") return 1;
    session->SetMaximumPayload(path.mtu>28 ? path.mtu-28 : 0);
    if (!session->Start(local)) return 1;
    struct Stop { runtime::ClientSession& s; ~Stop(){ s.Stop(); } } stop{*session};
    std::map<uint16_t,std::unique_ptr<Flow>> flows;
    uint16_t nextPort=uint16_t(49152+randombytes_uniform(16384)),packetId=0;
    Bytes wire(65536),decoded;
    std::string context;
    bool announced=false;
    const auto deadline=std::chrono::steady_clock::now()+std::chrono::seconds(26);
    struct Sender { SOCKET fd; uint32_t ip; } sender{data.value,ip.s_addr};
    auto transmit=[&](Bytes& packet) {
        TunnelDatagram builder;
        Bytes icmp;
        bool pending=false;
        runtime::DatagramOutput output{builder,path.path.source,ip.s_addr,0,packetId,65535,true,&sender,
            [](void*){},[](void* ctx,const uint8_t* bytes,size_t n,size_t count,bool) {
                if (count!=1 || n<=28) return false;
                auto& dest=*static_cast<Sender*>(ctx);
                sockaddr_in peer{};
                peer.sin_family=AF_INET; peer.sin_addr.s_addr=dest.ip;
                peer.sin_port=htons(mirror::Read16(bytes+22));
                return sendto(dest.fd,reinterpret_cast<const char*>(bytes+28),int(n-28),0,
                    reinterpret_cast<sockaddr*>(&peer),sizeof(peer))==int(n-28);
            }};
        return !session->Send(packet.data(),packet.size(),local,output,icmp,pending) && !pending && icmp.empty();
    };
    for (;;) {
        DWORD available=0;
        if (!PeekNamedPipe(GetStdHandle(STD_INPUT_HANDLE),nullptr,0,nullptr,&available,nullptr) || available) return 0;
        if (!announced) {
            if (session->HasAddress(local)) {
                std::cout << ntohs(bindTo.sin_port) << std::endl;
                announced=true;
            } else {
                auto status=session->Details();
                if (status.reason=="server_busy" || status.reason=="invitation_busy") {
                    std::cout << status.reason << std::endl;
                    return 1;
                }
                if (std::chrono::steady_clock::now()>=deadline) return 1;
            }
        } else if (!session->HasAddress(local)) return 1;
        WSAPOLLFD watch[]={{data.value,POLLRDNORM,0},{listener.value,POLLRDNORM,0}};
        if (WSAPoll(watch,2,flows.empty()?40:3)<0) return 1;
        if (announced && watch[1].revents&POLLRDNORM) {
            sockaddr_in peer{};
            int length=sizeof(peer);
            auto fd=accept(listener.value,reinterpret_cast<sockaddr*>(&peer),&length);
            if (fd!=INVALID_SOCKET) {
                if (flows.size()>=8 || !OwnedBy(peer,bindTo.sin_port,parent) || ioctlsocket(fd,FIONBIO,&enabled))
                    closesocket(fd);
                else {
                    do { if (++nextPort<49152) nextPort=49152; } while (flows.count(nextPort));
                    flows.emplace(nextPort,std::make_unique<Flow>(fd,local,ntohl(target.s_addr),uint16_t(port),nextPort));
                }
            }
        }
        if (watch[0].revents&POLLRDNORM) {
            sockaddr_in peer{};
            int length=sizeof(peer);
            int n=recvfrom(data.value,reinterpret_cast<char*>(wire.data()),int(wire.size()),0,
                           reinterpret_cast<sockaddr*>(&peer),&length);
            if (n>0 && peer.sin_addr.s_addr==ip.s_addr && session->AcceptsPort(ntohs(peer.sin_port))) {
                context.clear();
                auto packet=session->Decode(wire.data(),n,ntohs(peer.sin_port),false,decoded,context);
                if (packet.bytes && packet.length>=40) {
                    auto it=flows.find(mirror::Read16(packet.bytes+22));
                    if (it!=flows.end()) it->second->tcp.Accept(packet.bytes,packet.length);
                }
            }
        }
        for (auto it=flows.begin();it!=flows.end();) {
            auto& flow=*it->second;
            if (!flow.Pump()) { it=flows.erase(it); continue; }
            for (int i=0;i<16;++i) {
                auto segment=flow.tcp.Poll(0);
                if (segment.empty()) break;
                if (!transmit(segment)) return 1;
            }
            ++it;
        }
    }
}
}
}
