// Only run by the offline QEMU lab. stdin/stdout are a single OpenSSH ProxyCommand.
// fd 3 is an isolated guest TUN. No route or firewall changes in the host.
#define MIGA_SSH_FIXTURE
#include "../../../miga_server/tests/ProtocolNegotiationTests.cpp"
#include "../../../Shared/MirrorTcp.h"

int main() {
    using namespace miga;
    using namespace miga::v2;
    using namespace std::chrono_literals;
    assert(fcntl(3,F_GETFD)>=0 && Initialize());
    char dir[]="/tmp/ssh-vpn-XXXXXX";
    assert(mkdtemp(dir));
    Invitation invite;
    invite.host="127.0.0.1";
    invite.portStart=26100; invite.portEnd=26163;
    Key privateKey{};
    assert(NoiseHandshake::GenerateKeypair(privateKey,invite.serverKey));
    Random(invite.clientId.data(),invite.clientId.size());
    Random(invite.clientSecret.data(),invite.clientSecret.size());
    Random(invite.serverSecret.data(),invite.serverSecret.size());
    V2Server server;
    auto& impl=V2ServerTests::ForSsh(server);
    int tunnel=V2ServerTests::PrepareServer(impl,dir,privateKey,invite);
    assert(impl.store.Add(ClientRecord{invite.clientId,invite.clientSecret,"ordinary",1,false,ClientRole::User}));
    ClientRecord stored;
    assert(impl.store.Get(invite.clientId,stored) && stored.role==ClientRole::User &&
           stored.maxConnections==1 && !impl.store.IsActiveAdmin(invite.clientId));
    std::atomic<bool> run{true};
    std::thread worker([&]{ impl.Run(run); });
    int fd=BindPort(0,256*1024,impl.listenAddress);
    assert(fd>=0);
    ProtocolV2Session session(invite,impl.listenAddress,fd);
    constexpr uint32_t local=0x0afe5302;
    assert(session.Start(local));
    const auto deadline=Clock::now()+25s;
    while(!session.Snapshot() && Clock::now()<deadline) std::this_thread::sleep_for(10ms);
    auto state=session.Snapshot();
    // The protocol's admin channel capability does not confer administrator rights.
    assert(state && state->addresses.count(local));
    std::cerr << "PASS ordinary one-slot invitation, MIGA session ready" << std::endl;
    uint32_t source=state->addresses.at(local);
    sockaddr_in peer{};
    peer.sin_family=AF_INET; peer.sin_addr.s_addr=impl.listenAddress; peer.sin_port=htons(state->port);
    uint32_t seed{};
    Random(reinterpret_cast<uint8_t*>(&seed),sizeof(seed));
    mirror::TcpStream tcp(local,0x08080808,22,uint16_t(49152+seed%16384),seed);
    Bytes buffer(65536), pending;
    pollfd fds[]={{0,POLLIN,0},{fd,POLLIN,0},{tunnel,POLLIN,0},{3,POLLIN,0}};
    while (run) {
        fds[0].events=pending.empty()?POLLIN:0;
        if (poll(fds,4,5)<0) break;
        if (fds[0].revents&(POLLIN|POLLHUP) && pending.empty()) {
            int n=read(0,buffer.data(),8192);
            if(n<=0) break;
            pending.assign(buffer.begin(),buffer.begin()+n);
        }
        if (!pending.empty()) {
            int count=tcp.Write(pending.data(),pending.size());
            if(count<0) break;
            pending.erase(pending.begin(),pending.begin()+count);
        }
        for(int i=1;i<4;++i) {
            if(!(fds[i].revents&POLLIN)) continue;
            int n=read(fds[i].fd,buffer.data(),buffer.size());
            if(n<=0) continue;
            if(i==1) {
                Bytes plain;
                if(DecryptData(state->keys.dataS2C,state->keys.prefixS2C,buffer.data(),n,plain) &&
                    TranslateAddress(plain.data(),plain.size(),source,local,false))
                    tcp.Accept(plain.data(),plain.size());
            } else {
                if(buffer[0]!=0x45 || buffer[9]!=6) continue;
                assert(write(i==2?3:tunnel,buffer.data(),n)==n);
            }
        }
        for (;;) {
            auto packet=tcp.Poll(0);
            if(packet.empty()) break;
            assert(TranslateAddress(packet.data(),packet.size(),local,source,true));
            Bytes wire;
            assert(EncryptData(state->keys.dataC2S,state->keys.prefixC2S,packet.data(),packet.size(),wire));
            assert(Send(fd,peer,wire));
        }
        int n=tcp.Read(buffer.data(),buffer.size(),0);
        if(n<0) break;
        for(int i=0;i<n;) {
            auto written=write(1,buffer.data()+i,n-i);
            if(written<=0) { run=false; break; }
            i+=int(written);
        }
    }
    session.Stop();
    run=false;
    worker.join();
    close(fd); close(tunnel);
    return 0;
}
