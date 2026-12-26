#include "MirrorTransport.h"
#include "MirrorRouteRecovery.h"
#include "ProtocolV2Session.h"
#include <stdexcept>
#include <iostream>
#include <map>
#include <future>

using namespace miga::runtime;
using namespace std::chrono_literals;

struct Session final : ClientSession {
    std::atomic<int> attempts{0};
    std::atomic<int> stops{0};
    std::atomic<int> transitVerifications{0};
    std::atomic<int> adminRequests{0};
    std::atomic<bool> ready{true};
    std::atomic<bool> adminReady{true};
    std::atomic<bool> needsTransit{false};
    bool transient = false;
    bool requireAddressReplay = false;
    MirrorAddressReplay replay;
    std::function<void()> onStart;
    std::function<const char*(uint8_t*, size_t, DatagramOutput&)> send;
    bool Start(uint32_t) override {
        const auto n = ++attempts;
        if (onStart) onStart();
        adminReady = true;
        if (transient && n == 2) throw std::runtime_error("temporary startup error");
        return !transient || n >= 3;
    }
    void Stop() override { ++stops; }
    void RequestResume() override {}
    bool NeedsMirrorTransitRecovery() const override { return needsTransit; }
    MirrorAddressReplay CaptureMirrorAddresses() const override { return replay; }
    void VerifyReopenedMirrorTransit(const MirrorAddressReplay& addresses) override {
        replay = addresses;
        ++transitVerifications;
    }
    void DisableSessionAdmin() override { adminReady = false; }
    bool MatchesAdminIdentity(const Fingerprint&, const OperationId&) const override { return adminReady; }
    std::string RequestSessionAdmin(const OperationId&, const Buffer&) override { ++adminRequests; return "test"; }
    void SetMaximumPayload(size_t) override {}
    uint32_t Overhead() const override { return 28; }
    bool HasAddress(uint32_t ip) const override {
        return ready && (!requireAddressReplay || std::find(replay.addresses.begin(), replay.addresses.end(), ip) != replay.addresses.end());
    }
    bool HasAddress6(const std::array<uint8_t, 16>& ip) const override {
        return ready && (!requireAddressReplay || std::find(replay.ipv6.begin(), replay.ipv6.end(), ip) != replay.ipv6.end());
    }
    bool AcceptsPort(uint16_t) const override { return true; }
    std::string Status() const override { return ready ? "ready" : "connecting"; }
    SessionStatus Details() const override { return {Status(), {}, 0, "test", ready && adminReady}; }
    const char* Send(uint8_t* bytes, size_t size, uint32_t, DatagramOutput& output, Buffer&, bool&) override {
        return send(bytes, size, output);
    }
    DecodedPacket Decode(const uint8_t*, size_t, uint16_t, bool, Buffer&, std::string&) override { return {}; }
};

struct V3Route {
    using Time = std::chrono::steady_clock::time_point;
    struct Snapshot { std::map<uint32_t, uint32_t> addresses{{1, 11}, {2, 12}}; } state;
    bool closing = false;
    bool closeAccepted = true;
    bool canceled = false;
    unsigned missedDataProbes = 0;
    unsigned closeRequests = 0;

    const Snapshot* Current(Time) const { return closing || canceled ? nullptr : &state; }
    bool CheckDataPath(Time, Buffer& probe) const {
        if (missedDataProbes == 3) return false;
        probe = {0x45};
        return true;
    }
    bool Request(miga::v3::Type type, const miga::v2::Id&, const Buffer&, Time) {
        if (type != miga::v3::Type::Close) return false;
        ++closeRequests;
        return closing = closeAccepted;
    }
    void Cancel() { canceled = true; }
    Buffer Poll(Time) const { return closing ? Buffer{0x22} : Buffer{}; }
};

