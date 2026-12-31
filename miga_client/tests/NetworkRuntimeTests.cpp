#include "../src/NetworkRuntimeImpl.h"
#include "V2Transport.h"

static miga::v2::ProtocolV2Session& Native(const std::shared_ptr<miga::runtime::ClientSession>& session) {
    return dynamic_cast<miga::v2::V2Transport&>(*session).native;
}

#include <cassert>
#include <cstring>
#include <iostream>
#include <fstream>
#include <filesystem>
#include <stdexcept>

namespace miga::v2 {
struct ProtocolV2SessionTestAccess {
    static void Ready(ProtocolV2Session& session, uint16_t port, bool ipv6 = false) {
        auto state = std::make_shared<SessionSnapshot>();
        state->port = port;
        state->addresses.emplace(0xc0000201, 0x0a420001);
        state->ipv6Supported = ipv6;
        if (ipv6) state->addresses.emplace(0xf0000000, 0x0a420002);
        Random(state->keys.dataC2S.data(), state->keys.dataC2S.size());
        Random(state->keys.dataS2C.data(), state->keys.dataS2C.size());
        session.Publish(state);
        session.state_.store(ProtocolV2Session::State::Ready);
    }
    static void ReadyAdmin(ProtocolV2Session& session, uint16_t port) {
        auto state = std::make_shared<SessionSnapshot>();
        state->port = port;
        state->version = ControlVersion::V21;
        state->keys = DeriveSession(Key{1}, Key{2}, Id{3}, Id{4});
        Message ready;
        Put64(ready.body, 0);
        Put64(ready.body, SessionAdminCapability | uint64_t{1});
        session.ConfigureReady(*state, ready);
        session.Publish(state);
        session.state_.store(ProtocolV2Session::State::Ready);
    }
    static void SetControl(ProtocolV2Session& session, uint16_t localPort, uint16_t remotePort) {
        session.controlLocal_.store(localPort);
        session.dailyCurrent_.store(remotePort);
    }
    static bool TakeResume(ProtocolV2Session& session) { return session.resumeRequested_.exchange(false); }
    static size_t MaximumPayload(ProtocolV2Session& session) { return session.maximumPayload_.load(); }
};
}

namespace miga::runtime {
struct WinDivertPacketIoTestAccess {
    static auto& Readers(WinDivertPacketIo& io) { return io.readers_; }
    static auto& SendHandle(WinDivertPacketIo& io) { return io.network_; }
};
}

namespace {
BOOL EvalNetworkFilter(const char* filter, const void* bytes, UINT size, const PacketContext* context) {
    const auto address = ToWinDivert(*context);
    return WinDivertHelperEvalFilter(filter, bytes, size, &address);
}

std::vector<std::vector<uint8_t>> submissions;
std::mutex submissionMutex;
bool lastSubmissionOutbound = false;
WINDIVERT_ADDRESS lastSubmissionAddress{};
struct SendState {DWORD length; bool cancelled = false;};
std::unordered_map<OVERLAPPED*, SendState> pendingSends;
BOOL PendingSend(HANDLE, const VOID*, UINT length, UINT*, UINT64,
    const WINDIVERT_ADDRESS*, UINT, OVERLAPPED* operation) {
    pendingSends.emplace(operation, SendState{length}); SetLastError(ERROR_IO_PENDING); return FALSE;
}
BOOL WINAPI SendResult(HANDLE, OVERLAPPED* operation, DWORD* bytes, BOOL) {
    auto found = pendingSends.find(operation); assert(found != pendingSends.end());
    *bytes = found->second.length; const auto cancelled = found->second.cancelled; pendingSends.erase(found);
    if (cancelled) {SetLastError(ERROR_OPERATION_ABORTED); return FALSE;}
    return TRUE;
}
BOOL WINAPI CancelSend(HANDLE, OVERLAPPED* operation) {
    pendingSends.at(operation).cancelled = true; SetEvent(operation->hEvent); return TRUE;
}
struct ReceiveState {
    void* bytes; UINT capacity; WINDIVERT_ADDRESS* addresses; UINT* addressLength;
    DWORD length = 0; bool complete = false, cancelled = false;
    bool failResult = false; DWORD resultError = ERROR_INVALID_HANDLE;
};
std::mutex receiveMutex;
std::condition_variable receiveChanged;
std::unordered_map<OVERLAPPED*, ReceiveState> receiveStates;
BOOL ReceiveMock(HANDLE, void* bytes, UINT capacity, UINT*, UINT64, WINDIVERT_ADDRESS* addresses,
    UINT* addressLength, OVERLAPPED* operation) {
    std::lock_guard lock(receiveMutex);
    assert(operation && bytes && capacity >= 65535);
    receiveStates.emplace(operation, ReceiveState{bytes, capacity, addresses, addressLength});
    receiveChanged.notify_all(); SetLastError(ERROR_IO_PENDING); return FALSE;
}
BOOL WINAPI ResultMock(HANDLE, OVERLAPPED* operation, DWORD* bytes, BOOL wait) {
    if (wait) WaitForSingleObject(operation->hEvent, INFINITE);
    std::lock_guard lock(receiveMutex);
    auto found = receiveStates.find(operation); assert(found != receiveStates.end());
    if (!found->second.complete && !found->second.cancelled) {SetLastError(ERROR_IO_INCOMPLETE); return FALSE;}
    *bytes = found->second.length; const bool cancelled = found->second.cancelled;
    const bool failed = found->second.failResult; const auto failure = found->second.resultError;
    receiveStates.erase(found);
    if (cancelled) {SetLastError(ERROR_OPERATION_ABORTED); return FALSE;}
    if (failed) {SetLastError(failure); return FALSE;}
    return TRUE;
}
BOOL WINAPI CancelMock(HANDLE, OVERLAPPED* operation) {
    std::lock_guard lock(receiveMutex);
    auto found = receiveStates.find(operation);
    if (found == receiveStates.end()) {SetLastError(ERROR_NOT_FOUND); return FALSE;}
    found->second.cancelled = true; SetEvent(operation->hEvent); return TRUE;
}
BOOL CloseMock(HANDLE) {return TRUE;}
BOOL ShutdownMock(HANDLE, WINDIVERT_SHUTDOWN) {return TRUE;}
BOOL SendMock(HANDLE, const VOID* data, UINT length, UINT* sent, UINT64,
    const WINDIVERT_ADDRESS* metadata, UINT addresses, OVERLAPPED*) {
    std::lock_guard lock(submissionMutex);
    lastSubmissionAddress = metadata[addresses / sizeof(WINDIVERT_ADDRESS) - 1];
    lastSubmissionOutbound = lastSubmissionAddress.Outbound != 0;
    size_t offset = 0;
    for (UINT i = 0; i < addresses / sizeof(WINDIVERT_ADDRESS); ++i) {
        const auto size = Ipv4BatchPacketLength(static_cast<const uint8_t*>(data), length, offset);
        assert(size);
        const auto* packet = static_cast<const uint8_t*>(data) + offset;
        submissions.emplace_back(packet, packet + size); offset += size;
    }
    assert(offset == length);
    if (sent) *sent = length;
    return TRUE;
}
Packet MakePacket(bool tcp, uint16_t port = 5000, uint16_t remote = 443, uint32_t sequence = 123) {
    Packet packet;
    packet.bytes = std::make_shared<std::vector<uint8_t>>(tcp ? 40 : 29, 0);
    auto* data = packet.bytes->data();
    data[0] = 0x45; Write16(data + 2, static_cast<uint16_t>(packet.bytes->size()));
    data[8] = 64; data[9] = tcp ? 6 : 17;
    Write32(data + 12, 0xc0000201); Write32(data + 16, 0xcb007101);
    Write16(data + 20, port); Write16(data + 22, remote);
    if (tcp) {data[32] = 0x50; data[33] = 2; Write32(data + 24, sequence);}
    else {Write16(data + 24, 9); data[28] = 42;}
    packet.address.Outbound = 1; packet.address.Timestamp = 200;
    packet.received = Clock::now(); assert(packet.view.Read(data, packet.bytes->size()));
    return packet;
}
ProcessOwner Identity(uint32_t pid, const char* name) {
    return std::make_shared<const ProcessIdentity>(pid, [] {return true;}, [name] {return std::string(name);});
}
Packet DnsPacket(uint16_t id, bool response, std::vector<uint32_t> answers = {}) {
    auto packet = MakePacket(false, 53000, 53);
    auto& data = *packet.bytes; data.resize(28 + 12, 0);
    const uint8_t question[]{7,'e','x','a','m','p','l','e',3,'c','o','m',0,0,1,0,1};
    data.insert(data.end(), std::begin(question), std::end(question));
    Write16(data.data() + 28, id); Write16(data.data() + 30, response ? 0x8180 : 0x100);
    Write16(data.data() + 32, 1); Write16(data.data() + 34, static_cast<uint16_t>(answers.size()));
    for (auto ip : answers) {
        const size_t offset = data.size(); data.resize(offset + 16, 0);
        Write16(data.data() + offset, 0xc00c); Write16(data.data() + offset + 2, 1);
        Write16(data.data() + offset + 4, 1); Write32(data.data() + offset + 6, 60);
        Write16(data.data() + offset + 10, 4); Write32(data.data() + offset + 12, ip);
    }
    Write16(data.data() + 2, static_cast<uint16_t>(data.size()));
    Write16(data.data() + 24, static_cast<uint16_t>(data.size() - 20));
    if (response) {
        Write32(data.data() + 12, 0xcb007101); Write32(data.data() + 16, 0xc0000201);
        Write16(data.data() + 20, 53); Write16(data.data() + 22, 53000); packet.address.Outbound = 0;
    }
    assert(packet.view.Read(data.data(), data.size()));
    return packet;
}
Configuration ConfigurationFixture() {
    Configuration config; config.version = 1;
    for (size_t i = 1; i <= 2; ++i) {
        Server server; server.transport = std::make_shared<Transport>(); server.transport->id = i;
        server.transport->destination = htonl(0xc6336400 + static_cast<uint32_t>(i));
        server.transport->localPort = static_cast<uint16_t>(60000 + i);
        server.rules.portStart = server.rules.portEnd = static_cast<uint16_t>(20000 + i);
        server.rules.processRules = {i == 1 ? "chrome.exe" : "other.exe"};
        server.transport->session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, server.transport->destination, INVALID_SOCKET);
        miga::v2::ProtocolV2SessionTestAccess::Ready(Native(server.transport->session), static_cast<uint16_t>(20000 + i));
        config.servers.push_back(std::move(server));
    }
    config.Index(); return config;
}
void UnicodeProcessRules() {
    auto config = ConfigurationFixture();
    config.servers[0].rules.processRules.push_back("probe-\xD0\xB6\xE8\xB7\xAF.exe");
    config.servers[1].rules.processRules.push_back("probe-\xD0\xB6-other.exe");
    config.Index();
    assert(config.Process("PROBE-\xD0\x96\xE8\xB7\xAF.EXE") == config.ById(1));
    assert(config.Process("probe-\xD0\x96-OTHER.exe") == config.ById(2));
    assert(config.Process("probe-\xD0\x96.exe") == nullptr);
}
void DnsReuseTests() {
    DnsClassifier dns; PacketBufferPool pool; auto config = ConfigurationFixture();
    config.servers.resize(1);
    config.servers[0].rules.domainRules = {"example.com"};
    config.Index();
    auto now = Clock::now();
    auto packet = DnsPacket(1234, false);
    {
        DnsClassifier fast;
        for (uint32_t i = 0; i < 65536; ++i) {
            auto request = fast.Query(packet, config, {}, pool, now);
            assert(request.size() == 1 && request.front().ticket && request.front().ticket->id == i);
            if (i == 1) {
                ++config.version;
                fast.Reconfigure(config);
            } else if (i == 2) {
                assert(fast.Failed(request.front().ticket));
            } else assert(fast.Response(DnsPacket(uint16_t(i), true), 1, config, now));
        }
        auto same = DnsPacket(4321, false);
        auto exhausted = fast.Query(same, config, {}, pool, now);
        assert(exhausted.size() == 1 && !exhausted.front().ticket && !exhausted.front().packet.address.Outbound);
        for (uint16_t id : {0, 1, 2}) assert(!fast.Response(DnsPacket(id, true), 1, config, now));
        auto resumed = fast.Query(same, config, {}, pool, now + std::chrono::seconds(31));
        assert(resumed.front().ticket && resumed.front().ticket->id == 0);
        fprintf(stderr, "MIGA-28 65536 wire IDs quarantined through success, reload and failure; recovery at 31s passed\n");
    }
    // Exhaust the FIFO once, retiring each transaction before its ID can be reused.
    for (uint32_t i = 0; i < 65536; ++i) {
        const auto request = dns.Query(packet, config, "unrelated.exe", pool, now);
        assert(request.size() == 1 && Read16(request.front().packet.bytes->data() + 28) == i);
        now += std::chrono::seconds(31);
        dns.Cleanup(now);
    }
    auto next = DnsPacket(4321, false);
    Write16(next.bytes->data() + 20, 53001);
    assert(next.view.Read(next.bytes->data(), next.bytes->size()));
    auto reused = dns.Query(next, config, "unrelated.exe", pool, now);
    assert(reused.size() == 1 && Read16(reused.front().packet.bytes->data() + 28) == 0);
    assert(!dns.Response(DnsPacket(0, true, {0xcb007180}), 1, config, now));
    assert(!dns.Select(config, "unrelated.exe", 0xcb007180, now));
    auto direct = dns.Response(DnsPacket(0, true, {0xcb007181}), 0, config, now);
    assert(direct && Read16(direct->bytes->data() + 28) == 0);
    assert(dns.Select(config, "unrelated.exe", 0xcb007181, now) == config.ById(1));
    auto response = DnsPacket(0, true, {0xcb007182});
    Write16(response.bytes->data() + 22, 53001);
    assert(response.view.Read(response.bytes->data(), response.bytes->size()));
    auto valid = dns.Response(response, 1, config, now);
    assert(valid && Read16(valid->bytes->data() + 28) == 4321);

    // A forced query and a classified query can share the tuple, question and application ID.
    FlowRoute forced{FlowRoute::Kind::Tunnel, 1};
    auto raw = dns.Query(packet, config, {}, pool, now, forced);
    auto classified = dns.Query(packet, config, {}, pool, now);
    assert(raw.size() == 1 && classified.size() == 1);
    const auto rawId = Read16(raw[0].packet.bytes->data() + 28);
    const auto classifiedId = Read16(classified[0].packet.bytes->data() + 28);
    assert(rawId != classifiedId);
    assert(!dns.Response(DnsPacket(rawId, true, {0xcb007183}), 2, config, now));
    auto pass = dns.Response(DnsPacket(rawId, true, {0xcb007183}), 1, config, now);
    assert(pass && Read16(pass->bytes->data() + 28) == 1234);
    assert(!dns.Select(config, "unrelated.exe", 0xcb007183, now));
    assert(!dns.Response(DnsPacket(rawId, true, {0xcb007184}), 1, config, now));
    auto learned = dns.Response(DnsPacket(classifiedId, true, {0xcb007185}), 1, config, now);
    assert(learned && Read16(learned->bytes->data() + 28) == 1234);
    assert(dns.Select(config, "unrelated.exe", 0xcb007185, now) == config.ById(1));
    auto synthetic = DnsPacket(7890, false);
    Write32(synthetic.bytes->data() + 16, 0xc6120001);
    assert(synthetic.view.Read(synthetic.bytes->data(), synthetic.bytes->size()));
    FlowRoute translated{FlowRoute::Kind::Tunnel, 1, 0xcb007101};
    auto wire = dns.Query(synthetic, config, {}, pool, now, translated);
    assert(wire.size() == 1 && wire[0].route.translatedIp == translated.translatedIp);
    auto restored = dns.Response(DnsPacket(Read16(wire[0].packet.bytes->data() + 28), true), 1, config, now);
    assert(restored && restored->view.tuple.localIp == 0xc6120001 &&
        Read32(restored->bytes->data() + 12) == 0xc6120001 && Read16(restored->bytes->data() + 28) == 7890);
    for (bool offline : {false, true}) {
        auto attempt = dns.Query(synthetic, config, {}, pool, now, translated);
        const auto ticket = attempt.front().ticket;
        assert(ticket);
        std::optional<Packet> failure;
        if (offline) {
            auto& session = config.servers.front().transport->session;
            auto saved = std::exchange(session, {});
            std::vector<DnsClassifier::Output> errors;
            dns.Poll(config, now, errors);
            session = saved;
            assert(errors.size() == 1);
            failure = errors.front().packet;
        } else failure = dns.Failed(ticket);
        assert(failure && !failure->address.Outbound && failure->view.tuple.localIp == 0xc6120001 &&
            Read32(failure->bytes->data() + 12) == 0xc6120001 && Read16(failure->bytes->data() + 28) == 7890 &&
            (failure->bytes->at(31) & 15) == 2);
        assert(!dns.Failed(ticket) && !dns.Response(DnsPacket(ticket->id, true), 1, config, now));
    }
    for (int i = 0; i < 8192; ++i) {
        auto request = dns.Query(packet, config, {}, pool, now, forced);
        assert(request.size() == 1 && request.front().ticket);
    }
    auto overflow = dns.Query(packet, config, {}, pool, now, forced);
    assert(overflow.size() == 1 && !overflow.front().ticket && !overflow.front().packet.address.Outbound);
    assert(dns.TakeOverflows() == 1);
    std::vector<DnsClassifier::Output> expired;
    dns.Poll(config, now + std::chrono::seconds(31), expired);
    assert(expired.size() == 8192 && !dns.Pending());
    auto pending = dns.Query(packet, config, {}, pool, now, forced);
    ++config.version;
    assert(!dns.Response(DnsPacket(Read16(pending[0].packet.bytes->data() + 28), true), 1, config, now));
}
void DnsTests() {
    DnsClassifier dns; PacketBufferPool pool; auto config = ConfigurationFixture();
    const auto now = Clock::now();
    auto boundaries = config;
    auto& first = boundaries.servers[0].rules.staticIPRule;
    auto& otherRules = boundaries.servers[1].rules.staticIPRule;
    first.ipRanges = {{0, 2}, {3, 4}, {7, 10}};
    otherRules.ipRanges = {{12, UINT32_MAX}};
    boundaries.Index();
    assert(boundaries.ipv4.size() == 3 && boundaries.Static(4) == boundaries.ById(1));
    assert(!boundaries.Static(5) && !boundaries.Static(11) && boundaries.Static(UINT32_MAX) == boundaries.ById(2));
    otherRules.ipRanges.front().startIP = 9;
    boundaries.Index();
    assert(boundaries.Static(9) == boundaries.ById(1) && boundaries.Static(11) == boundaries.ById(2));
    auto assigned = dns.Query(DnsPacket(1234, false), config, "chrome.exe", pool, now);
    assert(assigned.size() == 1 && assigned.front().route.serverId == 1);
    config.servers[1].rules.staticIPRule.ipRanges = {{0xcb0071fe, 0xcb0071fe}};
    config.Index();
    auto pinned = dns.Query(DnsPacket(1234, false), config, "chrome.exe", pool, now);
    auto other = dns.Query(DnsPacket(1234, false), config, "unrelated.exe", pool, now);
    assert(other.size() == 1 && other[0].route.kind == FlowRoute::Kind::Direct);
    config.servers[0].rules.domainRules = {"example.com"};
    config.Index();
    {
        // A competing IP rule requires the second profile only for a domain decision.
        DnsClassifier busy;
        auto client = DnsPacket(111, false);
        for (int i = 0; i < 8191; ++i) {
            auto work = busy.Query(client, config, {}, pool, now);
            assert(work.size() == 2 && work[0].route.serverId == 1 && work[1].route.serverId == 2);
            assert(busy.Response(DnsPacket(work[0].ticket->id, true, {0xcb0071fe}), 1, config, now));
        }
        auto firstMain = busy.Query(DnsPacket(112, false), config, {}, pool, now);
        auto secondMain = busy.Query(DnsPacket(113, false), config, {}, pool, now);
        fprintf(stderr, "MIGA-28 process exits=%zu, after 8191 silent helpers primary tickets=%d,%d\n",
            pinned.size(), int(bool(firstMain.front().ticket)), int(bool(secondMain.front().ticket)));
        assert(pinned.size() == 1 && pinned.front().route.serverId == 1);
        assert(firstMain.front().ticket && secondMain.front().ticket &&
            firstMain.front().route.serverId == 1 && secondMain.front().route.serverId == 1);
        assert(firstMain.front().ticket->id == 16382 && secondMain.front().ticket->id == 16383);
        auto response2 = busy.Response(DnsPacket(secondMain.front().ticket->id, true), 1, config, now);
        auto response1 = busy.Response(DnsPacket(firstMain.front().ticket->id, true), 1, config, now);
        assert(response2 && Read16(response2->bytes->data() + 28) == 113);
        assert(response1 && Read16(response1->bytes->data() + 28) == 112);
        assert(!busy.TakeOverflows());
        std::vector<DnsClassifier::Output> errors;
        busy.Poll(config, now + std::chrono::seconds(31), errors);
        assert(errors.empty() && !busy.Pending());
    }
    {
        // Leave one optional lookup among 8191 primaries, then force its
        // eviction. Its late reply must neither install a translation nor
        // unlock its ID before the original wire deadline.
        DnsClassifier full;
        const auto client = DnsPacket(201, false);
        auto pair = full.Query(client, config, {}, pool, now);
        assert(pair.size() == 2);
        assert(full.Response(DnsPacket(pair.front().ticket->id, true, {0xcb0071fe}), 1, config, now));
        for (int i = 0; i < 8192; ++i) {
            auto pinnedQuery = full.Query(client, config, "chrome.exe", pool, now);
            assert(pinnedQuery.size() == 1 && pinnedQuery[0].ticket && pinnedQuery[0].route.serverId == 1);
        }
        assert(!full.Response(DnsPacket(pair[1].ticket->id, true, {0xcb007101}), 2, config, now));
        assert(!full.Translate(0xcb0071fe, 2, now));
        ++config.version;
        full.Reconfigure(config);
        for (int i = 8194; i < 65536; ++i) {
            auto work = full.Query(client, config, "chrome.exe", pool, now);
            assert(work.front().ticket && work.front().ticket->id == i);
            assert(full.Failed(work.front().ticket));
        }
        assert(!full.Query(client, config, "chrome.exe", pool, now).front().ticket);
        auto next = full.Query(client, config, "chrome.exe", pool, now + std::chrono::seconds(31));
        assert(next.front().ticket);
        fprintf(stderr, "MIGA-28 evicted helper ignored; wire ID lease across reload and recovery passed\n");
    }
    {
        auto three = config;
        Server neutral;
        neutral.transport = std::make_shared<Transport>();
        neutral.transport->id = 3;
        neutral.transport->session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, 0, INVALID_SOCKET);
        miga::v2::ProtocolV2SessionTestAccess::Ready(Native(neutral.transport->session), 20003);
        three.servers.push_back(neutral);
        three.Index();
        DnsClassifier limited;
        auto request = limited.Query(DnsPacket(555, false), three, {}, pool, now);
        assert(request.size() == 2 && request[0].route.serverId == 1 && request[1].route.serverId == 2);
        auto& primary = three.servers.front().transport->session;
        auto saved = std::exchange(primary, {});
        auto unavailable = limited.Query(DnsPacket(556, false), three, "chrome.exe", pool, now);
        primary = saved;
        assert(unavailable.size() == 1 && !unavailable.front().ticket && !unavailable.front().packet.address.Outbound &&
            (unavailable.front().packet.bytes->at(31) & 15) == 2);
    }
    auto both = dns.Query(DnsPacket(1234, false), config, "CHROME.EXE", pool, now);
    assert(both.size() == 1 && both.front().route.serverId == 1);
    auto requests = dns.Query(DnsPacket(1234, false), config, "unrelated.exe", pool, now);
    assert(requests.size() == 2);
    const auto primaryId = Read16(requests[0].packet.bytes->data() + 28);
    const auto secondaryId = Read16(requests[1].packet.bytes->data() + 28);
    assert(primaryId != secondaryId);
    auto wrongType = DnsPacket(primaryId, true, {0xcb007110});
    Write16(wrongType.bytes->data() + wrongType.bytes->size() - 20, 28);
    assert(!dns.Response(wrongType, 1, config, now));
    assert(!dns.Response(DnsPacket(secondaryId, true, {0xcb007120, 0xcb007121}), 2, config, now));
    auto response = dns.Response(DnsPacket(primaryId, true, {0xcb007110, 0xcb007111}), 1, config, now);
    assert(response && Read16(response->bytes->data() + 28) == 1234);
    assert(dns.Select(config, "unrelated.exe", 0xcb007110, now) == config.ById(1));
    config.servers[0].rules.domainRules.clear();
    assert(dns.Select(config, "CHROME.EXE", 0xcb007110, now)->transport->id == 1);
    assert(dns.Translate(0xcb007110, 2, now) == 0xcb007120);
    assert(dns.Translate(0xcb007111, 2, now) == 0xcb007121);
    assert(!dns.Translate(0xcb007110, 2, now + std::chrono::seconds(61)));
    config.servers[0].rules.wildcardDomainSuffixes = {"example.com"};
    config.servers[1].rules.domainRules = {"chat.example.com"};
    config.Index();
    assert(!config.Domain("chat.example.com"));
    assert(config.Domain("mail.example.com") == &config.servers[0]);
    {
        auto resolved = config;
        for (auto& server : resolved.servers) server.rules.explicitDomainPriority = true;
        resolved.servers[1].rules.wildcardDomainSuffixes = {"api.example.com"};
        resolved.Index();
        assert(resolved.Domain("chat.example.com") == resolved.ById(2));
        assert(resolved.Domain("chat.api.example.com") == resolved.ById(2));
        assert(resolved.Domain("mail.example.com") == resolved.ById(1));
        assert(resolved.Domain("example.com") == resolved.ById(1));
        assert(resolved.Static(0xcb0071fe) == resolved.ById(2));
        {
            // Without Fake IP even a resolved domain cannot override a literal
            // IP or process. Only otherwise unassigned IPs inherit DNS.
            DnsClassifier ordinary;
            auto answers = ordinary.Query(DnsPacket(5557, false), resolved, {}, pool, now);
            assert(!answers.empty() && answers.front().ticket && answers.front().route.serverId == 1);
            assert(ordinary.Response(DnsPacket(answers.front().ticket->id, true, {0xcb0071fe, 0xcb007110}), 1, resolved, now));
            assert(ordinary.Select(resolved, "chrome.exe", 0xcb0071fe, now) == resolved.ById(1));
            assert(ordinary.Select(resolved, {}, 0xcb0071fe, now) == resolved.ById(2));
            assert(ordinary.Select(resolved, {}, 0xcb007110, now) == resolved.ById(1));
            auto partial = resolved;
            ++partial.version;
            partial.blockedRoutes.processRules = {"other-blocked.exe"};
            partial.Index();
            assert(partial.HasBlocks() && ordinary.Select(partial, {}, 0xcb007110, now) == partial.ById(1));
        }
        resolved.dnsResolverEnabled = true;
        DnsClassifier scoped;
        auto request = scoped.Query(DnsPacket(5557, false), resolved, {}, pool, now);
        assert(request.size() == 1 && !request.front().ticket && !request.front().route.serverId);
        assert(!scoped.Select(resolved, {}, 0xcb007110, now));
        assert(scoped.Response(DnsPacket(5557, true, {0xcb0071fe, 0xcb007110}), 0, resolved, now));
        assert(!scoped.Select(resolved, {}, 0xcb007110, now));
        auto query6 = DnsPacket(5558, false);
        Write16(query6.bytes->data() + query6.view.length - 4, 28);
        auto ipv6Query = scoped.Query(query6, resolved, {}, pool, now);
        assert(ipv6Query.size() == 1 && ipv6Query.front().ticket && ipv6Query.front().route.serverId == 1);
        auto blocked = resolved;
        ++blocked.version;
        blocked.blockedRoutes.domainRules = {"example.com"};
        blocked.blockedRoutes.processRules = {"blocked.exe"};
        blocked.Index();
        assert(blocked.BlocksDomain("example.com") && blocked.BlocksProcess("BLOCKED.EXE"));
        assert(scoped.Query(DnsPacket(5559, false), blocked, "blocked.exe", pool, now).empty());
        auto deny = scoped.Query(DnsPacket(5560, false), blocked, {}, pool, now);
        assert(deny.size() == 1 && !deny.front().ticket && !deny.front().route.serverId);
        auto allow = scoped.Query(DnsPacket(5561, false), blocked, "chrome.exe", pool, now);
        assert(allow.size() == 1 && allow.front().route.serverId == 1);
        assert(scoped.Select(resolved, {}, 0xcb0071fe, now) == resolved.ById(2));
        assert(scoped.Select(resolved, "chrome.exe", 0xcb0071fe, now) == resolved.ById(1));
        assert(!scoped.Translate(0xcb0071fe, 2, now));
    }
    config.servers[0].rules.wildcardDomainSuffixes.clear();
    config.servers[1].rules.domainRules = {"example.com"};
    config.Index();
    auto aaaaQuery = DnsPacket(5556, false);
    Write16(aaaaQuery.bytes->data() + aaaaQuery.view.length - 4, 28);
    auto aaaaSent = dns.Query(aaaaQuery, config, {}, pool, now);
    assert(aaaaSent.size() == 1 && aaaaSent.front().route.serverId == 2);
    auto aaaa = DnsPacket(5566, true, {0});
    auto& bytes = *aaaa.bytes;
    const auto rr = bytes.size() - 16;
    bytes.resize(bytes.size() + 12);
    Write16(bytes.data() + rr - 4, 28);
    Write16(bytes.data() + rr + 2, 28);
    Write16(bytes.data() + rr + 10, 16);
    Ip6 destination{0x20, 1, 0xd, 0xb8};
    destination.back() = 22;
    std::copy(destination.begin(), destination.end(), bytes.begin() + rr + 12);
    Write16(bytes.data() + 2, uint16_t(bytes.size()));
    Write16(bytes.data() + 24, uint16_t(bytes.size() - 20));
    assert(aaaa.view.Read(bytes.data(), bytes.size()) && dns.Response(aaaa, 0, config, now));
    assert(dns.Select6(config, "unrelated.exe", destination, now, nullptr) == config.ById(2));
    {
        // Fake IP only covers IPv4. Preserve AAAA observations across reloads.
        auto policy = config;
        ++policy.version;
        policy.dnsResolverEnabled = true;
        for (auto& server : policy.servers) server.rules.explicitDomainPriority = true;
        policy.servers[0].rules.domainRules = {"txample.com"};
        policy.Index();
        DnsClassifier after;
        assert(after.Response(aaaa, 0, config, now));
        assert(after.Select6(config, {}, destination, now, nullptr) == config.ById(2));
        assert(after.Select6(policy, {}, destination, now, nullptr) == policy.ById(2));
        assert(after.Response(aaaa, 0, policy, now));
        assert(after.Select6(policy, {}, destination, now, nullptr) == policy.ById(2));
        policy.servers[0].rules.staticIPRule.ranges6.emplace_back(destination, destination);
        policy.Index();
        assert(after.Select6(policy, {}, destination, now, nullptr) == policy.ById(1));
        assert(after.Select6(policy, "other.exe", destination, now, nullptr) == policy.ById(2));
        assert(after.Select6(policy, "chrome.exe", destination, now, nullptr) == policy.ById(1));
        for (const char first : {'e', 't'}) {
            auto shared = DnsPacket(5555, true, {0xcb007110});
            (*shared.bytes)[41] = first; // example.com and txample.com share a public address
            assert(after.Response(shared, 0, policy, now));
            assert(!after.Select(policy, {}, 0xcb007110, now));
            assert(!after.Translate(0xcb007110, 2, now));
        }
    }
    Write16(bytes.data() + rr, 0xc014);
    DnsMessage unrelated;
    assert(unrelated.Read(aaaa) && unrelated.addresses6.empty());
    Write16(bytes.data() + rr, 0xc00c);
    Write16(bytes.data() + rr + 10, 15);
    DnsMessage shortAnswer;
    assert(!shortAnswer.Read(aaaa));
    assert(dns.Select6(config, "chrome.exe", destination, now, nullptr) == config.ById(1));
    assert(!dns.Select6(config, "unrelated.exe", destination, now + std::chrono::seconds(61), nullptr));
    assert(dns.Response(DnsPacket(5555, true, {0xcb007130}), 0, config, now));
    assert(dns.Select(config, "unrelated.exe", 0xcb007130, now)->transport->id == 2);
    config.servers[1].rules.domainRules.clear();
    config.Index();
    assert(!dns.Select(config, "unrelated.exe", 0xcb007130, now));
    auto malformed = DnsPacket(1, false);
    (*malformed.bytes)[40] = 0xc0; (*malformed.bytes)[41] = 12;
    DnsMessage parsed; assert(!parsed.Read(malformed));
    config.servers[0].rules.domainRules = {"example.com"};
    config.Index();
    auto second = dns.Query(DnsPacket(1234, false), config, {}, pool, now);
    assert(second.size() == 2);
    assert(Read16(second[0].packet.bytes->data() + 28) != primaryId);
    auto primaryFirst = dns.Response(DnsPacket(Read16(second[0].packet.bytes->data() + 28), true,
        {0xcb007180, 0xcb007181}), 1, config, now);
    assert(primaryFirst && Read16(primaryFirst->bytes->data() + 28) == 1234);
    assert(!dns.Response(DnsPacket(Read16(second[1].packet.bytes->data() + 28), true,
        {0xcb007190}), 2, config, now + std::chrono::seconds(20)));
    assert(dns.Translate(0xcb007181, 2, now + std::chrono::seconds(30)) == 0xcb007190);
    assert(!dns.Translate(0xcb007181, 2, now + std::chrono::seconds(61)));
    config.servers[0].rules.domainRules.clear();
    config.Index();
    auto pending = dns.Query(DnsPacket(2468, false), config, "chrome.exe", pool, now);
    const auto oldId = Read16(pending[0].packet.bytes->data() + 28);
    config.servers[1].rules.processRules.push_back("chrome.exe");
    config.servers[0].rules.staticIPRule.ipRanges = {{0xcb007200, 0xcb0072ff}};
    config.servers[0].rules.wildcardDomainSuffixes = {"example.com"};
    config.servers[1].rules.domainRules = {"chat.example.com"};
    config.Index();
    assert(!config.Domain("chat.example.com"));
    assert(config.Domain("mail.example.com") == &config.servers[0]);
    config.servers[0].rules.wildcardDomainSuffixes.clear();
    config.servers[1].rules.domainRules = {"example.com"}; config.Index(); ++config.version;
    assert(config.Process("CHROME.EXE")->transport->id == 1);
    assert(!dns.Response(DnsPacket(oldId, true, {0xcb007201}), 1, config, now));
    assert(!dns.Translate(0xcb007181, 2, now + std::chrono::seconds(30)));
    const auto late = now + std::chrono::seconds(31);
    assert(!dns.Response(DnsPacket(oldId, true, {0xcb007182}), 1, config, late));
    dns.Cleanup(late);
    assert(!dns.Response(DnsPacket(oldId, true, {0xcb007182}), 1, config, late));
    // The earlier domain response taught .129; .130 appeared only in the stale reply.
    assert(dns.Select(config, "unrelated.exe", 0xcb007181, late) == config.ById(2));
    assert(!dns.Select(config, "unrelated.exe", 0xcb007182, late));
    assert(dns.Response(DnsPacket(7777, true, {0xcb007201}), 0, config, now));
    assert(dns.Select(config, "other.exe", 0xcb007201, now)->transport->id == 2);
    assert(dns.Select(config, "unrelated.exe", 0xcb007201, now)->transport->id == 1);
    config.servers[0].rules.staticIPRule.ipRanges.clear();
    config.Index();
    assert(dns.Select(config, "unrelated.exe", 0xcb007201, now)->transport->id == 2);
    std::swap(config.servers[0], config.servers[1]); config.Index(); ++config.version;
    assert(config.Process("chrome.exe")->transport->id == 2);
    assert(dns.Select(config, "unrelated.exe", 0xcb007201, now)->transport->id == 2);
    assert(!dns.Select(config, "unrelated.exe", 0xcb007201, now + std::chrono::seconds(61)));
}
}

