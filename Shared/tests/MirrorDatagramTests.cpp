#include "MirrorPath.h"
#include <cassert>
#include <iostream>
using namespace miga::mirror;

int main() {
    constexpr uint32_t source = 0x0a000002, target = 0x08080808;
    constexpr uint16_t port = 12345;
    const Client alice{1}, bob{2};
    const Grants grants{{alice, {{target, port, port + 1}}}};
    uint8_t payload[Nonce]{1,2,3,4,5};
    auto probe = Wrap(source, 3456, target, port, payload, sizeof(payload), true);
    auto data = Wrap(source, 3456, target, port, payload, sizeof(payload), false);
    auto run = [&](auto packet, const Client &client) {
        auto n = packet.size();
        return Handle(grants, client, packet.data(), n);
    };
    assert(run(data,bob) == Action::Drop);
    assert(run(probe,bob) == Action::Drop);
    assert(run(Wrap(source,3456,target,port+2,payload,Nonce,false),alice) == Action::Drop);
    assert(run(Wrap(source,3456,target+1,port,payload,Nonce,false),alice) == Action::Drop);
    for (auto ip : {0u,0x7f000001u,0x0a000002u,0xc0a80101u,0xa9fea9feu,0xffffffffu})
        assert(Wrap(source,3456,ip,port,payload,Nonce,false).empty());
    for (size_t i : {2,6,22,24,28,32,33,34,38}) {
        auto bad=data; bad[i]^=0x80;
        assert(run(bad,alice)==Action::Drop);
    }
    for (size_t n=20; n<data.size(); ++n) {
        auto length=n;
        assert(Handle(grants,alice,data.data(),length)==Action::Drop);
    }
    size_t n=probe.size();
    assert(Handle(grants,alice,probe.data(),n)==Action::Reply);
    assert(probe[33]==3 && Read32(&probe[16])==source && Read16(&probe[22])==3456);
    assert(!std::memcmp(&probe[Header],payload,Nonce));
    n=data.size();
    assert(Handle(grants,alice,data.data(),n)==Action::Forward);
    assert(n==28+Nonce && Read32(&data[12])==source && Read32(&data[16])==target);
    assert(Read16(&data[20])==3456 && Read16(&data[22])==port);
    assert(!std::memcmp(&data[28],payload,Nonce));
    const auto ordinary=data;
    assert(Handle(grants,bob,data.data(),n)==Action::Ordinary && ordinary==data);
    size_t sent = 0;
    std::vector<uint8_t> out;
    Path path(source,target,3456,3457,[&](const auto &packet) { ++sent; out=packet; return true; });
    std::array<uint8_t,Nonce> challenge{42};
    assert(!path.Transmit(false,port,data) && sent==0);
    assert(path.Probe(port,challenge) && sent==1);
    auto len=out.size();
    assert(Handle(grants,alice,out.data(),len)==Action::Reply);
    out.back() ^= 1;
    assert(!path.Accept(out.data(),len) && !path.Ready());
    out.back() ^= 1;
    assert(path.Accept(out.data(),len) && path.Ready());
    assert(path.Transmit(true,port,data) && sent==2);
    Datagram(out.data(),out.size(),target+1,port,source,3457);
    assert(!path.Accept(out.data(),out.size()));
    Datagram(out.data(),out.size(),target,port,source,3457);
    assert(path.Accept(out.data(),out.size()));
    uint8_t buffer[256]{};
    uint16_t peer=0;
    assert(path.Receive(false,buffer,sizeof(buffer),peer,0)==0);
    assert(path.Receive(true,buffer,sizeof(buffer),peer,0)==int(out.size()-28) && peer==port);
    assert(path.Accept(out.data(),out.size()));
    path.Close();
    assert(!path.Ready() && !path.Transmit(true,port,data) && sent==2);
    assert(!path.Accept(out.data(),out.size()) && path.Receive(true,buffer,sizeof(buffer),peer,0)==0);
    std::cout << "PASS mirror probe, datagram, identity, bounds, malformed input and ordinary traffic\n";
}