static bool ReconnectOnlyStalledRoute() {
    V3Route target, neighbor;
    std::deque<uint32_t> targetMissing{3, 2}, neighborMissing{4};
    const auto now = std::chrono::steady_clock::now();
    auto check = [&](V3Route& route, std::deque<uint32_t>& missing, Buffer& outgoing, Buffer& probe) {
        if (!route.Current(now) || route.CheckDataPath(now, probe)) return false;
        probe.clear();
        return miga::v3::CloseMirrorRoute(route, 1, missing, now, outgoing, [] { return miga::v2::Id{1}; });
    };
    // The shared client reports failure only after three unsuccessful IP
    // checks. While it is still Ready, existing control traffic can continue.
    for (unsigned missed = 0; missed < 3; ++missed) {
        target.missedDataProbes = missed;
        Buffer control{0x11}, probe;
        if (check(target, targetMissing, control, probe) || target.closeRequests ||
            control != Buffer{0x11} || probe != Buffer{0x45}) return false;
    }
    target.missedDataProbes = 3;
    Buffer outgoing{0x11}, probe;
    if (!check(target, targetMissing, outgoing, probe) || !target.closing ||
        outgoing != Buffer{0x22} || !probe.empty() || targetMissing != std::deque<uint32_t>{2, 3}) return false;
    if (check(target, targetMissing, outgoing, probe) || target.closeRequests != 1) return false;
    Buffer neighborControl{0x33}, neighborProbe;
    if (check(neighbor, neighborMissing, neighborControl, neighborProbe) || neighbor.closeRequests ||
        neighbor.closing || neighbor.canceled || neighborMissing != std::deque<uint32_t>{4} ||
        neighborControl != Buffer{0x33} || neighborProbe != Buffer{0x45}) return false;

    V3Route unavailable;
    unavailable.missedDataProbes = 3;
    unavailable.closeAccepted = false;
    return check(unavailable, targetMissing, outgoing, probe) && unavailable.canceled && outgoing.empty();
}