namespace miga::runtime {
struct SyntheticDnsStoreTests {
    static void SetHistoryUnknown(SyntheticDnsStore& store, bool unknown) { store.historyUnknown_ = unknown; }
};

struct SyntheticDnsResolverTestAccess {
    static void SetHistoryUnknown(SyntheticDnsResolver& resolver, bool unknown) {
        SyntheticDnsStoreTests::SetHistoryUnknown(resolver.store_, unknown);
    }
    static std::optional<uint32_t> Allocate(SyntheticDnsResolver& resolver, const std::string& name,
        uint32_t upstream = 0x08080808, uint32_t source = 0xc0000201, uint32_t index = 7) {
        return resolver.Allocate({name, 0, upstream, source, index});
    }
    static size_t Pending(const SyntheticDnsResolver& resolver) { return resolver.queries_.size(); }
    static void StartResolver(SyntheticDnsResolver& resolver) {
        assert(resolver.Preflight(true) == 0xc613ffffu);
    }
    static void SetMockPort(SyntheticDnsResolver& resolver, uint16_t port) {
        resolver.port_.store(port, std::memory_order_relaxed);
    }
    static void CacheAnswer(SyntheticDnsResolver& resolver, const Configuration& config, const std::string& domain,
        size_t server, uint32_t address) {
        assert(resolver.Configure(config));
        resolver.cache_[{domain, server, 0x08080808, 0xc0000201, 7}] =
            {Clock::now() + std::chrono::minutes(1), {address}, 60};
    }
    static std::optional<Clock::time_point> DirectAnswerExpiry(const SyntheticDnsResolver& resolver,
        const char* name, uint32_t upstream, uint32_t source, uint32_t index) {
        const auto found = resolver.cache_.find({name, 0, upstream, source, index});
        if (found == resolver.cache_.end()) return std::nullopt;
        return found->second.expires;
    }
#ifdef MIGA_ROUTE_POLICY_FIXTURE
    static bool SetDirectAnswerExpiry(SyntheticDnsResolver& resolver, const char* name, uint32_t upstream,
        uint32_t source, uint32_t index, Clock::time_point expires) {
        const auto found = resolver.cache_.find({name, 0, upstream, source, index});
        if (found == resolver.cache_.end()) return false;
        found->second.expires = expires;
        return true;
    }
#endif
};
}

struct TunnelRouteCacheTestAccess {
#ifdef MIGA_ROUTE_POLICY_FIXTURE
    static void ForceDnsPolicyRefresh(TunnelRouteCache& routes) { routes.dnsPolicyChecked_ = {}; }
    static void NotifyVirtualAdapter(TunnelRouteCache& routes, uint32_t index) {
        MIB_IPINTERFACE_ROW interfaceRow{};
        interfaceRow.Family = AF_INET;
        interfaceRow.InterfaceIndex = index;
        interfaceRow.InterfaceLuid.Value = 55;
        TunnelRouteCache::InterfaceChanged(&routes, &interfaceRow, MibAddInstance);
        TunnelRouteCache::InterfaceChanged(&routes, &interfaceRow, MibParameterNotification);
        MIB_UNICASTIPADDRESS_ROW address{};
        address.InterfaceIndex = index;
        address.InterfaceLuid.Value = 55;
        address.Address.Ipv4.sin_family = AF_INET;
        address.Address.Ipv4.sin_addr.s_addr = htonl(0x0aa13d02);
        address.OnLinkPrefixLength = 32;
        TunnelRouteCache::AddressChanged(&routes, &address, MibAddInstance);
        NotifyIpv4HostRoute(routes, index, 0x0aa13d01);
    }
    static void NotifySourceLoss(TunnelRouteCache& routes, uint32_t index, uint32_t source) {
        MIB_UNICASTIPADDRESS_ROW address{};
        address.InterfaceIndex = index;
        address.InterfaceLuid.Value = 37;
        address.Address.Ipv4.sin_family = AF_INET;
        address.Address.Ipv4.sin_addr.s_addr = htonl(source);
        TunnelRouteCache::AddressChanged(&routes, &address, MibDeleteInstance);
    }
#endif
    static void SetFakeIpRoutes(TunnelRouteCache& routes, std::vector<std::pair<uint32_t, uint32_t>> entries = {},
        bool known = true) {
        routes.fakeIpRoutesKnown_ = known;
        routes.fakeIpRoutes_ = std::move(entries);
        routes.fakeIpRevision_ = routes.Revision();
        routes.fakeIpChecked_ = Clock::now() + std::chrono::hours(1);
    }
    static void SetDnsPolicy(TunnelRouteCache& routes, bool hasPolicy = false,
        std::vector<std::wstring> suffixes = {}, std::vector<uint32_t> virtualInterfaces = {},
        std::vector<TunnelRouteCache::DnsEndpoint> servers = {}) {
        routes.hasDnsPolicy_ = hasPolicy;
        routes.dnsSuffixes_ = std::move(suffixes);
        routes.dnsServers_ = std::move(servers);
        routes.dnsVirtualInterfaces_ = std::move(virtualInterfaces);
        routes.dnsGateways_ = {{0, 0xc0a80001}, {7, 0xc0a80001}, {7, 0xc0a80301}};
        routes.dnsPolicyRevision_ = routes.Revision();
        routes.dnsPolicyChecked_ = Clock::now() + std::chrono::hours(1);
    }
    static void Change(TunnelRouteCache& routes, uint32_t index) { routes.Changed(index); }
    static void NotifyIpv4Route(TunnelRouteCache& routes, uint32_t index, uint32_t destination, uint8_t prefix,
        MIB_NOTIFICATION_TYPE type = MibAddInstance) {
        MIB_IPFORWARD_ROW2 row{};
        row.InterfaceIndex = index;
        row.DestinationPrefix.Prefix.Ipv4.sin_family = AF_INET;
        row.DestinationPrefix.Prefix.Ipv4.sin_addr.s_addr = htonl(destination);
        row.DestinationPrefix.PrefixLength = prefix;
        if (type == MibParameterNotification) row.Metric = 123;
        TunnelRouteCache::RouteChanged(&routes, &row, type);
    }
    static void NotifyIpv4HostRoute(TunnelRouteCache& routes, uint32_t index, uint32_t destination,
        MIB_NOTIFICATION_TYPE type = MibAddInstance) {
        NotifyIpv4Route(routes, index, destination, 32, type);
    }
    static void NotifyUnknownNetwork(TunnelRouteCache& routes) {
        TunnelRouteCache::AddressChanged(&routes, nullptr, MibParameterNotification);
    }
    static void SetDirectPinPaths(TunnelRouteCache& routes, uint32_t index, uint32_t gateway, uint32_t fake = 0,
        uint32_t fakeGateway = 0) {
        const TunnelRouteCache::Ipv4Path path{37, index, gateway};
        routes.ipv4RoutesComplete_ = true;
        routes.ipv4Routes_ = {{0, 0xffffffff, path}};
        routes.ipv4Paths_.clear();
        if (fake) routes.ipv4Routes_.push_back({fake, fake, {37, index, fakeGateway ? fakeGateway : gateway}});
    }
    static void ChangeConfiguredDns(TunnelRouteCache& routes, uint32_t index, uint32_t upstream) {
        routes.configuredDnsServers_ = {{index, upstream}};
        routes.dnsAllChangedAt_ = ++routes.dnsPolicyVersion_;
    }
    static bool SameRouter(const MIB_IPNET_ROW2& neighbor4, const MIB_IPNET_ROW2* neighbor6, const Ip6& server) {
        return TunnelRouteCache::SameRouter(neighbor4, neighbor6, server);
    }
    static void SetPairedDns(TunnelRouteCache& routes, const Ip6& server,
        uint32_t interfaceIndex, TunnelRouteCache::Ipv4Dns ipv4) {
        routes.routerDns_ = {{server, interfaceIndex, ipv4}};
        routes.routerDnsRevision_ = routes.Revision();
        routes.routerDnsChecked_ = Clock::now();
    }
};

#ifdef MIGA_ROUTE_POLICY_FIXTURE
#include "SyntheticDnsVirtualAdapterFixture.inl"
#endif

