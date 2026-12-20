// Windows service packet adapter smoke test. Two loopback sockets, no WinDivert.
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <sodium.h>
#include "AwgSession.h"
#include <cassert>
#include <iostream>
using namespace miga::runtime;
using namespace std::chrono_literals;

std::string key(const unsigned char *value){
    char buf[45]{};
    sodium_bin2base64(buf,sizeof(buf),value,32,sodium_base64_VARIANT_ORIGINAL);
    return buf;
}
void Run(bool v31){
    unsigned char secret[2][32],pub[2][32],header[32];
    randombytes_buf(header,32);
    SOCKET fd[2];
    sockaddr_in local[2]{};
    for(int i=0;i<2;i++){
        randombytes_buf(secret[i],32);
        crypto_scalarmult_base(pub[i],secret[i]);
        fd[i]=socket(AF_INET,SOCK_DGRAM,0);
        local[i].sin_family=AF_INET;
        local[i].sin_addr.s_addr=htonl(INADDR_LOOPBACK);
        assert(!bind(fd[i],reinterpret_cast<sockaddr*>(&local[i]),sizeof(local[i])));
        int len=sizeof(local[i]);
        assert(!getsockname(fd[i],reinterpret_cast<sockaddr*>(&local[i]),&len));
        u_long nonblocking=1;
        ioctlsocket(fd[i],FIONBIO,&nonblocking);
    }
    std::unique_ptr<AwgSession> session[2];
    std::atomic<int> received{0};
    for(int i=0;i<2;i++){
        const auto port=ntohs(local[1-i].sin_port);
        std::string cfg="[Interface]\nPrivateKey = "+key(secret[i])+"\nAddress = 10.212.0."+std::to_string(i+2)+
            "/32\nDNS = 1.1.1.1\nMTU = 1280\nJc = 4\nJmin = 40\nJmax = 80\nS1 = 32\nS2 = 24\nS3 = 16\nS4 = 12\nH1 = 1\nH2 = 2\nH3 = 3\nH4 = 4\n"+
            (v31?"HeaderProtectionKey = "+key(header)+"\n":"")+
            "\n[Peer]\nPublicKey = "+key(pub[1-i])+"\nAllowedIPs = 0.0.0.0/0\nEndpoint = 127.0.0.1:"+std::to_string(port)+(i?"\nPersistentKeepalive = 0\n":"\nPersistentKeepalive = 25\n");
        miga::access::Json json={{"config",cfg},{"protocol",v31?"awg31":"awg2"},{"port",port},
            {"pinned",false},{"host","127.0.0.1"},{"id",std::string(32,'1')},{"activation",key(header)},{"certificate_sha256",std::string(64,'e')}};
        assert(miga::access::Awg(json));
        miga::access::Json exported;
        assert(miga::access::Read(miga::access::Export(json),exported)&&!exported.contains("config"));
        session[i]=std::make_unique<AwgSession>(fd[i],htonl(INADDR_LOOPBACK),json);
        session[i]->onPacket=[&,i](Buffer b){if(b.size()==28 && b[16]==127 && b[19]==1) received|=(1<<i);};
        assert(session[i]->Start(INADDR_LOOPBACK));
    }
    // Neither peer has received a single UDP datagram yet.
    std::this_thread::sleep_for(300ms);
    for (const auto& s:session) assert(s->Status()=="connecting");
    TunnelDatagram builder;
    uint16_t id=0;
    DatagramOutput out{builder,0,0,0,id,1500,false,nullptr,[](void*){},nullptr};
    for(int round=0;round<1000 && received!=3;round++){
        for(int i=0;i<2;i++){
            Buffer buf(4096),decoded,icmp;
            std::string context;
            int n;
            while((n=recv(fd[i],reinterpret_cast<char*>(buf.data()),int(buf.size()),0))>0)
                session[i]->Decode(buf.data(),n,ntohs(local[1-i].sin_port),false,decoded,context);
            if(round%20==0){
                Buffer p={69,0,0,28,0,0,0,0,64,17,0,0,127,0,0,1,10,212,0,uint8_t(3-i),0,1,0,2,0,8,0,0};
                bool pending=false;
                assert(!session[i]->Send(p.data(),p.size(),INADDR_LOOPBACK,out,icmp,pending));
            }
        }
        std::this_thread::sleep_for(10ms);
    }
    assert(received==3);
    for(const auto& s:session) assert(s->Status()=="ready");
    for(int i=0;i<2;i++){session[i].reset();closesocket(fd[i]);}
    std::cout<<"PASS Windows loopback "<<(v31?"3.1":"2.0")<<std::endl;
}
int main(){
    WSADATA data{};
    assert(!WSAStartup(MAKEWORD(2,2),&data));
    assert(miga::v2::Initialize());
    Run(false);Run(true);
    WSACleanup();
}
