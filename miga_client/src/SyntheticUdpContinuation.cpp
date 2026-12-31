#include "SyntheticUdpContinuation.h"
#include <tuple>

namespace miga::runtime {
namespace {
constexpr auto IdleTime = std::chrono::minutes(20);
constexpr auto ReplyQuarantine = std::chrono::seconds(30);
constexpr DWORD ReceiveRetryMs = 100;

std::optional<SyntheticUdpContinuation::Bind> FindBind(const SocketTuple& tuple, std::vector<uint64_t>& buffer) {
    constexpr ULONG MaximumBytes = 4 * 1024 * 1024;
    if (buffer.empty()) buffer.resize(512);
    for (int attempt = 0; attempt < 3; ++attempt) {
        ULONG bytes = static_cast<ULONG>(buffer.size() * sizeof(buffer.front()));
        const auto error = GetExtendedUdpTable(buffer.data(), &bytes, FALSE, AF_INET, UDP_TABLE_OWNER_MODULE, 0);
        if (error == ERROR_INSUFFICIENT_BUFFER && bytes <= MaximumBytes) {
            buffer.resize((bytes + sizeof(buffer.front()) - 1) / sizeof(buffer.front()));
            continue;
        }
        if (error != NO_ERROR || bytes < offsetof(MIB_UDPTABLE_OWNER_MODULE, table)) return {};
        const auto* table = reinterpret_cast<const MIB_UDPTABLE_OWNER_MODULE*>(buffer.data());
        if (table->dwNumEntries > (bytes - offsetof(MIB_UDPTABLE_OWNER_MODULE, table)) / sizeof(table->table[0])) return {};
        std::optional<SyntheticUdpContinuation::Bind> match;
        for (DWORD i = 0; i < table->dwNumEntries; ++i) {
            const auto& row = table->table[i];
            const auto local = ntohl(row.dwLocalAddr);
            if (ntohs(static_cast<uint16_t>(row.dwLocalPort)) != tuple.localPort || (local && local != tuple.localIp)) continue;
            if (match || !row.dwOwningPid || !row.liCreateTimestamp.QuadPart) return {};
            match = SyntheticUdpContinuation::Bind{local, row.dwOwningPid, row.liCreateTimestamp.QuadPart};
        }
        return match;
    }
    return {};
}

std::string AddressText(uint32_t ip) {
    return std::to_string(ip >> 24) + "." + std::to_string((ip >> 16) & 255) + "." +
        std::to_string((ip >> 8) & 255) + "." + std::to_string(ip & 255);
}

bool Send(const WinDivertApi& api, HANDLE handle, const uint8_t* bytes, UINT size, const WINDIVERT_ADDRESS& address) {
    UINT sent = 0;
    return api.send(handle, bytes, size, &sent, &address) && sent == size;
}

// Cancellation joins the receive. Keep the handle and packet buffer alive until then.
class Receiver : public WinDivertRead {
public:
    enum class State { Error, Pending, Ready };
    Receiver(const WinDivertApi& api, HANDLE input) : WinDivertRead(api) { handle = input; }
    State Poll(uint8_t* data = nullptr, UINT capacity = 0) {
        if (!operation.hEvent) return State::Error;
        if (pending) {
            if (WaitForSingleObject(operation.hEvent, 0) == WAIT_TIMEOUT) return State::Pending;
            DWORD transferred = 0;
            if (!api.result(handle, &operation, &transferred, FALSE)) return State::Error;
            size = transferred;
            pending = false;
            return State::Ready;
        }
        ResetEvent(operation.hEvent);
        size = 0;
        addressLength = data ? sizeof(addresses[0]) : sizeof(addresses);
        if (api.receive(handle, data, capacity, data ? &size : nullptr, 0, addresses.data(), &addressLength, &operation)) return State::Ready;
        if (GetLastError() != ERROR_IO_PENDING) return State::Error;
        pending = true;
        return State::Pending;
    }
    UINT size = 0;
};

bool PhysicalSource(TunnelRouteCache& routes, uint32_t target, uint32_t source,
    uint32_t index, TunnelRouteCache::Route& route) {
    if (!index || routes.Resolve(htonl(target), route) != NO_ERROR || ntohl(route.path.source) != source) return false;
    NET_LUID luid{};
    luid.Value = route.path.interfaceLuid;
    NET_IFINDEX actual = 0;
    return ConvertInterfaceLuidToIndex(&luid, &actual) == NO_ERROR && actual == index;
}

bool NativePath(uint32_t remote, uint32_t local, uint32_t index) {
    SOCKADDR_INET source{}, target{}, bestSource{};
    source.Ipv4.sin_family = target.Ipv4.sin_family = AF_INET;
    source.Ipv4.sin_addr.s_addr = htonl(local);
    target.Ipv4.sin_addr.s_addr = htonl(remote);
    MIB_IPFORWARD_ROW2 best{};
    return index && local && GetBestRoute2(nullptr, 0, &source, &target, 0, &best, &bestSource) == NO_ERROR &&
        best.InterfaceIndex == index && bestSource.Ipv4.sin_addr.s_addr == source.Ipv4.sin_addr.s_addr;
}

}

struct SyntheticUdpContinuation::Bridge {
    SyntheticUdpContinuation& parent;
    Candidate candidate;
    HANDLE stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    HANDLE network = INVALID_HANDLE_VALUE, socket = INVALID_HANDLE_VALUE;
    std::thread worker;
    std::mutex submission;
    std::atomic<bool> finished{false};
    bool revoked = false;
    Clock::time_point retired{};
    Clock::time_point lastActivity;
    Clock::time_point lastOwnerCheck{};
    std::vector<uint64_t> ownerTable;
    TunnelRouteCache::Route fakeRoute, peerRoute;