struct NetworkRuntimeTests {
#include "SyntheticDnsNetworkTests.inl"
    using Impl = NetworkRuntime::Impl;
    static std::unique_ptr<Impl> Fixture(Logger& logger, ConfigManager& source) {
        auto runtime = std::make_unique<Impl>(&source, &logger);
        TunnelRouteCacheTestAccess::SetFakeIpRoutes(runtime->windowsRoutes);
        TunnelRouteCacheTestAccess::SetDnsPolicy(runtime->windowsRoutes);
        runtime->config = std::make_shared<Configuration>(ConfigurationFixture());
        runtime->published.store(runtime->config);
        assert(runtime->packetIo.reinject.Reset() && runtime->packetIo.tunnel.Reset());
        AsyncTunnelSender::Api api; api.send = SendMock;
        runtime->packetIo.reinject.SetApi(api); runtime->packetIo.tunnel.SetApi(api);
        for (const auto& server : runtime->config->servers)
            runtime->routes[server.transport->id] = {{htonl(0xc0000201)}, 1500, runtime->windowsRoutes.Revision(), Clock::now()};
        return runtime;
    }
    static void AdminLifecycle(Logger& logger, ConfigManager& source) {
        using namespace miga::v2;
        const auto open = [] {
            const auto fd = ::socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
            sockaddr_in local{};
            local.sin_family = AF_INET;
            local.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
            assert(fd != INVALID_SOCKET && ::bind(fd, reinterpret_cast<const sockaddr*>(&local), sizeof(local)) == 0);
            return fd;
        };
        const auto peer = open();
        sockaddr_in address{};
        int size = sizeof(address);
        assert(getsockname(peer, reinterpret_cast<sockaddr*>(&address), &size) == 0);
        const auto port = ntohs(address.sin_port);
        const auto runtime = Fixture(logger, source);
        runtime->running.store(true);
        const auto newTransport = [&] {
            auto path = std::make_shared<Transport>();
            path->reservation = open();
            path->session = std::make_shared<miga::v2::V2Transport>(Invitation{}, htonl(INADDR_LOOPBACK), path->reservation);
            ProtocolV2SessionTestAccess::ReadyAdmin(Native(path->session), port);
            return path;
        };
        const std::string profile(32, 'a');
        const auto publish = [&](const std::shared_ptr<Transport>& path) {
            auto next = std::make_shared<Configuration>();
            if (path) {
                ServerConfig rules;
                rules.profileId = profile;
                next->servers.push_back({std::move(rules), path});
            }
            runtime->PublishConfiguration(next);
        };
        const auto receive = [&](long milliseconds) {
            fd_set read;
            FD_ZERO(&read);
            FD_SET(peer, &read);
            timeval timeout{milliseconds / 1000, (milliseconds % 1000) * 1000};
            const auto ready = select(0, &read, nullptr, nullptr, &timeout);
            assert(ready != SOCKET_ERROR);
            return ready != 0;
        };
        const auto begin = [&](unsigned index) {
            return std::async(std::launch::async, [&, index] {
                const auto command = std::string(R"({"operation":"capabilities"})");
                return runtime->RequestProfileAdmin(profile, Id{static_cast<uint8_t>(index)},
                                                     Bytes(command.begin(), command.end()));
            });
        };
        auto path = newTransport();
        publish(path);
        const Key wrongFingerprint{0xff};
        const Id wrongInitiator{0xff};
        const Id initiator{};
        const std::string command = R"({"operation":"capabilities"})";
        const Bytes commandBytes(command.begin(), command.end());
        assert(runtime->RequestProfileAdmin(profile, Id{1}, commandBytes, &wrongFingerprint, &initiator) ==
               R"({"error":"admin_identity_changed"})");
        constexpr Key emptyKeyFingerprint{0x66, 0x68, 0x7a, 0xad, 0xf8, 0x62, 0xbd, 0x77,
            0x6c, 0x8f, 0xc1, 0x8b, 0x8e, 0x9f, 0x8e, 0x20, 0x08, 0x97, 0x14, 0x85, 0x6e, 0xe2, 0x33, 0xb3,
            0x90, 0x2a, 0x59, 0x1d, 0x0d, 0x5f, 0x29, 0x25};
        const std::string expectedMirror(32, 'b');
        assert(runtime->RequestProfileAdmin(profile, Id{1}, commandBytes, &emptyKeyFingerprint, &initiator, &expectedMirror) ==
               R"({"error":"profile_not_configured"})");
        assert(!receive(40));
        assert(runtime->RequestProfileAdmin(profile, Id{1}, commandBytes, &emptyKeyFingerprint, &wrongInitiator) ==
               R"({"error":"admin_identity_changed"})");
        assert(!receive(40));
        auto pending = std::async(std::launch::async, [&] {
            return runtime->RequestProfileAdmin(profile, Id{1}, commandBytes, &emptyKeyFingerprint, &initiator);
        });
        assert(receive(1200));
        uint8_t datagram[MaxAdminDatagram]{};
        const auto count = recv(peer, reinterpret_cast<char*>(datagram), sizeof(datagram), 0);
        const auto state = Native(path->session).Snapshot();
        Bytes plaintext;
        AdminRecord request;
        ReplayWindow replay;
        assert(count > 0 && DecryptData(state->keys.dataC2S, state->keys.prefixC2S, datagram, count, plaintext));
        assert(ReadAdminRecord(state->keys, plaintext, false, state->wireGeneration, replay, request));
        publish(path);
        assert(pending.wait_for(std::chrono::milliseconds(0)) != std::future_status::ready);
        const std::string reply = R"({"client_roles":true})";
        Bytes input;
        assert(EncryptAdminRecord(state->keys, true, state->wireGeneration, 1,
                                  AdminRecord{request.operation, Bytes(reply.begin(), reply.end()), 0, request.sequence}, input));
        assert(DecryptData(state->keys.dataS2C, state->keys.prefixS2C, input.data(), input.size(), plaintext));
        assert(Native(path->session).ReceiveSessionAdmin(*state, plaintext));
        assert(pending.wait_for(std::chrono::milliseconds(250)) == std::future_status::ready && pending.get() == reply);

        for (unsigned index = 2; index <= 4; ++index) {
            path = newTransport();
            publish(path);
            pending = begin(index);
            assert(receive(1200));
            assert(recv(peer, reinterpret_cast<char*>(datagram), sizeof(datagram), 0) > 0);
            if (index == 2) publish({});
            if (index == 3) publish(newTransport());
            if (index == 4) runtime->Stop();
            assert(pending.wait_for(std::chrono::milliseconds(250)) == std::future_status::ready);
            assert(pending.get() == R"({"error":"session_changed"})");
            assert(!receive(500));
        }
        closesocket(peer);
        std::cout << "Windows session administration: same-transport reload, removal, replacement and stop passed\n";
    }
    static void RouteRefresh(Logger& logger, ConfigManager& source) {
        using Access = miga::v2::ProtocolV2SessionTestAccess;
        const auto runtime = Fixture(logger, source);
        auto& session = Native(runtime->config->ById(1)->transport->session);
        auto& other = Native(runtime->config->ById(2)->transport->session);
        const auto refresh = [&](const TunnelRouteCache::Route& route, bool resume) {
            auto updates = runtime->routes;
            updates[1] = route;
            runtime->ApplyRoutes(*runtime->config, std::move(updates));
            assert(Access::TakeResume(session) == resume);
            assert(!Access::TakeResume(other));
        };
        auto route = runtime->routes.at(1);
        ++route.revision;
        route.mtu = 1400;
        refresh(route, false);
        assert(Access::MaximumPayload(session) == 1372);

        ++route.revision;
        route.path.interfaceLuid = 42;
        refresh(route, true);
        ++route.revision;
        route.path.nextHop = htonl(0xc00002fe);
        refresh(route, true);
        ++route.revision;
        route.path.source = htonl(0xc0000202);
        refresh(route, true);

        refresh({{}, 0, ++route.revision, Clock::now()}, false);
        assert(!runtime->routes.at(1).mtu && Access::MaximumPayload(session) == 0);
        assert(runtime->routes.at(1).path == route.path);
        ++route.revision;
        refresh(route, false);
        refresh({{}, 0, ++route.revision, Clock::now()}, false);
        ++route.revision;
        route.path.nextHop = htonl(0xc00002fd);
        refresh(route, true);
    }
    static void Pump(Impl& runtime) {
        for (size_t i = 0; i < 100; ++i) {
            bool progress = false; std::function<void()> action;
            while (runtime.classifierCommands.Pop(action)) {action(); action = {}; progress = true;}
            while (runtime.networkCommands.Pop(action)) {action(); action = {}; progress = true;}
            if (!runtime.readyWaiting.empty()) {runtime.DrainReady(); progress = true;}
            if (!progress) return;
        }
        assert(false);
    }
    static void Check(bool value, const char* message) {
        if (!value) throw std::runtime_error(message);
    }
    template <class Predicate>
    static void WaitFor(Predicate&& predicate, const char* message, int milliseconds = 3000) {
        const auto deadline = Clock::now() + std::chrono::milliseconds(milliseconds);
        while (!predicate()) {
            if (Clock::now() >= deadline) throw std::runtime_error(message);
            Sleep(1);
        }
    }
    static OVERLAPPED* WaitReceive(OVERLAPPED* exclude = nullptr) {
        std::unique_lock lock(receiveMutex);
        const auto ready = [&] {
            for (const auto& item : receiveStates) if (item.first != exclude) return true;
            return false;
        };
        if (!receiveChanged.wait_for(lock, std::chrono::seconds(3), ready))
            throw std::runtime_error("network receive was not issued");
        for (const auto& item : receiveStates) if (item.first != exclude) return item.first;
        throw std::runtime_error("network receive is missing");
    }
    static void CompleteReceive(OVERLAPPED* operation, const std::vector<uint8_t>& bytes,
        const std::vector<WINDIVERT_ADDRESS>& addresses, bool failResult = false,
        DWORD resultError = ERROR_INVALID_HANDLE, DWORD declaredLength = 0,
        UINT addressLengthOverride = 0) {
        std::lock_guard lock(receiveMutex);
        auto found = receiveStates.find(operation);
        if (found == receiveStates.end()) throw std::runtime_error("receive operation is not pending");
        Check(addresses.size() <= 64, "too many receive addresses");
        auto& state = found->second;
        Check(bytes.size() <= state.capacity, "receive batch exceeds the buffer");
        if (!bytes.empty()) std::memcpy(state.bytes, bytes.data(), bytes.size());
        if (!addresses.empty()) std::memcpy(state.addresses, addresses.data(),
            addresses.size() * sizeof(WINDIVERT_ADDRESS));
        *state.addressLength = addressLengthOverride ? addressLengthOverride :
            static_cast<UINT>(addresses.size() * sizeof(WINDIVERT_ADDRESS));
        state.length = declaredLength ? declaredLength : static_cast<DWORD>(bytes.size());
        state.failResult = failResult;
        state.resultError = resultError;
        state.complete = true;
        SetEvent(operation->hEvent);
    }
#include "NetworkRuntimeBenchmark.inl"
    static void Receive(Impl& runtime, Packet packet) {
        packet.bytes = std::make_shared<std::vector<uint8_t>>(*packet.bytes);
        runtime.PacketReceived(packet.bytes->data(), packet.bytes->size(), packet.address);
    }
    static void AlternativeProtocol(Logger& logger, ConfigManager& source) {
        struct TestSession final : ClientSession {
            bool Start(uint32_t) override { return true; }
            void Stop() override {}
            void RequestResume() override {}
            void SetMaximumPayload(size_t) override {}
            uint32_t Overhead() const override { return 28; }
            bool HasAddress(uint32_t) const override { return true; }
            bool AcceptsPort(uint16_t port) const override { return port == 30200; }
            std::string Status() const override { return "ready"; }
            SessionStatus Details() const override { return {"ready", {}, 0, "test", false}; }
            const char* Send(uint8_t* packet, size_t size, uint32_t, DatagramOutput& output, Buffer&, bool&) override {
                output.prepare(output.context);
                return output.builder.Build(packet, size, output.source, output.destination, output.localPort,
                    30200, ++output.packetId, output.mtu, [&](const uint8_t* bytes, size_t length, size_t count, bool last) {
                        return output.submit(output.context, bytes, length, count, last);
                    }) ? nullptr : "test_failed";
            }
            DecodedPacket Decode(const uint8_t* packet, size_t size, uint16_t port, bool adminOnly,
                                 Buffer& decoded, std::string&) override {
                if (!AcceptsPort(port) || adminOnly) return {};
                decoded.assign(packet, packet + size);
                return {decoded.data(), decoded.size()};
            }
        };
        auto runtime = Fixture(logger, source);
        auto& transport = *runtime->config->servers[0].transport;
        const ProtocolProvider alternate{
            "test:", [](const json& version) { return version == "test"; },
            [](const std::string& text, ProfileInfo& profile, std::string*) {
                profile.identity = text.substr(5);
                return !profile.identity.empty();
            },
            [](const ServerConfig&, uint32_t, uintptr_t) -> std::shared_ptr<ClientSession> {
                return std::make_shared<TestSession>();
            }
        };
        const ProtocolProvider* providers[]{&miga::v2::provider, &alternate};
        const ProtocolRegistry registry(providers);
        ProfileInfo profile;
        const auto* provider = registry.Parse("test:fixture", profile);
        assert(provider == &alternate && provider == registry.Find("test"));
        assert(!registry.Find("unknown") && registry.Find("2.1") == &miga::v2::provider);
        assert(!protocols.Find("test") && !registry.Parse("test:", profile));
        const ProtocolProvider* duplicates[]{&alternate, &alternate};
        const ProtocolRegistry ambiguous(duplicates);
        assert(!ambiguous.Find("test") && !ambiguous.Parse("test:fixture", profile));
        transport.session = provider->create(runtime->config->servers[0].rules, transport.destination, INVALID_SOCKET);
        assert(!transport.session->Details().adminReady);
        const auto before = submissions.size();
        auto packet = MakePacket(false);
        runtime->Send(packet, {FlowRoute::Kind::Tunnel, transport.id, 0}, false);
        assert(submissions.size() == before + 1 && submissions.back().size() == 28 + packet.view.length);
        assert(Read16(submissions.back().data() + 22) == 30200);
        auto reply = MakePacket(false, 443, 5000);
        Write32(reply.bytes->data() + 12, 0xcb007101);
        Write32(reply.bytes->data() + 16, 0xc0000201);
        TunnelDatagram wrapper;
        Buffer outer;
        assert(wrapper.Build(reply.bytes->data(), reply.bytes->size(), transport.destination, htonl(0xc0000201),
            30200, transport.localPort, 1, 1500, [&](const uint8_t* bytes, size_t length, size_t, bool) {
                outer.assign(bytes, bytes + length);
                return true;
            }));
        PacketContext inbound{};
        runtime->PacketReceived(outer.data(), outer.size(), inbound);
        assert(submissions.size() == before + 2 && submissions.back().size() == reply.bytes->size());
        assert(Read16(submissions.back().data() + 22) == 5000);
        submissions.clear();
        std::cout << "Alternative protocol round trip passed" << std::endl;
    }
    static void ReplyFilterTests(Logger& logger, ConfigManager& source) {
        Impl::ReplyFilter plan;
        plan.localUdp.insert(45000);
        assert(plan.Add(6, 443) && plan.Add(17, 3478));
        const auto captured = [&](bool tcp, uint16_t from, uint16_t to, uint8_t flags = 16, bool outbound = false) {
            auto packet = MakePacket(tcp, from, to);
            packet.address.Outbound = outbound;
            if (tcp) packet.bytes->at(33) = flags;
            assert(WinDivertHelperCompileFilter(plan.Expression().c_str(), WINDIVERT_LAYER_NETWORK, nullptr, 0, nullptr, nullptr));
            return EvalNetworkFilter(plan.Expression().c_str(), packet.bytes->data(),
                static_cast<UINT>(packet.bytes->size()), &packet.address);
        };
        assert(captured(true, 443, 51001) && !captured(false, 443, 51001));
        assert(!captured(true, 3478, 51001) && captured(false, 3478, 51001));
        assert(captured(false, 53, 51001) && captured(false, 50000, 45000));
        assert(!captured(false, 50000, 51001) && captured(false, 50000, 51001, 0, true));
        for (uint8_t flag : {1, 2, 4}) assert(captured(true, 50000, 51001, flag));
        assert(!captured(true, 50000, 51001) && captured(true, 50000, 51001, 16, true));
        plan.acks.insert({0xc0000201, 0xcb007101, 50000, 51001});
        assert(!captured(true, 50000, 51001, 16, true));
        assert(captured(true, 50001, 51001, 16, true));
        for (uint8_t flag : {1, 2, 4, 18, 24, 48}) assert(captured(true, 50000, 51001, flag, true));
        auto payload = MakePacket(true, 50000, 51001);
        payload.bytes->push_back(1);
        Write16(payload.bytes->data() + 2, 41);
        payload.bytes->at(33) = 16;
        assert(EvalNetworkFilter(plan.Expression().c_str(), payload.bytes->data(), 41, &payload.address));
        for (uint16_t port = 50001; port < 50016; ++port) plan.acks.insert({0xc0000201, 0xcb007101, port, 51001});
        for (uint16_t i = 0; i < 61; ++i) assert(plan.Add(17, 8000 + i));
        assert(captured(false, 8060, 51001) && !captured(false, 8061, 51001));
        assert(!plan.Add(17, 8061) && captured(false, 50000, 51001));

        auto runtime = Fixture(logger, source);
        auto& rt = *runtime;
        rt.api.open = [](const char*, WINDIVERT_LAYER, INT16, UINT64) -> HANDLE {return INVALID_HANDLE_VALUE;};
        rt.api.close = [](HANDLE) -> BOOL {return TRUE;};
        rt.api.shutdown = [](HANDLE, WINDIVERT_SHUTDOWN) -> BOOL {return TRUE;};
        WinDivertPacketIoTestAccess::Readers(rt.packetIo).push_back(reinterpret_cast<HANDLE>(10));
        Configuration split{};
        assert(!rt.UpdateReader(split, 17, 443));
        assert(WinDivertPacketIoTestAccess::Readers(rt.packetIo).size() == 1 && rt.installed.services.empty());
        rt.api.open = [](const char* filter, WINDIVERT_LAYER, INT16, UINT64) -> HANDLE {
            return std::string_view(filter) == DirectIp::Filter ? reinterpret_cast<HANDLE>(11) : INVALID_HANDLE_VALUE;
        };
        assert(rt.UpdateReader(split, 17, 443) && rt.installed.broad);
        assert(rt.AdvanceReader() && !rt.AdvanceReader());
        assert(WinDivertPacketIoTestAccess::Readers(rt.packetIo).front() == reinterpret_cast<HANDLE>(11));
        rt.api.open = [](const char*, WINDIVERT_LAYER, INT16, UINT64) -> HANDLE {return reinterpret_cast<HANDLE>(12);};
        assert(rt.UpdateReader(split) && !rt.installed.broad && rt.AdvanceReader());
        rt.config = std::make_shared<Configuration>(split);
        for (uint32_t port = 1; port <= 20; ++port) rt.ackSamples[{1, 2, port, 443}] = {1, port + 12};
        rt.RankAcks(Clock::now());
        assert(rt.installed.acks.size() == 16 && rt.installed.acks.contains({1, 2, 20, 443}));
        assert(!rt.installed.acks.contains({1, 2, 4, 443}) && rt.AdvanceReader());
        const auto now = Clock::now();
        rt.RankAcks(now + std::chrono::seconds(9));
        assert(rt.ackSamples.size() == 20);
        rt.ackSamples.at({1, 2, 4, 443}).hits = 100;
        rt.RankAcks(now + std::chrono::seconds(10));
        assert(rt.installed.acks.empty() && rt.AdvanceReader());
        rt.ackSamples.at({1, 2, 4, 443}).hits = 100;
        rt.ackSamples.at({1, 2, 20, 443}).hits = 80;
        rt.RankAcks(now + std::chrono::seconds(11));
        assert(rt.installed.acks.contains({1, 2, 4, 443}) && rt.AdvanceReader());
        assert(rt.ResetAck({1, 2, 20, 443}) && !rt.installed.acks.contains({1, 2, 20, 443}));
        assert(rt.AdvanceReader());
        split.fullRoutingServerId = 1;
        assert(rt.UpdateReader(split) && rt.installed.broad && rt.installed.acks.empty());
    }

    static void ReplyEndpointTests(Logger& logger, ConfigManager& source) {
        constexpr uint32_t firstPeer = 0xc6336401, secondPeer = 0xc6336402, tunnelPeer = 0xc6336403;
        auto runtime = Fixture(logger, source);
        auto& rt = *runtime;
        rt.api.close = [](HANDLE) -> BOOL {return TRUE;};
        rt.api.shutdown = [](HANDLE, WINDIVERT_SHUTDOWN) -> BOOL {return TRUE;};
        WinDivertPacketIoTestAccess::Readers(rt.packetIo).push_back(reinterpret_cast<HANDLE>(10));
        Configuration split{};
        const auto validFilter = [](const char* filter) {
            return WinDivertHelperCompileFilter(filter, WINDIVERT_LAYER_NETWORK, nullptr, 0, nullptr, nullptr);
        };
        rt.api.open = [](const char* filter, WINDIVERT_LAYER, INT16, UINT64) -> HANDLE {
            assert(WinDivertHelperCompileFilter(filter, WINDIVERT_LAYER_NETWORK, nullptr, 0, nullptr, nullptr));
            return reinterpret_cast<HANDLE>(11);
        };
        const auto now = Clock::now();
        const auto commit = [&](uint16_t localPort, uint32_t peer, size_t server = 0) {
            auto packet = MakePacket(false, localPort, 3478);
            const auto route = server ? FlowRoute::Kind::Tunnel : FlowRoute::Kind::Direct;
            assert(rt.flows.Commit(packet.view, 200, {{route, server, peer}, {}}, now));
        };
        const auto captured = [&](uint32_t peer, uint16_t port, bool tcp = false, bool outbound = false) {
            auto packet = MakePacket(tcp, port, 51001);
            Write32(packet.bytes->data() + 12, peer);
            packet.address.Outbound = outbound;
            if (tcp) packet.bytes->at(33) = 16;
            const auto expression = rt.installed.Expression();
            assert(validFilter(expression.c_str()));
            return EvalNetworkFilter(expression.c_str(), packet.bytes->data(),
                static_cast<UINT>(packet.bytes->size()), &packet.address);
        };

        // The pending endpoint must be captured even before a reverse mapping exists.
        assert(rt.UpdateReader(split, 17, 3478, firstPeer) && rt.AdvanceReader());
        assert(captured(firstPeer, 3478) && !captured(secondPeer, 3478));
        assert(!captured(firstPeer, 3479) && !captured(firstPeer, 3478, true));
        assert(captured(secondPeer, 53) && captured(secondPeer, 3478, false, true));
        commit(51001, firstPeer);
        commit(51002, tunnelPeer, 1);
        rt.flows.RecheckRoutes();
        assert(rt.UpdateReader(split, 17, 3478, secondPeer) && rt.AdvanceReader());
        assert(captured(firstPeer, 3478) && captured(secondPeer, 3478));
        assert(!captured(tunnelPeer, 3478) && !captured(0xcb007101, 3478));

        // Reject the endpoint expression and accept the legacy port expression.
        rt.api.open = [](const char* filter, WINDIVERT_LAYER, INT16, UINT64) -> HANDLE {
            if (std::string_view(filter).find("ip.SrcAddr ==") != std::string_view::npos) return INVALID_HANDLE_VALUE;
            return reinterpret_cast<HANDLE>(12);
        };
        assert(rt.UpdateReader(split, 17, 3478, tunnelPeer) && rt.AdvanceReader());
        assert(!rt.installed.broad && rt.installed.endpoints.empty() && captured(tunnelPeer, 3478));

        // Many reverse mappings may still fit in a single legacy port rule.
        for (uint16_t i = 0; i < Impl::ReplyFilter::Limit; ++i) commit(52000 + i, firstPeer + 10 + i);
        rt.api.open = [](const char*, WINDIVERT_LAYER, INT16, UINT64) -> HANDLE {
            assert(false); // The existing port filter already covers every reply.
            return INVALID_HANDLE_VALUE;
        };
        assert(rt.UpdateReader(split));
        assert(WinDivertPacketIoTestAccess::Readers(rt.packetIo).size() == 1 && rt.installed.services.size() == 1 && rt.installed.endpoints.empty());
    }

