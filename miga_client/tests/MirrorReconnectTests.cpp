#include "MirrorTransport.h"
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