    Bridge(SyntheticUdpContinuation& parent, const Candidate& candidate)
        : parent(parent), candidate(candidate), lastActivity(candidate.LastActivity()) {}
    ~Bridge() {
        if (stop) SetEvent(stop);
        if (worker.joinable()) worker.join();
        Close(network);
        Close(socket);
        if (stop) CloseHandle(stop);
    }

    bool Close(HANDLE& handle) {
        if (handle == INVALID_HANDLE_VALUE) return true;
        if (!parent.api_.close(handle) && GetLastError() != ERROR_INVALID_HANDLE) return false;
        handle = INVALID_HANDLE_VALUE;
        return true;
    }

    void Revoke(const char* reason) {
        if (revoked) return;
        revoked = true;
        retired = Clock::now();
        parent.logger_->log(LOGGER_LEVEL_DEBUG, std::string("synthetic_udp_continuation_revoked reason=") + reason +
            " local_port=" + std::to_string(candidate.tuple.localPort));
    }

    bool Active() {
        std::lock_guard lock(submission);
        return !revoked;
    }

    bool OwnerCurrent(Clock::time_point now) {
        lastOwnerCheck = now;
        return candidate.owner->owner->process->isAlive() && FindBind(candidate.tuple, ownerTable) == candidate.bind;
    }

    bool Validate() {
        const auto& tuple = candidate.tuple;
        const auto now = Clock::now();
        if (!parent.Ready() || now - lastActivity >= IdleTime || !OwnerCurrent(now)) return false;
        const auto paths = parent.routes_.SyntheticUdpRoute(tuple.remoteIp, candidate.peer);
        if (!paths || paths->fake != candidate.paths.fake || paths->peer != candidate.paths.peer) return false;
        const auto changes = parent.routes_.ChangesSince(candidate.paths.revision);
        if (changes.NetworkChanged(candidate.index) || changes.RouteChanged(tuple.localIp) ||
            changes.RouteChanged(tuple.remoteIp) || changes.RouteChanged(candidate.peer)) return false;
        const auto dns = parent.routes_.RefreshDnsPolicyVersion();
        if (dns != candidate.dnsVersion) {
            const auto dnsChanges = parent.routes_.DnsPolicyChangesSince(candidate.dnsVersion);
            if (dnsChanges.Affects(candidate.index)) return false;
        }
        if (!PhysicalSource(parent.routes_, tuple.remoteIp, tuple.localIp, candidate.index, fakeRoute) ||
            !PhysicalSource(parent.routes_, candidate.peer, tuple.localIp, candidate.index, peerRoute) ||
            parent.routes_.Revision() != paths->revision) return false;
        candidate.paths.revision = paths->revision;
        candidate.dnsVersion = dns;
        return true;
    }