    static void Run() {
        Logger logger; logger.enable(LOGGER_LEVEL_NONE, false); ConfigManager source(&logger);
        ReplyFilterTests(logger, source);
        ReplyEndpointTests(logger, source);
        assert(RoutingRecovery(logger, source));
        AlternativeProtocol(logger, source);
        RouteRefresh(logger, source);
        V2PendingTests(logger, source);
        SummaryPreservesPendingTests(logger, source);
        SnapshotFamilyTests();
        DiagnosticObservationTests();
        FullRoutingDiagnosticTests(logger, source);
        {
            auto diagnostic = Fixture(logger, source);
            diagnostic->config->dnsResolverEnabled = true;
            diagnostic->config->dnsResolverReserveRange = true;
            auto owner = Identity(1203, "miga_diagnostics.exe");
            diagnostic->diagnostics.Configure(owner, 2, true);
            auto probe = MakePacket(false, 5203, 47901);
            probe.bytes->resize(48);
            Write16(probe.bytes->data() + 2, 48);
            Write16(probe.bytes->data() + 24, 28);
            Write32(probe.bytes->data() + 16, 0xc6120001);
            assert(probe.view.Read(probe.bytes->data(), probe.bytes->size()));
            diagnostic->directory.Observe(probe.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{owner, 40, 100}), Clock::now());

            const auto before = submissions.size();
            Receive(*diagnostic, probe);
            Pump(*diagnostic);
            assert(submissions.size() == before + 1);
            const auto& outer = submissions.back();
            assert(Read16(outer.data() + 22) == 20002);
            const auto session = Native(diagnostic->config->ById(2)->transport->session).Snapshot();
            miga::v2::Bytes inner;
            assert(miga::v2::DecryptData(session->keys.dataC2S, session->keys.prefixC2S,
                outer.data() + 28, outer.size() - 28, inner));
            assert(inner.size() == 48 && Read32(inner.data() + 16) == 0xc6120001);
            assert(Read16(inner.data() + 22) == 47901);
            submissions.resize(before);
        }
        {
            auto diagnostic = Fixture(logger, source);
            auto owner = Identity(1202, "other.exe");
            diagnostic->diagnostics.Configure(owner, 2, false);
            auto packet = MakePacket(true, 5201);
            diagnostic->directory.Observe(packet.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{owner, 38, 100}), Clock::now());
            AsyncTunnelSender::Api api; api.send = PendingSend; api.result = SendResult; api.cancel = CancelSend;
            diagnostic->packetIo.tunnel.SetApi(api);
            Receive(*diagnostic, packet); Pump(*diagnostic);
            assert(diagnostic->diagnostics.submitted_ == 1 && diagnostic->diagnostics.completed_ == 0);
            assert(diagnostic->diagnostics.rejected_ == 0 && pendingSends.size() == 1);
            SetEvent(pendingSends.begin()->first->hEvent); diagnostic->packetIo.tunnel.Reap();
            assert(diagnostic->diagnostics.completed_ == 1 && pendingSends.empty());
            Receive(*diagnostic, packet);
            assert(diagnostic->diagnostics.submitted_ == 2 && pendingSends.size() == 1);
            diagnostic->packetIo.tunnel.RequestStop(); diagnostic->packetIo.tunnel.Drain();
            assert(diagnostic->diagnostics.completed_ == 1 && diagnostic->diagnostics.rejected_ == 1);
            assert(diagnostic->packetIo.tunnel.Reset());
            Receive(*diagnostic, packet);
            const auto oldSession = diagnostic->diagnostics.session_;
            diagnostic->diagnostics.Configure(owner, 2, false);
            diagnostic->packetIo.tunnel.RequestStop(); diagnostic->packetIo.tunnel.Drain();
            diagnostic->diagnostics.Submitted(oldSession);
            diagnostic->diagnostics.RejectBeforeSend(oldSession);
            assert(diagnostic->diagnostics.submitted_ == 0 && diagnostic->diagnostics.completed_ == 0);
            assert(diagnostic->diagnostics.rejected_ == 0 && diagnostic->diagnostics.preSendRejected_ == 0);
            diagnostic->diagnostics.RejectBeforeSend(diagnostic->diagnostics.session_);
            assert(diagnostic->diagnostics.preSendRejected_ == 1 && diagnostic->diagnostics.submitted_ == 0);
            Receive(*diagnostic, packet);
            assert(diagnostic->diagnostics.submitted_ == 1 && diagnostic->diagnostics.rejected_ == 1);
            diagnostic->diagnostics.Configure(owner, 2, false);
            auto oversize = MakePacket(false, 5202);
            oversize.bytes->resize(64, 0); Write16(oversize.bytes->data() + 2, 64); Write16(oversize.bytes->data() + 24, 44);
            assert(oversize.view.Read(oversize.bytes->data(), oversize.bytes->size()));
            diagnostic->diagnostics.mss_ = true; diagnostic->diagnostics.probePort_ = 5202;
            diagnostic->routes[2].mtu = 68;
            diagnostic->directory.Observe(oversize.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{owner, 39, 100}), Clock::now());
            Receive(*diagnostic, oversize); Pump(*diagnostic);
            assert(diagnostic->diagnostics.preSendRejected_ == 1 && diagnostic->diagnostics.submitted_ == 0);
            assert(diagnostic->diagnostics.rejected_ == 0);
        }
        {
            auto diagnostic = Fixture(logger, source);
            auto owner = Identity(1201, "miga_diagnostics.exe");
            diagnostic->diagnostics.Configure(owner, 2, true);
            auto probe = MakePacket(false, 5200);
            diagnostic->directory.Observe(probe.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{owner, 37, 100}), Clock::now());
            Receive(*diagnostic, probe);
            Pump(*diagnostic);
            assert(submissions.size() == 1 && Read16(submissions.back().data() + 22) == 20002);
            diagnostic->diagnostics.sequencePort_ = 5200;
            probe.bytes->resize(30); Write16(probe.bytes->data() + 2, 30); Write16(probe.bytes->data() + 24, 10);
            (*probe.bytes)[28] = 0; (*probe.bytes)[29] = 0;
            assert(probe.view.Read(probe.bytes->data(), probe.bytes->size()));
            diagnostic->diagnostics.ObserveProbe(probe.view.tuple, probe.bytes->data(), probe.bytes->size());
            diagnostic->diagnostics.ObserveProbe(probe.view.tuple, probe.bytes->data(), probe.bytes->size());
            auto options = diagnostic->diagnostics.Options(probe.view.tuple, 2, probe.bytes->data(), probe.bytes->size());
            assert(options.sequence == 1);
            diagnostic->diagnostics.Submitted(options.session);
            diagnostic->diagnostics.Sent(options.session, true, options.sequence);
            diagnostic->diagnostics.Submitted(options.session);
            diagnostic->diagnostics.Sent(options.session, true, options.sequence);
            diagnostic->diagnostics.Submitted(options.session + 1);
            diagnostic->diagnostics.Sent(options.session + 1, true, 2);
            diagnostic->diagnostics.Submitted(options.session);
            diagnostic->diagnostics.Sent(options.session, false, 3);
            assert(diagnostic->diagnostics.submitted_ == diagnostic->diagnostics.completed_ + diagnostic->diagnostics.rejected_);
            assert(diagnostic->diagnostics.capturedSequences_.size() == 1);
            assert(diagnostic->diagnostics.completedSequences_.size() == 1);
            (*probe.bytes)[28] = 255; (*probe.bytes)[29] = 255;
            assert(diagnostic->diagnostics.Options(probe.view.tuple, 2, probe.bytes->data(), 30).sequence == 65536);
            (*probe.bytes)[0] = 0x4f;
            assert(!diagnostic->diagnostics.Options(probe.view.tuple, 2, probe.bytes->data(), 30).sequence);
            assert(!diagnostic->diagnostics.Options(probe.view.tuple, 2, probe.bytes->data(), 19).sequence);
            auto different = probe.view.tuple;
            different.remotePort++;
            assert(diagnostic->diagnostics.Options(probe.view.tuple, 2).session);
            assert(!diagnostic->diagnostics.Options(different, 2).session);
            assert(!diagnostic->diagnostics.Options(probe.view.tuple, 1).session);
            FlowRoute isolated;
            assert(!diagnostic->diagnostics.Route(Identity(1201, "replacement.exe"), isolated));
            diagnostic->diagnostics.load.Configure({{"run", "000000000000007b"}, {"step", 1}, {"direction", 0}, {"rate", 10}, {"seconds", 1}});
            probe.bytes->resize(60); (*probe.bytes)[0] = 0x45;
            Write16(probe.bytes->data() + 2, 60); Write16(probe.bytes->data() + 24, 40);
            miga::diagnostics::Probe loadProbe{123, 1, 0, 0};
            miga::diagnostics::WriteProbe(probe.bytes->data() + 28, 32, loadProbe);
            assert(probe.view.Read(probe.bytes->data(), probe.bytes->size()));
            diagnostic->diagnostics.ObserveProbe(probe.view.tuple, probe.bytes->data(), probe.bytes->size());
            const auto loadOptions = diagnostic->diagnostics.Options(probe.view.tuple, 2, probe.bytes->data(), probe.bytes->size());
            assert(loadOptions.probe.run == 123 && loadOptions.probe.step == 1);
            assert(diagnostic->diagnostics.load.Snapshot()["captured"]["unique"] == 1);
            diagnostic->diagnostics.load.Configure({{"run", "000000000000007b"}, {"step", 2}, {"direction", 0}, {"rate", 10}, {"seconds", 1}});
            diagnostic->diagnostics.load.Record(miga::diagnostics::LoadCounters::WireSent, loadOptions.probe);
            assert(diagnostic->diagnostics.load.Snapshot()["wire_sent"]["unique"] == 0);
            diagnostic->diagnostics.Stop();
            assert(!diagnostic->diagnostics.load.enabled);
            assert(!diagnostic->diagnostics.enabled && !diagnostic->diagnostics.TracksPort(probe.view.tuple));
            submissions.clear();
        }
        auto runtime = Fixture(logger, source);
        auto packet = MakePacket(true);
        auto owner = runtime->directory.Observe(packet.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(100, "chrome.exe"), 10, 100}), Clock::now());
        Receive(*runtime, packet); assert(runtime->pendingPackets == 1); Pump(*runtime);
        assert(runtime->pendingPackets == 0 && submissions.size() == 1);
        auto encrypted = submissions.back();
        const auto sentState = Native(runtime->config->servers[0].transport->session).Snapshot();
        miga::v2::Bytes plain;
        assert(miga::v2::DecryptData(sentState->keys.dataC2S, sentState->keys.prefixC2S, encrypted.data() + 28, encrypted.size() - 28, plain));
        assert(plain[9] == 6 && Read32(plain.data() + 24) == 123);
        runtime->directory.Close(packet.view.tuple, 10, 100, 220, Clock::now());
        packet.address.Timestamp = 230;
        Receive(*runtime, packet); assert(submissions.size() == 2 && runtime->pendingPackets == 0);
        auto newSyn = MakePacket(true, 5000, 443, 124); newSyn.address.Timestamp = 240;
        Receive(*runtime, newSyn); Pump(*runtime); assert(runtime->pendingPackets == 1);
        auto ack = MakePacket(true); (*ack.bytes)[33] = 16; ack.address.Timestamp = 250;
        assert(ack.view.Read(ack.bytes->data(), ack.bytes->size()));
        Receive(*runtime, ack); assert(submissions.size() == 3 && runtime->pendingPackets == 1);
        auto separate = MakePacket(true, 5001);
        runtime->directory.Observe(separate.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(200, "unrelated.exe"), 20, 100}), Clock::now());
        Receive(*runtime, separate); Pump(*runtime);
        assert(submissions.back().size() == 40 && Read32(submissions.back().data() + 16) == 0xcb007101);
        runtime->directory.Observe(newSyn.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(200, "unrelated.exe"), 30, 235}), Clock::now());
        runtime->RetryPort(PortKey(newSyn.view.tuple)); Pump(*runtime);
        assert(runtime->pendingPackets == 0 && submissions.back().size() == 40);
        assert(Read32(submissions.back().data() + 24) == 124);
        auto translated = MakePacket(true, 5002);
        auto translatedOwner = runtime->directory.Observe(translated.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(300, "other.exe"), 40, 100}), Clock::now());
        assert(runtime->flows.Commit(translated.view, 200, {{FlowRoute::Kind::Tunnel, 2, 0xcb007150}, translatedOwner}, Clock::now()));
        auto wire = translated.view.tuple; wire.remoteIp = 0xcb007150;
        assert(runtime->flows.Reverse(wire, 2, 210, Clock::now()) == 0xcb007101);
        assert(!runtime->flows.Reverse(wire, 1, 210, Clock::now()));
        runtime->routes[2] = {};
        Receive(*runtime, translated); assert(runtime->routeWaiting.size() == 1);
        runtime->routes[2] = {{htonl(0xc0000201)}, 1500, runtime->windowsRoutes.Revision(), Clock::now()};
        runtime->ResumeRoutes(); assert(runtime->routeWaiting.empty());
        auto reply = MakePacket(true, 443, 5002);
        Write32(reply.bytes->data() + 12, 0xcb007150); Write32(reply.bytes->data() + 16, 0xc0000201);
        (*reply.bytes)[33] = 16;
        const auto replyState = Native(runtime->config->servers[1].transport->session).Snapshot();
        Write32(reply.bytes->data() + 16, 0x0a420001);
        WinDivertHelperCalcChecksums(reply.bytes->data(), static_cast<UINT>(reply.bytes->size()), nullptr, 0);
        miga::v2::Bytes replyPayload;
        assert(miga::v2::EncryptData(replyState->keys.dataS2C, replyState->keys.prefixS2C, reply.bytes->data(), reply.bytes->size(), replyPayload));
        TunnelDatagram wrapper;
        std::vector<uint8_t> outer;
        assert(wrapper.Build(replyPayload.data(), replyPayload.size(), htonl(0xc6336402), htonl(0xc0000201),
            20002, 60002, 1, 1500, [&](const uint8_t* data, size_t length, size_t count, bool) {
                assert(count == 1); outer.assign(data, data + length); return true;
            }));
        PacketContext inbound{}; inbound.Timestamp = 250;
        runtime->PacketReceived(outer.data(), outer.size(), inbound);
        assert(submissions.back().size() == 40 && Read32(submissions.back().data() + 12) == 0xcb007101);
        InternetChecksum checksum; checksum.Add(submissions.back().data(), 20); assert(checksum.Value() == 0);
        auto unknown = MakePacket(false, 5003);
        Receive(*runtime, unknown); Pump(*runtime); assert(runtime->pendingPackets == 1);
        auto& group = runtime->waiting.at(FlowKey::From(unknown.view.tuple));
        group.packets.front().received -= std::chrono::seconds(6);
        runtime->waitingDeadlines.Set(FlowKey::From(unknown.view.tuple), Clock::now());
        runtime->ExpireWaiting(); assert(runtime->pendingPackets == 0 && submissions.back().size() == 29);
        auto ordered = MakePacket(false, 5500);
        runtime->directory.Observe(ordered.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(200, "unrelated.exe"), 50, 100}), Clock::now());
        const auto firstSubmission = submissions.size();
        for (uint8_t i = 0; i < 200; ++i) {(*ordered.bytes)[28] = i; Receive(*runtime, ordered);}
        assert(runtime->pendingPackets == 200); Pump(*runtime);
        assert(submissions.size() == firstSubmission + 200);
        for (size_t i = 0; i < 200; ++i) assert(submissions[firstSubmission + i][28] == i);
        runtime->config->servers[0].rules.domainRules = {"example.com"}; runtime->config->Index();
        auto observedDns = DnsPacket(5555, true, {0xcb007160});
        const auto beforeDns = submissions.size(); Receive(*runtime, observedDns);
        assert(submissions.size() == beforeDns + 1 && submissions.back() == *observedDns.bytes);
        Pump(*runtime);
        assert(runtime->dns.Select(*runtime->config, "unrelated.exe", 0xcb007160, Clock::now())->transport->id == 1);
        DelayedConnect(*runtime);
        V2SessionAddressTests(logger, source);
        DualStackSessionTests(logger, source);
        Ipv6PolicyTests(logger, source);
        UnicodeProcessRules();
        DnsTests();
        DnsReuseTests();
        ReloadTests(logger, source);
        NoActiveServersTests(logger, source);
        LocalDnsTests(logger, source);
        SyntheticDnsNetworkTests(logger, source);
        CorporateVpnTests(logger, source);
        UnknownFakeIpHistoryTests(logger, source);
        StopReaderTests(logger, source);
        FullRoutingTests(logger, source);
        PacketDelayTests();
        BootstrapDnsTests(logger, source);
        BatchErrorTests(logger, source);
        BatchUnusableTests(logger, source);
        LoopTests(logger, source);
        std::cout << "Network runtime routing and DNS tests passed\n";
    }
    static void DelayedConnect(Impl& runtime) {
        auto process = Identity(3476, "unrelated.exe");
        auto syn = MakePacket(true, 57759);
        auto now = Clock::now();
        runtime.directory.Observe({6, 0, 57759, 0, 0}, std::make_shared<const SocketOwner>(
            SocketOwner{process, 145541, 100, false, SocketOrigin::Bind}), now);
        const auto before = submissions.size();
        Receive(runtime, syn);
        Pump(runtime);
        assert(submissions.size() == before + 1 && submissions.back() == *syn.bytes);

        runtime.directory.Observe(syn.view.tuple, std::make_shared<const SocketOwner>(
            SocketOwner{process, 145557, 190, false, SocketOrigin::Connect}), now);
        auto reply = MakePacket(true, 443, 57759, 500);
        reply.address.Outbound = 0;
        reply.address.Timestamp = 210;
        Write32(reply.bytes->data() + 12, syn.view.tuple.remoteIp);
        Write32(reply.bytes->data() + 16, syn.view.tuple.localIp);
        Write32(reply.bytes->data() + 28, 124);
        (*reply.bytes)[33] = 18;
        Receive(runtime, reply);
        assert(submissions.size() == before + 2 && submissions.back() == *reply.bytes);

        auto ack = MakePacket(true, 57759, 443, 124);
        ack.address.Timestamp = 211;
        Write32(ack.bytes->data() + 28, 501);
        (*ack.bytes)[33] = 16;
        Receive(runtime, ack);
        assert(runtime.pendingPackets == 0 && submissions.size() == before + 3 && submissions.back() == *ack.bytes);
    }
    static bool RoutingRecovery(Logger& logger, ConfigManager& source) {
        bool pass = true;
        auto check = [&](bool ok, const char* label, size_t value) {
            std::cout << (ok ? "PASS " : "FAIL ") << label << " " << value << std::endl;
            pass &= ok;
        };
        {
            DnsClassifier dns;
            const auto now = Clock::now();
            auto config = ConfigurationFixture();
            config.servers.front().rules.domainRules = {"example.com", "fxample.com"};
            config.Index();
            const uint32_t ip = 0xcb007101;
            dns.Response(DnsPacket(1, true, {ip}), 0, config, now);
            auto shorter = DnsPacket(2, true, {ip});
            (*shorter.bytes)[41] = 'f';
            Write32(shorter.bytes->data() + shorter.bytes->size() - 10, 1);
            dns.Response(shorter, 0, config, now);
            check(dns.Select(config, {}, ip, now + std::chrono::seconds(6)) != nullptr, "shared DNS before TTL", 6);
            check(!dns.Select(config, {}, ip, now + std::chrono::seconds(60)), "shared DNS after TTL", 60);
            config.servers.front().rules.domainRules = {"fxample.com"};
            ++config.version; config.Index();
            check(!dns.Select(config, {}, ip, now + std::chrono::seconds(6)), "removed domain", 6);
        }
        {
            auto runtime = Fixture(logger, source);
            auto packet = MakePacket(false);
            auto reply = MakePacket(false);
            Write32(reply.bytes->data() + 12, packet.view.tuple.remoteIp);
            Write32(reply.bytes->data() + 16, packet.view.tuple.localIp);
            Write16(reply.bytes->data() + 20, 443);
            Write16(reply.bytes->data() + 22, 5000);
            reply.address.Outbound = 0;
            reply.address.Timestamp = 400;
            for (size_t target : {1, 2}) {
                runtime->directory.Observe(packet.view.tuple, std::make_shared<const SocketOwner>(
                    SocketOwner{Identity(100 + DWORD(target), target == 1 ? "chrome.exe" : "other.exe"), target,
                        target == 1 ? 100 : 250}), Clock::now());
                packet.address.Timestamp = target == 1 ? 200 : 300;
                Receive(*runtime, packet); Pump(*runtime);
                for (size_t from : {1, 2}) {
                    auto before = submissions.size();
                    runtime->Deliver(runtime->config->ById(from), {reply.bytes->data(), reply.bytes->size()}, {}, reply.address, {});
                    check(submissions.size() == before + (from == target), "UDP reply source", from);
                }
            }
        }
        for (bool tcp : {false, true}) {
            for (bool known : {false, true}) {
                auto runtime = Fixture(logger, source);
                auto packet = MakePacket(tcp);
                auto key = FlowKey::From(packet.view.tuple);
                Receive(*runtime, packet);
                Pump(*runtime);
                if (known) runtime->directory.Observe(packet.view.tuple, std::make_shared<const SocketOwner>(
                    SocketOwner{Identity(100, "chrome.exe"), 1, 100}), Clock::now());
                runtime->waiting.at(key).packets.front().received -= std::chrono::seconds(6);
                runtime->waitingDeadlines.Set(key, Clock::now());
                const auto before = submissions.size();
                runtime->ExpireWaiting();
                if (!known) check(submissions.size() == before + 1, "unknown direct at deadline", tcp);
                Pump(*runtime);
                const auto result = runtime->flows.Lookup(packet.view, 200, Clock::now());
                check(result.route.serverId == size_t(known) && submissions.size() == before + 1 &&
                    (submissions.back().size() == packet.view.length) == !known, tcp ? "TCP server" : "UDP server", result.route.serverId);
                if (known && tcp) {
                    // Establish an independent baseline for the DNS mode switch.
                    if (result.route.serverId != 1) {
                        runtime = Fixture(logger, source);
                        runtime->directory.Observe(packet.view.tuple, std::make_shared<const SocketOwner>(
                            SocketOwner{Identity(100, "chrome.exe"), 1, 100}), Clock::now());
                        Receive(*runtime, packet); Pump(*runtime);
                    }
                    check(submissions.back().size() != packet.view.length, "TCP before DNS change", submissions.back().size());
                    Impl::Prepared reload;
                    reload.config = std::make_shared<Configuration>(*runtime->config);
                    reload.config->version++;
                    reload.config->dnsResolverEnabled = true;
                    reload.routes = runtime->routes;
                    reload.completion = std::make_shared<std::promise<bool>>();
                    runtime->prepared.emplace(std::move(reload));
                    runtime->ApplyPrepared();
                    (*packet.bytes)[33] = 16;
                    Receive(*runtime, packet);
                    Pump(*runtime);
                    check(submissions.back().size() != packet.view.length, "TCP after DNS change", submissions.back().size());
                }
            }
        }
        {
            auto runtime = Fixture(logger, source);
            auto packet = MakePacket(false);
            const auto ip = packet.view.tuple.remoteIp;
            runtime->config->servers[0].rules.staticIPRule.ipRanges.emplace_back(ip, ip);
            runtime->config->Index();
            Receive(*runtime, packet); Pump(*runtime);
            auto key = FlowKey::From(packet.view.tuple);
            auto& group = runtime->waiting.at(key);
            group.packets.front().received -= std::chrono::seconds(6);
            runtime->waitingDeadlines.Set(key, Clock::now());
            runtime->ExpireWaiting(); Pump(*runtime);
            auto result = runtime->flows.Lookup(packet.view, 200, Clock::now());
            check(result.route.serverId == 1, "static VPN", result.route.serverId);
        }
        for (int count : {1,127,128,129,256,1024}) {
            auto runtime = Fixture(logger, source);
            auto& transport = *runtime->config->servers[0].transport;
            transport.session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, transport.destination, INVALID_SOCKET);
            auto packet = MakePacket(false);
            FlowRoute route{FlowRoute::Kind::Tunnel, 1};
            for (int i = 1; i <= count; ++i) {
                packet.address.Timestamp = i;
                Write16(packet.bytes->data() + 4, uint16_t(i));
                runtime->Send(packet, route, false);
            }
            runtime->DrainSessions();
            const auto first = runtime->sessionWaiting.front().packet.address.Timestamp;
            check(first == 1, "pending head", first);
            const auto previous = submissions.size();
            runtime->Send(MakePacket(false), {FlowRoute::Kind::Tunnel, 2}, false);
            check(submissions.size() == previous + 1, "second VPS", count);
            auto before = submissions.size();
            miga::v2::ProtocolV2SessionTestAccess::Ready(Native(transport.session), 20001);
            runtime->DrainSessions();
            if (count > 128) {
                Write16(packet.bytes->data() + 4, uint16_t(count + 1));
                runtime->Send(packet, route, false);
                Write16(packet.bytes->data() + 4, uint16_t(count + 2));
                runtime->SendCaptured(packet.bytes->data(), packet.view, packet.address, route, {});
                check(submissions.size() == before + 128, "both send paths respect backlog", submissions.size() - before);
                for (int i = 0; i < 9 && !runtime->sessionWaiting.empty(); ++i) runtime->DrainSessions();
                check(runtime->sessionWaiting.empty() && runtime->sessionWaitingBytes == 0, "queue drained", count);
            }
            check(submissions.size() == before + count + (count > 128 ? 2 : 0), "total delivered", submissions.size() - before);
            const auto state = Native(transport.session).Snapshot();
            bool ordered = true;
            for (size_t i = before; i < submissions.size(); ++i) {
                const auto& outer = submissions[i];
                miga::v2::Bytes inner;
                ordered &= outer.size() > 28 && miga::v2::DecryptData(state->keys.dataC2S, state->keys.prefixC2S,
                    outer.data() + 28, outer.size() - 28, inner) && inner.size() == 29 &&
                    Read16(inner.data() + 4) == i - before + 1;
            }
            check(ordered, "decoded sequence", count);
        }
        {
            auto runtime = Fixture(logger, source);
            auto& transport = *runtime->config->servers[0].transport;
            transport.session = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, transport.destination, INVALID_SOCKET);
            auto packet = MakePacket(false);
            packet.bytes->resize(32768);
            Write16(packet.bytes->data() + 2, 32768);
            Write16(packet.bytes->data() + 24, 32748);
            assert(packet.view.Read(packet.bytes->data(), packet.bytes->size()));
            for (int i = 0; i < 129; ++i) runtime->Send(packet, {FlowRoute::Kind::Tunnel, 1}, false);
            check(runtime->sessionWaitingBytes == 4 * 1024 * 1024 && runtime->sessionWaiting.size() == 128,
                "session byte limit", runtime->sessionWaitingBytes);
            runtime->config->servers.clear();
            runtime->config->Index();
            runtime->DrainSessions();
            check(runtime->sessionWaiting.empty() && runtime->sessionWaitingBytes == 0, "profile removal", 128);
        }
        return pass;
    }
    static void V2PendingTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        auto& server = runtime->config->servers[0];
        miga::v2::Invitation invitation;
        server.transport->session = std::make_shared<miga::v2::V2Transport>(invitation, server.transport->destination, INVALID_SOCKET);
        auto packet = MakePacket(false); const auto before = submissions.size();
        for (size_t i = 0; i < 1025; ++i) runtime->Send(packet, {FlowRoute::Kind::Tunnel, server.transport->id, 0}, false);
        assert(runtime->sessionWaiting.size() == 1024 && runtime->sessionWaitingBytes == 1024 * packet.view.length);
        assert(submissions.size() == before);
        for (auto& pending : runtime->sessionWaiting) pending.packet.received -= std::chrono::seconds(31);
        for (size_t i = 0; i < 8; ++i) runtime->DrainSessions();
        assert(runtime->sessionWaiting.empty() && runtime->sessionWaitingBytes == 0 && submissions.size() == before);
    }
    static void Ipv6PolicyTests(Logger& logger, ConfigManager& source) {
        const auto packet6 = [](uint8_t protocol) {
            auto packet = MakePacket(protocol == 6);
            packet.address.IPv6 = 1;
            auto& data = *packet.bytes;
            data.assign(protocol == 6 ? 60 : 48, 0);
            data[0] = 0x60; data[5] = uint8_t(data.size() - 40); data[6] = protocol; data[7] = 64;
            data[8] = 0x20; data[9] = 1; data[23] = 8; data[24] = 0x26; data[39] = 1;
            Write16(data.data() + 40, 5000); Write16(data.data() + 42, 443);
            if (protocol == 6) { data[52] = 0x50; data[53] = 2; }
            else data[45] = 8;
            assert(packet.view.Read(data.data(), data.size()));
            return packet;
        };
        const auto aaaaReply = [](const Ip6& destination) {
            auto reply = DnsPacket(1234, true, {0});
            auto& data = *reply.bytes;
            const auto questionType = data.size() - 20;
            const auto answer = data.size() - 16;
            data.resize(data.size() + 12);
            Write16(data.data() + questionType, 28);
            Write16(data.data() + answer + 2, 28);
            Write32(data.data() + answer + 6, 0);
            Write16(data.data() + answer + 10, 16);
            std::copy(destination.begin(), destination.end(), data.begin() + answer + 12);
            Write16(data.data() + 2, uint16_t(data.size()));
            Write16(data.data() + 24, uint16_t(data.size() - 20));
            return reply;
        };
        const auto observe = [](Impl& runtime, const Packet& packet, const char* name) {
            runtime.directory.Observe(packet.view.tuple, std::make_shared<const SocketOwner>(
                SocketOwner{Identity(100, name), 1, 100}), Clock::now());
        };
        for (const bool selected : {true, false}) {
            auto runtime = Fixture(logger, source);
            auto packet = packet6(6);
            (*packet.bytes)[53] = 0x10;
            assert(packet.view.Read(packet.bytes->data(), packet.bytes->size()));
            observe(*runtime, packet, selected ? "chrome.exe" : "direct.exe");
            runtime->flows.Seed(packet.view.tuple, 150, Clock::now());
            const auto before = submissions.size();
            Receive(*runtime, packet); Pump(*runtime);
            assert(submissions.size() == before + (selected ? 0 : 1));
            if (!selected) assert(submissions.back() == *packet.bytes);
        }
        {
            auto runtime = Fixture(logger, source);
            auto packet = packet6(17);
            for (auto& server : runtime->config->servers) server.rules.processRules.clear();
            const auto destination = packet.view.tuple.remote6;
            runtime->config->servers[0].rules.staticIPRule.ranges6.emplace_back(destination, destination);
            runtime->config->Index();
            const auto before = submissions.size();
            // The classifier may still have the request when the owner deadline fires.
            Receive(*runtime, packet);
            auto key = FlowKey::From(packet.view.tuple);
            runtime->waiting.at(key).packets.front().received -= std::chrono::seconds(6);
            runtime->waitingDeadlines.Set(key, Clock::now());
            runtime->ExpireWaiting(); Pump(*runtime);
            assert(submissions.size() == before && runtime->pendingPackets == 0);
            assert(runtime->flows.Lookup(packet.view, 200, Clock::now()).route.serverId == 1);

            auto echo = packet6(17);
            (*echo.bytes)[6] = 58; (*echo.bytes)[40] = 128; (*echo.bytes)[41] = 0;
            Receive(*runtime, echo); Pump(*runtime);
            assert(submissions.size() == before);
        }
        {
            auto runtime = Fixture(logger, source);
            for (auto& server : runtime->config->servers) server.rules.processRules.clear();
            runtime->config->servers[0].rules.domainRules = {"example.com"};
            runtime->config->Index();

            auto packet = packet6(17);
            auto selected = aaaaReply(packet.view.tuple.remote6);
            auto unrelated = aaaaReply(packet.view.tuple.remote6);
            (*unrelated.bytes)[41] = 'f';
            size_t queued = 0;
            while (runtime->classifierCommands.TryPush([] {})) ++queued;
            assert(queued);
            const auto before = submissions.size();
            Receive(*runtime, selected);
            assert(submissions.size() == before);
            Receive(*runtime, unrelated);
            assert(submissions.size() == before + 1 && submissions.back() == *unrelated.bytes);
            Pump(*runtime);
            assert(submissions.size() == before + 1);

            Receive(*runtime, selected);
            assert(submissions.size() == before + 1);
            Pump(*runtime);
            assert(submissions.size() == before + 2 && submissions.back() == *selected.bytes);
            Receive(*runtime, packet); Pump(*runtime);
            assert(submissions.size() == before + 2);
            assert(runtime->flows.Lookup(packet.view, 200, Clock::now()).route.serverId == 1);
        }
        for (const uint8_t protocol : {6, 17}) {
            auto runtime = Fixture(logger, source);
            auto packet = packet6(protocol);
            auto key = FlowKey::From(packet.view.tuple);
            const auto before = submissions.size();
            Receive(*runtime, packet); Pump(*runtime);
            assert(runtime->pendingPackets == 1 && submissions.size() == before);
            runtime->waiting.at(key).packets.front().received -= std::chrono::seconds(6);
            for (int deadline = 0; deadline < 2; ++deadline) {
                runtime->waitingDeadlines.Set(key, Clock::now());
                runtime->ExpireWaiting(); Pump(*runtime);
            }
            assert(runtime->pendingPackets == 0 && submissions.size() == before);
        }
        enum class ServerState { Connecting, Ipv4Only, DualStack };
        for (const uint8_t protocol : {6, 17}) for (const bool domain : {false, true}) {
            for (const auto state : {ServerState::Connecting, ServerState::Ipv4Only, ServerState::DualStack}) {
                auto runtime = Fixture(logger, source);
                auto packet = packet6(protocol);
                if (domain) {
                    for (auto& server : runtime->config->servers) server.rules.processRules.clear();
                    runtime->config->servers[0].rules.domainRules = {"example.com"};
                } else observe(*runtime, packet, "chrome.exe");
                runtime->config->Index();
                auto& transport = *runtime->config->ById(1)->transport;
                miga::v2::Invitation invitation;
                transport.session = std::make_shared<miga::v2::V2Transport>(invitation, transport.destination, INVALID_SOCKET);
                auto& session = Native(transport.session);
                const bool supported = state == ServerState::DualStack;
                if (state != ServerState::Connecting)
                    miga::v2::ProtocolV2SessionTestAccess::Ready(session, 20001, supported);

                if (domain) { Receive(*runtime, aaaaReply(packet.view.tuple.remote6)); Pump(*runtime); }
                const auto before = submissions.size();
                Receive(*runtime, packet); Pump(*runtime);
                assert(submissions.size() == before + (supported ? 1 : 0));
                assert(runtime->flows.Lookup(packet.view, 200, Clock::now()).route.serverId == 1);
                if (state == ServerState::Connecting) {
                    assert(runtime->sessionWaiting.size() == 1);
                    miga::v2::ProtocolV2SessionTestAccess::Ready(session, 20001);
                    runtime->DrainSessions();
                    assert(submissions.size() == before);
                }
                if (supported) assert((submissions.back()[0] >> 4) == 4);

                auto ipv4 = MakePacket(protocol == 6, 5001);
                if (domain) Receive(*runtime, DnsPacket(1235, true, {ipv4.view.tuple.remoteIp}));
                observe(*runtime, ipv4, domain ? "direct.exe" : "chrome.exe");
                const auto beforeIpv4 = submissions.size();
                Receive(*runtime, ipv4); Pump(*runtime);
                assert(submissions.size() == beforeIpv4 + 1 && submissions.back() != *ipv4.bytes);
                assert(runtime->flows.Lookup(ipv4.view, 200, Clock::now()).route.serverId == 1);

                auto direct = packet6(protocol);
                (*direct.bytes)[39] = 2;
                Write16(direct.bytes->data() + 40, 5002);
                assert(direct.view.Read(direct.bytes->data(), direct.bytes->size()));
                observe(*runtime, direct, "direct.exe");
                const auto beforeDirect = submissions.size();
                Receive(*runtime, direct); Pump(*runtime);
                assert(submissions.size() == beforeDirect + 1 && submissions.back() == *direct.bytes);
            }
        }
        {
            auto config = ConfigurationFixture();
            auto query4 = DnsPacket(1234, false);
            auto query = packet6(17);
            auto& data = *query.bytes;
            data.resize(40 + query4.bytes->size() - 20);
            std::copy(query4.bytes->begin() + 20, query4.bytes->end(), data.begin() + 40);
            Write16(data.data() + 4, uint16_t(data.size() - 40));
            assert(query.view.Read(data.data(), data.size()));
            const auto resolver = query.view.tuple.remote6;
            config.servers[1].rules.staticIPRule.ranges6.emplace_back(resolver, resolver);
            config.servers[0].rules.domainRules = {"example.com"};
            config.Index();
            DnsClassifier dns;
            PacketBufferPool pool;
            const auto output = dns.Query(query, config, "direct.exe", pool, Clock::now());
            assert(output.size() == 1 && output.front().route.serverId == 2);
            Write16(data.data() + data.size() - 4, 28);
            for (bool fake : {false, true}) {
                config.dnsResolverEnabled = fake;
                ++config.version;
                const auto resolverRoute = dns.Query(query, config, "direct.exe", pool, Clock::now());
                assert(resolverRoute.size() == 1 && resolverRoute.front().route.serverId == 2);
                const auto appRoute = dns.Query(query, config, "chrome.exe", pool, Clock::now());
                assert(appRoute.size() == 1 && appRoute.front().route.serverId == 1);
            }
        }
    }

    static void DualStackSessionTests(Logger& logger, ConfigManager& source) {
        using namespace miga::v2;
        for (const bool supported : {false, true}) for (const auto protocol : {6, 17}) {
            auto runtime = Fixture(logger, source);
            auto& session = Native(runtime->config->ById(1)->transport->session);
            ProtocolV2SessionTestAccess::Ready(session, 20001, supported);
            const auto state = session.Snapshot();
            const auto roundTrip = [&](Packet packet, bool ipv6) {
                runtime->directory.Observe(packet.view.tuple,
                    std::make_shared<const SocketOwner>(SocketOwner{Identity(100, "chrome.exe"), 10, 100}), Clock::now());
                const auto before = submissions.size();
                Receive(*runtime, packet);
                Pump(*runtime);
                if (ipv6 && !supported) { assert(submissions.size() == before); return; }
                assert(submissions.size() == before + 1);
                const auto& wire = submissions.back();
                Bytes plain;
                assert(DecryptData(state->keys.dataC2S, state->keys.prefixC2S, wire.data() + 28, wire.size() - 28, plain));
                assert(plain.size() == packet.bytes->size());
                if (ipv6) {
                    assert(plain[0] == 0x8a && Get32(plain.data() + 20) == 0x0a420002);
                    std::swap_ranges(plain.begin() + 8, plain.begin() + 24, plain.begin() + 24);
                } else {
                    assert(plain[0] == 0x45 && Get32(plain.data() + 12) == 0x0a420001);
                    assert(Get32(plain.data() + 16) == 0xcb007101 && plain[9] == protocol);
                    std::swap_ranges(plain.begin() + 12, plain.begin() + 16, plain.begin() + 16);
                }
                const size_t header = ipv6 ? 40 : 20;
                Write16(plain.data() + header, 443); Write16(plain.data() + header + 2, 5000);
                if (protocol == 6) plain[header + 13] = 0x12;
                if (!ipv6) WinDivertHelperCalcChecksums(plain.data(), static_cast<UINT>(plain.size()), nullptr, 0);
                Bytes response;
                assert(EncryptData(state->keys.dataS2C, state->keys.prefixS2C, plain.data(), plain.size(), response));
                TunnelDatagram wrapper;
                Bytes outer;
                assert(wrapper.Build(response.data(), response.size(), htonl(0xc6336401), htonl(0xc0000201),
                    20001, 60001, 1, 1500, [&](const uint8_t* bytes, size_t length, size_t, bool) {
                        outer.assign(bytes, bytes + length); return true;
                    }));
                PacketContext address{}; address.Timestamp = 250;
                runtime->PacketReceived(outer.data(), outer.size(), address);
                assert(submissions.size() == before + 2);
                const auto& reply = submissions.back();
                assert(reply.size() == packet.bytes->size());
                assert(Read16(reply.data() + header) == 443 && Read16(reply.data() + header + 2) == 5000);
                if (ipv6) {
                    assert(reply[0] == 0x6a);
                    assert(std::equal(packet.bytes->begin() + 8, packet.bytes->begin() + 24, reply.begin() + 24));
                } else {
                    assert(reply[0] == 0x45 && Read32(reply.data() + 16) == 0xc0000201);
                    assert(Read32(reply.data() + 12) == 0xcb007101 && reply[9] == protocol);
                    if (protocol == 17) assert(reply[28] == 42);
                }
                submissions.resize(before);
            };
            auto packet = MakePacket(protocol == 6);
            packet.address.IPv6 = 1;
            auto& data = *packet.bytes;
            data.assign(protocol == 6 ? 60 : 48, 0);
            data[0] = 0x6a; data[5] = uint8_t(data.size() - 40); data[6] = uint8_t(protocol); data[7] = 64;
            data[8] = 0x20; data[9] = 1; data[23] = 8; data[24] = 0x26; data[39] = 1;
            Write16(data.data() + 40, 5000); Write16(data.data() + 42, 443);
            if (protocol == 6) { data[52] = 0x50; data[53] = 2; }
            else data[45] = 8;
            assert(packet.view.Read(data.data(), data.size()));
            roundTrip(std::move(packet), true);
            roundTrip(MakePacket(protocol == 6), false);
        }
    }

    static void V2SessionAddressTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        const auto* server = runtime->config->ById(2);
        assert(server && server->transport->session);
        auto& session = Native(server->transport->session);
        miga::v2::ProtocolV2SessionTestAccess::Ready(session, 20002);
        const auto state = session.Snapshot();
        const auto deliver = [&](uint32_t address) {
            auto reply = MakePacket(true, 443, 5002);
            Write32(reply.bytes->data() + 12, 0xcb007150);
            Write32(reply.bytes->data() + 16, address);
            (*reply.bytes)[33] = 16;
            WinDivertHelperCalcChecksums(reply.bytes->data(), static_cast<UINT>(reply.bytes->size()), nullptr, 0);
            miga::v2::Bytes payload;
            assert(miga::v2::EncryptData(state->keys.dataS2C, state->keys.prefixS2C,
                reply.bytes->data(), reply.bytes->size(), payload));
            TunnelDatagram wrapper;
            std::vector<uint8_t> outer;
            assert(wrapper.Build(payload.data(), payload.size(), htonl(0xc6336402), htonl(0xc0000201),
                20002, 60002, 1, 1500, [&](const uint8_t* data, size_t length, size_t count, bool) {
                    assert(count == 1);
                    outer.assign(data, data + length);
                    return true;
                }));
            PacketContext inbound{}; inbound.Timestamp = 250;
            runtime->PacketReceived(outer.data(), outer.size(), inbound);
        };
        const auto before = submissions.size();
        deliver(0x0a420002);
        assert(submissions.size() == before);
        deliver(0x0a420001);
        assert(submissions.size() == before + 1);
        assert(submissions.back().size() == 40 && Read32(submissions.back().data() + 16) == 0xc0000201);
        submissions.resize(before);
    }
    static void SnapshotFamilyTests() {
        WindowsSnapshot snapshot;
        const auto owner = Identity(100, "chrome.exe");
        const SocketTuple v4{6, 0xc0000201, 5000, 0xcb007101, 443};
        SocketTuple v6{6, 0, 5000, 0, 443, true};
        v6.local6[0] = 0x20;
        v6.remote6[0] = 0x26;
        snapshot.entries.push_back({v4, owner->pid});
        const auto index = snapshot.MakeIndex();
        assert(snapshot.Contains(index, v4, owner) == true);
        assert(snapshot.Contains(index, v6, owner) == false);
        snapshot.ipv6Error = ERROR_INSUFFICIENT_BUFFER;
        assert(snapshot.Contains(index, v4, owner) == true);
        assert(!snapshot.Contains(index, v6, owner).has_value());
    }

    static void DiagnosticObservationTests() {
        DiagnosticSession diagnostics;
        const auto owner = Identity(102, "miga_diagnostics.exe");
        const auto unrelated = Identity(202, "unrelated.exe");
        diagnostics.Configure(owner, 1, true);
        const SocketTuple target{17, 0xc0000202, 53531, 0xc0000201, 47901};
        auto other = target;
        ++other.remotePort;
        diagnostics.registrations_.insert((uint32_t(target.protocol) << 16) | target.localPort);
        const FlowRoute chosen{FlowRoute::Kind::Tunnel, 1, 0};
        const FlowRoute another{FlowRoute::Kind::Tunnel, 2, 0};
        diagnostics.Observe(target, owner, chosen, "previous_step");
        assert(diagnostics.BeginObservation(target)["ok"] == true);
        diagnostics.Observe(target, unrelated, chosen, "unrelated_owner");
        diagnostics.Observe(other, owner, chosen, "unrelated_endpoint");
        diagnostics.ObserveUnowned(other);
        const auto empty = diagnostics.EndObservation();
        assert(empty["ok"] == true && empty["captured"] == 0 && empty["unowned"] == 0 && empty["flows"].empty());

        assert(diagnostics.BeginObservation(target)["ok"] == true);
        diagnostics.ObserveUnowned(target);
        diagnostics.Observe(target, owner, another, "other_server");
        diagnostics.Observe(target, owner, chosen, "selected_server");
        const auto result = diagnostics.EndObservation();
        assert(result["ok"] == true && result["captured"] == 2 && result["unowned"] == 1);
        assert(result["flows"].size() == 1 && result["flows"][0]["server_id"] == 1 &&
            result["flows"][0]["reason"] == "selected_server");
    }
    static void SummaryPreservesPendingTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        auto& server = runtime->config->servers[0];
        server.transport->session = std::make_shared<miga::v2::V2Transport>(
            miga::v2::Invitation{}, server.transport->destination, INVALID_SOCKET);
        auto packet = MakePacket(false);
        const auto before = submissions.size();
        runtime->Send(packet, {FlowRoute::Kind::Tunnel, server.transport->id, 0}, false);
        assert(runtime->sessionWaiting.size() == 1 && runtime->sessionWaitingBytes == packet.view.length);

        miga::v2::Bytes first(28), second(28), complete;
        for (auto* fragment : {&first, &second}) {
            std::copy_n(packet.bytes->begin(), 20, fragment->begin());
            Write16(fragment->data() + 2, static_cast<uint16_t>(fragment->size()));
        }
        Write16(first.data() + 6, 0x2000);
        Write16(second.data() + 6, 1);
        first[20] = 0x56; second[20] = 0x78;
        using Result = miga::v2::Ipv4Reassembler::Result;
        for (auto* assembler : {&runtime->reassembler, &runtime->innerReassembler})
            assert(assembler->Add(first.data(), first.size(), complete) == Result::Waiting);

        runtime->lastSummary = Clock::now() - std::chrono::seconds(5);
        runtime->Summary();
        assert(runtime->sessionWaiting.size() == 1 && runtime->sessionWaitingBytes == packet.view.length);
        for (auto* assembler : {&runtime->reassembler, &runtime->innerReassembler}) {
            assert(assembler->Add(second.data(), second.size(), complete) == Result::Complete);
            assert(complete.size() == 36 && complete[20] == 0x56 && complete[28] == 0x78);
        }

        miga::v2::ProtocolV2SessionTestAccess::Ready(Native(server.transport->session), 20000);
        runtime->DrainSessions();
        assert(runtime->sessionWaiting.empty() && runtime->sessionWaitingBytes == 0);
        assert(submissions.size() == before + 1);
        submissions.resize(before);
    }
    static void ReloadTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        AsyncTunnelSender::Api api; api.send = PendingSend; api.result = SendResult; api.cancel = CancelSend;
        runtime->packetIo.reinject.SetApi(api); runtime->packetIo.tunnel.SetApi(api);
        auto packet = MakePacket(false);
        runtime->Send(packet, {}, false);
        runtime->Send(packet, {FlowRoute::Kind::Tunnel, 1, 0}, false);
        assert(pendingSends.size() == 2);
        Impl::Prepared reload;
        reload.config = std::make_shared<Configuration>(*runtime->config); reload.config->version = 2;
        std::swap(reload.config->servers[0], reload.config->servers[1]); reload.config->Index();
        reload.routes = runtime->routes; reload.completion = std::make_shared<std::promise<bool>>();
        auto future = reload.completion->get_future(); runtime->prepared.emplace(std::move(reload));
        runtime->ApplyPrepared(); assert(runtime->config->version == 1);
        auto pending = pendingSends.begin()->first; SetEvent(pending->hEvent);
        runtime->ApplyPrepared(); assert(runtime->config->version == 1);
        for (const auto& item : pendingSends) SetEvent(item.first->hEvent);
        runtime->ApplyPrepared(); assert(runtime->config->version == 2 && future.get());
        assert(runtime->config->ById(1)->rules.processRules[0] == "chrome.exe");
        runtime->Send(packet, {}, false); assert(pendingSends.size() == 1);
        runtime->packetIo.reinject.RequestStop(); runtime->packetIo.reinject.Drain(); assert(pendingSends.empty());
    }
