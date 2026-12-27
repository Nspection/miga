#include "Responder.h"

#include <algorithm>
#include <arpa/inet.h>
#include <cerrno>
#include <charconv>
#include <iostream>
#include <poll.h>
#include <sodium.h>
#include <sys/socket.h>
#include <unistd.h>

namespace miga::transit {
namespace {
using namespace std::chrono;
constexpr size_t IpHeader = 20, UdpHeader = 8, Header = IpHeader + UdpHeader;
constexpr uint8_t Data = 'D', ProbeRequest = 'P', ProbeReply = 'Q';
constexpr auto Lease = milliseconds{500};

bool Send(int fd, const Bytes& data) {
    return !data.empty() && send(fd, data.data(), data.size(), MSG_DONTWAIT | MSG_NOSIGNAL) == ssize_t(data.size());
}

ssize_t Receive(int fd, Bytes& data) {
    data.resize(MaxDatagram);
    const auto count = recv(fd, data.data(), data.size(), MSG_DONTWAIT | MSG_TRUNC);
    if (count > 0 && size_t(count) <= data.size()) data.resize(size_t(count));
    else data.clear();
    return count;
}

Bytes HeaderFor(bool initiator, uint16_t length) {
    Bytes header{0x45, 0};
    v2::Put16(header, length);
    header.insert(header.end(), {0, 0, 0, 0, 1, IPPROTO_UDP, 0, 0});
    v2::Put32(header, initiator ? LocalTag : TargetTag);
    v2::Put32(header, initiator ? TargetTag : LocalTag);
    v2::Put16(header, initiator ? 1 : 2);
    v2::Put16(header, initiator ? 2 : 1);
    v2::Put16(header, length - IpHeader);
    v2::Put16(header, 0);
    return header;
}

Bytes Wrap(const Bytes& frame, bool initiator) {
    if (frame.size() < 2 || frame.size() > MaxInner - Header) return {};
    auto packet = HeaderFor(initiator, uint16_t(Header + frame.size()));
    packet.insert(packet.end(), frame.begin(), frame.end());
    return packet;
}

Bytes Unwrap(const Bytes& packet, bool initiator) {
    if (packet.size() < Header + 2) return {};
    const auto header = HeaderFor(!initiator, uint16_t(packet.size()));
    if (!std::equal(header.begin(), header.end(), packet.begin())) return {};
    return Bytes(packet.begin() + Header, packet.end());
}

int Descriptor(const std::string_view value) {
    int fd = -1;
    const auto end = value.data() + value.size();
    const auto parsed = std::from_chars(value.data(), end, fd);
    return parsed.ec == std::errc{} && parsed.ptr == end && fd >= 3 ? fd : -1;
}

bool SocketType(int fd, int type) {
    int value;
    socklen_t length = sizeof(value);
    return getsockopt(fd, SOL_SOCKET, SO_TYPE, &value, &length) == 0 && value == type;
}

bool LocalIpc(int fd) {
    sockaddr_storage peer{};
    socklen_t length = sizeof(peer);
    return SocketType(fd, SOCK_SEQPACKET) && getpeername(fd, reinterpret_cast<sockaddr*>(&peer), &length) == 0 &&
        peer.ss_family == AF_UNIX;
}

bool Endpoint(int fd, bool peer, Address& endpoint) {
    sockaddr_in addr{};
    socklen_t length = sizeof(addr);
    auto name = peer ? getpeername : getsockname;
    if (name(fd, reinterpret_cast<sockaddr*>(&addr), &length) || addr.sin_family != AF_INET) return false;
    endpoint = {ntohl(addr.sin_addr.s_addr), ntohs(addr.sin_port)};
    return endpoint.port != 0 && endpoint.ip != 0;
}

class Adapter {
public:
    Adapter(bool initiator, int ipc, int udp) : initiator_(initiator), ipc_(ipc), udp_(udp) {}
    bool Init();
    int Run();

private:
    bool Ready(Time now) const { return initiator_ ? client_->Ready(now) : responder_->Ready(now); }
    bool Announce(Time now);
    bool ReadLocal(Time now);
    void ReadNetwork(Time now);
    void SendRecord(const Bytes& frame, Time now);
    bool initiator_;
    int ipc_, udp_;
    std::unique_ptr<Client> client_;
    std::unique_ptr<Responder> responder_;
    Time enabledUntil_{}, setupDeadline_{};
    bool announced_ = false;
};

bool Adapter::Init() {
    Address local, peer;
    if (!LocalIpc(ipc_) || !SocketType(udp_, SOCK_DGRAM) || !Endpoint(udp_, false, local) ||
        !Endpoint(udp_, true, peer)) return false;
    pollfd start{ipc_, POLLIN, 0};
    Bytes config;
    const auto size = 1 + Id{}.size() + Key{}.size() * (initiator_ ? 2 : 3);
    if (poll(&start, 1, 5000) != 1) return false;
    Receive(ipc_, config);
    if (config.empty()) return false;
    struct WipeBytes {
        Bytes& bytes;
        ~WipeBytes() { sodium_memzero(bytes.data(), bytes.size()); }
    } wipe{config};
    if (config.size() != size || config[0] != 1) return false;
    v2::Invitation invitation;
    auto next = config.begin() + 1;
    for (auto* key : {&invitation.serverKey, &invitation.clientSecret}) {
        std::copy_n(next, key->size(), key->begin());
        next += key->size();
        if (*key == Key{}) return false;
    }
    std::copy_n(next, invitation.clientId.size(), invitation.clientId.begin());
    if (invitation.clientId == Id{}) return false;
    next += invitation.clientId.size();
    const auto now = Client::Clock::now();
    setupDeadline_ = now + seconds{30};
    if (initiator_) {
        Key device{};
        v2::Random(device.data(), device.size());
        client_ = std::make_unique<Client>(invitation, device, ChannelPurpose(Purpose, &invitation));
        sodium_memzero(device.data(), device.size());
        return client_->Start(LocalTag, 0, now);
    }
    Key privateKey{}, derived{};
    std::copy_n(next, privateKey.size(), privateKey.begin());
    const bool valid = privateKey != Key{} && !crypto_scalarmult_curve25519_base(derived.data(), privateKey.data()) &&
        derived == invitation.serverKey;
    if (valid) responder_ = std::make_unique<Responder>(invitation, privateKey, local, peer, now);
    sodium_memzero(privateKey.data(), privateKey.size());
    return valid;
}

void Adapter::SendRecord(const Bytes& frame, Time now) {
    const auto inner = Wrap(frame, initiator_);
    if (inner.empty()) return;
    if (initiator_) {
        Bytes wire;
        if (client_->Encode(inner.data(), inner.size(), now, wire)) Send(udp_, wire);
    } else Send(udp_, responder_->Encode(inner, now));
}

bool Adapter::ReadLocal(Time now) {
    Bytes frame;
    const auto count = Receive(ipc_, frame);
    if (count == 0 || (count < 0 && errno != EAGAIN && errno != EINTR)) return false;
    if (frame.empty()) return true;
    if (frame[0] == 'E' && frame.size() == 9 && announced_) {
        const auto ticks = v2::Get64(frame.data() + 1);
        if (ticks <= INT64_MAX) {
            const Time expiry(duration_cast<Client::Clock::duration>(nanoseconds{int64_t(ticks)}));
            if (expiry > now && expiry <= now + Lease) enabledUntil_ = expiry;
        }
    } else if (frame[0] == 'X' && frame.size() == 1) {
        enabledUntil_ = {};
    } else if (Ready(now) && ((frame[0] == Data && now < enabledUntil_) || frame[0] == ProbeRequest)) {
        SendRecord(frame, now);
    }
    return true;
}

void Adapter::ReadNetwork(Time now) {
    Bytes wire, inner;
    Receive(udp_, wire);
    if (wire.empty()) return;
    if (initiator_) {
        if (client_->Receive(wire.data(), wire.size(), now, inner) != Client::Event::Data) return;
    } else Send(udp_, responder_->Receive(wire, now, inner));
    auto frame = Unwrap(inner, initiator_);
    if (frame.empty()) return;
    if (frame[0] == Data && now < enabledUntil_) Send(ipc_, frame);
    if (frame[0] == ProbeRequest) {
        frame[0] = ProbeReply;
        SendRecord(frame, now);
    } else if (frame[0] == ProbeReply) {
        frame[0] = ProbeRequest;
        Send(ipc_, frame);
    }
}

bool Adapter::Announce(Time now) {
    if (announced_ || !Ready(now)) return true;
    const auto& id = initiator_ ? client_->Current(now)->path.session : responder_->Session();
    Bytes ready{'R'};
    ready.insert(ready.end(), id.begin(), id.end());
    announced_ = Send(ipc_, ready);
    return announced_;
}

int Adapter::Run() {
    pollfd sockets[]{{ipc_, POLLIN, 0}, {udp_, POLLIN, 0}};
    for (;;) {
        auto now = Client::Clock::now();
        if ((!announced_ && now >= setupDeadline_) || (announced_ && !Ready(now)) ||
            (initiator_ && client_->Phase() == Client::State::Failed)) return 3;
        if (initiator_) Send(udp_, client_->Poll(now));
        const auto pending = poll(sockets, 2, 25);
        if (pending < 0) {
            if (errno == EINTR) continue;
            return 4;
        }
        now = Client::Clock::now();
        if (sockets[0].revents & (POLLHUP | POLLERR | POLLNVAL)) return 0;
        if (sockets[0].revents & POLLIN && !ReadLocal(now)) return 0;
        if (sockets[1].revents & (POLLIN | POLLERR)) ReadNetwork(now);
        if (sockets[1].revents & (POLLHUP | POLLNVAL) || !Announce(now)) return 4;
    }
}
}
}

int main(int argc, char** argv) {
    using namespace miga::transit;
    if (argc != 4 || !miga::v2::Initialize()) return 2;
    const std::string_view role(argv[1]);
    const auto ipc = Descriptor(argv[2]), udp = Descriptor(argv[3]);
    if ((role != "initiator" && role != "responder") || ipc < 0 || udp < 0 || ipc == udp) return 2;
    Adapter adapter(role == "initiator", ipc, udp);
    if (!adapter.Init()) return 2;
    return adapter.Run();
}