static bool RebuildOnlyTheSelectedMirror() {
    using miga::mirror::Path;
    constexpr uint32_t local = 0x0a000001;
    auto oldOuter = std::make_shared<Session>(), oldInner = std::make_shared<Session>();
    auto newOuter = std::make_shared<Session>(), newInner = std::make_shared<Session>();
    auto neighborOuter = std::make_shared<Session>(), neighborInner = std::make_shared<Session>();
    constexpr uint32_t additional = local + 1;
    const std::array<uint8_t, 16> local6{0x20, 0x01, 0x0d, 0xb8};
    oldInner->replay = {{local, additional, 0xf0000000}, {local6}};
    newInner->requireAddressReplay = true;
    std::shared_ptr<Path> oldPath, newPath;
    MirrorTransport target(oldOuter, INVALID_SOCKET, htonl(0x08080808), htonl(0x01010101), 30100);
    MirrorTransport neighbor(neighborOuter, INVALID_SOCKET, htonl(0x08080808), htonl(0x09090909), 30100);
    target.createOuter = [newOuter] { return newOuter; };
    target.create = [&](auto path) {
        if (!oldPath) {
            oldPath = std::move(path);
            return oldInner;
        }
        newPath = std::move(path);
        return newInner;
    };
    neighbor.create = [neighborInner](auto) { return neighborInner; };
    auto waitFor = [](auto predicate) {
        const auto deadline = std::chrono::steady_clock::now() + 3s;
        while (!predicate() && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(10ms);
        return predicate();
    };
    if (!target.Start(local) || !neighbor.Start(local) ||
        !waitFor([&] { return target.HasAddress(local) && neighbor.HasAddress(local); })) return false;
    oldInner->needsTransit = true;
    if (!waitFor([&] { return newInner->attempts == 1 && target.HasAddress(local); })) return false;
    return oldOuter->stops == 1 && oldInner->stops == 1 && newOuter->attempts == 1 && newInner->transitVerifications == 1 &&
        target.HasAddress(additional) && target.HasAddress6(local6) &&
        oldPath && newPath && oldPath != newPath && !oldPath->Ready() && newPath->Ready() &&
        neighbor.HasAddress(local) && neighborInner->attempts == 1 &&
        neighborInner->stops == 0 && neighborOuter->stops == 0 && neighborInner->transitVerifications == 0;
}

static bool VerifyRecoveryByIpReply() {
    miga::v3::MirrorRecovery recovery;
    const auto now = std::chrono::steady_clock::now();
    if (miga::v3::MirrorRecovery::LostControlAndData(true, now + 1s, now) ||
        miga::v3::MirrorRecovery::LostControlAndData(false, now - 1s, now) ||
        !miga::v3::MirrorRecovery::LostControlAndData(true, now - 1s, now)) return false;
    recovery.Begin(now);
    if (recovery.Expired(now + 34s, now - 1s) || !recovery.Pending() ||
        !recovery.Expired(now + 35s, now - 1s)) return false;
    recovery.Begin(now);
    if (recovery.Expired(now + 12s, now + 11s) || recovery.Pending()) return false;
    if (recovery.Expired(now + 35s, {})) return false;
    using Discovery = miga::v3::MirrorRecovery::Discovery;
    recovery.Begin(now);
    if (recovery.Expired(now + 36s, {}, Discovery::Pending) || !recovery.Pending()) return false;
    if (recovery.Expired(now + 46s, {}, Discovery::Compatibility) || recovery.Pending()) return false;
    return !recovery.Expired(now + 90s, {});
}

static bool DisableAdminDuringStart() {
    constexpr uint32_t local = 0x0a000001;
    auto outer = std::make_shared<Session>(), inner = std::make_shared<Session>();
    std::promise<void> started, finish;
    auto starting = started.get_future();
    auto continueStart = finish.get_future();
    inner->onStart = [&] { started.set_value(); continueStart.wait(); };
    MirrorTransport target(outer, INVALID_SOCKET, htonl(0x08080808), htonl(0x01010101), 30100);
    target.create = [inner](auto) { return inner; };
    if (!target.Start(local)) return false;
    if (starting.wait_for(3s) != std::future_status::ready) {
        finish.set_value();
        return false;
    }
    target.DisableSessionAdmin();
    finish.set_value();
    const auto deadline = std::chrono::steady_clock::now() + 3s;
    while (!target.HasAddress(local) && std::chrono::steady_clock::now() < deadline)
        std::this_thread::sleep_for(10ms);
    return target.HasAddress(local) && !target.Details().adminReady && !inner->adminReady &&
        !target.MatchesAdminIdentity({}, {}) && target.RequestSessionAdmin({}, {}) != "test" && !inner->adminRequests;
}

static bool StopDuringTransitStart() {
    constexpr uint32_t local = 0x0a000001;
    auto oldOuter = std::make_shared<Session>(), oldInner = std::make_shared<Session>();
    auto newOuter = std::make_shared<Session>(), newInner = std::make_shared<Session>();
    std::promise<void> entered, resume;
    auto transitStarting = entered.get_future();
    auto finishStart = resume.get_future();
    newOuter->onStart = [&] { entered.set_value(); finishStart.wait(); };
    MirrorTransport target(oldOuter, INVALID_SOCKET, htonl(0x08080808), htonl(0x01010101), 30100);
    target.createOuter = [newOuter] { return newOuter; };
    unsigned creates = 0;
    target.create = [&](auto) { return ++creates == 1 ? oldInner : newInner; };
    if (!target.Start(local)) return false;
    oldInner->needsTransit = true;
    if (transitStarting.wait_for(3s) != std::future_status::ready) {
        resume.set_value();
        return false;
    }
    auto closing = std::async(std::launch::async, [&] { target.Stop(); });
    const bool heldForStart = closing.wait_for(100ms) == std::future_status::timeout;
    resume.set_value();
    return heldForStart && closing.wait_for(3s) == std::future_status::ready && !target.HasAddress(local) &&
        oldInner->stops == 1 && oldOuter->stops == 1 && newOuter->stops == 1 && newInner->attempts == 0;
}

int main() {
    if (!VerifyRecoveryByIpReply() || !RebuildOnlyTheSelectedMirror() || !StopDuringTransitStart() ||
        !DisableAdminDuringStart()) {
        std::cerr << "Cascade recovery did not verify or replace only the selected mirror." << std::endl;
        return 18;
    }
    std::cout << "Cascade recovery waited for IP proof and replaced only the selected mirror chain." << std::endl;
    if (!ReconnectOnlyStalledRoute()) {
        std::cerr << "Data-path recovery did not isolate the stalled mirror target." << std::endl;
        return 17;
    }
    std::cout << "Data-path recovery isolated the stalled mirror target." << std::endl;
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