#include "NetworkRuntimeRouteChangeTests.inl"
#include "SyntheticDnsRouteNotificationTests.inl"
#include "SyntheticDnsEstablishedConflictTests.inl"
#ifdef MIGA_ROUTE_POLICY_FIXTURE
#include "SyntheticDnsVirtualAdapterTests.inl"
#endif
    static void NoActiveServersTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->config->dnsResolverEnabled = true;
        runtime->nextConfiguration = runtime->config->version;
        Impl::Prepared reload;
        reload.config = runtime->Prepare({}, {}, 1400, LOGGER_LEVEL_NONE, "", false, 0, runtime->config, reload.routes);
        assert(reload.config);
        runtime->prepared.emplace(std::move(reload));
        runtime->ApplyPrepared();
        assert(runtime->config->servers.empty() && !runtime->config->dnsResolverEnabled);
        auto owner = Identity(1202, "chrome.exe");
        for (auto packet : {MakePacket(true), MakePacket(false), DnsPacket(1234, false)}) {
            assert(WinDivertHelperCalcChecksums(packet.bytes->data(), static_cast<UINT>(packet.bytes->size()), nullptr, 0));
            runtime->directory.Observe(packet.view.tuple,
                std::make_shared<const SocketOwner>(SocketOwner{owner, 10, 100}), Clock::now());
            const auto before = submissions.size();
            Receive(*runtime, packet);
            Pump(*runtime);
            assert(submissions.size() == before + 1 && submissions.back() == *packet.bytes);
        }
    }
    static void LocalDnsTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        auto query = DnsPacket(1234, false);
        uint32_t resolver = 0xc0a80001;
        Write32(query.bytes->data() + 16, resolver);
        assert(WinDivertHelperCalcChecksums(query.bytes->data(), static_cast<UINT>(query.bytes->size()), nullptr, 0));
        assert(query.view.Read(query.bytes->data(), query.bytes->size()));
        runtime->directory.Observe(query.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(100, "unrelated.exe"), 10, 100}), Clock::now());

        const auto before = submissions.size();
        Receive(*runtime, query);
        Pump(*runtime);
        assert(submissions.size() == before + 1 && submissions.back() == *query.bytes);

        auto rules = std::make_shared<Configuration>(*runtime->config);
        ++rules->version;
        rules->servers[1].rules.domainRules.push_back("example.com");
        // Preserve the two-exit translation fixture with competing IP rules.
        rules->servers[0].rules.staticIPRule.ipRanges = {{0xcb0071fe, 0xcb0071fe}};
        rules->servers[1].rules.staticIPRule.ipRanges = {{0xcb0071fd, 0xcb0071fd}};
        rules->Index();
        runtime->config = rules;
        runtime->published.store(rules);
        Receive(*runtime, query);
        Pump(*runtime);
        assert(submissions.size() == before + 3);

        const auto reply = [&](size_t serverId, const std::vector<uint8_t>& outer, uint32_t answer, bool reload = false) {
            const auto* server = rules->ById(serverId);
            const auto state = Native(server->transport->session).Snapshot();
            assert(Read32(outer.data() + 16) == ntohl(server->transport->destination));
            miga::v2::Bytes inner;
            assert(miga::v2::DecryptData(state->keys.dataC2S, state->keys.prefixC2S,
                outer.data() + 28, outer.size() - 28, inner));
            assert(Read32(inner.data() + 16) == resolver);
            auto response = DnsPacket(Read16(inner.data() + 28), true, {answer});
            Write32(response.bytes->data() + 12, resolver);
            Write32(response.bytes->data() + 16, Read32(inner.data() + 12));
            miga::v2::Bytes encrypted;
            assert(miga::v2::EncryptData(state->keys.dataS2C, state->keys.prefixS2C,
                response.bytes->data(), response.bytes->size(), encrypted));
            TunnelDatagram datagram;
            assert(datagram.Build(encrypted.data(), encrypted.size(), server->transport->destination, htonl(query.view.tuple.localIp),
                state->port, server->transport->localPort, 1, 1500, [&](const uint8_t* data, size_t length, size_t count, bool) {
                    assert(count == 1);
                    auto outerReply = response;
                    outerReply.bytes = std::make_shared<std::vector<uint8_t>>(data, data + length);
                    Receive(*runtime, outerReply);
                    return true;
                }));
            if (reload) {
                std::function<void()> action;
                assert(runtime->classifierCommands.Pop(action));
                action();
                auto updated = std::make_shared<Configuration>(*rules);
                ++updated->version;
                runtime->config = updated;
                runtime->published.store(updated);
            }
            Pump(*runtime);
        };
        reply(1, submissions[before + 2], 0xcb007120);
        assert(submissions.size() == before + 3);
        reply(2, submissions[before + 1], 0xcb007110);
        assert(submissions.size() == before + 4);
        assert(Read32(submissions.back().data() + 12) == resolver &&
            Read32(submissions.back().data() + 16) == query.view.tuple.localIp &&
            Read16(submissions.back().data() + 28) == 1234);
        PacketView answerView;
        DnsMessage answer;
        assert(answerView.Read(submissions.back().data(), submissions.back().size()));
        assert(answer.Read(submissions.back().data(), answerView) && answer.addresses.size() == 1 &&
            answer.addresses.front().first == 0xcb007110);

        runtime->directory.Observe(query.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(101, "chrome.exe"), 11, 201}), Clock::now());
        query.address.Timestamp = 202;
        Receive(*runtime, query);
        Pump(*runtime);
        assert(submissions.size() == before + 5 && Read32(submissions[before + 4].data() + 16) == 0xc6336401);
        runtime->dns.Cleanup(Clock::now() + std::chrono::seconds(31));
        reply(1, submissions[before + 4], 0xcb007141);
        assert(submissions.size() == before + 5);
        assert(!runtime->dns.Select(*rules, "unrelated.exe", 0xcb007141, Clock::now()));

        query = DnsPacket(4567, false);
        query.address.Timestamp = 204;
        resolver = query.view.tuple.remoteIp;
        auto owner = Identity(1204, "miga_diagnostics.exe");
        runtime->diagnostics.Configure(owner, 1, true);
        runtime->diagnostics.registrations_.insert((17u << 16) | 53000u);
        runtime->diagnostics.MarkPort(17, 53000);
        runtime->directory.Observe(query.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{owner, 41, 203}), Clock::now());
        assert(runtime->directory.Find(query.view.tuple, query.address.Timestamp, false, Clock::now())->owner->process == owner);
        Receive(*runtime, query);
        Pump(*runtime);
        assert(submissions.size() == before + 6);
        runtime->diagnostics.Configure(owner, 1, false);
        Receive(*runtime, query);
        Pump(*runtime);
        assert(submissions.size() == before + 8);
        reply(1, submissions[before + 5], 0xcb007142);
        assert(submissions.size() == before + 9 && Read16(submissions.back().data() + 28) == 4567);
        assert(!runtime->dns.Select(*rules, "unrelated.exe", 0xcb007142, Clock::now()));
        reply(2, submissions[before + 6], 0xcb007143);
        assert(submissions.size() == before + 10 && Read16(submissions.back().data() + 28) == 4567);
        assert(runtime->dns.Select(*rules, "unrelated.exe", 0xcb007143, Clock::now()) == rules->ById(2));
        Receive(*runtime, query);
        Pump(*runtime);
        assert(submissions.size() == before + 12);
        reply(2, submissions[before + 10], 0xcb007144, true);
        assert(submissions.size() == before + 12);
    }
    static void BootstrapDnsTests(Logger& logger, ConfigManager& source) {
        assert(Impl::BootstrapHosts("# comment\r\n198.18.0.1 vps.example\r\n::1 vps.example\r\n"
            "192.0.2.34 alias VPS.EXAMPLE # comment\r\n", "vps.example") == 0xc0000222u);
        assert(!Impl::BootstrapHosts("192.0.2.34 other.example # vps.example\n", "vps.example"));
        auto runtime = Fixture(logger, source);
        runtime->config->dnsResolverEnabled = true;
        runtime->config->fullRoutingServerId = 1;
        auto query = DnsPacket(1234, false);
        auto reply = DnsPacket(1234, true, {0xcb007110});
        runtime->bootstrapDnsTuple.store(Impl::BootstrapDnsKey(query.view.tuple));
        const auto before = submissions.size();
        Receive(*runtime, query);
        Receive(*runtime, reply);
        assert(submissions.size() == before + 2);
        assert(submissions[before] == *query.bytes && submissions[before + 1] == *reply.bytes);
        auto unrelated = query;
        unrelated.bytes = std::make_shared<std::vector<uint8_t>>(*query.bytes);
        Write32(unrelated.bytes->data() + 16, 0xcb007102);
        Receive(*runtime, unrelated);
        assert(submissions.size() == before + 2);
        runtime->bootstrapDnsTuple.store(0);
        Receive(*runtime, query);
        assert(submissions.size() == before + 2);

        auto& first = runtime->config->servers[0];
        auto& second = runtime->config->servers[1];
        first.rules.profileId = std::string(32, 'a');
        second.rules.profileId = std::string(32, 'b');
        first.rules.credentialId = std::string(32, 'c');
        second.rules.credentialId = std::string(32, 'd');
        first.rules.serverIP = "vps.example";
        second.rules.serverIP = "second.example";
        first.transport->destination = htonl(0xc0000222);
        second.transport->destination = htonl(0xcb007110);
        miga::v2::ProtocolV2SessionTestAccess::ReadyAdmin(Native(first.transport->session), 20001);
        miga::v2::ProtocolV2SessionTestAccess::ReadyAdmin(Native(second.transport->session), 20002);
        runtime->running.store(true);
        assert(runtime->MatchesOnlinePortsTarget(first.rules.profileId, first.rules.credentialId, first.rules.serverIP));
        assert(!runtime->MatchesOnlinePortsTarget(first.rules.profileId, first.rules.profileId, first.rules.serverIP));
        assert(!runtime->MatchesOnlinePortsTarget(first.rules.profileId, second.rules.credentialId, first.rules.serverIP));
        assert(!runtime->MatchesOnlinePortsTarget(first.rules.profileId, first.rules.credentialId, second.rules.serverIP));
        second.rules.profileId = first.rules.profileId;
        assert(!runtime->MatchesOnlinePortsTarget(first.rules.profileId, first.rules.credentialId, first.rules.serverIP));
        second.rules.profileId = std::string(32, 'b');
        assert(runtime->ControlEntryAddresses("192.0.2.34", {}) == std::vector<uint32_t>{0xc0000222u});
        assert(runtime->ControlEntryAddresses("198.18.1.2", {}).empty());
        assert(runtime->ControlEntryAddresses("VPS.EXAMPLE.", first.rules.profileId) == std::vector<uint32_t>{0xc0000222u});
        assert(runtime->ControlEntryAddresses("second.example", second.rules.profileId) == std::vector<uint32_t>{0xcb007110u});
        assert(runtime->ControlEntryAddresses("second.example", first.rules.profileId).empty());
        assert(runtime->ControlEntryAddresses("vps.example", std::string(32, 'c')).empty());
        first.rules.serverIP = "192.0.2.34";
        assert(runtime->ControlEntryAddresses("192.0.2.34", first.rules.profileId) == std::vector<uint32_t>{0xc0000222u});
        first.transport->destination = htonl(0xc6336401);
        assert(runtime->ControlEntryAddresses("192.0.2.34", first.rules.profileId).empty());
        first.rules.serverIP = "vps.example";
        first.transport->destination = htonl(0xc6120001);
        assert(runtime->ControlEntryAddresses("vps.example", first.rules.profileId).empty());
        runtime->running.store(false);
        assert(!runtime->MatchesOnlinePortsTarget(first.rules.profileId, first.rules.credentialId, first.rules.serverIP));
        assert(runtime->ControlEntryAddresses("192.0.2.34", {}).empty());
        assert(runtime->ControlEntryAddresses("vps.example", first.rules.profileId).empty());
    }
    static void FullRoutingDiagnosticTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->config->fullRoutingServerId = 1;
        auto owner = Identity(1204, "miga_diagnostics.exe");
        runtime->diagnostics.Configure(owner, 2, true);
        auto probe = MakePacket(false, 5204, 47901);
        runtime->diagnostics.registrations_.insert((17u << 16) | 5204u);
        runtime->diagnostics.MarkPort(17, 5204);
        runtime->directory.Observe(probe.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{owner, 41, 100}), Clock::now());
        auto unrelated = MakePacket(false, 5205, 47901);
        runtime->directory.Observe(unrelated.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(1205, "browser.exe"), 42, 100}), Clock::now());
        const auto before = submissions.size();
        Receive(*runtime, probe);
        Receive(*runtime, unrelated);
        assert(submissions.size() == before + 2);
        assert(Read16(submissions[before].data() + 22) == 20002);
        assert(Read16(submissions[before + 1].data() + 22) == 20001);

        auto replyFromSecondary = [&](uint16_t destinationPort) {
            auto reply = MakePacket(false, 47901, destinationPort);
            Write32(reply.bytes->data() + 12, probe.view.tuple.remoteIp);
            Write32(reply.bytes->data() + 16, 0x0a420001);
            const auto state = Native(runtime->config->ById(2)->transport->session).Snapshot();
            miga::v2::Bytes encrypted;
            assert(miga::v2::EncryptData(state->keys.dataS2C, state->keys.prefixS2C, reply.bytes->data(), reply.bytes->size(), encrypted));
            TunnelDatagram wrapper;
            assert(wrapper.Build(encrypted.data(), encrypted.size(), htonl(0xc6336402), htonl(0xc0000201),
                20002, 60002, destinationPort, 1500, [&](const uint8_t* bytes, size_t size, size_t count, bool) {
                    assert(count == 1);
                    std::vector<uint8_t> wire(bytes, bytes + size);
                    PacketContext inbound{}; inbound.Timestamp = 250;
                    runtime->PacketReceived(wire.data(), wire.size(), inbound);
                    return true;
                }));
        };
        replyFromSecondary(5205);
        assert(submissions.size() == before + 2);
        replyFromSecondary(5204);
        assert(submissions.size() == before + 3 && Read16(submissions.back().data() + 22) == 5204);
        runtime->diagnostics.Clear();
        replyFromSecondary(5204);
        assert(submissions.size() == before + 3 && runtime->config->fullRoutingServerId == 1);
        submissions.resize(before);
    }

    static void TcpQueueTest(Logger& logger, ConfigManager& source, bool inFlight, bool timeout) {
        auto runtime = Fixture(logger, source);
        auto syn = MakePacket(true);
        if (timeout) {
            Receive(*runtime, syn);
            Pump(*runtime);
            auto& pending = runtime->waiting.at(FlowKey::From(syn.view.tuple)).packets.front();
            Check(pending.stages.stage == PacketStages::Owner, "owner wait starts after a missing socket");
            pending.captured -= std::chrono::milliseconds(120);
            pending.stages.since -= std::chrono::milliseconds(120);
        }
        runtime->directory.Observe(syn.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(100, "chrome.exe"), 10, 100}), Clock::now());
        if (timeout) runtime->RetryPort(PortKey(syn.view.tuple));
        else Receive(*runtime, syn);
        Pump(*runtime);
        if (timeout) Check(runtime->outboundDelay.waitedOver100 == 1 &&
            runtime->outboundDelay.waitedPeak.us[PacketStages::Owner] >= 120'000, "owner delay survives reclassification");
        const auto before = submissions.size();
        runtime->directory.Observe(syn.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(200, "unrelated.exe"), 30, 235}), Clock::now());
        auto ack = MakePacket(true);
        (*ack.bytes)[33] = 16;
        ack.address.Timestamp = 250;
        Receive(*runtime, ack);
        if (!inFlight) Pump(*runtime);
        Check(runtime->pendingPackets == 1 && submissions.size() == before, "ambiguous ACK must wait");
        if (timeout) {
            const auto key = FlowKey::From(syn.view.tuple);
            runtime->waiting.at(key).packets.front().received -= std::chrono::seconds(6);
            runtime->waitingDeadlines.Set(key, Clock::now());
            runtime->ExpireWaiting();
            Check(runtime->pendingPackets == 0 && submissions.size() == before &&
                runtime->dropSamples.contains("tcp_generation_unresolved detail=new_owner_without_syn"),
                "missing SYN must expire with the owner mismatch reason");
            runtime->lastSummary = Clock::now() - std::chrono::seconds(6);
            runtime->Summary();
            return;
        }
        auto next = MakePacket(true, 5000, 443, 124);
        next.address.Timestamp = 260;
        Receive(*runtime, next);
        Pump(*runtime);
        Check(runtime->dropSamples.contains("older_flow_generation detail=superseded_by_syn") &&
            runtime->pendingBytes == 0 && runtime->waiting.empty(), "only the stale ACK is discarded");
        Check(runtime->pendingPackets == 0 && submissions.size() == before + 1 &&
            submissions.back().size() == 40 && Read32(submissions.back().data() + 24) == 124,
            "new SYN blocked behind ambiguous ACK");
    }
    static void PacketDelayTests() {
        Logger logger;
        logger.enable(LOGGER_LEVEL_WARNING, false);
        ConfigManager source(&logger);
        const auto original = submissions.size();
        TcpQueueTest(logger, source, false, true);
        TcpQueueTest(logger, source, false, false);
        TcpQueueTest(logger, source, true, false);
        auto runtime = Fixture(logger, source);
        runtime->config->fullRoutingServerId = 1;
        const auto packet = MakePacket(false);
        const auto send = [&](Clock::time_point observed) {
            auto copy = *packet.bytes;
            runtime->PacketReceived(copy.data(), copy.size(), packet.address, observed);
        };

        for (auto level : {LOGGER_LEVEL_NONE, LOGGER_LEVEL_ERROR}) {
            logger.setLevel(level);
            send(Clock::now() - std::chrono::milliseconds(150));
            runtime->Drop("test");
            Check(!runtime->outboundDelay.samples && runtime->dropSamples.empty() && !runtime->dropped.load(),
                "silent levels skip delay and drop samples");
        }
        logger.setLevel(LOGGER_LEVEL_WARNING);
        const auto before = submissions.size();
        send(Clock::now());
        Check(runtime->outboundDelay.samples == 1 && submissions.size() == before + 1,
            "an isolated packet is submitted and measured without a second packet");
        const auto firstOver50 = runtime->outboundDelay.over50;

        runtime->packetIo.tunnel.BeginBatch();
        const auto captured = Clock::now();
        constexpr size_t burst = 16;
        for (size_t i = 0; i < burst; ++i) send(captured);
        Check(runtime->outboundDelay.samples == 1, "packets queued in the sender do not count as submitted");
        std::this_thread::sleep_until(captured + std::chrono::milliseconds(65));
        Check(runtime->packetIo.tunnel.EndBatch(), "release the delayed burst");
        Check(runtime->outboundDelay.samples == burst + 1 &&
            runtime->outboundDelay.over50 == firstOver50 + burst && runtime->outboundDelay.maxMicros >= 65'000 &&
            runtime->outboundDelay.knownPeak.us[PacketStages::Sender] >= 50'000,
            "the outbound delay includes the send queue for each packet of the burst");

        // A delayed sender burst can outlast the interface sample under load.
        // Attribute the peak only among packets measured in this scenario.
        runtime->outboundDelay = {};
        const auto routes = runtime->routes;
        runtime->routes.clear();
        send(Clock::now() - std::chrono::milliseconds(80));
        Check(runtime->routeWaiting.size() == 1 && runtime->outboundDelay.samples == 0,
            "waiting for the selected interface does not submit the packet");
        runtime->routeWaiting.front().packet.stages.since -= std::chrono::milliseconds(30);
        runtime->routes = routes;
        runtime->ResumeRoutes();
        Check(runtime->outboundDelay.knownPeak.us[PacketStages::Interface] >= 30'000, "interface delay attributed to peak");
        Check(runtime->outboundDelay.samples == 1 && runtime->outboundDelay.over50 == 1,
            "the timestamp survives the interface queue");

        auto reply = MakePacket(false, 443, 5000);
        Write32(reply.bytes->data() + 12, 0xcb007101);
        Write32(reply.bytes->data() + 16, 0x0a420001);
        WinDivertHelperCalcChecksums(reply.bytes->data(), static_cast<UINT>(reply.bytes->size()), nullptr, 0);
        const auto state = Native(runtime->config->servers[0].transport->session).Snapshot();
        miga::v2::Bytes payload, outer;
        Check(miga::v2::EncryptData(state->keys.dataS2C, state->keys.prefixS2C, reply.bytes->data(),
            reply.bytes->size(), payload), "encode tunnel response");
        TunnelDatagram wrapper;
        Check(wrapper.Build(payload.data(), payload.size(), htonl(0xc6336401), htonl(0xc0000201),
            20001, 60001, 1, 1500, [&](const uint8_t* data, size_t length, size_t count, bool) {
                Check(count == 1, "one response datagram");
                outer.assign(data, data + length);
                return true;
            }), "build response datagram");
        const auto singleResponse = outer;
        runtime->packetIo.reinject.BeginBatch();
        runtime->PacketReceived(outer.data(), outer.size(), {}, Clock::now() - std::chrono::milliseconds(70));
        Check(runtime->inboundDelay.samples == 0, "inbound sample waits for reinjection");
        Check(runtime->packetIo.reinject.EndBatch(), "submit the response to WinDivert");
        Check(runtime->inboundDelay.samples == 1 && runtime->inboundDelay.over50 == 1 &&
            runtime->inboundDelay.maxMicros >= 70'000, "inbound delay uses original capture time");

        reply.bytes->resize(300, 0);
        Write16(reply.bytes->data() + 2, static_cast<uint16_t>(reply.bytes->size()));
        Write16(reply.bytes->data() + 24, static_cast<uint16_t>(reply.bytes->size() - 20));
        WinDivertHelperCalcChecksums(reply.bytes->data(), static_cast<UINT>(reply.bytes->size()), nullptr, 0);
        Check(miga::v2::EncryptData(state->keys.dataS2C, state->keys.prefixS2C, reply.bytes->data(),
            reply.bytes->size(), payload), "encode a response before fragmentation");
        outer.clear();
        Check(wrapper.Build(payload.data(), payload.size(), htonl(0xc6336401), htonl(0xc0000201),
            20001, 60001, 2, 100, [&](const uint8_t* data, size_t length, size_t, bool) {
                outer.insert(outer.end(), data, data + length);
                return true;
            }), "fragment the response datagram");
        const auto firstFragmentAt = Clock::now() - std::chrono::milliseconds(90);
        for (size_t offset = 0; offset < outer.size();) {
            const auto size = Ipv4BatchPacketLength(outer.data(), outer.size(), offset);
            Check(size != 0, "a complete outer fragment is available");
            runtime->PacketReceived(outer.data() + offset, size, {}, offset ? Clock::now() : firstFragmentAt);
            offset += size;
        }
        Check(runtime->inboundDelay.samples == 2 && runtime->inboundDelay.over50 == 2 &&
            runtime->inboundDelay.maxMicros >= 90'000, "reassembly retains the arrival time of the first fragment");

        runtime->packetIo.reinject.BeginBatch();
        const auto inboundCaptured = Clock::now();
        for (size_t i = 0; i < burst; ++i) {
            auto copy = singleResponse;
            runtime->PacketReceived(copy.data(), copy.size(), {}, inboundCaptured);
        }
        Check(runtime->inboundDelay.samples == 2, "the inbound burst waits in the reinjection queue");
        std::this_thread::sleep_until(inboundCaptured + std::chrono::milliseconds(65));
        Check(runtime->packetIo.reinject.EndBatch() && runtime->inboundDelay.samples == burst + 2 &&
            runtime->inboundDelay.over50 == burst + 2, "each inbound burst packet exceeds the threshold after queuing");

        Impl::PacketDelays limits;
        const auto end = Clock::now();
        const AsyncTunnelSender::Timing timing[]{{end - std::chrono::milliseconds(50), false},
            {end - std::chrono::milliseconds(50) - std::chrono::microseconds(1), false},
            {end - std::chrono::milliseconds(150), true}};
        limits.Record(timing, end);
        Check(limits.samples == 2 && limits.over50 == 1 && limits.waited == 1 && limits.waitedOver100 == 1,
            "the 50 ms boundary is strict and classification waits are separate");
        runtime->lastSummary = Clock::now() - std::chrono::seconds(6);
        runtime->Summary();
        submissions.resize(original);
        std::cout << "Windows packet latency: single submission, delayed burst, route queue, reinjection and strict thresholds passed\n";
    }

    static void FullRoutingTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        auto packet = MakePacket(true);
        runtime->directory.Observe(packet.view.tuple,
            std::make_shared<const SocketOwner>(SocketOwner{Identity(100, "chrome.exe"), 10, 100}), Clock::now());
        Receive(*runtime, packet); Pump(*runtime);

        auto apply = [&](size_t serverId) {
            Impl::Prepared next;
            next.config = std::make_shared<Configuration>(*runtime->config);
            ++next.config->version;
            next.config->fullRoutingServerId = serverId;
            next.routes = runtime->routes;
            runtime->prepared.emplace(std::move(next));
            runtime->ApplyPrepared();
        };
        auto checkTunnel = [&](Packet testPacket, uint16_t port) {
            const auto before = submissions.size();
            Receive(*runtime, testPacket);
            assert(submissions.size() == before + 1 && runtime->pendingPackets == 0);
            assert(Read32(submissions.back().data() + 16) == 0xc6336402);
            assert(Read16(submissions.back().data() + 22) == port);
            const auto state = Native(runtime->config->ById(2)->transport->session).Snapshot();
            miga::v2::Bytes data;
            const auto& outer = submissions.back();
            assert(miga::v2::DecryptData(state->keys.dataC2S, state->keys.prefixC2S, outer.data() + 28, outer.size() - 28, data));
            assert(data[9] == testPacket.view.tuple.protocol && Read32(data.data() + 16) == testPacket.view.tuple.remoteIp);
            if (testPacket.view.tuple.remotePort == 53)
                assert(Read16(data.data() + 28) == Read16(testPacket.bytes->data() + 28));
        };
        apply(2);
        checkTunnel(packet, 20002);
        checkTunnel(MakePacket(false, 5201), 20002);
        auto stun = MakePacket(false, 5201, 3478);
        checkTunnel(stun, 20002);
        runtime->diagnostics.directProbeOwner_ = Identity(1201, "miga_diagnostics.exe");
        runtime->diagnostics.directProbeTuple_ = stun.view.tuple;
        runtime->diagnostics.directProbePort_.store(5201);
        const auto directBefore = submissions.size();
        Receive(*runtime, stun);
        assert(submissions.size() == directBefore + 1 && submissions.back() == *stun.bytes);
        auto stunReply = MakePacket(false, 3478, 5201);
        Write32(stunReply.bytes->data() + 12, stun.view.tuple.remoteIp);
        Write32(stunReply.bytes->data() + 16, stun.view.tuple.localIp);
        stunReply.address.Outbound = 0;
        Receive(*runtime, stunReply);
        assert(submissions.size() == directBefore + 2 && submissions.back() == *stunReply.bytes);
        checkTunnel(MakePacket(false, 5201, 3479), 20002);
        checkTunnel(MakePacket(false, 5202, 3478), 20002);
        apply(0);
        Receive(*runtime, stun);
        assert(submissions.back() == *stun.bytes);
        apply(2);
        runtime->diagnostics.Clear();
        checkTunnel(stun, 20002);

        auto entry = MakePacket(false, 5203, 21000);
        auto scheduled = MakePacket(false, 5203, 21001);
        auto challenge = MakePacket(false, 5203, 21002);
        const auto replyTo = [&](uint16_t port, uint16_t local) {
            auto reply = MakePacket(false, port, local);
            Write32(reply.bytes->data() + 12, entry.view.tuple.remoteIp);
            Write32(reply.bytes->data() + 16, entry.view.tuple.localIp);
            reply.address.Outbound = 0;
            return reply;
        };
        checkTunnel(entry, 20002);
        const auto assertInboundDropped = [&](Packet reply) {
            const auto before = submissions.size();
            Receive(*runtime, reply);
            assert(submissions.size() == before);
        };
        assertInboundDropped(replyTo(21000, 5203));
        runtime->diagnostics.directProbeOwner_ = Identity(1202, "MIGA.exe");
        runtime->diagnostics.directProbeTuple_ = entry.view.tuple;
        runtime->diagnostics.directProbeRemotePorts_ = {21000, 21001, 21002};
        runtime->diagnostics.directProbeExpires_ = Clock::now() + std::chrono::seconds(8);
        runtime->diagnostics.directProbePort_.store(5203);
        for (auto packet : {entry, scheduled, challenge}) {
            const auto before = submissions.size();
            Receive(*runtime, packet);
            assert(submissions.size() == before + 1 && submissions.back() == *packet.bytes);
            auto reply = replyTo(packet.view.tuple.remotePort, 5203);
            Receive(*runtime, reply);
            assert(submissions.size() == before + 2 && submissions.back() == *reply.bytes);
        }
        checkTunnel(MakePacket(false, 5203, 21003), 20002);
        checkTunnel(MakePacket(false, 5204, 21000), 20002);
        auto otherHost = MakePacket(false, 5203, 21000);
        Write32(otherHost.bytes->data() + 16, entry.view.tuple.remoteIp ^ 1u);
        assert(otherHost.view.Read(otherHost.bytes->data(), otherHost.bytes->size()));
        checkTunnel(otherHost, 20002);
        assertInboundDropped(replyTo(21003, 5203));
        assertInboundDropped(replyTo(21000, 5204));
        runtime->diagnostics.directProbeExpires_ = Clock::now();
        checkTunnel(entry, 20002);
        assertInboundDropped(replyTo(21000, 5203));
        runtime->diagnostics.directProbeExpires_ = Clock::now() + std::chrono::seconds(8);
        runtime->diagnostics.ClearDirectProbe();
        checkTunnel(entry, 20002);
        assertInboundDropped(replyTo(21000, 5203));

        WSADATA winsock{};
        assert(WSAStartup(MAKEWORD(2, 2), &winsock) == 0);
        const SOCKET udp = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        assert(udp != INVALID_SOCKET);
        sockaddr_in endpoint{};
        endpoint.sin_family = AF_INET;
        endpoint.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        endpoint.sin_port = htons(3478);
        assert(connect(udp, reinterpret_cast<const sockaddr*>(&endpoint), sizeof(endpoint)) == 0);
        sockaddr_in bound{};
        int size = sizeof(bound);
        assert(getsockname(udp, reinterpret_cast<sockaddr*>(&bound), &size) == 0);
        const SocketTuple boundTuple{17, ntohl(bound.sin_addr.s_addr), ntohs(bound.sin_port), INADDR_LOOPBACK, 3478};
        WindowsSnapshot sockets;
        assert(sockets.Read(true, AF_INET) == NO_ERROR);
        assert(std::none_of(sockets.entries.begin(), sockets.entries.end(), [](const auto& entry) { return entry.tuple.ipv6; }));
        assert(std::any_of(sockets.entries.begin(), sockets.entries.end(), [&](const auto& entry) {
            return entry.pid == GetCurrentProcessId() && Matches(entry.tuple, boundTuple);
        }));
        const DiagnosticSession::Json registration{{"local_ip", boundTuple.localIp}, {"local_port", boundTuple.localPort},
            {"remote_ip", boundTuple.remoteIp}};
        assert(!runtime->diagnostics.RegisterDirectProbe(0, registration));
        assert(runtime->diagnostics.RegisterDirectProbe(GetCurrentProcessId(), registration));
        assert(runtime->diagnostics.DirectProbeMatches(boundTuple));
        runtime->diagnostics.ClearDirectProbe();
        assert(!runtime->diagnostics.DirectProbeMatches(boundTuple));
        auto entryRegistration = registration;
        entryRegistration["remote_ports"] = {3478, 21000};
        assert(!runtime->diagnostics.RegisterDirectProbe(GetCurrentProcessId(), entryRegistration, true));
        closesocket(udp);
        WSACleanup();

        checkTunnel(DnsPacket(1234, false), 20002);
        auto localDns = DnsPacket(1234, false);
        Write32(localDns.bytes->data() + 16, 0xc0a80001);
        assert(localDns.view.Read(localDns.bytes->data(), localDns.bytes->size()));
        checkTunnel(localDns, 20002);
        auto invalidDns = MakePacket(false, 53000, 53);
        Write32(invalidDns.bytes->data() + 16, 0xc0a80001);
        Receive(*runtime, invalidDns);
        assert(submissions.back() == *invalidDns.bytes);
        auto localTcp = MakePacket(true);
        Write32(localTcp.bytes->data() + 16, 0xc0a80001);
        Receive(*runtime, localTcp);
        assert(submissions.back() == *localTcp.bytes);
        auto candidate = std::make_shared<miga::v2::V2Transport>(miga::v2::Invitation{}, htonl(0xcb007101), INVALID_SOCKET);
        miga::v2::ProtocolV2SessionTestAccess::SetControl(candidate->native, 54000, 24000);
        auto candidates = std::make_shared<std::vector<std::weak_ptr<ClientSession>>>();
        candidates->push_back(candidate);
        runtime->preparingSessions.store(candidates);
        auto control = MakePacket(false, 54000, 24000);
        Receive(*runtime, control);
        assert(submissions.back() == *control.bytes);
        checkTunnel(MakePacket(false, 54000, 24001), 20002);

        auto directReply = DnsPacket(1234, true);
        const auto before = submissions.size();
        Receive(*runtime, directReply);
        assert(submissions.size() == before);

        const auto state = Native(runtime->config->ById(2)->transport->session).Snapshot();
        Write32(directReply.bytes->data() + 12, localDns.view.tuple.remoteIp);
        Write32(directReply.bytes->data() + 16, 0x0a420001);
        miga::v2::Bytes encrypted;
        assert(miga::v2::EncryptData(state->keys.dataS2C, state->keys.prefixS2C,
            directReply.bytes->data(), directReply.bytes->size(), encrypted));
        TunnelDatagram wrapper;
        assert(wrapper.Build(encrypted.data(), encrypted.size(), htonl(0xc6336402), htonl(0xc0000201),
            20002, 60002, 1, 1500, [&](const uint8_t* data, size_t length, size_t count, bool) {
                assert(count == 1);
                std::vector<uint8_t> outer(data, data + length);
                runtime->PacketReceived(outer.data(), outer.size(), directReply.address);
                return true;
            }));
        assert(submissions.size() == before + 1);
        assert(Read32(submissions.back().data() + 12) == localDns.view.tuple.remoteIp &&
            Read32(submissions.back().data() + 16) == 0xc0000201 &&
            Read16(submissions.back().data() + 28) == 1234);

        runtime->routes[2] = {};
        Receive(*runtime, packet);
        assert(runtime->routeWaiting.size() == 1 && submissions.size() == before + 1);
        apply(0);
        assert(runtime->routeWaiting.empty());
        Receive(*runtime, packet); Pump(*runtime);
        assert(submissions.size() == before + 2 && Read32(submissions.back().data() + 16) == 0xc6336401);
    }
    static void CorporateVpnTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->config->dnsResolverEnabled = true;
        runtime->config->dnsResolverReserveRange = true;
        runtime->config->dnsResolverReservedThrough = 0xc613ffff;
        runtime->config->fullRoutingServerId = 2;
        auto& windows = runtime->windowsRoutes;
        auto& resolver = runtime->syntheticDns;
        resolver.SetNetworkRevision(windows);
        const auto issued = SyntheticDnsResolverTestAccess::Allocate(resolver, "original.example");
        assert(issued && resolver.Issued(*issued) && !resolver.Issued(0xc6120002u));
        resolver.Stop();
        assert(resolver.Issued(*issued));
        resolver.SetNetworkRevision(windows);
        TunnelRouteCacheTestAccess::SetFakeIpRoutes(windows, {{0xc6120000, 0xc613ffff}});
        assert(!SyntheticDnsResolverTestAccess::Allocate(resolver, "new.example"));
        const auto before = submissions.size();
        const auto synAck = [](const Packet& request) {
            auto reply = request;
            reply.bytes = std::make_shared<std::vector<uint8_t>>(*request.bytes);
            auto* bytes = reply.bytes->data();
            Write32(bytes + 12, request.view.tuple.remoteIp);
            Write32(bytes + 16, request.view.tuple.localIp);
            Write16(bytes + 20, request.view.tuple.remotePort);
            Write16(bytes + 22, request.view.tuple.localPort);
            bytes[33] = 0x12;
            reply.address.Outbound = 0;
            assert(reply.view.Read(bytes, reply.bytes->size()));
            return reply;
        };
        auto rdp = MakePacket(true, 53500, 3389);
        Write32(rdp.bytes->data() + 16, *issued);
        assert(rdp.view.Read(rdp.bytes->data(), rdp.bytes->size()));
        rdp.address.Outbound = 1;
        Receive(*runtime, rdp);
        Pump(*runtime);
        Receive(*runtime, synAck(rdp));
        assert(submissions.size() == before);

        Write32(rdp.bytes->data() + 16, 0xc6120002);
        assert(rdp.view.Read(rdp.bytes->data(), rdp.bytes->size()));
        Receive(*runtime, rdp);
        assert(submissions.size() == before + 1 && submissions.back() == *rdp.bytes && lastSubmissionOutbound);
        const auto rdpReply = synAck(rdp);
        Receive(*runtime, rdpReply);
        assert(submissions.size() == before + 2 && submissions.back() == *rdpReply.bytes && !lastSubmissionOutbound);
        TunnelRouteCacheTestAccess::SetFakeIpRoutes(windows);
        Receive(*runtime, rdpReply);
        assert(submissions.size() == before + 2);
        assert(SyntheticDnsResolverTestAccess::Allocate(resolver, "original.example") == issued);

        auto dns = DnsPacket(654, false);
        dns.address.Network.IfIdx = 17;
        TunnelRouteCacheTestAccess::SetDnsPolicy(windows, false, {L"example.com"});
        Receive(*runtime, dns);
        Pump(*runtime);
        assert(submissions.size() == before + 3 && submissions.back() == *dns.bytes && lastSubmissionOutbound);
        TunnelRouteCacheTestAccess::SetDnsPolicy(windows, true);
        Receive(*runtime, dns);
        assert(submissions.size() == before + 4 && submissions.back() == *dns.bytes && lastSubmissionOutbound);
        TunnelRouteCacheTestAccess::SetDnsPolicy(windows, false, {}, {17});
        Receive(*runtime, dns);
        assert(submissions.size() == before + 5 && submissions.back() == *dns.bytes && lastSubmissionOutbound);
        auto dnsTcp = MakePacket(true, 53501, 53);
        dnsTcp.address.Network.IfIdx = 17;
        Receive(*runtime, dnsTcp);
        assert(submissions.size() == before + 6 && submissions.back() == *dnsTcp.bytes && lastSubmissionOutbound);
        const TunnelRouteCache::DnsEndpoint systemServer{17, dnsTcp.view.tuple.remoteIp};
        TunnelRouteCacheTestAccess::SetDnsPolicy(windows, false, {L"example.com"}, {}, {systemServer});
        Receive(*runtime, dnsTcp);
        assert(submissions.size() == before + 7 && submissions.back() == *dnsTcp.bytes && lastSubmissionOutbound);
        const auto dnsTcpReply = synAck(dnsTcp);
        Receive(*runtime, dnsTcpReply);
        assert(submissions.size() == before + 8 && submissions.back() == *dnsTcpReply.bytes && !lastSubmissionOutbound);
        TunnelRouteCacheTestAccess::SetDnsPolicy(windows, false, {}, {}, {systemServer});
        Receive(*runtime, dnsTcp);
        assert(submissions.size() == before + 9 && submissions.back() != *dnsTcp.bytes);
        TunnelRouteCacheTestAccess::SetDnsPolicy(windows, false, {L"example.com"}, {}, {{23, systemServer.ipv4}});
        Receive(*runtime, dnsTcp);
        assert(submissions.size() == before + 10 && submissions.back() != *dnsTcp.bytes);

        runtime->config->servers[0].rules.domainRules = {"example.com"};
        runtime->config->Index();
        TunnelRouteCacheTestAccess::SetDnsPolicy(windows, false, {L"example.com"});
        auto dnsReply = DnsPacket(654, true, {0xcb007166});
        dnsReply.address.Outbound = 0;
        Receive(*runtime, dnsReply);
        Pump(*runtime);
        assert(submissions.size() == before + 11 && submissions.back() == *dnsReply.bytes);
        assert(!runtime->dns.Select(*runtime->config, "unrelated.exe", 0xcb007166, Clock::now()));
    }

    static void UnknownFakeIpHistoryTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        auto& windows = runtime->windowsRoutes;
        SyntheticDnsResolverTestAccess::SetHistoryUnknown(runtime->syntheticDns, true);
        constexpr auto stale = SyntheticDnsStore::FirstAddress;
        const auto packet = [](uint32_t peer, bool outbound, bool tcp) {
            auto item = MakePacket(tcp, outbound ? 53501 : 3389, outbound ? 3389 : 53501);
            Write32(item.bytes->data() + (outbound ? 16 : 12), peer);
            if (!outbound && tcp) (*item.bytes)[33] = 0x12;
            item.address.Outbound = outbound;
            assert(item.view.Read(item.bytes->data(), item.bytes->size()));
            return item;
        };

        for (const auto route : {std::optional<bool>{}, std::optional<bool>{false}, std::optional<bool>{true}}) {
            TunnelRouteCacheTestAccess::SetFakeIpRoutes(windows, route == true ?
                std::vector<std::pair<uint32_t, uint32_t>>{{stale, stale}} : std::vector<std::pair<uint32_t, uint32_t>>{},
                route.has_value());
            assert(windows.FakeIpRoute(stale) == route);
            const auto count = submissions.size();
            for (const auto outbound : {false, true}) for (const auto tcp : {false, true}) {
                Receive(*runtime, packet(stale, outbound, tcp));
                Pump(*runtime);
                assert(submissions.size() == count && runtime->waiting.empty());
            }
            // An ordinary LAN host still uses the system path in both directions.
            for (const auto outbound : {false, true}) {
                const auto local = packet(0xc0a80101, outbound, false);
                const auto before = submissions.size();
                Receive(*runtime, local);
                assert(submissions.size() == before + 1 && submissions.back() == *local.bytes &&
                    lastSubmissionOutbound == outbound);
            }
        }

        const auto count = submissions.size();
        const auto deferred = packet(stale, true, true);
        runtime->Send(deferred, {}, false);
        assert(submissions.size() == count);
        SyntheticDnsResolverTestAccess::SetHistoryUnknown(runtime->syntheticDns, false);
        for (const auto outbound : {false, true}) {
            const auto corporate = packet(stale, outbound, true);
            const auto before = submissions.size();
            Receive(*runtime, corporate);
            assert(submissions.size() == before + 1 && submissions.back() == *corporate.bytes &&
                lastSubmissionOutbound == outbound);
        }
    }

    static void StopReaderTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        static std::vector<HANDLE> closed, shutdown;
        static bool failClose = true;
        closed.clear();
        shutdown.clear();
        failClose = true;
        runtime->api.receive = ReceiveMock;
        runtime->api.result = ResultMock;
        runtime->api.cancel = CancelMock;
        runtime->api.close = [](HANDLE handle) -> BOOL {
            if (handle == reinterpret_cast<HANDLE>(2) && std::exchange(failClose, false)) {
                SetLastError(ERROR_ACCESS_DENIED);
                return FALSE;
            }
            closed.push_back(handle);
            return TRUE;
        };
        runtime->api.shutdown = [](HANDLE handle, WINDIVERT_SHUTDOWN how) -> BOOL {
            assert(how == WINDIVERT_SHUTDOWN_RECV);
            shutdown.push_back(handle);
            return TRUE;
        };
        WinDivertPacketIoTestAccess::SendHandle(runtime->packetIo) = reinterpret_cast<HANDLE>(1);
        WinDivertPacketIoTestAccess::Readers(runtime->packetIo) = {reinterpret_cast<HANDLE>(2), reinterpret_cast<HANDLE>(3)};
        runtime->socket = reinterpret_cast<HANDLE>(4);
        ResetEvent(runtime->stop);
        runtime->running.store(true);
        runtime->networkThread = std::thread([&] {runtime->NetworkLoop();});
        WaitReceive();
        assert(runtime->Stop() == ERROR_ACCESS_DENIED);
        assert(receiveStates.empty());
        assert(WinDivertPacketIoTestAccess::Readers(runtime->packetIo).size() == 1 && WinDivertPacketIoTestAccess::Readers(runtime->packetIo).front() == reinterpret_cast<HANDLE>(2));
        assert(closed.size() == 3 && shutdown.size() == 4);
        assert(runtime->Stop() == ERROR_SUCCESS);
        assert(WinDivertPacketIoTestAccess::Readers(runtime->packetIo).empty());
        assert(closed.size() == 4 && shutdown.size() == 5);
        assert(runtime->Stop() == ERROR_SUCCESS && closed.size() == 4);
    }

    static void BatchErrorTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->api.receive = ReceiveMock; runtime->api.result = ResultMock; runtime->api.cancel = CancelMock;
        runtime->api.close = CloseMock; runtime->api.shutdown = ShutdownMock;
        ResetEvent(runtime->stop); runtime->networkCommands.Reset();
        runtime->config = std::make_shared<Configuration>(ConfigurationFixture());
        WinDivertPacketIoTestAccess::SendHandle(runtime->packetIo) = reinterpret_cast<HANDLE>(1); runtime->running.store(true);
        Check(runtime->packetIo.reinject.Reset() && runtime->packetIo.tunnel.Reset(), "send queues reset");
        runtime->packetIo.ResetStatus();
        runtime->networkThread = std::thread([&] {runtime->NetworkLoop();});

        auto packet = MakePacket(false); packet.address.Outbound = 0;
        const std::vector<uint8_t> one(packet.bytes->begin(), packet.bytes->end());
        WINDIVERT_ADDRESS capturedAddress{};
        capturedAddress.Timestamp = 1981;
        capturedAddress.Network = {7, 3};
        capturedAddress.Loopback = capturedAddress.Impostor = capturedAddress.Sniffed = 1;
        capturedAddress.IPChecksum = capturedAddress.TCPChecksum = 1;
        const std::vector<WINDIVERT_ADDRESS> oneAddress{capturedAddress};
        auto pending = WaitReceive();
        const auto capturedAtStart = runtime->captured.load();

        auto reinjectEnds = runtime->packetIo.reinject.BatchEnds();
        auto tunnelEnds = runtime->packetIo.tunnel.BatchEnds();
        CompleteReceive(pending, {0x45, 0x00, 0x00, 0x03}, oneAddress);
        WaitFor([&] {
            return runtime->packetIo.reinject.BatchEnds() > reinjectEnds && runtime->packetIo.tunnel.BatchEnds() > tunnelEnds;
        }, "invalid first packet did not close both batches");
        Check(runtime->captured.load() == capturedAtStart, "invalid first packet reached the runtime");
        Check(!runtime->packetIo.Receiving() && !runtime->packetIo.Sending(),
            "an invalid receive cannot prove capture or send");
        Check(!runtime->packetIo.reinject.Batching() && !runtime->packetIo.tunnel.Batching(), "send queues stayed in batch mode");
        pending = WaitReceive(pending);
        CompleteReceive(pending, one, oneAddress);
        WaitFor([&] {
            return runtime->captured.load() == capturedAtStart + 1 && runtime->packetIo.Receiving() &&
                runtime->packetIo.Sending() &&
                runtime->packetIo.reinject.BatchEnds() > reinjectEnds + 1 &&
                runtime->packetIo.tunnel.BatchEnds() > tunnelEnds + 1 &&
                [&] {
                    std::lock_guard lock(submissionMutex);
                    return lastSubmissionAddress.Timestamp == 1981;
                }();
        },
            "correct batch after an invalid first packet was not processed");
        Check(!runtime->packetIo.reinject.Batching() && !runtime->packetIo.tunnel.Batching(), "valid batch left batching mode");
        {
            std::lock_guard lock(submissionMutex);
            Check(lastSubmissionAddress.Timestamp == 1981 && lastSubmissionAddress.Network.IfIdx == 7 &&
                lastSubmissionAddress.Network.SubIfIdx == 3 && !lastSubmissionAddress.Outbound &&
                lastSubmissionAddress.Loopback && lastSubmissionAddress.Impostor && lastSubmissionAddress.Sniffed &&
                lastSubmissionAddress.IPChecksum && lastSubmissionAddress.TCPChecksum && !lastSubmissionAddress.UDPChecksum,
                "receive and reinjection preserve direction, interface, QPC, and WinDivert packet flags");
        }

        auto captured = runtime->captured.load();
        reinjectEnds = runtime->packetIo.reinject.BatchEnds();
        tunnelEnds = runtime->packetIo.tunnel.BatchEnds();
        pending = WaitReceive(pending);
        CompleteReceive(pending, {}, oneAddress, false, ERROR_INVALID_HANDLE, 100);
        WaitFor([&] {
            return runtime->packetIo.reinject.BatchEnds() > reinjectEnds && runtime->packetIo.tunnel.BatchEnds() > tunnelEnds;
        }, "overlong batch did not close both batches");
        Check(runtime->captured.load() == captured, "overlong batch reached the runtime");
        pending = WaitReceive(pending);
        CompleteReceive(pending, one, oneAddress);
        WaitFor([&] {return runtime->captured.load() == captured + 1;},
            "correct batch after an overlong batch was not processed");

        captured = runtime->captured.load();
        reinjectEnds = runtime->packetIo.reinject.BatchEnds();
        tunnelEnds = runtime->packetIo.tunnel.BatchEnds();
        pending = WaitReceive(pending);
        CompleteReceive(pending, one, oneAddress, false, ERROR_INVALID_HANDLE, 0,
            static_cast<UINT>(sizeof(WINDIVERT_ADDRESS) + 1));
        WaitFor([&] {
            return runtime->packetIo.reinject.BatchEnds() > reinjectEnds && runtime->packetIo.tunnel.BatchEnds() > tunnelEnds;
        }, "misaligned batch did not close both batches");
        Check(runtime->captured.load() == captured, "misaligned batch reached the runtime");
        pending = WaitReceive(pending);
        CompleteReceive(pending, one, oneAddress);
        WaitFor([&] {return runtime->captured.load() == captured + 1;},
            "correct batch after a misaligned batch was not processed");

        captured = runtime->captured.load();
        reinjectEnds = runtime->packetIo.reinject.BatchEnds();
        tunnelEnds = runtime->packetIo.tunnel.BatchEnds();
        auto partial = one;
        partial.resize(partial.size() + 3, 0);
        const std::vector<WINDIVERT_ADDRESS> twoAddresses{ToWinDivert(packet.address), ToWinDivert(packet.address)};
        pending = WaitReceive(pending);
        CompleteReceive(pending, partial, twoAddresses);
        WaitFor([&] {
            return runtime->captured.load() == captured + 1;
        }, "valid prefix before a corrupt packet was not forwarded");
        WaitFor([&] {
            return runtime->packetIo.reinject.BatchEnds() > reinjectEnds && runtime->packetIo.tunnel.BatchEnds() > tunnelEnds;
        }, "partially corrupt batch did not close both batches");
        pending = WaitReceive(pending);
        CompleteReceive(pending, one, oneAddress);
        WaitFor([&] {return runtime->captured.load() == captured + 2;},
            "correct batch after a partially corrupt batch was not processed");

        pending = WaitReceive(pending);
        CompleteReceive(pending, {}, {}, true, ERROR_INVALID_HANDLE);
        WaitFor([&] {return WaitForSingleObject(runtime->stop, 0) == WAIT_OBJECT_0;},
            "fatal receive failure did not halt the network loop");
        runtime->networkThread.join();
        runtime->Stop();
        Check(receiveStates.empty(), "pending receives survived the fatal loop exit");
    }
    static void BatchUnusableTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->api.receive = ReceiveMock; runtime->api.result = ResultMock; runtime->api.cancel = CancelMock;
        runtime->api.close = CloseMock; runtime->api.shutdown = ShutdownMock;
        ResetEvent(runtime->stop); runtime->networkCommands.Reset();
        runtime->config = std::make_shared<Configuration>(ConfigurationFixture());
        WinDivertPacketIoTestAccess::SendHandle(runtime->packetIo) = reinterpret_cast<HANDLE>(1); runtime->running.store(true);
        Check(runtime->packetIo.reinject.Reset() && runtime->packetIo.tunnel.Reset(), "send queues reset");
        runtime->networkThread = std::thread([&] {runtime->NetworkLoop();});

        auto packet = MakePacket(false); packet.address.Outbound = 0;
        const std::vector<WINDIVERT_ADDRESS> oneAddress{ToWinDivert(packet.address)};
        auto pending = WaitReceive();
        for (size_t i = 0; i < Impl::MaximumConsecutiveBatchErrors; ++i) {
            CompleteReceive(pending, {0x45, 0x00, 0x00, 0x03}, oneAddress);
            if (i + 1 < Impl::MaximumConsecutiveBatchErrors) pending = WaitReceive(pending);
        }
        WaitFor([&] {return WaitForSingleObject(runtime->stop, 0) == WAIT_OBJECT_0;},
            "a run of corrupt batches did not stop the network loop");
        runtime->networkThread.join();
        runtime->Stop();
        Check(receiveStates.empty(), "pending receives survived the unusable-batch stop");
    }
    static void LoopTests(Logger& logger, ConfigManager& source) {
        auto runtime = Fixture(logger, source);
        runtime->api.receive = ReceiveMock; runtime->api.result = ResultMock; runtime->api.cancel = CancelMock;
        runtime->api.close = CloseMock; runtime->api.shutdown = ShutdownMock;
        for (size_t iteration = 0; iteration < 3; ++iteration) {
            ResetEvent(runtime->stop); runtime->networkCommands.Reset();
            runtime->config = std::make_shared<Configuration>(ConfigurationFixture());
            WinDivertPacketIoTestAccess::SendHandle(runtime->packetIo) = reinterpret_cast<HANDLE>(1); runtime->running.store(true);
            assert(runtime->packetIo.reinject.Reset() && runtime->packetIo.tunnel.Reset());
            runtime->networkThread = std::thread([&] {runtime->NetworkLoop();});
            {
                std::unique_lock lock(receiveMutex);
                assert(receiveChanged.wait_for(lock, std::chrono::seconds(2), [] {return !receiveStates.empty();}));
            }
            std::promise<void> woke; auto future = woke.get_future();
            assert(runtime->networkCommands.TryPush([&] {woke.set_value();}));
            assert(future.wait_for(std::chrono::seconds(2)) == std::future_status::ready);
            auto packet = MakePacket(false); packet.address.Outbound = 0;
            const auto before = runtime->captured.load();
            {
                std::lock_guard lock(receiveMutex);
                auto& item = *receiveStates.begin();
                std::memcpy(item.second.bytes, packet.bytes->data(), packet.bytes->size());
                item.second.addresses[0] = ToWinDivert(packet.address); *item.second.addressLength = sizeof(WINDIVERT_ADDRESS);
                item.second.length = static_cast<DWORD>(packet.bytes->size()); item.second.complete = true;
                SetEvent(item.first->hEvent);
            }
            const auto deadline = Clock::now() + std::chrono::seconds(2);
            while (runtime->captured.load() == before && Clock::now() < deadline) Sleep(1);
            assert(runtime->captured.load() > before);
            const auto stopped = Clock::now(); runtime->Stop();
            assert(Clock::now() - stopped < std::chrono::seconds(2));
            assert(receiveStates.empty());
        }
    }
};