    bool Start() {
        if (!stop || !Validate()) return false;
        const auto& tuple = candidate.tuple;
        const auto watcher = "!ipv6 and protocol == 17 and localPort == " + std::to_string(tuple.localPort);
        socket = parent.api_.open(watcher.c_str(), WINDIVERT_LAYER_SOCKET, 2, WINDIVERT_FLAG_SNIFF | WINDIVERT_FLAG_RECV_ONLY);
        if (socket == INVALID_HANDLE_VALUE || candidate.owner->activity->closed.load() ||
            candidate.owner->activity->cutoff.load() || !Validate()) return false;
        const auto local = AddressText(tuple.localIp), fake = AddressText(tuple.remoteIp), peer = AddressText(candidate.peer);
        const auto localPort = std::to_string(tuple.localPort), remotePort = std::to_string(tuple.remotePort);
        const auto filter = "ip and udp and ((outbound and ip.SrcAddr == " + local + " and udp.SrcPort == " + localPort +
            " and (ip.DstAddr == " + fake + " or ip.DstAddr == " + peer + ") and udp.DstPort == " + remotePort +
            ") or (inbound and ip.SrcAddr == " + peer + " and udp.SrcPort == " + remotePort +
            " and ip.DstAddr == " + local + " and udp.DstPort == " + localPort + "))";
        network = parent.api_.open(filter.c_str(), WINDIVERT_LAYER_NETWORK, 2, 0);
        if (network == INVALID_HANDLE_VALUE) return false;
        worker = std::thread([this] {
            try { Run(); } catch (...) {
                Clock::time_point deadline;
                {
                    std::lock_guard lock(submission);
                    Revoke("worker");
                    deadline = retired + ReplyQuarantine;
                }
                const auto delay = std::chrono::ceil<std::chrono::milliseconds>(deadline - Clock::now()).count();
                if (delay > 0) WaitForSingleObject(stop, static_cast<DWORD>(delay));
            }
            Finish();
        });
        return true;
    }

    void Process(uint8_t* bytes, UINT size, WINDIVERT_ADDRESS address) {
        PacketView view;
        if (address.IPv6 || address.Loopback || size < 28 || !view.Read(bytes, size) || view.length != size ||
            view.tuple.protocol != 17 || view.tuple.ipv6 || (Read16(bytes + 6) & 0x3fff) ||
            Read16(bytes + view.header + 4) != size - view.header) return;
        auto wire = candidate.tuple;
        wire.remoteIp = candidate.peer;
        std::lock_guard lock(submission);
        if (address.Outbound && Exact(view.tuple, wire)) {
            Revoke("native_wire_tuple");
            Send(parent.api_, network, bytes, size, address);
            return;
        }
        if (revoked || !(address.Outbound ? Exact(view.tuple, candidate.tuple) : Exact(view.IncomingTuple(), wire))) return;
        if (address.Network.IfIdx != candidate.index || address.Network.SubIfIdx != candidate.subIndex || !Validate()) {
            Revoke("path_or_owner");
            return;
        }
        Write32(bytes + (address.Outbound ? 16 : 12), address.Outbound ? candidate.peer : candidate.tuple.remoteIp);
        // Inject below both the narrow reader and the ordinary runtime, including after 129.
        if (WinDivertHelperCalcChecksums(bytes, size, &address, 0) && Send(parent.api_, parent.pool_, bytes, size, address))
            lastActivity = Clock::now();
        else Revoke("send");
    }

