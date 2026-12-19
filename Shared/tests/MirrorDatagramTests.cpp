#include "../MirrorPath.h"
#include <cassert>
#include <iostream>
#include <future>
using namespace miga::mirror;

int main() {
    constexpr uint32_t source=0x0afe5302,target=0x08080808;
    for (auto ip : {0u,0x7f000001u,0xc0a80001u,0x0a000001u,0xa9fe0001u,0xe0000001u}) {
        Path blocked(source,ip,30001,30002,[](const auto&){ assert(false); return false; });
        assert(!blocked.Ready() && !blocked.Transmit(true,22,{1}));
    }
    Path::Packet sent;
    Path path(source,target,30001,30002,[&](const auto& p){sent=p; return true;});
    assert(path.Ready() && sent.empty());
    assert(!path.Transmit(true,0,{1}) && !path.Transmit(true,1,{}));
    for(bool data : {false,true}) {
        Path::Packet body{1,2,3};
        assert(path.Transmit(data,12345,body));
        assert(sent.size()==31 && Read32(sent.data()+16)==target && Read16(sent.data()+22)==12345);
        assert(std::equal(body.begin(),body.end(),sent.begin()+28));
        const auto port=Read16(sent.data()+20);
        assert(port==(data?30002:30001));
        Datagram(sent.data(),sent.size(),target+1,12345,source,port);
        assert(!path.Accept(sent.data(),sent.size()));
        Datagram(sent.data(),sent.size(),target,12345,source,port);
        assert(!path.Accept(sent.data(),sent.size()-1));
        assert(path.Accept(sent.data(),sent.size()));
        uint16_t from=0;
        uint8_t buf[3]{};
        assert(path.Receive(!data,buf,sizeof(buf),from,0)==0);
        assert(path.Receive(data,buf,sizeof(buf),from,0)==3 && from==12345 && !memcmp(buf,body.data(),3));
    }
    for(int i=0;i<128;++i) assert(path.Accept(sent.data(),sent.size()));
    assert(!path.Accept(sent.data(),sent.size()));
    path.Close();
    assert(!path.Ready() && !path.Transmit(true,22,{1}) && !path.Accept(sent.data(),sent.size()));
    // A lost outer link must fail the send and close must unblock both
    // receive queues. A fresh session must never see packets from the old one.
    int attempts=0;
    Path lost(source,target,30001,30002,[&](const auto&){ ++attempts; return false; });
    assert(!lost.Transmit(true,12345,{1}) && attempts==1);
    auto waitForClose=[&](bool data) {
        uint8_t buf[16]{};
        uint16_t port=0;
        return lost.Receive(data,buf,sizeof(buf),port,10000);
    };
    auto controlWait=std::async(std::launch::async,waitForClose,false);
    auto dataWait=std::async(std::launch::async,waitForClose,true);
    lost.Close();
    for(auto *pending : {&controlWait,&dataWait}) {
        assert(pending->wait_for(std::chrono::seconds(2))==std::future_status::ready);
        assert(pending->get()==0);
    }
    Path fresh(source,target,30003,30004,[&](const auto& p){sent=p; return true;});
    assert(!fresh.Accept(sent.data(),sent.size()));
    for(size_t size : {1,1200,1280,1400,1472,65471}) {
        Path::Packet payload(size,0x41), received(size);
        assert(fresh.Transmit(true,12345,payload));
        assert(sent.size()==size+28 && Read16(sent.data()+2)==sent.size());
        Datagram(sent.data(),sent.size(),target,12345,source,30004);
        assert(!lost.Accept(sent.data(),sent.size()));
        assert(fresh.Accept(sent.data(),sent.size()));
        uint16_t port=0;
        assert(fresh.Receive(true,received.data(),size,port,0)==int(size));
        assert(received==payload && port==12345);
    }
    assert(!fresh.Transmit(true,12345,Path::Packet(65472)));
    std::cout << "PASS failed send, close, fresh queues and payload boundaries\n";
    std::cout << "PASS ordinary UDP, source binding, malformed packets, bounds and close\n";
}
