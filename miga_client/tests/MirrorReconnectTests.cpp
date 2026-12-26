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
    bool AcceptsPort(uint16_t) const override { return true; }
    std::string Status() const override { return "ready"; }
    SessionStatus Details() const override { return {"ready", {}, 0, "test", false}; }
    const char* Send(uint8_t*, size_t, uint32_t, DatagramOutput&, Buffer&, bool&) override { return nullptr; }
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
    link.Stop();
    std::cout << "Mirror startup recovered from false and exception without restarting outer session." << std::endl;
}