    void Run() {
        std::vector<uint8_t> bytes(65535);
        Receiver observations(parent.api_, socket), packets(parent.api_, network);
        const HANDLE events[]{stop, observations.operation.hEvent, packets.operation.hEvent};
        while (WaitForSingleObject(stop, 0) == WAIT_TIMEOUT) {
            bool progress = false;
            std::unique_lock lock(submission);
            if (!revoked) {
                for (int burst = 0; burst < 8; ++burst) {
                    const auto read = observations.Poll();
                    if (read == Receiver::State::Pending) break;
                    if (read == Receiver::State::Error || !observations.addressLength ||
                        observations.addressLength > sizeof(observations.addresses) ||
                        observations.addressLength % sizeof(WINDIVERT_ADDRESS)) {
                        Revoke("socket_observation");
                        break;
                    }
                    for (size_t i = 0; i < observations.addressLength / sizeof(WINDIVERT_ADDRESS); ++i) {
                        const auto& owner = *candidate.owner->owner;
                        if (Revokes(observations.addresses[i], candidate.tuple, candidate.peer, owner.process->pid,
                            owner.endpointId, owner.timestamp)) Revoke("socket_changed");
                    }
                    progress = true;
                }
                const auto now = Clock::now();
                if (now - lastActivity >= IdleTime) Revoke("idle");
                else if (!revoked && now - lastOwnerCheck >= std::chrono::seconds(1) && !OwnerCurrent(now))
                    Revoke("socket_owner");
            }
            if (revoked && Clock::now() - retired >= ReplyQuarantine) break;
            lock.unlock();
            const auto read = packets.Poll(bytes.data(), static_cast<UINT>(bytes.size()));
            if (read == Receiver::State::Error) {
                {
                    std::lock_guard failure(submission);
                    Revoke("network_observation");
                }
                packets.Cancel();
                WaitForSingleObject(stop, ReceiveRetryMs);
                continue;
            }
            if (read == Receiver::State::Ready && packets.addressLength == sizeof(WINDIVERT_ADDRESS))
                Process(bytes.data(), packets.size, packets.addresses[0]);
            else if (!progress && read == Receiver::State::Pending) {
                bool quarantined = false;
                {
                    std::lock_guard state(submission);
                    quarantined = revoked;
                }
                if (quarantined) observations.Cancel();
                // A canceled observer has a signaled event, which must not spin the quarantine loop.
                const HANDLE packetEvents[]{stop, packets.operation.hEvent};
                if (quarantined) WaitForMultipleObjects(2, packetEvents, FALSE, 500);
                else WaitForMultipleObjects(3, events, FALSE, 1000);
            }
        }
    }

    void Finish() {
        // Windivert can reinject queued packets on close. Drain privately where possible;
        // any undispatched outbound F still reaches the lower-priority service guard.
        if (network != INVALID_HANDLE_VALUE && parent.api_.shutdown(network, WINDIVERT_SHUTDOWN_RECV)) {
            std::array<uint8_t, 65535> discard{};
            Receiver packets(parent.api_, network);
            const auto deadline = Clock::now() + std::chrono::milliseconds(100);
            while (Clock::now() < deadline) {
                const auto status = packets.Poll(discard.data(), static_cast<UINT>(discard.size()));
                if (status == Receiver::State::Error) break;
                if (status == Receiver::State::Pending) WaitForSingleObject(packets.operation.hEvent, 5);
            }
        }
        for (;;) {
            const bool closedNetwork = Close(network);
            const bool closedSocket = Close(socket);
            if (closedNetwork && closedSocket) {
                finished.store(true);
                parent.logger_->logLazy(LOGGER_LEVEL_DEBUG, [&] {
                    return "synthetic_udp_continuation_closed local_port=" + std::to_string(candidate.tuple.localPort);
                });
                return;
            }
            parent.logger_->log(LOGGER_LEVEL_WARNING, "synthetic_udp_continuation_close_failed");
            if (WaitForSingleObject(stop, 1000) != WAIT_TIMEOUT) return;
        }
    }
};

SyntheticUdpContinuation::SyntheticUdpContinuation(const WinDivertApi& api, SyntheticDnsResolver& dns, Logger* logger)
    : api_(api), dns_(dns), logger_(logger) {}
SyntheticUdpContinuation::~SyntheticUdpContinuation() { Stop(); }

DWORD SyntheticUdpContinuation::Start() {
    std::lock_guard lock(guardMutex_);
    if (Ready()) return ERROR_SUCCESS;
    if (!enabled_) {
        if (const auto error = routes_.Start(); error != ERROR_SUCCESS) return error;
        if (!stop_) stop_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!poolReady_) poolReady_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!stop_ || !poolReady_) return ERROR_NOT_ENOUGH_MEMORY;
        pool_ = api_.open(PoolFilter, WINDIVERT_LAYER_NETWORK, -1, 0);
        if (pool_ == INVALID_HANDLE_VALUE) return GetLastError();
        enabled_.store(true);
    }
    if (!poolThread_.joinable()) {
        try { poolThread_ = std::thread([this] { Protect(); }); }
        catch (...) { return ERROR_NOT_ENOUGH_MEMORY; }
    }
    return WaitForSingleObject(poolReady_, 2000) == WAIT_OBJECT_0 && Ready() ? ERROR_SUCCESS : ERROR_NOT_READY;
}