#include "RouteIndexBenchmark.inl"

#include "WinpkIoTests.inl"
#include "WinpkPppTests.inl"

namespace miga::runtime {
struct SyntheticUdpContinuationTestAccess {
    struct PoolIo {
        static inline std::atomic<int> opens{0}, closes{0}, sends{0};
        static inline std::atomic<bool> failed{true}, deliver{false};
        static inline std::atomic<HANDLE> pending{nullptr};
        static inline LPOVERLAPPED inFlight = nullptr;
        static inline bool cancelled = false;
        static inline int joined = 0;
        static inline uint32_t fake = 0;
        static HANDLE Handle() { return reinterpret_cast<HANDLE>(2); }

        static HANDLE Open(const char* filter, WINDIVERT_LAYER layer, INT16 priority, UINT64) {
            assert(std::string_view(filter) == SyntheticUdpContinuation::PoolFilter);
            assert(layer == WINDIVERT_LAYER_NETWORK && priority == -1);
            if (++opens == 1) { SetLastError(ERROR_OPEN_FAILED); return INVALID_HANDLE_VALUE; }
            return Handle();
        }
        static BOOL Close(HANDLE handle) {
            assert(handle == Handle() && !inFlight);
            ++closes;
            return TRUE;
        }
        static BOOL Cancel(HANDLE handle, LPOVERLAPPED operation) {
            assert(handle == Handle() && operation == inFlight && !cancelled);
            cancelled = true;
            return TRUE;
        }
        static BOOL Result(HANDLE handle, LPOVERLAPPED operation, LPDWORD, BOOL wait) {
            assert(handle == Handle() && operation == inFlight && !!wait == cancelled);
            if (wait) {
                inFlight = nullptr;
                cancelled = false;
                ++joined;
            }
            SetLastError(wait ? ERROR_OPERATION_ABORTED : ERROR_RETRY);
            return FALSE;
        }
        static BOOL Send(HANDLE, const VOID*, UINT size, UINT* sent, const WINDIVERT_ADDRESS*) {
            ++sends;
            *sent = size;
            return TRUE;
        }
        static BOOL Receive(HANDLE handle, VOID* buffer, UINT size, UINT* read, UINT64,
            WINDIVERT_ADDRESS* address, UINT* addressSize, LPOVERLAPPED operation) {
            assert(handle == Handle());
            if (failed.load()) { SetLastError(ERROR_RETRY); return FALSE; }
            if (deliver.exchange(false)) {
                assert(size >= 28);
                auto* bytes = static_cast<uint8_t*>(buffer);
                std::fill_n(bytes, 28, 0);
                bytes[0] = 0x45;
                bytes[9] = IPPROTO_UDP;
                Write16(bytes + 2, 28);
                Write32(bytes + 12, 0xc000023f);
                Write32(bytes + 16, fake);
                *read = 28;
                *address = {};
                address->Outbound = 1;
                address->Network.IfIdx = 6;
                *addressSize = sizeof(*address);
                return TRUE;
            }
            assert(!inFlight);
            inFlight = operation;
            pending.store(operation->hEvent);
            SetLastError(ERROR_IO_PENDING);
            return FALSE;
        }
    };

