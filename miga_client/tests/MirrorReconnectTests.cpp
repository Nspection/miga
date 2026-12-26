#include "MirrorTransport.h"
#include "ProtocolV2Session.h"
#include <stdexcept>
#include <iostream>

using namespace miga::runtime;
using namespace std::chrono_literals;

struct Session final : ClientSession {
    std::atomic<int> attempts{0};
    std::atomic<bool> ready{true};
    bool transient = false;
    std::function<const char*(uint8_t*, size_t, DatagramOutput&)> send;
    bool Start(uint32_t) override {
        const auto n = ++attempts;
        if (transient && n == 2) throw std::runtime_error("temporary startup error");
        return !transient || n >= 3;
    }
    void Stop() override {}
    void RequestResume() override {}
    void SetMaximumPayload(size_t) override {}
    uint32_t Overhead() const override { return 28; }
    bool HasAddress(uint32_t) const override { return ready; }
    bool HasAddress6(const std::array<uint8_t, 16>&) const override { return ready; }
    bool AcceptsPort(uint16_t) const override { return true; }
    std::string Status() const override { return ready ? "ready" : "connecting"; }
    SessionStatus Details() const override { return {Status(), {}, 0, "test", ready}; }
    const char* Send(uint8_t* bytes, size_t size, uint32_t, DatagramOutput& output, Buffer&, bool&) override {
        return send(bytes, size, output);
    }
    DecodedPacket Decode(const uint8_t*, size_t, uint16_t, bool, Buffer&, std::string&) override { return {}; }
};

int main() {
    miga::v2::ReturnPathProbe probe;
    using Action = miga::v2::ReturnPathProbe::Action;
    miga::v2::Id token{};
    auto tick = [&](int64_t now) {
        return probe.Tick(now, token, [](uint8_t* value, size_t) { ++value[0]; });
    };
    probe.Reset(0);
    if (tick(44999) != Action::Wait || tick(45000) != Action::Probe) return 11;
    const auto first = token;
    if (tick(50000) != Action::Probe) return 12;
    probe.Reply(first, 51000);
    if (tick(55000) != Action::Probe || tick(60000) != Action::Resume) return 13;
    if (tick(105000) != Action::Probe) return 14;
    probe.Reply(token, 106000);
    if (tick(110000) != Action::Wait || tick(151000) != Action::Probe) return 15;
    probe.Reset(152000);
    if (tick(156000) != Action::Wait) return 16;
    constexpr uint32_t local = 0x0a000001;
    auto outer = std::make_shared<Session>(), inner = std::make_shared<Session>();
    inner->transient = true;
    outer->ready = false;
    MirrorTransport link(outer, INVALID_SOCKET, htonl(0x08080808), htonl(0x01010101), 30100);
    link.create = [inner](auto) { return inner; };
    if (!link.Start(local)) return 1;
    std::this_thread::sleep_for(100ms);
    if (inner->attempts) return 2;
    outer->ready = true;
    const auto limit = std::chrono::steady_clock::now() + 4s;
    while (!link.HasAddress(local) && std::chrono::steady_clock::now() < limit)
        std::this_thread::sleep_for(10ms);
    if (!link.HasAddress(local) || outer->attempts != 1 || inner->attempts != 3) return 3;

    Buffer transmitted;
    outer->send = [&](uint8_t* bytes, size_t size, DatagramOutput&) {
        transmitted.assign(bytes, bytes + size);
        return nullptr;
    };
    inner->send = [](uint8_t* bytes, size_t size, DatagramOutput& output) {
        const bool sent = output.builder.Build(bytes, size, output.source, output.destination, output.localPort,
            30101, output.packetId, output.mtu, [&](const uint8_t* data, size_t length, size_t count, bool last) {
                return output.submit(output.context, data, length, count, last);
            }, output.dontFragment);
        return sent ? nullptr : "test_send_failed";
    };
    bool directSend = false;
    TunnelDatagram datagram;
    uint16_t id = 0;
    DatagramOutput output{datagram, htonl(local), htonl(0x08080808), 40000, id, 1400, false, &directSend,
        [](void*) {}, [](void* context, const uint8_t*, size_t, size_t, bool) {
            *static_cast<bool*>(context) = true;
            return false;
        }};
    std::array<uint8_t, 16> local6{0x20, 0x01, 0x0d, 0xb8};
    Buffer payload{0x12, 0x34}, icmp;
    bool pending = false;
    if (!link.HasAddress6(local6) || !link.Details().adminReady) return 4;
    outer->ready = false;
    const auto unavailable = link.Details();
    if (unavailable.state != "connecting" || unavailable.adminReady ||
        link.Send(payload.data(), payload.size(), local, output, icmp, pending) || !pending ||
        !transmitted.empty() || directSend) return 5;
    if (link.HasAddress(local) || link.HasAddress6(local6)) {
        std::cerr << "Mirror advertised address readiness with the outer path down." << std::endl;
        return 6;
    }
    outer->ready = true;
    pending = false;
    if (!link.HasAddress(local) || !link.HasAddress6(local6) || !link.Details().adminReady ||
        link.Send(payload.data(), payload.size(), local, output, icmp, pending) || pending || directSend ||
        transmitted.size() != miga::mirror::Header + payload.size() ||
        miga::mirror::Read32(transmitted.data() + 16) != 0x01010101 ||
        miga::mirror::Read16(transmitted.data() + 22) != 30101 ||
        !std::equal(payload.begin(), payload.end(), transmitted.begin() + miga::mirror::Header) ||
        outer->attempts != 1 || inner->attempts != 3) return 7;
    link.Stop();
    std::cout << "Mirror recovered from startup failures and outer path loss without direct send." << std::endl;
}