DWORD SyntheticUdpContinuation::Stop() {
    Revoke();
    bridges_.clear();
    std::lock_guard lock(guardMutex_);
    if (stop_) SetEvent(stop_);
    if (poolThread_.joinable()) poolThread_.join();
    if (pool_ != INVALID_HANDLE_VALUE) {
        if (!api_.close(pool_)) return GetLastError();
        pool_ = INVALID_HANDLE_VALUE;
    }
    if (stop_) { CloseHandle(stop_); stop_ = nullptr; }
    if (poolReady_) { CloseHandle(poolReady_); poolReady_ = nullptr; }
    enabled_.store(false);
    healthy_.store(false);
    return routes_.Stop();
}

void SyntheticUdpContinuation::Protect() {
    bool retrying = false;
    while (WaitForSingleObject(stop_, 0) == WAIT_TIMEOUT) {
        try { ReadPool(retrying); } catch (...) {}
        ResetEvent(poolReady_);
        const bool wasHealthy = healthy_.exchange(false);
        if (WaitForSingleObject(stop_, 0) != WAIT_TIMEOUT) break;
        if (!retrying || wasHealthy)
            logger_->log(LOGGER_LEVEL_ERROR, "synthetic_address_guard_receive_failed");
        retrying = true;
        // A failed read does not remove the filter. Keep absorbing F in the same
        // handle while receivers restart, with no close/reopen gap in coverage.
        if (WaitForSingleObject(stop_, ReceiveRetryMs) != WAIT_TIMEOUT) break;
    }
}

void SyntheticUdpContinuation::ReadPool(bool recovering) {
    std::vector<uint8_t> bytes(65535);
    Receiver read(api_, pool_);
    const HANDLE events[]{stop_, read.operation.hEvent};
    bool ready = false;
    while (WaitForSingleObject(stop_, 0) == WAIT_TIMEOUT) {
        const auto state = read.Poll(bytes.data(), static_cast<UINT>(bytes.size()));
        if (state == Receiver::State::Error) return;
        if (!ready) {
            ready = true;
            healthy_.store(true);
            SetEvent(poolReady_);
            if (recovering) logger_->log(LOGGER_LEVEL_DEBUG, "synthetic_address_guard_receive_recovered");
        }
        if (state == Receiver::State::Pending) {
            if (WaitForMultipleObjects(2, events, FALSE, INFINITE) == WAIT_FAILED) return;
            continue;
        }
        if (read.addressLength != sizeof(WINDIVERT_ADDRESS) || read.size < 20 || (bytes[0] >> 4) != 4 ||
            (bytes[0] & 15) < 5 || size_t(bytes[0] & 15) * 4 > read.size || Read16(bytes.data() + 2) != read.size) continue;
        const auto& address = read.addresses[0];
        const auto remote = Read32(bytes.data() + 16);
        if (!address.Outbound || !SyntheticDnsStore::CanIssue(remote) || dns_.HistoryUnknown() || dns_.Issued(remote)) continue;
        const auto revision = routes_.Revision();
        if (NativePath(remote, Read32(bytes.data() + 12), address.Network.IfIdx) && routes_.Revision() == revision &&
            !dns_.Issued(remote)) Send(api_, pool_, bytes.data(), read.size, address);
    }
}

bool SyntheticUdpContinuation::Revokes(const WINDIVERT_ADDRESS& event, const SocketTuple& tuple,
    uint32_t peer, uint32_t pid, uint64_t endpoint, int64_t observed) {
    const auto& socket = event.Socket;
    if (event.IPv6 || socket.Protocol != 17 || socket.LocalPort != tuple.localPort || event.Timestamp < observed ||
        (socket.LocalAddr[0] && socket.LocalAddr[0] != tuple.localIp)) return false;
    if (event.Event == WINDIVERT_EVENT_SOCKET_CLOSE) return socket.EndpointId == endpoint;
    if (event.Event == WINDIVERT_EVENT_SOCKET_BIND)
        return event.Timestamp != observed || socket.EndpointId != endpoint || socket.ProcessId != pid;
    if (event.Event != WINDIVERT_EVENT_SOCKET_CONNECT) return false;
    if (socket.ProcessId == 4 && socket.RemoteAddr[0] == peer && socket.RemotePort == tuple.remotePort) return false;
    return socket.ProcessId != pid || socket.EndpointId != endpoint ||
        (socket.RemoteAddr[0] == peer && socket.RemotePort == tuple.remotePort);
}