    static void GuardRecovery() {
        Logger logger;
        SyntheticDnsResolver resolver(&logger);
        const auto fake = SyntheticDnsResolverTestAccess::Allocate(resolver, "pool-observation.example");
        assert(fake && resolver.Issued(*fake));
        PoolIo::fake = *fake;
        WinDivertApi api;
        api.open = PoolIo::Open;
        api.close = PoolIo::Close;
        api.receive = PoolIo::Receive;
        api.cancel = PoolIo::Cancel;
        api.result = PoolIo::Result;
        api.send = PoolIo::Send;
        SyntheticUdpContinuation continuation(api, resolver, &logger);
        const auto waitFor = [](auto condition) {
            for (int i = 0; i < 300 && !condition(); ++i) Sleep(10);
            assert(condition());
        };
        assert(continuation.Start() == ERROR_OPEN_FAILED);
        assert(!continuation.Open());
        assert(continuation.Start() == ERROR_NOT_READY);
        assert(continuation.Open() && !continuation.Ready() && PoolIo::closes.load() == 0);
        PoolIo::deliver.store(true);
        PoolIo::failed.store(false);
        assert(continuation.Start() == ERROR_SUCCESS);
        waitFor([] { return PoolIo::pending.load() != nullptr; });
        PoolIo::failed.store(true);
        assert(SetEvent(PoolIo::pending.exchange(nullptr)));
        waitFor([&] { return !continuation.Ready(); });
        assert(continuation.Open() && PoolIo::opens.load() == 2 && PoolIo::closes.load() == 0);
        PoolIo::deliver.store(true);
        PoolIo::failed.store(false);
        waitFor([&] { return continuation.Ready() && PoolIo::pending.load() != nullptr; });
        assert(continuation.Start() == ERROR_SUCCESS);
        assert(PoolIo::opens.load() == 2 && PoolIo::sends.load() == 0);
        assert(continuation.Stop() == ERROR_SUCCESS && PoolIo::closes.load() == 1);
        assert(PoolIo::joined == 2); // One read during recovery and one on stop.
    }

    static void CapacityAndProof() {
        Logger logger;
        SyntheticDnsResolver resolver(&logger);
        WinDivertApi api;
        SyntheticUdpContinuation continuation(api, resolver, &logger);
        continuation.healthy_.store(true);
        using Candidate = SyntheticUdpContinuation::Candidate;
        constexpr auto capacity = SyntheticUdpContinuation::CandidateCapacity;
        static_assert(capacity > SyntheticUdpContinuation::ActiveBridgeCapacity);
        static_assert(SyntheticUdpContinuation::BridgeCapacity > SyntheticUdpContinuation::ActiveBridgeCapacity);
        const auto now = Clock::now();
        const auto make = [&](size_t i, bool proven) {
            Candidate candidate{};
            candidate.tuple = {17, 0xc000023f, static_cast<uint16_t>(31000 + i), 0xc612ea2e, 51820};
            candidate.peer = 0xc000023e;
            candidate.proof = i + 1;
            candidate.generation = 17;
            candidate.bind = {0, 5356, 134431473144017393};
            candidate.bindObservedQpc = 100;
            candidate.verifiedOutboundQpc = 200;
            candidate.created = now - std::chrono::seconds(static_cast<int64_t>(capacity) - static_cast<int64_t>(i));
            auto owner = std::make_shared<SocketRecord>();
            owner->owner = std::make_shared<SocketOwner>();
            owner->activity = std::make_shared<SocketActivity>();
            candidate.owner = std::move(owner);
            if (proven) candidate.sent = candidate.replied = candidate.created;
            return candidate;
        };
        for (size_t i = 0; i < capacity; ++i) continuation.KeepCandidate(make(i, i != capacity - 1));
        assert(continuation.candidates_.size() == capacity);
        const auto evicted = make(capacity - 1, false);
        const auto selected = make(capacity, true);
        continuation.KeepCandidate(selected);
        assert(continuation.candidates_.size() == capacity);
        assert(!continuation.Proof(evicted.tuple, evicted.peer, 300));
        assert(continuation.Proof(make(0, true).tuple, selected.peer, 300) == 1);
        assert(continuation.HandoffCandidates(now).front()->proof == selected.proof);

        auto& closed = continuation.candidates_.at(FlowKey::From(make(1, true).tuple));
        closed.owner->activity->closed.store(7);
        auto& cutoff = continuation.candidates_.at(FlowKey::From(make(2, true).tuple));
        cutoff.owner->activity->cutoff.store(8);
        auto& idle = continuation.candidates_.at(FlowKey::From(make(3, true).tuple));
        idle.created = idle.sent = idle.replied = now - std::chrono::minutes(21);
        continuation.PruneCandidates(now);
        assert(continuation.candidates_.size() == capacity - 3);

        auto reused = evicted;
        reused.proof = 700;
        continuation.KeepCandidate(reused);
        assert(continuation.Proof(reused.tuple, reused.peer, 300) == reused.proof);
        continuation.Confirm(reused.tuple, evicted.proof, true);
        continuation.Confirm(reused.tuple, reused.proof, false);
        assert(continuation.HandoffCandidates(Clock::now()).front()->proof == selected.proof);
        continuation.Confirm(reused.tuple, reused.proof, true);
        assert(continuation.HandoffCandidates(Clock::now()).front()->proof == reused.proof);
        auto& ambiguous = continuation.candidates_.at(FlowKey::From(reused.tuple));
        ambiguous.ambiguous = true;
        assert(!continuation.Proof(reused.tuple, reused.peer, 300));
        assert(continuation.HandoffCandidates(Clock::now()).front()->proof == selected.proof);
        continuation.revision_ = "previous";
        continuation.CheckRevision("previous", true);
        assert(continuation.Proof(selected.tuple, selected.peer, 300) == selected.proof);
        continuation.CheckRevision("updated", true);
        assert(!continuation.Proof(selected.tuple, selected.peer, 300));
        assert(continuation.HandoffCandidates(Clock::now()).empty());

        // Initial classification populated the bind, but its packet was captured
        // before the observation. Disconnection here has nothing to transfer.
        auto early = make(capacity + 1, false);
        early.verifiedOutboundQpc = 0;
        continuation.KeepCandidate(early);
        assert(!continuation.Proof(early.tuple, early.peer, 99, early.generation, early.owner));
        assert(!continuation.Proof(early.tuple, early.peer, 100, early.generation, early.owner));
        assert(!continuation.Proof(early.tuple, early.peer, 101));
        continuation.Confirm(early.tuple, early.proof, true);
        assert(continuation.HandoffCandidates(Clock::now()).empty());
        continuation.Handoff("before-proof");
        assert(continuation.candidates_.empty());
        assert(!continuation.Proof(early.tuple, early.peer, 120, early.generation, early.owner));

        continuation.KeepCandidate(early);
        auto& staged = continuation.candidates_.at(FlowKey::From(early.tuple));
        assert(!staged.SameFlow(early.generation + 1, early.owner));
        assert(!staged.SameFlow(early.generation, make(1, true).owner));

        // A later packet lets both directions start contributing proof, even
        // when the FILETIME epoch cannot be mapped onto packet timestamps.
        assert(staged.ConfirmWitness(120, early.bind));
        assert(!continuation.Proof(early.tuple, early.peer, 119));
        assert(continuation.Proof(early.tuple, early.peer, 120, early.generation, early.owner) == early.proof);
        continuation.Confirm(early.tuple, early.proof, true);
        assert(continuation.HandoffCandidates(Clock::now()).empty());
        continuation.Confirm(early.tuple, early.proof, false);
        assert(continuation.HandoffCandidates(Clock::now()).front()->proof == early.proof);

        auto closedAndReused = early;
        auto replacementBind = early.bind;
        ++replacementBind.created;
        assert(!closedAndReused.ConfirmWitness(120, replacementBind));
        assert(closedAndReused.ambiguous && !closedAndReused.verifiedOutboundQpc);
    }
};
}

static void SyntheticUdpContinuationTests() {
    miga::runtime::SyntheticUdpContinuationTestAccess::CapacityAndProof();
    miga::runtime::SyntheticUdpContinuationTestAccess::GuardRecovery();
    using Continuation = miga::runtime::SyntheticUdpContinuation;
    assert(WinDivertHelperCompileFilter(Continuation::PoolFilter, WINDIVERT_LAYER_NETWORK, nullptr, 0, nullptr, nullptr));
    std::array<uint8_t, 28> fragment{};
    fragment[0] = 0x45;
    fragment[9] = IPPROTO_UDP;
    Write16(fragment.data() + 2, static_cast<uint16_t>(fragment.size()));
    Write16(fragment.data() + 6, 1);
    Write32(fragment.data() + 12, 0xc000023f);
    Write32(fragment.data() + 16, 0xc612ea2e);
    WINDIVERT_ADDRESS packet{};
    packet.Layer = WINDIVERT_LAYER_NETWORK;
    packet.Event = WINDIVERT_EVENT_NETWORK_PACKET;
    packet.Outbound = 1;
    assert(WinDivertHelperEvalFilter(Continuation::PoolFilter, fragment.data(), static_cast<UINT>(fragment.size()), &packet));
    packet.Outbound = 0;
    assert(!WinDivertHelperEvalFilter(Continuation::PoolFilter, fragment.data(), static_cast<UINT>(fragment.size()), &packet));
    packet.Outbound = 1;
    Write32(fragment.data() + 16, 0xc000023e);
    assert(!WinDivertHelperEvalFilter(Continuation::PoolFilter, fragment.data(), static_cast<UINT>(fragment.size()), &packet));
    SocketTuple tuple{17, 0xc000023f, 55673, 0xc612ea2e, 51820};
    constexpr uint32_t peer = 0xc000023e, pid = 7596;
    constexpr uint64_t endpoint = 256;
    constexpr int64_t observed = 5719206596;
    WINDIVERT_ADDRESS event{};
    event.Socket.Protocol = 17;
    event.Socket.LocalPort = tuple.localPort;
    event.Socket.ProcessId = pid;
    event.Socket.EndpointId = endpoint;
    event.Timestamp = observed;
    event.Event = WINDIVERT_EVENT_SOCKET_BIND;
    assert(!Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    ++event.Timestamp;
    event.Socket.EndpointId = endpoint + 1;
    assert(Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    event.Socket.EndpointId = endpoint;
    event.Event = WINDIVERT_EVENT_SOCKET_CLOSE;
    assert(Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    event.Timestamp = observed - 1;
    assert(!Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    event.Timestamp = observed + 1;
    event.Event = WINDIVERT_EVENT_SOCKET_CONNECT;
    event.Socket.RemoteAddr[0] = tuple.remoteIp;
    event.Socket.RemotePort = tuple.remotePort;
    assert(!Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    event.Socket.EndpointId = endpoint + 1;
    assert(Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    event.Socket.ProcessId = 4;
    event.Socket.RemoteAddr[0] = peer;
    assert(!Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    event.Socket.ProcessId = pid + 1;
    assert(Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    event.Socket.LocalPort = tuple.localPort + 1;
    assert(!Continuation::Revokes(event, tuple, peer, pid, endpoint, observed));
    std::cout << "Synthetic UDP continuation fixtures passed\n";
}

int main(int argc, char** argv) {
    assert(miga::v2::Initialize());
    if (argc == 3 && std::string_view(argv[1]) == "--route-index") {
        RouteIndexBenchmark(argv[2]);
        return 0;
    }
    std::filesystem::create_directories("Build/tests/runtime");
    assert(SetCurrentDirectoryW(L"Build/tests/runtime"));
    const std::string_view option = argc == 2 ? argv[1] : "";
    if (option == "--synthetic-udp-continuation") {
        SyntheticUdpContinuationTests();
        return 0;
    }
#ifdef MIGA_ROUTE_POLICY_FIXTURE
    if (option == "--synthetic-dns-virtual-adapter") {
        Logger logger; logger.enable(LOGGER_LEVEL_NONE, false); ConfigManager source(&logger);
        return NetworkRuntimeTests::SyntheticDnsVirtualAdapterTests(logger, source) ? 0 : 1;
    }
    if (option == "--synthetic-dns-host-route-removed") {
        Logger logger; logger.enable(LOGGER_LEVEL_NONE, false); ConfigManager source(&logger);
        return NetworkRuntimeTests::SyntheticDnsVirtualAdapterTests(logger, source, true) ? 0 : 1;
    }
#endif
    if (option == "--synthetic-dns-established-conflict") {
        Logger logger; logger.enable(LOGGER_LEVEL_NONE, false); ConfigManager source(&logger);
        return NetworkRuntimeTests::SyntheticDnsEstablishedConflictTests(logger, source) ? 0 : 1;
    }
    if (option == "--synthetic-dns-route-notification") {
        Logger logger; logger.enable(LOGGER_LEVEL_NONE, false); ConfigManager source(&logger);
        return NetworkRuntimeTests::SyntheticDnsRouteNotificationTests(logger, source) ? 0 : 1;
    }
    if (option == "--route-change") {
        Logger logger; logger.enable(LOGGER_LEVEL_NONE, false); ConfigManager source(&logger);
        NetworkRuntimeTests::RouteChangeTests(logger, source);
        return 0;
    }
    if (option == "--routing-recovery") {
        Logger logger; logger.enable(LOGGER_LEVEL_NONE, false); ConfigManager source(&logger);
        NetworkRuntimeTests::V2PendingTests(logger, source);
        NetworkRuntimeTests::SummaryPreservesPendingTests(logger, source);
        NetworkRuntimeTests::ReloadTests(logger, source);
        NetworkRuntimeTests::RouteChangeTests(logger, source);
        NetworkRuntimeTests::DualStackSessionTests(logger, source);
        NetworkRuntimeTests::Ipv6PolicyTests(logger, source);
        return NetworkRuntimeTests::RoutingRecovery(logger, source) ? 0 : 1;
    }
    if (option == "--alternate-protocol") {
        Logger logger;
        ConfigManager source(&logger);
        NetworkRuntimeTests::AlternativeProtocol(logger, source);
        return 0;
    }
    if (option == "--session-admin") {
        WSADATA winsock{};
        assert(WSAStartup(MAKEWORD(2, 2), &winsock) == 0);
        Logger logger;
        ConfigManager source(&logger);
        NetworkRuntimeTests::AdminLifecycle(logger, source);
        WSACleanup();
        return 0;
    }
    if (option == "--winpk-io") {
        WinpkIoTests();
        WinpkBatchTests();
        WinpkPppTests();
        WinpkPppSettlingTests();
        std::cout << "Winpk packet I/O fixtures passed\n";
        return 0;
    }
    if (option == "--packet-io") {
        Logger logger;
        logger.enable(LOGGER_LEVEL_NONE, false);
        ConfigManager source(&logger);
        NetworkRuntimeTests::StopReaderTests(logger, source);
        NetworkRuntimeTests::BatchErrorTests(logger, source);
        NetworkRuntimeTests::BatchUnusableTests(logger, source);
        std::cout << "Windows packet I/O fixtures passed\n";
        return 0;
    }
    if (option == "--reply-filter") {
        Logger logger;
        logger.enable(LOGGER_LEVEL_NONE, false);
        ConfigManager source(&logger);
        NetworkRuntimeTests::ReplyFilterTests(logger, source);
        NetworkRuntimeTests::ReplyEndpointTests(logger, source);
        std::cout << "Windows reply filters passed\n";
        return 0;
    }
    if (option == "--packet-delay") {
        NetworkRuntimeTests::PacketDelayTests();
        return 0;
    }
    if (option == "--full-routing" || option == "--control-entry-target") {
        Logger logger;
        logger.enable(LOGGER_LEVEL_NONE, false);
        ConfigManager source(&logger);
        NetworkRuntimeTests::BootstrapDnsTests(logger, source);
        if (option == "--full-routing") {
            NetworkRuntimeTests::FullRoutingTests(logger, source);
            std::cout << "Windows full routing and scoped direct UDP probes passed\n";
        } else {
            std::cout << "Windows control entry address and active credential binding passed\n";
        }
        return 0;
    }
    if (option == "--benchmark" || option == "--benchmark-valid-checksums") {
        for (bool enabled : {false, true})
            for (bool tunnelled : {false, true})
                for (bool inbound : {false, true})
                    for (size_t bytes : {40, 1400})
                        for (bool tcp : {true, false})
                            NetworkRuntimeTests::Benchmark(tcp, tunnelled, inbound, enabled, bytes, option == "--benchmark-valid-checksums");
        return 0;
    }
    SyntheticUdpContinuationTests();
    NetworkRuntimeTests::Run();
    Logger logger; logger.enable(LOGGER_LEVEL_NONE, false); ConfigManager source(&logger);
    const bool routeNotifications = NetworkRuntimeTests::SyntheticDnsRouteNotificationTests(logger, source);
    const bool establishedConflict = NetworkRuntimeTests::SyntheticDnsEstablishedConflictTests(logger, source);
#ifdef MIGA_ROUTE_POLICY_FIXTURE
    const bool virtualAdapter = NetworkRuntimeTests::SyntheticDnsVirtualAdapterTests(logger, source);
    const bool hostRouteRemoved = NetworkRuntimeTests::SyntheticDnsVirtualAdapterTests(logger, source, true);
#else
    constexpr bool virtualAdapter = true;
    constexpr bool hostRouteRemoved = true;
#endif
    return routeNotifications && establishedConflict && virtualAdapter && hostRouteRemoved ? 0 : 1;
}