void SyntheticUdpContinuation::Track(const Packet& packet, const RouteDecision& decision, const Configuration& config, uint64_t generation) {
    const auto& tuple = packet.view.tuple;
    const auto peer = decision.route.translatedIp;
    const auto& name = decision.evidence.domain;
    const auto& owner = decision.owner;
    if (!Ready() || !packet.address.Outbound || packet.address.Loopback || packet.address.link.valid || tuple.ipv6 ||
        tuple.protocol != 17 || !tuple.localIp || !tuple.localPort || !tuple.remotePort || tuple.remotePort == 53 ||
        !config.dnsResolverEnabled || config.fullRoutingServerId || !decision.evidence.synthetic || name.empty() ||
        decision.route.kind != FlowRoute::Kind::Direct || !peer || SyntheticDnsStore::Contains(peer) ||
        !dns_.Issued(tuple.remoteIp) || !owner || owner->owner->snapshot || !owner->owner->endpointId ||
        !owner->owner->process->isAlive() || owner->owner->process->pid <= 4) return;
    const auto ownerName = owner->owner->process->Name();
    if (ownerName == "unknown" || config.BlocksProcess(ownerName) || config.Process(ownerName) ||
        config.BlocksDomain(name) || config.Domain(name) || config.BlocksStatic(peer) || config.Static(peer) ||
        (decision.route.policyAddress && (config.BlocksStatic(decision.route.policyAddress) || config.Static(decision.route.policyAddress)))) return;
    const auto now = Clock::now();
    std::lock_guard lock(mutex_);
    if (now >= nextPrune_ || candidates_.size() >= CandidateCapacity) PruneCandidates(now);
    const auto key = FlowKey::From(tuple);
    if (auto existing = candidates_.find(key); existing != candidates_.end()) {
        auto& candidate = existing->second;
        if (candidate.peer != peer || !candidate.SameFlow(generation, owner)) candidate.ambiguous = true;
        return;
    }
    for (auto& [original, candidate] : candidates_) {
        if (candidate.tuple.localIp != tuple.localIp || candidate.tuple.localPort != tuple.localPort ||
            candidate.tuple.remotePort != tuple.remotePort) continue;
        if (candidate.peer == peer) {
            candidate.ambiguous = true;
            return;
        }
    }
    const auto bind = FindBind(tuple, ownerTable_);
    LARGE_INTEGER observed{};
    const bool timed = QueryPerformanceCounter(&observed) && packet.address.Timestamp > 0 && observed.QuadPart >= packet.address.Timestamp;
    const auto paths = routes_.SyntheticUdpRoute(tuple.remoteIp, peer);
    if (!bind || bind->pid != owner->owner->process->pid || !timed ||
        !paths || paths->fake.interfaceIndex != packet.address.Network.IfIdx) {
        logger_->logLazy(LOGGER_LEVEL_DEBUG, [&] {
            return "synthetic_udp_candidate_unavailable local_port=" + std::to_string(tuple.localPort) +
                " bind=" + std::to_string(bind && bind->pid == owner->owner->process->pid) +
                " path=" + std::to_string(paths && paths->fake.interfaceIndex == packet.address.Network.IfIdx) +
                " qpc=" + std::to_string(timed);
        });
        return;
    }
    KeepCandidate({tuple, peer, packet.address.Network.IfIdx, packet.address.Network.SubIfIdx,
        *bind, owner, *paths, routes_.RefreshDnsPolicyVersion(), ++nextProof_, generation, observed.QuadPart, 0, now});
}

void SyntheticUdpContinuation::PruneCandidates(Clock::time_point now) {
    std::erase_if(candidates_, [&](const auto& entry) {
        const auto& candidate = entry.second;
        return candidate.Closed() || now - candidate.LastActivity() >= IdleTime;
    });
    nextPrune_ = now + std::chrono::seconds(1);
}

void SyntheticUdpContinuation::KeepCandidate(Candidate candidate) {
    if (candidates_.size() >= CandidateCapacity) {
        const auto score = [](const auto& entry) {
            const auto& pending = entry.second;
            const auto exchange = pending.LastExchange();
            const bool established = !pending.ambiguous && exchange != Clock::time_point{};
            return std::tuple(established, established ? exchange : pending.LastActivity(), pending.proof);
        };
        const auto oldest = std::ranges::min_element(candidates_, {}, score);
        candidates_.erase(oldest);
    }
    const auto key = FlowKey::From(candidate.tuple);
    candidates_.emplace(key, std::move(candidate));
}

uint64_t SyntheticUdpContinuation::Proof(const SocketTuple& tuple, uint32_t peer, int64_t packetQpc,
    uint64_t generation, const OwnerRecord& owner) {
    if (!Ready() || tuple.ipv6 || tuple.protocol != 17) return 0;
    std::lock_guard lock(mutex_);
    const auto found = candidates_.find(FlowKey::From(tuple));
    if (found == candidates_.end()) return 0;
    auto& candidate = found->second;
    if (candidate.ambiguous || candidate.peer != peer || candidate.Closed()) return 0;
    if (generation && !candidate.SameFlow(generation, owner)) {
        candidate.ambiguous = true;
        return 0;
    }
    if (!candidate.verifiedOutboundQpc) {
        // The FILETIME identifies the bind, but only QPC orders a packet against
        // our observation of that bind. The first packet may already be queued.
        if (!generation || packetQpc <= candidate.bindObservedQpc ||
            !candidate.ConfirmWitness(packetQpc, FindBind(tuple, ownerTable_)) || candidate.Closed()) return 0;
        logger_->logLazy(LOGGER_LEVEL_DEBUG, [&] {
            return "synthetic_udp_candidate_confirmed local_port=" + std::to_string(tuple.localPort) +
                " generation=" + std::to_string(generation) + " observed_qpc=" + std::to_string(candidate.bindObservedQpc) +
                " packet_qpc=" + std::to_string(packetQpc);
        });
    }
    return packetQpc >= candidate.verifiedOutboundQpc ? candidate.proof : 0;
}

void SyntheticUdpContinuation::Confirm(const SocketTuple& tuple, uint64_t proof, bool outbound) {
    if (!Ready() || !proof) return;
    std::lock_guard lock(mutex_);
    const auto found = candidates_.find(FlowKey::From(tuple));
    if (found == candidates_.end() || found->second.proof != proof || !found->second.verifiedOutboundQpc ||
        found->second.ambiguous || found->second.Closed()) return;
    auto& candidate = found->second;
    (outbound ? candidate.sent : candidate.replied) = Clock::now();
}

std::vector<const SyntheticUdpContinuation::Candidate*> SyntheticUdpContinuation::HandoffCandidates(Clock::time_point now) const {
    std::vector<const Candidate*> eligible;
    eligible.reserve(candidates_.size());
    for (const auto& [original, candidate] : candidates_) {
        const auto exchange = candidate.LastExchange();
        if (!candidate.ambiguous && !candidate.Closed() && candidate.verifiedOutboundQpc &&
            exchange != Clock::time_point{} && now - exchange < IdleTime)
            eligible.push_back(&candidate);
    }
    std::ranges::sort(eligible, std::greater{}, [](const Candidate* candidate) {
        return std::tuple(candidate->LastExchange(), candidate->proof);
    });
    return eligible;
}

void SyntheticUdpContinuation::Handoff(const std::string& revision) {
    std::lock_guard lock(mutex_);
    std::erase_if(bridges_, [](const auto& bridge) { return bridge->finished.load(); });
    if (Ready() && !revision.empty()) {
        auto active = static_cast<size_t>(std::ranges::count_if(bridges_, [](const auto& bridge) { return bridge->Active(); }));
        for (const auto* candidate : HandoffCandidates(Clock::now())) {
            if (active >= ActiveBridgeCapacity || bridges_.size() >= BridgeCapacity) break;
            if (std::ranges::any_of(bridges_, [&](const auto& bridge) {
                return bridge->candidate.tuple.localPort == candidate->tuple.localPort;
            })) continue;
            auto bridge = std::make_unique<Bridge>(*this, *candidate);
            if (bridge->Start()) {
                logger_->log(LOGGER_LEVEL_DEBUG, "synthetic_udp_continuation_started local_port=" + std::to_string(candidate->tuple.localPort));
                bridges_.push_back(std::move(bridge));
                ++active;
            } else logger_->log(LOGGER_LEVEL_DEBUG, "synthetic_udp_continuation_unavailable local_port=" + std::to_string(candidate->tuple.localPort));
        }
    }
    candidates_.clear();
    revision_ = revision;
}

void SyntheticUdpContinuation::CheckRevision(const std::string& revision, bool eligible) {
    if (!eligible || revision != revision_) Revoke();
}

void SyntheticUdpContinuation::Revoke() {
    std::lock_guard lock(mutex_);
    for (auto& bridge : bridges_) {
        std::lock_guard submission(bridge->submission);
        bridge->Revoke("policy");
    }
    candidates_.clear();
    revision_.clear();
}
}
