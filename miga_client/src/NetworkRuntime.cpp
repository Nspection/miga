#include "NetworkRuntimeImpl.h"
#include <sodium/crypto_hash_sha256.h>
#include <sodium/randombytes.h>
#include "runtime/SyntheticDnsWire.h"
#include <fstream>

namespace {
FlowTable::FinPayload DirectFinPayload(const uint8_t* bytes, const PacketView& view) {
    if (view.tuple.protocol != 6 || !(view.tcp.flags & 1) || !view.tcp.payloadLength) return {};
    return {{bytes + view.length - view.tcp.payloadLength, view.tcp.payloadLength},
        [](std::span<const uint8_t> payload, FlowTable::FinDigest& digest) {
            static_assert(FlowTable::FinDigest{}.size() == crypto_hash_sha256_BYTES);
            return crypto_hash_sha256(digest.data(), payload.data(), payload.size()) == 0;
        }};
}

void TranslateDirect(uint8_t* bytes, const PacketView& view, PacketContext& address,
    uint32_t translatedIp, bool source, bool dirty = false) {
    const auto original = source ? view.tuple.localIp : view.tuple.remoteIp;
    const bool transportValid = view.tuple.protocol == 6 ? address.TCPChecksum : address.UDPChecksum;
    if (!dirty && address.IPChecksum && transportValid &&
        miga::v2::TranslateAddress(bytes, view.length, original, translatedIp, source))
        return;
    Write32(bytes + (source ? 12 : 16), translatedIp);
    CalculateChecksums(bytes, view.length, &address);
}

void RejectConnection(const Packet& packet, NetworkPacketIo& io, bool established) {
    const auto& view = packet.view;
    const auto& tuple = view.tuple;
    if (!packet.address.Outbound || tuple.ipv6 || (tuple.protocol != 6 && tuple.protocol != 17)) return;

    std::array<uint8_t, 28 + 60 + 8> reply{};
    auto* data = reply.data();
    const auto* original = packet.bytes->data();
    size_t length;
    if (tuple.protocol == 6) {
        if (established) {
            if ((view.tcp.flags & 0x16) != 0x10) return;
        } else if (!view.syn || (view.tcp.flags & 0x15)) return;
        const auto tcpHeader = size_t(original[view.header + 12] >> 4) * 4;
        const auto payload = static_cast<uint32_t>(view.length - view.header - tcpHeader);
        length = 40;
        data[9] = IPPROTO_TCP;
        Write16(data + 20, tuple.remotePort);
        Write16(data + 22, tuple.localPort);
        if (established) Write32(data + 24, view.tcp.acknowledgment);
        else Write32(data + 28, view.tcp.sequence + payload + 1);
        data[32] = 0x50;
        data[33] = established ? 0x04 : 0x14;
    } else {
        length = 28 + view.header + 8;
        data[9] = IPPROTO_ICMP;
        data[20] = 3;
        data[21] = 1;
        std::copy_n(original, view.header + 8, data + 28);
    }
    data[0] = 0x45;
    data[8] = 64;
    Write16(data + 2, static_cast<uint16_t>(length));
    Write32(data + 12, tuple.remoteIp);
    Write32(data + 16, tuple.localIp);
    PacketContext address{};
    address.Network = packet.address.Network;
    address.link = packet.address.link;
    if (CalculateChecksums(data, length, &address))
        io.SendDirect(data, length, address);
}

constexpr uint16_t BootstrapDnsPort = 53;
constexpr uint16_t BootstrapDnsPayload = 1232;
constexpr size_t MaximumHostsBytes = 1024 * 1024;

bool BootstrapAddress(uint32_t address) {
    return address >= 0x01000000 && address < 0xe0000000 && !SyntheticDnsStore::Contains(address);
}

bool SameIpRules(const IPRule& left, const IPRule& right) {
    return left.ranges6 == right.ranges6 && std::ranges::equal(left.ipRanges, right.ipRanges,
        [](const IPRange& a, const IPRange& b) {return a.startIP == b.startIP && a.endIP == b.endIP;});
}

bool SameDomainRules(const ServerConfig& left, const ServerConfig& right) {
    return left.domainRules == right.domainRules && left.wildcardDomainSuffixes == right.wildcardDomainSuffixes &&
        left.explicitDomainPriority == right.explicitDomainPriority;
}

bool SameRules(const ServerConfig& left, const ServerConfig& right) {
    return SameDomainRules(left, right) && left.processRules == right.processRules &&
        SameIpRules(left.staticIPRule, right.staticIPRule);
}

bool SameDomainPolicy(const Configuration& left, const Configuration& right) {
    if (!left.hasDomainRules && !right.hasDomainRules) return true;
    return left.HasBlocks() == right.HasBlocks() && SameDomainRules(left.blockedRoutes, right.blockedRoutes) &&
        std::ranges::equal(left.servers, right.servers, [](const Server& a, const Server& b) {
            return a.transport->id == b.transport->id && SameDomainRules(a.rules, b.rules);
        });
}

bool SameRoutingPolicy(const Configuration& left, const Configuration& right) {
    return left.fullRoutingServerId == right.fullRoutingServerId && left.dnsResolverEnabled == right.dnsResolverEnabled &&
        left.dnsResolverReserveRange == right.dnsResolverReserveRange &&
        left.dnsResolverReservedThrough == right.dnsResolverReservedThrough &&
        SameRules(left.blockedRoutes, right.blockedRoutes) &&
        std::ranges::equal(left.servers, right.servers, [](const Server& a, const Server& b) {
            return a.transport->id == b.transport->id && SameRules(a.rules, b.rules);
        });
}

bool KeepExistingRoute(const Configuration& config, bool sameDomains, uint32_t ownPid,
    const FlowKey& key, const FlowRoute& route, const OwnerRecord& owner, const RouteEvidence& evidence) {
    const auto matches = [&](const Server* server) {
        return server ? route.kind == FlowRoute::Kind::Tunnel && route.serverId == server->transport->id :
            route.kind == FlowRoute::Kind::Direct;
    };
    const auto process = owner ? owner->owner->process : nullptr;
    const auto name = process ? process->Name() : std::string{};
    if (evidence.synthetic && (!config.dnsResolverEnabled || config.fullRoutingServerId)) return false;
    if (process && (process->pid == 4 || process->pid == ownPid || _stricmp(name.c_str(), "MIGA Agent.exe") == 0))
        return matches(nullptr);
    if (config.BlocksProcess(name) || (!process && (!config.processes.empty() || !config.blockedProcesses.empty())))
        return false;
    if (const auto* server = config.Process(name)) return matches(server);
    if (evidence.synthetic) {
        if (evidence.domain.empty() || config.BlocksDomain(evidence.domain)) return false;
        if (const auto* server = config.Domain(evidence.domain)) return matches(server);
        if (!config.NeedsDirectLookup(nullptr)) return matches(nullptr);
        const auto address = route.kind == FlowRoute::Kind::Direct ? route.translatedIp : route.policyAddress;
        if (!address) return false;
        const bool publicAddress = BootstrapAddress(address) && !Local(address) && (address & 0xffc00000) != 0x64400000;
        if (publicAddress && config.BlocksStatic(address)) return false;
        return matches(publicAddress ? config.Static(address) : nullptr);
    }
    if (key.ipv6 ? config.BlocksStatic(key.dst6) : config.BlocksStatic(key.dstIp)) return false;
    if (const auto* server = key.ipv6 ? config.Static(key.dst6) : config.Static(key.dstIp)) return matches(server);
    if (!key.ipv6 && !config.LegacyDnsMapping()) return matches(nullptr);
    if (!evidence.domain.empty())
        return !config.BlocksDomain(evidence.domain) && matches(config.Domain(evidence.domain));
    return sameDomains && matches(nullptr);
}

std::vector<uint32_t> BootstrapDnsServers() {
    ULONG length = 0;
    if (GetNetworkParams(nullptr, &length) != ERROR_BUFFER_OVERFLOW || !length || length > 1024 * 1024)
        return {};
    std::vector<uint8_t> buffer(length);
    auto* info = reinterpret_cast<FIXED_INFO*>(buffer.data());
    if (GetNetworkParams(info, &length) != NO_ERROR)
        return {};
    std::vector<uint32_t> servers;
    for (const auto* item = &info->DnsServerList; item && servers.size() < 3; item = item->Next) {
        in_addr address{};
        if (inet_pton(AF_INET, item->IpAddress.String, &address) != 1)
            continue;
        const auto ip = ntohl(address.s_addr);
        if (BootstrapAddress(ip) && std::find(servers.begin(), servers.end(), ip) == servers.end())
            servers.push_back(ip);
    }
    return servers;
}

struct BootstrapSocket {
    SOCKET handle = ::socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    ~BootstrapSocket() { if (handle != INVALID_SOCKET) closesocket(handle); }
};

struct BootstrapScope {
    std::atomic<uint64_t>& active;
    explicit BootstrapScope(std::atomic<uint64_t>& tuple, uint64_t key) : active(tuple) {
        active.store(key, std::memory_order_release);
    }
    ~BootstrapScope() { active.store(0, std::memory_order_release); }
};

class BatchScope {
public:
    BatchScope(AsyncTunnelSender& reinject, AsyncTunnelSender& tunnel, Logger* logger)
        : reinject_(reinject), tunnel_(tunnel), logger_(logger) {
        reinject_.BeginBatch();
        tunnel_.BeginBatch();
    }
    ~BatchScope() noexcept { Finish(); }
    BatchScope(const BatchScope&) = delete;
    BatchScope& operator=(const BatchScope&) = delete;

    void Finish() noexcept {
        if (closed_) return;
        closed_ = true;
        try { tunnel_.EndBatch(); } catch (...) { LogCloseFailure(); }
        try { reinject_.EndBatch(); } catch (...) { LogCloseFailure(); }
    }

private:
    void LogCloseFailure() noexcept {
        try {
            if (logger_) logger_->log(LOGGER_LEVEL_ERROR, "network_batch_end_failed");
        } catch (...) {
        }
    }

    AsyncTunnelSender& reinject_;
    AsyncTunnelSender& tunnel_;
    Logger* logger_ = nullptr;
    bool closed_ = false;
};
}

NetworkRuntime::NetworkRuntime(ConfigManager* config, Logger* logger) : impl_(std::make_unique<Impl>(config, logger)) {}
bool NetworkRuntime::IsFullRouting() const {
    const auto configuration = impl_->published.load();
    return configuration && configuration->fullRoutingServerId != 0;
}

void NetworkRuntime::RememberNegotiatedProfiles(std::unordered_set<std::string>& remembered) const {
    if (const auto configuration = impl_->published.load())
        for (const auto& server : configuration->servers) {
            const auto& session = server.transport->session;
            const auto& id = server.rules.credentialId;
            if (session && session->HasNegotiatedUpgrade() && !remembered.count(id) && session->RememberUpgrade(id))
                remembered.insert(id);
        }
}

NetworkRuntime::~NetworkRuntime() = default;
bool NetworkRuntime::StartFromConfig(bool winpk) {
    impl_->restartRules.reset();
    impl_->syntheticUdp.CheckRevision(impl_->initial->GetRevision(), !winpk && impl_->initial->GetDnsResolverEnabled() &&
        impl_->initial->GetFullRoutingProfileId().empty());
    try { if (impl_->Start(winpk)) return true; } catch (...) { impl_->Error("runtime_start_failed", ERROR_NOT_ENOUGH_MEMORY); }
    impl_->Stop();
    return false;
}
bool NetworkRuntime::Start() {
    try { if (impl_->Start(false)) return true; } catch (...) { impl_->Error("runtime_start_failed", ERROR_NOT_ENOUGH_MEMORY); }
    impl_->Stop();
    return false;
}
const char* NetworkRuntime::ProbeCapture() {
    try { return WinpkPacketIo::Probe(); } catch (...) { return "unknown"; }
}
bool NetworkRuntime::CaptureFailed() const { return impl_->packetIo.Failed(); }
bool NetworkRuntime::CaptureReceiving() const { return impl_->packetIo.Receiving(); }
bool NetworkRuntime::CaptureSending() const { return impl_->packetIo.Sending(); }
unsigned long NetworkRuntime::Stop() { return impl_->Stop(); }
unsigned long NetworkRuntime::StartSyntheticGuard() { return impl_->syntheticUdp.Start(); }
unsigned long NetworkRuntime::StopSyntheticGuard() { return impl_->syntheticUdp.Stop(); }
unsigned long NetworkRuntime::Disconnect(const std::string& revision) {
    impl_->syntheticRepliesAllowed.store(false);
    if (HasSyntheticHistory() && !impl_->syntheticUdp.Ready() && impl_->syntheticUdp.Start() != ERROR_SUCCESS)
        impl_->syntheticUdp.Revoke();
    if (impl_->syntheticUdp.Ready()) {
        try { impl_->syntheticUdp.Handoff(revision); }
        catch (...) { impl_->syntheticUdp.Revoke(); }
    }
    const auto error = impl_->Stop();
    return error == ERROR_SUCCESS && HasSyntheticHistory() && !impl_->syntheticUdp.Ready() ? ERROR_NOT_READY : error;
}
bool NetworkRuntime::HasSyntheticGuard() const { return impl_->syntheticUdp.Open(); }
bool NetworkRuntime::HasSyntheticHistory() const { return impl_->syntheticDns.LastAllocated() != 0; }
void NetworkRuntime::RevokeSyntheticUdp() { impl_->syntheticUdp.Revoke(); }
void NetworkRuntime::EnableServiceHistory() {
    impl_->syntheticDns.EnableServiceHistory();
    impl_->serviceHistory = true;
}
bool NetworkRuntime::ReloadConfig(const std::string& path, std::string* revision) { return impl_->Reload(path, revision); }
bool NetworkRuntime::IsRunning() const { return impl_->running.load() && WaitForSingleObject(impl_->stop, 0) == WAIT_TIMEOUT; }

NetworkRuntime::Impl::Impl(ConfigManager* source, Logger* output) : initial(source), logger(output), syntheticDns(output) {
    packetIo.tunnel.SetSubmissionHandler([this](auto packets, auto submitted) {outboundDelay.Record(packets, submitted);});
    packetIo.reinject.SetSubmissionHandler([this](auto packets, auto submitted) {inboundDelay.Record(packets, submitted);});
    packetIo.winpkOutbound = [this](auto packets, auto submitted) {outboundDelay.Record(packets, submitted);};
    packetIo.winpkInbound = [this](auto packets, auto submitted) {inboundDelay.Record(packets, submitted);};
    packetIo.captureLost = [this] {
        Halt();
        logger->log(LOGGER_LEVEL_ERROR,
            std::string("winpk_capture_lost reason=") + packetIo.winpk.Diagnostic());
    };
}

void NetworkRuntime::Impl::PacketDelays::Record(std::span<const AsyncTunnelSender::Timing> packets,
    Clock::time_point submitted) {
    for (const auto& packet : packets) {
        const auto elapsed = submitted - packet.received;
        const auto micros = static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::microseconds>(elapsed).count());
        if (packet.waitedForRoute) {
            ++waited;
            if (elapsed > std::chrono::milliseconds(100)) ++waitedOver100;
            if (micros > waitedMaxMicros) {
                waitedMaxMicros = micros;
                waitedPeak = packet.stages;
                waitedPeak.Switch(PacketStages::Count, submitted);
            }
        } else {
            ++samples;
            if (elapsed > std::chrono::milliseconds(50)) ++over50;
            if (micros > maxMicros) {
                maxMicros = micros;
                knownPeak = packet.stages;
                knownPeak.Switch(PacketStages::Count, submitted);
            }
        }
    }
}

NetworkRuntime::Impl::~Impl() { Stop(); if (stop) CloseHandle(stop); }

void NetworkRuntime::Impl::Error(const char* event, DWORD code) {
    logger->log(LOGGER_LEVEL_ERROR, std::string(event) + " win32_error=" + std::to_string(code));
}

void NetworkRuntime::Impl::ReceiveError(const char* event, DWORD error) {
    if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT && (error == ERROR_OPERATION_ABORTED || error == ERROR_NO_DATA)) return;
    Error(event, error);
}

std::string NetworkRuntime::Impl::Ip(uint32_t ip) {
    return std::to_string(ip >> 24) + "." + std::to_string((ip >> 16) & 255) + "." +
        std::to_string((ip >> 8) & 255) + "." + std::to_string(ip & 255);
}

std::string NetworkRuntime::Impl::Describe(const SocketTuple& tuple) {
    if (tuple.ipv6) {
        char local[INET6_ADDRSTRLEN]{}, remote[INET6_ADDRSTRLEN]{};
        inet_ntop(AF_INET6, tuple.local6.data(), local, sizeof(local));
        inet_ntop(AF_INET6, tuple.remote6.data(), remote, sizeof(remote));
        return " protocol=" + std::to_string(tuple.protocol) + " local=[" + local + "]:" +
            std::to_string(tuple.localPort) + " remote=[" + remote + "]:" + std::to_string(tuple.remotePort);
    }
    return " protocol=" + std::to_string(tuple.protocol) + " local=" + Ip(tuple.localIp) + ":" +
        std::to_string(tuple.localPort) + " remote=" + Ip(tuple.remoteIp) + ":" + std::to_string(tuple.remotePort);
}

std::string NetworkRuntime::Impl::Describe(const PacketView& packet, const PacketContext& address) {
    return Describe(packet.tuple) + " outbound=" + std::to_string(address.Outbound) +
        " packet_timestamp_qpc=" + std::to_string(address.Timestamp) + " tcp_flags=" + std::to_string(packet.tcp.flags) +
        " sequence=" + std::to_string(packet.tcp.sequence) + " ack=" + std::to_string(packet.tcp.acknowledgment);
}

void NetworkRuntime::Impl::Halt() {
    SetEvent(stop);
    networkCommands.Close(); classifierCommands.Close(); windowsCommands.Close(); socketCommands.Close();
}

void NetworkRuntime::Impl::SeedSockets(bool verifyExistingIpv4) {
    LARGE_INTEGER timestamp{}; QueryPerformanceCounter(&timestamp);
    uint64_t endpoint = 0;
    std::vector<SocketTuple> existingTcp;
    for (bool udp : {false, true}) {
        WindowsSnapshot snapshot;
        const auto error = snapshot.Read(udp);
        if (error != NO_ERROR) Error("socket_snapshot_failed", error);
        for (const auto& item : snapshot.entries) {
            auto identity = processes.Get(item.pid, LoadWindowsProcessIdentity);
            if (!identity->isAlive()) continue;
            const auto now = Clock::now();
            directory.Observe(item.tuple, std::make_shared<const SocketOwner>(SocketOwner{
                identity, ++endpoint, timestamp.QuadPart, true}), now);
            if (!udp) existingTcp.push_back(item.tuple);
        }
    }
    QueryPerformanceCounter(&timestamp);
    for (const auto& tuple : existingTcp)
        if (!SyntheticAddress(tuple.remoteIp)) flows.Seed(tuple, timestamp.QuadPart, Clock::now(), verifyExistingIpv4);
}

void NetworkRuntime::Impl::ConfigureProbes() {
    directory.SetProbeHandler([this](std::vector<SocketDirectory::Probe> batch) {
        return windowsCommands.TryPush([this, batch = std::move(batch)] {
            WindowsSnapshot snapshot; const auto error = snapshot.Read(false);
            const auto index = snapshot.MakeIndex();
            std::vector<std::optional<bool>> results; results.reserve(batch.size());
            for (const auto& probe : batch)
                results.push_back(snapshot.Contains(index, probe.record->tuple, probe.record->owner->process));
            if (error != NO_ERROR) Error("tcp_snapshot_failed", error);
            socketCommands.Push([this, batch, results] {
                for (size_t i = 0; i < batch.size(); ++i) directory.Probed(batch[i], results[i], Clock::now());
            });
        });
    });
    flows.SetProbeHandler([this](std::vector<FlowTable::Probe> batch) {
        return windowsCommands.TryPush([this, batch = std::move(batch)] {
            WindowsSnapshot snapshot; const auto error = snapshot.Read(false);
            const auto index = snapshot.MakeIndex();
            std::vector<std::optional<bool>> results; results.reserve(batch.size());
            for (const auto& probe : batch) {
                SocketTuple tuple{probe.key.proto, probe.key.srcIp, probe.key.srcPort, probe.key.dstIp, probe.key.dstPort,
                    probe.key.ipv6, probe.key.src6, probe.key.dst6};
                results.push_back(snapshot.Contains(index, tuple, probe.owner->owner->process));
            }
            if (error != NO_ERROR) Error("tcp_snapshot_failed", error);
            networkCommands.Push([this, batch, results] {
                for (size_t i = 0; i < batch.size(); ++i) flows.Probed(batch[i], results[i], Clock::now());
            });
        });
    });
}

void NetworkRuntime::Impl::Drop(const char* reason, const char* detail) {
    if (!logger->isEnabled(LOGGER_LEVEL_WARNING)) return;
    ++dropped;
    auto& sample = dropSamples[detail ? std::string(reason) + " detail=" + detail : std::string(reason)];
    if (!sample.count++) sample.first = std::chrono::system_clock::now();
    logger->recordWarning(NetworkWarning::RoutingDrop);
    logger->logLazy(LOGGER_LEVEL_DEBUG, [&] {return std::string("routing_drop reason=") + reason;});
}

uint64_t NetworkRuntime::Impl::BootstrapDnsKey(const SocketTuple& tuple) {
    return uint64_t(tuple.remoteIp) << 16 | tuple.localPort;
}

std::optional<uint32_t> NetworkRuntime::Impl::BootstrapHosts(std::string_view contents, std::string_view name) {
    if (contents.starts_with("\xef\xbb\xbf"))
        contents.remove_prefix(3);
    while (!contents.empty()) {
        const auto newline = contents.find('\n');
        auto line = contents.substr(0, newline);
        contents.remove_prefix(newline == std::string_view::npos ? contents.size() : newline + 1);
        line = line.substr(0, line.find('#'));
        const auto token = [&] {
            const auto first = line.find_first_not_of(" \t\r");
            if (first == std::string_view::npos) {
                line = {};
                return std::string_view{};
            }
            line.remove_prefix(first);
            const auto end = line.find_first_of(" \t\r");
            const auto value = line.substr(0, end);
            line.remove_prefix(value.size());
            return value;
        };
        const auto ip = token();
        if (ip.empty() || ip.size() >= INET_ADDRSTRLEN)
            continue;
        in_addr address{};
        if (inet_pton(AF_INET, std::string(ip).c_str(), &address) != 1 || !BootstrapAddress(ntohl(address.s_addr)))
            continue;
        for (auto alias = token(); !alias.empty(); alias = token()) {
            if (NormalizeSyntheticDnsName(alias) == name)
                return ntohl(address.s_addr);
        }
    }
    return std::nullopt;
}

std::vector<uint32_t> NetworkRuntime::Impl::ResolveBootstrapIpv4(std::string_view host) {
    const auto name = NormalizeSyntheticDnsName(host);
    if (!name)
        return {};
    wchar_t systemDirectory[MAX_PATH]{};
    const auto size = GetSystemDirectoryW(systemDirectory, MAX_PATH);
    if (size && size < MAX_PATH) {
        const auto hostsPath = std::filesystem::path(systemDirectory) / L"drivers" / L"etc" / L"hosts";
        std::ifstream hosts(hostsPath, std::ios::binary | std::ios::ate);
        const auto length = hosts.tellg();
        if (length >= 0 && length <= static_cast<std::streamoff>(MaximumHostsBytes)) {
            std::string contents(static_cast<size_t>(length), '\0');
            hosts.seekg(0);
            if (hosts.read(contents.data(), static_cast<std::streamsize>(contents.size()))) {
                if (const auto address = BootstrapHosts(contents, *name))
                    return {*address};
            }
        }
    }

    std::lock_guard lock(bootstrapDnsMutex);
    for (const auto server : BootstrapDnsServers()) {
        if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT)
            break;
        BootstrapSocket channel;
        if (channel.handle == INVALID_SOCKET)
            continue;
        const BOOL exclusive = TRUE;
        const DWORD timeout = 1250;
        sockaddr_in local{}; local.sin_family = AF_INET;
        sockaddr_in destination{}; destination.sin_family = AF_INET;
        destination.sin_port = htons(BootstrapDnsPort);
        destination.sin_addr.s_addr = htonl(server);
        if (setsockopt(channel.handle, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, reinterpret_cast<const char*>(&exclusive),
                sizeof(exclusive)) != 0 ||
            setsockopt(channel.handle, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&timeout),
                sizeof(timeout)) != 0 ||
            bind(channel.handle, reinterpret_cast<const sockaddr*>(&local), sizeof(local)) != 0 ||
            connect(channel.handle, reinterpret_cast<const sockaddr*>(&destination), sizeof(destination)) != 0)
            continue;
        int localSize = sizeof(local);
        if (getsockname(channel.handle, reinterpret_cast<sockaddr*>(&local), &localSize) != 0 || !local.sin_port)
            continue;
        const BootstrapScope direct(bootstrapDnsTuple, BootstrapDnsKey({17, ntohl(local.sin_addr.s_addr),
            ntohs(local.sin_port), server, BootstrapDnsPort}));
        uint16_t id = 0;
        randombytes_buf(&id, sizeof(id));
        const auto query = BuildSyntheticDnsQuery(*name, 1, id, BootstrapDnsPayload);
        if (query.empty() || send(channel.handle, reinterpret_cast<const char*>(query.data()), static_cast<int>(query.size()), 0)
            != static_cast<int>(query.size()))
            continue;
        std::array<uint8_t, BootstrapDnsPayload> response{};
        const auto received = recv(channel.handle, reinterpret_cast<char*>(response.data()), static_cast<int>(response.size()), 0);
        if (received < 12 || Read16(response.data()) != id)
            continue;
        const auto parsed = ReadSyntheticDnsResponse(std::span(response).first(static_cast<size_t>(received)));
        if (!parsed || parsed->name != *name)
            continue;
        std::vector<uint32_t> addresses;
        for (const auto& [address, ttl] : parsed->addresses)
            if (BootstrapAddress(address) && std::find(addresses.begin(), addresses.end(), address) == addresses.end()) {
                addresses.push_back(address);
                if (addresses.size() == 4) break;
            }
        if (!addresses.empty())
            return addresses;
    }
    return {};
}

std::vector<uint32_t> NetworkRuntime::Impl::ControlEntryAddresses(std::string_view host, const std::string& profile) {
    if (!running.load() || host.empty())
        return {};
    if (host.back() == '.') host.remove_suffix(1);
    const auto name = NormalizeSyntheticDnsName(host);
    if (!name)
        return {};
    in_addr ipv4{};
    const auto numeric = inet_pton(AF_INET, name->c_str(), &ipv4) == 1;
    if (profile.empty()) {
        if (numeric) {
            const auto address = ntohl(ipv4.s_addr);
            return BootstrapAddress(address) ? std::vector<uint32_t>{address} : std::vector<uint32_t>{};
        }
        return ResolveBootstrapIpv4(*name);
    }
    const auto active = published.load();
    std::optional<uint32_t> address;
    if (active) for (const auto& server : active->servers) {
        if (server.rules.profileId != profile)
            continue;
        auto configuredHost = std::string_view(server.rules.serverIP);
        if (!configuredHost.empty() && configuredHost.back() == '.') configuredHost.remove_suffix(1);
        if (address || NormalizeSyntheticDnsName(configuredHost) != name ||
            !server.transport->session || server.transport->session->Status() != "ready")
            return {};
        const auto peer = ntohl(server.transport->destination);
        if (!BootstrapAddress(peer) || (numeric && peer != ntohl(ipv4.s_addr)))
            return {};
        address = peer;
    }
    return address && running.load() && published.load() == active ?
        std::vector<uint32_t>{*address} : std::vector<uint32_t>{};
}

std::shared_ptr<Configuration> NetworkRuntime::Impl::Prepare(const std::vector<ServerConfig>& servers, const ServerConfig& blockedRules, uint16_t mss, int level,
    const std::string& fullRoutingProfileId, bool dnsResolverEnabled, uint32_t dnsResolverReservedThrough, const std::shared_ptr<const Configuration>& previous, std::unordered_map<size_t, TunnelRouteCache::Route>& ready) {
    auto result = std::make_shared<Configuration>();
    result->version = ++nextConfiguration; result->mss = mss; result->logLevel = level;
    result->dnsResolverEnabled = dnsResolverEnabled && fullRoutingProfileId.empty();
    result->dnsResolverReserveRange = dnsResolverReservedThrough != 0;
    result->dnsResolverReservedThrough = dnsResolverReservedThrough;
    std::unordered_set<size_t> reused;
    std::vector<std::shared_ptr<Transport>> newTransports;
    auto newSessions = std::make_shared<std::vector<std::weak_ptr<ClientSession>>>();
    for (const auto& rules : servers) {
        std::shared_ptr<Transport> transport;
        if (previous) for (const auto& old : previous->servers) {
            if (reused.count(old.transport->id)) continue;
            const bool negotiatedVersionMatches = old.transport->session && old.transport->session->MatchesUpgrade(rules);
            if (old.rules.SameTransport(rules, negotiatedVersionMatches)) { transport = old.transport; break; }
        }
        if (!transport) {
            transport = std::make_shared<Transport>();
            transport->id = ++nextServer;
            in_addr address{};
            if (!rules.mirrorId.empty() && !rules.mirror) return {};
            const auto& endpoint = rules.mirror ? rules.mirror->serverIP : rules.serverIP;
            if (inet_pton(AF_INET, endpoint.c_str(), &address) != 1) {
                if (dnsResolverReservedThrough || (previous && previous->dnsResolverReserveRange)) {
                    const auto resolved = ResolveBootstrapIpv4(endpoint);
                    if (resolved.empty()) { Error("tunnel_endpoint_dns_failed", WSAHOST_NOT_FOUND); return {}; }
                    address.s_addr = htonl(resolved.front());
                } else {
                    addrinfo hint{}; hint.ai_family = AF_INET; hint.ai_socktype = SOCK_DGRAM;
                    addrinfo* resolved = nullptr;
                    if (getaddrinfo(endpoint.c_str(), nullptr, &hint, &resolved) != 0) return {};
                    address = reinterpret_cast<sockaddr_in*>(resolved->ai_addr)->sin_addr;
                    freeaddrinfo(resolved);
                }
            }
            transport->destination = address.s_addr;
            transport->reservation = ::socket(AF_INET, SOCK_DGRAM, 0);
            if (transport->reservation == INVALID_SOCKET) return {};
            BOOL exclusive = TRUE;
            if (setsockopt(transport->reservation, SOL_SOCKET, SO_EXCLUSIVEADDRUSE,
                reinterpret_cast<const char*>(&exclusive), sizeof(exclusive)) != 0) return {};
            sockaddr_in local{}; local.sin_family = AF_INET;
            if (bind(transport->reservation, reinterpret_cast<sockaddr*>(&local), sizeof(local)) != 0) return {};
            int length = sizeof(local);
            if (getsockname(transport->reservation, reinterpret_cast<sockaddr*>(&local), &length) != 0) return {};
            transport->localPort = ntohs(local.sin_port);
        }
        TunnelRouteCache::Route route;
        const auto error = windowsRoutes.Resolve(transport->destination, route);
        if (error != NO_ERROR) Error("tunnel_route_failed", error);
        if (!transport->session) {
            if (!rules.provider) return {};
            transport->session = rules.provider->create(rules, transport->destination, transport->reservation);
            if (!transport->session) return {};
            transport->session->SetMaximumPayload(route.mtu > 28 ? route.mtu - 28 : 0);
            newTransports.push_back(transport);
            newSessions->push_back(transport->session);
        }
        ready.emplace(transport->id, route);
        reused.insert(transport->id);
        if (!fullRoutingProfileId.empty() && rules.profileId == fullRoutingProfileId)
            result->fullRoutingServerId = transport->id;
        result->servers.push_back({rules, std::move(transport)});
    }
    if (previous && !newSessions->empty()) preparingSessions.store(newSessions);
    for (const auto& transport : newTransports) {
        const std::weak_ptr<Transport> source=transport;
        transport->session->onPacket=[this,source](Buffer packet){
            networkCommands.TryPush([this,source,packet=std::move(packet)]() mutable {
                const auto current=source.lock();
                if(!current||!config)return;
                const auto* remote=config->ById(current->id);
                if(!remote||remote->transport!=current)return;
                PacketContext address{};
                LARGE_INTEGER timestamp{};
                QueryPerformanceCounter(&timestamp);
                address.Timestamp=timestamp.QuadPart;
                Deliver(remote,{packet.data(),packet.size()}, {},address,Clock::now());
            });
        };
        if (!transport->session->Start(ntohl(ready.at(transport->id).path.source))) return {};
    }
    result->blockedRoutes = blockedRules;
    result->Index();
    return result;
}

void NetworkRuntime::Impl::RefreshRoutes() {
    auto current = published.load();
    if (!current) {routeRefreshPending.store(false); return;}
    std::unordered_map<size_t, TunnelRouteCache::Route> updates;
    for (const auto& server : current->servers) {
        auto& route = routeCache[server.transport->id];
        const auto error = windowsRoutes.Resolve(server.transport->destination, route);
        if (error != NO_ERROR) Error("tunnel_route_failed", error);
        updates.emplace(server.transport->id, route);
    }
    routeCache = updates;
    networkCommands.Push([this, version = current->version, updates = std::move(updates)]() mutable {
        if (config && config->version == version) {
            ApplyRoutes(*config, std::move(updates));
            ResumeRoutes();
        }
    });
    routeRefreshPending.store(false);
}

void NetworkRuntime::Impl::ApplyRoutes(const Configuration& current, std::unordered_map<size_t, TunnelRouteCache::Route> updates) {
    for (const auto& server : current.servers) {
        const auto next = updates.find(server.transport->id);
        if (next == updates.end() || !server.transport->session) continue;
        auto& route = next->second;
        const auto previous = routes.find(server.transport->id);
        if (previous != routes.end()) {
            const auto& old = previous->second;
            if (route.revision < old.revision || (route.revision == old.revision && route.checked < old.checked))
                route = old;
            if (!route.mtu)
                route.path = old.path;
            else if (old.path.source && route.path != old.path)
                server.transport->session->RequestResume();
        }
        server.transport->session->SetMaximumPayload(route.mtu > 28 ? route.mtu - 28 : 0);
    }
    routes = std::move(updates);
}

void NetworkRuntime::Impl::QueueRouteRefresh() {
    if (!routeRefreshPending.exchange(true) && !windowsCommands.TryPush([this] {RefreshRoutes();}))
        routeRefreshPending.store(false);
}

void NetworkRuntime::Impl::FlushDns(const std::shared_ptr<const Configuration>& current,
    SyntheticDnsResolver::Outputs output) {
    auto wakeups = syntheticDns.TakeWakeups();
    if (output.empty() && wakeups.empty()) return;
    networkCommands.Push([this, current, output = std::move(output), wakeups = std::move(wakeups)] {
        if (prepared || config != current) return;
        for (const auto& item : output) SendDns(item);
        for (auto ip : wakeups) RetrySynthetic(ip);
    });
}

DWORD NetworkRuntime::Impl::DnsWait() {
    if (!dns.Pending() && !syntheticDns.Pending()) return INFINITE;
    const auto now = Clock::now();
    if (now >= nextDnsPoll || now >= syntheticDns.NextDeadline()) {
        const auto current = published.load();
        if (!current) return INFINITE;
        SyntheticDnsResolver::Outputs output;
        syntheticDns.SetNetworkRevision(windowsRoutes);
        syntheticDns.Cleanup(now, *current, buffers, output);
        if (now >= nextDnsPoll) {
            nextDnsPoll = now + std::chrono::milliseconds(250);
            dns.Poll(*current, now, output);
        }
        FlushDns(current, std::move(output));
        if (!dns.Pending() && !syntheticDns.Pending()) return INFINITE;
    }
    auto deadline = (std::min)(nextDnsPoll, syntheticDns.NextDeadline());
    const auto delay = std::chrono::ceil<std::chrono::milliseconds>(deadline - Clock::now()).count();
    return delay > 0 ? static_cast<DWORD>(delay) : 0;
}

void NetworkRuntime::Impl::SendDns(const DnsClassifier::Output& item) {
    if (!item.ticket) {
        if (item.syntheticAnswerRevision &&
            (item.syntheticPolicyVersion != windowsRoutes.DnsPolicyVersion() ||
             windowsRoutes.FakeIpRoute() != false ||
             item.syntheticAnswerRevision != windowsRoutes.Revision())) return;
        if (item.syntheticAnswerRevision && serviceHistory && !syntheticRepliesAllowed.load()) return;
        if (item.syntheticAnswerRevision && serviceHistory && !syntheticUdp.Ready()) {
            if (const auto error = syntheticUdp.Start(); error != ERROR_SUCCESS) {
                Error("synthetic_address_guard_open_failed", error);
                return;
            }
            if (!syntheticRepliesAllowed.load() || item.syntheticPolicyVersion != windowsRoutes.DnsPolicyVersion() ||
                item.syntheticAnswerRevision != windowsRoutes.Revision()) return;
        }
        Send(item.packet, item.route, true);
        return;
    }
    const auto& packet = item.packet;
    const auto& route = item.route;
    if (Clock::now() >= item.ticket->expires) return;
    // Registered DNS has its own deadline and retry. Never enqueue it in the
    // longer interface/session queues, even if readiness changed since Query.
    const bool systemDns = PreserveSystemDns(packet.bytes->data(), packet.view, packet.address.Network.IfIdx);
    const bool currentDns = (!item.ticket->syntheticPolicyVersion ||
        item.ticket->syntheticPolicyVersion == windowsRoutes.DnsPolicyVersion()) &&
        (!item.ticket->networkRevision || item.ticket->networkRevision == windowsRoutes.Revision()) &&
        (!item.ticket->syntheticInternal || !systemDns);
    if (currentDns && route.kind == FlowRoute::Kind::Direct) {
        auto address = packet.address;
        auto bytes = packet.bytes->data();
        CalculateChecksums(bytes, packet.view.length, &address);
        if (packetIo.SendDirectConfirmed(bytes, packet.view.length, address)) return;
    } else if (auto server = config->ById(route.serverId); currentDns && !systemDns && server && server->transport->ReadyForDns()) {
        auto ready = routes.find(route.serverId);
        if (ready != routes.end() && ready->second.mtu && ready->second.revision == windowsRoutes.Revision()) {
            if (Transmit(packet.bytes->data(), packet.view, packet.address, route, true, *server, ready->second,
                {packet.captured, packet.waitedForRoute, packet.stages}, true)) return;
        } else QueueRouteRefresh();
    }
    if (!classifierCommands.TryPush([this, current = config, ticket = item.ticket] {
        if (published.load() != current) return;
        SyntheticDnsResolver::Outputs output;
        if (ticket->synthetic) {
            syntheticDns.SetNetworkRevision(windowsRoutes);
            syntheticDns.Failed(ticket, buffers, output, Clock::now());
        }
        else if (auto reply = dns.Failed(ticket)) output.push_back({std::move(*reply), {}});
        FlushDns(current, std::move(output));
    })) Drop("dns_failure_queue_full");
}

bool NetworkRuntime::Impl::SendDirectWithSyntheticProof(const uint8_t* bytes, size_t size, const PacketContext& address,
    const SocketTuple& tuple, uint32_t translated, const AsyncTunnelSender::Timing* timing,
    uint64_t generation, const OwnerRecord& owner) {
    auto original = tuple;
    if (!address.Outbound) original.remoteIp = translated;
    const auto proof = translated ? syntheticUdp.Proof(original, address.Outbound ? translated : tuple.remoteIp,
        address.Timestamp, generation, owner) : 0;
    if (!proof) return packetIo.SendDirect(bytes, size, address, timing);
    return packetIo.ReinjectObserved(bytes, size, &address, 1,
        [this, original, proof, outbound = address.Outbound](bool success) {
            if (success) syntheticUdp.Confirm(original, proof, outbound);
        }, timing, true);
}

void NetworkRuntime::Impl::SendSyntheticDirectTcp(const uint8_t* bytes, size_t size, const PacketView& view,
    const PacketContext& address, uint32_t fake, const FlowTable::FinPayload& payload, uint64_t deferredGeneration,
    const AsyncTunnelSender::Timing* timing, bool pinned) {
    auto tuple = address.Outbound ? view.tuple : view.IncomingTuple();
    tuple.remoteIp = fake;
    if (!deferredGeneration && address.Outbound && (view.tcp.flags & 0x16) == 0x10 && flows.HasPendingPeerFin(tuple))
        packetIo.reinject.Reap();
    if (deferredGeneration && !address.Outbound && (view.tcp.flags & 0x16) == 0x10 && flows.HasPendingClientFin(tuple))
        packetIo.reinject.Reap();
    std::optional<FlowTable::SyntheticDirectDelivery> delivery;
    const auto send = flows.PrepareSyntheticDirectSend(tuple, view, address, payload, deferredGeneration, pinned, delivery);
    // Reinjection callbacks run on the network thread and do not replace flows.
    const bool submitted = delivery ? packetIo.ReinjectObserved(bytes, size, &address, 1,
        [this, delivery = *delivery](bool success) { flows.CompleteSyntheticDirectDelivery(delivery, success); }, timing, true)
        : packetIo.SendDirect(bytes, size, address, timing);
    if (submitted) flows.ConfirmSyntheticDirectPacket(send, tuple, view, address, deferredGeneration != 0);
}

void NetworkRuntime::Impl::Maintenance() {
    size_t ticks = 0;
    while (WaitForSingleObject(stop, 1000) == WAIT_TIMEOUT) {
        socketCommands.TryPush([this] {directory.Cleanup(Clock::now());});
        classifierCommands.TryPush([this] {
            if (auto current = published.load(); current && dns.Pending()) {
                SyntheticDnsResolver::Outputs out;
                dns.Poll(*current, Clock::now(), out);
                FlushDns(current, std::move(out));
            }
            dns.Cleanup(Clock::now());
            const auto overflow = dns.TakeOverflows();
            if (overflow) logger->log(LOGGER_LEVEL_WARNING, "dns_capacity_exceeded count=" + std::to_string(overflow));
        });
        QueueRouteRefresh();
        if (syntheticDns.Port()) windowsCommands.TryPush([this] { windowsRoutes.RefreshDnsPolicyVersion(); });
        if (++ticks % 30 == 0) windowsCommands.TryPush([this] {processes.Cleanup();});
        networkCommands.TryPush([this] {
            flows.Cleanup(Clock::now());
            if (packetIo.ReaderCount() == 1 && Clock::now() >= refreshAfter) {
                refreshAfter = Clock::now() + std::chrono::seconds(5);
                UpdateReader(*config);
            }
            Summary();
        });
    }
}

void NetworkRuntime::Impl::Summary() {
    const auto now = Clock::now();
    if (now - lastSummary < std::chrono::seconds(5)) return;
    lastSummary = now;
    const auto tunnelSends = packetIo.tunnel.TakeCounters();
    const auto reinjections = packetIo.reinject.TakeCounters();
    const auto rejected = tunnelSends.overflowSubmissions + reinjections.overflowSubmissions;
    if (rejected) logger->log(LOGGER_LEVEL_WARNING, "send_pool_full rejected_submissions=" + std::to_string(rejected) +
        " rejected_packets=" + std::to_string(tunnelSends.overflowPackets + reinjections.overflowPackets) +
        " tunnel_submissions=" + std::to_string(tunnelSends.overflowSubmissions) +
        " tunnel_packets=" + std::to_string(tunnelSends.overflowPackets) +
        " reinject_submissions=" + std::to_string(reinjections.overflowSubmissions) +
        " reinject_packets=" + std::to_string(reinjections.overflowPackets));
    const auto failed = tunnelSends.failedSubmissions + reinjections.failedSubmissions;
    if (failed) logger->log(LOGGER_LEVEL_WARNING, "send_failures failed_submissions=" + std::to_string(failed) +
        " failed_packets=" + std::to_string(tunnelSends.failedPackets + reinjections.failedPackets) +
        " tunnel_submissions=" + std::to_string(tunnelSends.failedSubmissions) +
        " tunnel_packets=" + std::to_string(tunnelSends.failedPackets) +
        " reinject_submissions=" + std::to_string(reinjections.failedSubmissions) +
        " reinject_packets=" + std::to_string(reinjections.failedPackets));
    const auto ownerFailures = directory.TakeCapacityFailures();
    if (ownerFailures) logger->log(LOGGER_LEVEL_WARNING, "socket_owner_capacity count=" + std::to_string(ownerFailures));
    for (const auto& entry : dropSamples)
        logger->log(LOGGER_LEVEL_WARNING, "runtime_drop reason=" + std::string(entry.first) +
            " count=" + std::to_string(entry.second.count), entry.second.first);
    dropSamples.clear();
    if (dnsObservationsLost) {
        logger->log(LOGGER_LEVEL_WARNING, "dns_observation_rejected count=" + std::to_string(dnsObservationsLost));
        dnsObservationsLost = 0;
    }
    const auto queueDelay = [&](auto& queue, const char* name) {
        const auto delay = queue.TakeDelay();
        if (delay.count) logger->log(LOGGER_LEVEL_WARNING, std::string("runtime_queue_delay queue=") + name +
            " count=" + std::to_string(delay.count) + " max_wait_ms=" + std::to_string(delay.maxMs) +
            " max_queue_depth_at_pop=" + std::to_string(delay.maxDepth));
    };
    queueDelay(networkCommands, "NETWORK_COMMAND"); queueDelay(classifierCommands, "CLASSIFIER");
    queueDelay(windowsCommands, "WINDOWS"); queueDelay(socketCommands, "SOCKET_COMMAND");
    const auto logDelay = [&](const char* direction, PacketDelays& counters) {
        if (!counters.samples && !counters.waited) return;
        logger->logLazy(counters.over50 || counters.waitedOver100 ? LOGGER_LEVEL_WARNING : LOGGER_LEVEL_INFO, [&] {
            const auto breakdown = [](const char* prefix, const PacketStages& peak, uint64_t total) {
                std::string result;
                if (!total) return result;
                static constexpr const char* names[] = {"flow_queue", "owner_wait", "classifier_queue",
                    "classification", "dns_wait", "interface_route_wait", "session_wait", "send_wait"};
                static_assert(std::size(names) == PacketStages::Count);
                for (size_t i = 0; i < peak.us.size(); ++i) {
                    if (!peak.us[i]) continue;
                    result += std::string(" ") + prefix + names[i] + "_us=" + std::to_string(peak.us[i]);
                    total -= (std::min)(total, uint64_t(peak.us[i]));
                }
                return result + " " + prefix + "other_us=" + std::to_string(total);
            };
            return std::string("tunnel_packet_delay direction=") + direction +
                " submitted=" + std::to_string(counters.samples) +
                " max_us=" + std::to_string(counters.maxMicros) +
                " over_50ms=" + std::to_string(counters.over50) +
                " waited_for_classification=" + std::to_string(counters.waited) +
                " waited_max_us=" + std::to_string(counters.waitedMaxMicros) +
                " waited_over_100ms=" + std::to_string(counters.waitedOver100) +
                breakdown("peak_", counters.knownPeak, counters.maxMicros) +
                breakdown("waited_peak_", counters.waitedPeak, counters.waitedMaxMicros);
        });
        counters = {};
    };
    logDelay("outbound", outboundDelay);
    logDelay("inbound", inboundDelay);
    logger->logLazy(LOGGER_LEVEL_DEBUG, [&] {
        return "runtime_counters captured=" + std::to_string(captured.exchange(0)) +
            " direct=" + std::to_string(reinjections.directCompleted) +
            " direct_selected=" + std::to_string(reinjections.directSelected) +
            " direct_submitted=" + std::to_string(reinjections.directSubmitted) +
            " tunnel=" + std::to_string(sentTunnel.exchange(0)) +
            " deferred=" + std::to_string(deferred.exchange(0)) + " dropped=" + std::to_string(dropped.exchange(0));
    });
    logger->flushWarnings();
}

void NetworkRuntime::Impl::SocketLoop() {
    WinDivertRead receive(api);
    receive.handle = socket;
    if (!receive.operation.hEvent) {Halt(); return;}
    bool active = false, ready = false;
    HANDLE events[]{stop, receive.operation.hEvent, socketCommands.Event()};
    while (WaitForSingleObject(stop, 0) == WAIT_TIMEOUT) {
        std::function<void()> command;
        for (size_t i = 0; i < 32 && socketCommands.Pop(command); ++i) {command(); command = {};}
        if (!active) {
            ResetEvent(receive.operation.hEvent);
            receive.addressLength = static_cast<UINT>(sizeof(receive.addresses));
            if (api.receive(socket, nullptr, 0, nullptr, 0, receive.addresses.data(),
                &receive.addressLength, &receive.operation)) ready = true;
            else if (GetLastError() == ERROR_IO_PENDING) active = receive.pending = true;
            else {ReceiveError("socket_receive_failed", GetLastError()); break;}
        }
        if (active && WaitForSingleObject(receive.operation.hEvent, 0) == WAIT_OBJECT_0) {
            DWORD bytes = 0;
            if (!api.result(socket, &receive.operation, &bytes, FALSE)) {ReceiveError("socket_receive_failed", GetLastError()); break;}
            active = receive.pending = false; ready = true;
        }
        if (ready) {
            ready = false;
            if (!receive.addressLength || receive.addressLength > sizeof(receive.addresses) ||
                receive.addressLength % sizeof(WINDIVERT_ADDRESS)) {Error("socket_batch_invalid", ERROR_INVALID_DATA); break;}
            std::vector<uint32_t> changed;
            for (size_t i = 0; i < receive.addressLength / sizeof(WINDIVERT_ADDRESS); ++i) {
                const auto& address = receive.addresses[i];
                if (address.Socket.Protocol != 6 && address.Socket.Protocol != 17) continue;
                SocketTuple tuple{address.Socket.Protocol, address.Socket.LocalAddr[0], address.Socket.LocalPort,
                    address.Socket.RemoteAddr[0], address.Socket.RemotePort};
                if (address.IPv6) {
                    tuple.ipv6 = true;
                    tuple.localIp = tuple.remoteIp = 0;
                    for (size_t word = 0; word < 4; ++word) {
                        Write32(tuple.local6.data() + 4 * word, address.Socket.LocalAddr[3 - word]);
                        Write32(tuple.remote6.data() + 4 * word, address.Socket.RemoteAddr[3 - word]);
                    }
                }
                const auto pid = address.Socket.ProcessId;
                const bool observesOwner = address.Event == WINDIVERT_EVENT_SOCKET_BIND ||
                    address.Event == WINDIVERT_EVENT_SOCKET_CONNECT || address.Event == WINDIVERT_EVENT_SOCKET_ACCEPT;
                auto identity = observesOwner ? processes.Get(pid, LoadWindowsProcessIdentity) : ProcessOwner{};
                logger->logLazy(LOGGER_LEVEL_DEBUG, [&] {
                    auto process = identity;
                    if (!process) {
                        const auto owner = directory.Find(tuple, address.Timestamp, false, Clock::now());
                        if (owner && owner->owner->endpointId == address.Socket.EndpointId && owner->owner->process->pid == pid)
                            process = owner->owner->process;
                    }
                    return "socket_event type=" + std::to_string(address.Event) + Describe(tuple) +
                        " pid=" + std::to_string(pid) + " process=" + LogValue(process ? process->Name() : "unknown") +
                        " endpoint_id=" + std::to_string(address.Socket.EndpointId) +
                        " parent_endpoint_id=" + std::to_string(address.Socket.ParentEndpointId) +
                        " event_timestamp_qpc=" + std::to_string(address.Timestamp);
                });
                if (address.Event == WINDIVERT_EVENT_SOCKET_CLOSE)
                    directory.Close(tuple, address.Socket.EndpointId, pid, address.Timestamp, Clock::now());
                else if (observesOwner) {
                    directory.Observe(tuple, std::make_shared<const SocketOwner>(SocketOwner{
                        std::move(identity), address.Socket.EndpointId, address.Timestamp, false,
                        address.Event == WINDIVERT_EVENT_SOCKET_BIND ? SocketOrigin::Bind :
                        address.Event == WINDIVERT_EVENT_SOCKET_CONNECT ? SocketOrigin::Connect : SocketOrigin::Other,
                        address.Socket.ParentEndpointId}), Clock::now());
                } else continue;
                changed.push_back(PortKey(tuple));
            }
            std::sort(changed.begin(), changed.end()); changed.erase(std::unique(changed.begin(), changed.end()), changed.end());
            networkCommands.Push([this, changed = std::move(changed)] {for (auto port : changed) RetryPort(port);});
            continue;
        }
        WaitForMultipleObjects(3, events, FALSE, INFINITE);
    }
    Halt();
}

void NetworkRuntime::Impl::RetryPort(uint32_t port) {
    const auto range = waitingPorts.equal_range(port);
    for (auto it = range.first; it != range.second; ++it) Request(it->second);
}

void NetworkRuntime::Impl::Request(const FlowKey& key) {
    auto found = waiting.find(key);
    if (prepared || found == waiting.end() || found->second.outstanding || found->second.retryQueued || found->second.packets.empty()) return;
    auto& group = found->second;
    const auto& head = group.packets.front();
    group.candidate = 0;
    if (key.proto == 6 && !head.view.syn && group.synCount &&
        flows.Lookup(head.view, head.address.Timestamp, Clock::now()).action == FlowTable::Action::Wait) {
        for (size_t i = 1; i < group.packets.size(); ++i) {
            const auto& next = group.packets[i];
            if (next.address.Timestamp < group.packets[i - 1].address.Timestamp) break;
            if (next.view.syn && next.address.Timestamp == group.packets[i - 1].address.Timestamp) break;
            if (next.view.syn) {group.candidate = i; break;}
        }
    }
    auto& candidate = group.packets[group.candidate];
    if (logger->isEnabled(LOGGER_LEVEL_WARNING))
        candidate.stages.Switch(PacketStages::ClassifierQueue, Clock::now());
    const auto packet = candidate;
    const auto recheck = flows.RouteToRecheck(key);
    auto current = config;
    const auto request = ++nextRequest;
    if (!classifierCommands.TryPush([this, packet, current, request, key, recheck, finalPass = group.finalClassification] {
        auto active = published.load();
        if (!active || active->version != current->version) {
            networkCommands.Push([this, key, request, version = current->version] {
                RouteDecision stale; stale.request = request; stale.configVersion = version; Classified(key, stale, false, {}, {});
            });
            return;
        }
        const auto now = Clock::now();
        syntheticDns.SetNetworkRevision(windowsRoutes);
        const auto ip = packet.view.tuple.remoteIp;
        const bool synthetic = syntheticDns.Issued(ip) || (SyntheticDnsResolver::Contains(*current, ip) &&
            windowsRoutes.FakeIpRoute(ip) != true);
        const bool directOnly = DirectIp::EchoProtocol(packet.view.tuple.protocol);
        const bool blockedApps = !current->blockedRoutes.processRules.empty();
        const bool blockedIp = current->HasBlocks() && !synthetic &&
            (packet.view.tuple.ipv6 ? current->BlocksStatic(packet.view.tuple.remote6) : current->BlocksStatic(ip));
        auto owner = directOnly ? OwnerRecord{} : directory.Find(packet.view.tuple, packet.address.Timestamp, packet.view.syn, now);
        RouteDecision decision;
        decision.request = request; decision.configVersion = current->version;
        decision.owner = owner;
        std::vector<DnsClassifier::Output> dnsOutput;
        std::string processName;
        bool dnsQuery = false;
        if (directOnly) {
            decision.ownerIndependent = true;
            const auto& tuple = packet.view.tuple;
            if (current->fullRoutingServerId || !current->processes.empty() || blockedApps || blockedIp) {
                decision.route = {FlowRoute::Kind::Unavailable};
                decision.reason = "echo_vpn_or_unknown_owner";
            } else if (synthetic) {
                syntheticDns.Route(packet, *current, {}, buffers, now, decision, dnsOutput);
            } else if (tuple.ipv6 ? dns.Select6(*current, {}, tuple.remote6, now, &decision.reason) :
                dns.Select(*current, {}, tuple.remoteIp, now, &decision.reason)) {
                decision.route = {FlowRoute::Kind::Unavailable};
            }
        } else if (synthetic) {
            if (owner) {
                const auto& process = owner->owner->process;
                processName = process->Name();
                std::optional<size_t> serverOverride;
                FlowRoute forcedRoute;
                if (process->pid == 4 || process->pid == ownPid || _stricmp(processName.c_str(), "MIGA Agent.exe") == 0)
                    serverOverride = 0;
                else if (diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.Route(process, forcedRoute))
                    serverOverride = forcedRoute.serverId;
                if (!serverOverride && blockedApps && current->BlocksProcess(processName)) {
                    decision.route = {FlowRoute::Kind::Unavailable};
                    decision.reason = "overlap_process_unassigned";
                } else {
                    const auto* established = recheck && key.proto == 6 && !packet.view.syn && recheck->translatedIp
                        ? &*recheck : nullptr;
                    syntheticDns.Route(packet, *current, processName, buffers, now, decision, dnsOutput, serverOverride, established);
                }
                if (decision.route.translatedIp && serverOverride)
                    decision.reason = *serverOverride ? "diagnostic_override" : "synthetic_direct_bypass";
            } else {
                decision.route = {FlowRoute::Kind::Unavailable};
                decision.reason = "synthetic_owner_unavailable";
            }
        } else if (owner) {
            const auto pid = owner->owner->process->pid;
            if (pid != 4 && pid != ownPid) {
                processName = owner->owner->process->Name();
                const bool bypass = _stricmp(processName.c_str(), "MIGA Agent.exe") == 0;
                const bool forced = !bypass && !Local(packet.view.tuple.remoteIp) &&
                    diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.Route(owner->owner->process, decision.route);
                if (forced) decision.reason = "diagnostic_override";
                if (bypass) decision.reason = "agent_control";
                dnsQuery = !bypass && !forced && packet.view.tuple.protocol == 17 && packet.view.tuple.remotePort == 53;
                if (!bypass && !forced && ((blockedApps && current->BlocksProcess(processName)) ||
                    (!dnsQuery && blockedIp && !current->Process(processName)))) {
                    dnsQuery = false;
                    decision.route = {FlowRoute::Kind::Unavailable};
                    decision.reason = "overlap_unassigned";
                } else if (dnsQuery) dnsOutput = dns.Query(packet, *current, processName, buffers, now);
                else if (!bypass && !forced && (recheck || packet.view.tuple.ipv6 || packet.view.tuple.protocol != 6 || packet.view.syn)) {
                    if (packet.view.tuple.ipv6) {
                        if (const auto* server = dns.Select6(*current, processName, packet.view.tuple.remote6,
                            now, &decision.reason, &decision.evidence.domain))
                            decision.route = {FlowRoute::Kind::Tunnel, server->transport->id};
                    } else if (const auto* server = dns.Select(*current, processName, packet.view.tuple.remoteIp,
                        now, &decision.reason, &decision.evidence.domain))
                        decision.route = {FlowRoute::Kind::Tunnel, server->transport->id,
                            current->LegacyDnsMapping() ? dns.Translate(packet.view.tuple.remoteIp, server->transport->id, now) : 0};
                }
            }
        }
        if (!owner && !directOnly && finalPass && !synthetic && (blockedApps || blockedIp)) {
            decision.ownerIndependent = true;
            decision.route = {FlowRoute::Kind::Unavailable};
            decision.reason = "overlap_owner_unavailable";
        } else if (!owner && !directOnly && finalPass && !synthetic && !packet.view.tuple.ipv6) {
            if (const auto* server = dns.Select(*current, {}, packet.view.tuple.remoteIp, now, &decision.reason, &decision.evidence.domain)) {
                decision.ownerIndependent = true;
                decision.route = {FlowRoute::Kind::Tunnel, server->transport->id,
                    current->LegacyDnsMapping() ? dns.Translate(packet.view.tuple.remoteIp, server->transport->id, now) : 0};
            }
        }
        if (!owner && !directOnly && !blockedApps && !blockedIp && packet.view.tuple.ipv6 && current->processes.empty()) {
            decision.ownerIndependent = true;
            dnsQuery = packet.view.tuple.protocol == 17 && packet.view.tuple.remotePort == 53;
            if (dnsQuery) dnsOutput = dns.Query(packet, *current, {}, buffers, now);
            else if (const auto* server = dns.Select6(*current, {}, packet.view.tuple.remote6, now, &decision.reason, &decision.evidence.domain))
                decision.route = {FlowRoute::Kind::Tunnel, server->transport->id};
        }
        // A forced DNS route can share a socket with classified queries. Track it by ID too.
        if (!dnsQuery && !current->fullRoutingServerId && !decision.resolutionPending &&
            decision.route.kind == FlowRoute::Kind::Tunnel && packet.view.tuple.protocol == 17 &&
            packet.view.tuple.remotePort == 53) {
            // Opaque UDP/53 still needs normal flow tracking, including reverse address translation.
            DnsMessage message;
            if (message.Read(packet) && !message.response) {
                dnsQuery = true;
                dnsOutput = dns.Query(packet, *current, processName, buffers, now, decision.route);
            }
        }
        if (dnsQuery && (dnsOutput.empty() || (dnsOutput.size() == 1 && !dnsOutput.front().ticket))) {
            DnsMessage message;
            if (!message.Read(packet) || message.response) {
                // Query selects the same exit for opaque traffic, but it has no DNS ticket.
                // Record the datagram's route so subsequent replies are checked across reloads.
                decision.route = dnsOutput.empty() ? FlowRoute{FlowRoute::Kind::Unavailable} : dnsOutput.front().route;
                dnsQuery = false;
                dnsOutput.clear();
            }
        }
        if (processName.empty() && owner && logger->isEnabled(LOGGER_LEVEL_DEBUG))
            processName = owner->owner->process->Name();
        networkCommands.Push([this, key, decision, dnsQuery, dnsOutput = std::move(dnsOutput),
            processName = std::move(processName), now,
            finished = logger->isEnabled(LOGGER_LEVEL_WARNING) ? Clock::now() : Clock::time_point{}]() mutable {
            Classified(key, decision, dnsQuery, std::move(dnsOutput), processName, now, finished);
        });
    })) {group.retryQueued = true; classificationRetries.push_back(key); return;}
    group.outstanding = true; group.request = request;
}

void NetworkRuntime::Impl::RemoveWaiting(const FlowKey& key) {
    waiting.erase(key); waitingDeadlines.Erase(key);
    const auto port = (uint32_t(key.proto == 17) << 16) | key.srcPort;
    const auto range = waitingPorts.equal_range(port);
    for (auto it = range.first; it != range.second;) {
        if (it->second == key) it = waitingPorts.erase(it); else ++it;
    }
}

Packet NetworkRuntime::Impl::Take(Waiting& group) {
    group.finalClassification = false;
    Packet packet = std::move(group.packets.front()); group.packets.pop_front();
    if (packet.view.syn) --group.synCount;
    --pendingPackets; pendingBytes -= packet.bytes->size(); return packet;
}

void NetworkRuntime::Impl::Classified(const FlowKey& key, const RouteDecision& decision, bool dnsQuery,
    std::vector<DnsClassifier::Output> output, const std::string& processName,
    Clock::time_point started, Clock::time_point finished) {
    auto found = waiting.find(key);
    if (found == waiting.end() || found->second.request != decision.request) return;
    auto& group = found->second; group.outstanding = false;
    if (prepared) return;
    if (decision.configVersion != config->version) {Request(key); return;}
    if (decision.syntheticNetworkRevision &&
        (decision.syntheticNetworkRevision != windowsRoutes.Revision() ||
         decision.syntheticPolicyVersion != windowsRoutes.DnsPolicyVersion())) {Request(key); return;}
    auto& first = group.packets[group.candidate];
    first.failure = nullptr;
    const bool measure = logger->isEnabled(LOGGER_LEVEL_WARNING);
    if (measure && finished != Clock::time_point{}) {
        first.stages.Switch(PacketStages::Classification, started);
        first.stages.Switch(PacketStages::ClassifierQueue, finished);
        first.stages.Switch(PacketStages::FlowQueue, Clock::now());
    }
    if (group.finalClassification && !decision.owner && decision.ownerIndependent &&
        directory.Find(first.view.tuple, first.address.Timestamp, first.view.syn, Clock::now())) {
        Request(key);
        return;
    }
    if (!decision.ownerIndependent) {
        const auto latest = directory.Find(first.view.tuple, first.address.Timestamp, first.view.syn, Clock::now());
        if (!decision.owner || !latest || latest->owner != decision.owner->owner) {
            if (measure) {
                first.stages.Switch(PacketStages::Owner, Clock::now());
            }
            if (latest) Request(key);
            return;
        }
    }
    if (decision.resolutionPending) {
        if (measure) first.stages.Switch(PacketStages::Dns, Clock::now());
        for (auto& item : output) SendDns(item);
        return;
    }
    if (decision.owner && diagnostics.enabled.load(std::memory_order_relaxed) &&
        (diagnostics.Selected(decision.owner->owner->process) || diagnostics.TracksPort(first.view.tuple)))
        diagnostics.Observe(first.view.tuple, decision.owner->owner->process, decision.route, decision.reason);
    if (SyntheticAddress(first.view.tuple.remoteIp) &&
        decision.route.kind == FlowRoute::Kind::Unavailable && !(key.proto == 6 && flows.RouteToRecheck(key))) {
        if (key.proto == 17 && flows.RouteToRecheck(key))
            flows.Commit(first.view, first.address.Timestamp, decision, Clock::now());
        bool firstRejected = true;
        while (!group.packets.empty()) {
            auto rejected = Take(group);
            DnsMessage request;
            if (rejected.view.tuple.remotePort == 53 && request.Read(rejected) && !request.response)
                Send(DnsClassifier::Failure(rejected), {}, true);
            else {
                if (firstRejected && decision.negativeDnsAnswer) RejectConnection(rejected, packetIo, false);
                Drop(decision.reason);
            }
            firstRejected = false;
        }
        RemoveWaiting(key);
        return;
    }
    if (DirectIp::EchoProtocol(key.proto)) {
        while (!group.packets.empty()) {
            auto packet = Take(group);
            if (decision.route.kind != FlowRoute::Kind::Direct || (SyntheticAddress(packet.view.tuple.remoteIp) &&
                (!decision.route.translatedIp || !directIp.Translate(packet, decision.route.translatedIp, Clock::now())))) {
                Drop("synthetic_direct_unavailable");
                continue;
            }
            packetIo.SendDirect(packet.bytes->data(), packet.view.length, packet.address);
        }
        RemoveWaiting(key);
        return;
    }
    if (dnsQuery) {
        if (decision.owner) decision.owner->activity->Touch(Millis(Clock::now()));
        auto query = Take(group);
        for (auto& item : output) {
            if (measure) {
                item.packet.stages = query.stages;
                item.packet.stages.Switch(PacketStages::Count, Clock::now());
            }
            SendDns(item);
        }
    } else {
        if (decision.route.translatedIp && decision.route.kind == FlowRoute::Kind::Direct &&
            !UpdateReader(*config, first.view.tuple.protocol, first.view.tuple.remotePort,
                decision.route.translatedIp)) {
            first.failure = "reply_filter_unavailable";
            return;
        }
        if (!flows.Commit(first.view, first.address.Timestamp, decision, Clock::now(),
            &first.failure)) {
            if (first.failure == FlowTable::TcpPolicyChanged) {
                RejectConnection(first, packetIo, !first.view.syn);
                const auto count = group.candidate + 1;
                for (size_t i = 0; i < count; ++i) {
                    Take(group);
                    Drop(FlowTable::TcpPolicyChanged);
                }
                if (group.packets.empty()) RemoveWaiting(key);
                else Request(key);
                return;
            }
            if (measure) first.stages.Switch(PacketStages::FlowQueue, Clock::now());
            return;
        }
        if (first.view.syn && decision.evidence.synthetic && decision.route.kind == FlowRoute::Kind::Direct &&
            decision.route.translatedIp && !first.view.tuple.ipv6) {
            if (auto path = windowsRoutes.EquivalentSyntheticDirectPath(first.view.tuple.remoteIp,
                decision.route.translatedIp, false))
                flows.TrackSyntheticDirectSyn(first.view, first.address, *path, routingEpoch);
        }
        while (group.candidate) {
            Take(group);
            --group.candidate;
            Drop("older_flow_generation", "superseded_by_syn");
        }
        group.readyGeneration = flows.Lookup(first.view, first.address.Timestamp, Clock::now()).generation;
        if (group.readyGeneration && !packetIo.UsingWinpk()) syntheticUdp.Track(first, decision, *config, group.readyGeneration);
        const auto& tuple = first.view.tuple;
        if (packetIo.ReaderCount() != 0 && !prepared && !config->fullRoutingServerId && group.readyGeneration &&
            tuple.protocol == 6 && !tuple.ipv6 && first.view.syn && first.view.tcp.flags == 2 &&
            tuple.localIp && tuple.remoteIp && tuple.localPort && tuple.remotePort &&
            decision.route.kind == FlowRoute::Kind::Direct && !decision.route.translatedIp &&
            !SyntheticAddress(tuple.remoteIp) && !config->Static(tuple.remoteIp) && ackSamples.size() < 4096) {
            ackSamples[TcpIdentity(tuple)] = {group.readyGeneration, 0};
        }
        logger->logLazy(LOGGER_LEVEL_DEBUG, [&] {
            auto description = "route_created" + Describe(first.view, first.address) +
                " generation=" + std::to_string(group.readyGeneration) + " server_id=" + std::to_string(decision.route.serverId);
            if (decision.owner) description += " pid=" + std::to_string(decision.owner->owner->process->pid) +
                " process=" + LogValue(processName.empty() ? "unknown" : processName) +
                " endpoint_id=" + std::to_string(decision.owner->owner->endpointId) +
                " owner_timestamp_qpc=" + std::to_string(decision.owner->owner->timestamp);
            return description;
        });
        ScheduleReady(key, group);
        return;
    }
    if (group.packets.empty()) RemoveWaiting(key);
    else {waitingDeadlines.Set(key, group.packets.front().received + std::chrono::seconds(5)); Request(key);}
}

void NetworkRuntime::Impl::ScheduleReady(const FlowKey& key, Waiting& group) {
    if (!group.readyQueued) {group.readyQueued = true; readyWaiting.push_back(key);}
}

void NetworkRuntime::Impl::DrainReady() {
    size_t budget = 128;
    while (budget && !readyWaiting.empty()) {
        const auto key = readyWaiting.front(); readyWaiting.pop_front();
        auto found = waiting.find(key);
        if (found == waiting.end()) {--budget; continue;}
        auto& group = found->second; group.readyQueued = false;
        while (budget && !group.packets.empty()) {
            --budget;
            const auto& packet = group.packets.front();
            auto result = flows.Lookup(packet.view, packet.address.Timestamp, Clock::now());
            if (result.action != FlowTable::Action::Send) {group.readyGeneration = 0; Request(key); break;}
            auto ready = Take(group);
            if (logger->isEnabled(LOGGER_LEVEL_WARNING)) ready.stages.Switch(PacketStages::Count, Clock::now());
            Send(ready, result.route, false, false, result.generation, result.owner);
        }
        if (group.packets.empty()) RemoveWaiting(key);
        else {
            waitingDeadlines.Set(key, group.packets.front().received + std::chrono::seconds(5));
            if (group.readyGeneration) ScheduleReady(key, group);
        }
    }
}

void NetworkRuntime::Impl::Defer(const uint8_t* bytes, size_t size, const PacketContext& address,
    const PacketView& view, AsyncTunnelSender::Timing timing) {
    if (pendingPackets >= 1024 || size > 4 * 1024 * 1024 - pendingBytes) {Drop("owner_queue_full"); return;}
    const auto key = FlowKey::From(view.tuple);
    auto [position, created] = waiting.try_emplace(key);
    auto& group = position->second;
    group.packets.push_back({buffers.Copy(bytes, size), address, view, Clock::now(), timing.received, timing.waitedForRoute});
    if (logger->isEnabled(LOGGER_LEVEL_WARNING))
        group.packets.back().stages.Switch(PacketStages::FlowQueue, group.packets.back().received);
    if (view.syn) ++group.synCount;
    ++pendingPackets; pendingBytes += size; ++deferred;
    if (created) {
        waitingPorts.emplace(PortKey(view.tuple), key);
        waitingDeadlines.Set(key, group.packets.front().received + std::chrono::seconds(5));
    }
    const auto& head = group.packets.front();
    if (view.syn && group.synCount == 1 && group.outstanding && !head.view.syn &&
        flows.Lookup(head.view, head.address.Timestamp, Clock::now()).action == FlowTable::Action::Wait) {
        group.request = ++nextRequest;
        group.outstanding = false;
    }
    if (group.readyGeneration) ScheduleReady(key, group); else Request(key);
}

void NetworkRuntime::Impl::ExpireWaiting() {
    FlowKey key{};
    const auto now = Clock::now();
    size_t budget = 128;
    size_t packetBudget = 128;
    while (budget-- && packetBudget && waitingDeadlines.PopDue(now, key)) {
        auto found = waiting.find(key);
        if (found == waiting.end()) continue;
        auto& group = found->second;
        while (packetBudget && !group.packets.empty() && now >= group.packets.front().received + std::chrono::seconds(5)) {
            --packetBudget;
            group.request = ++nextRequest; group.outstanding = false;
            auto& head = group.packets.front();
            // Only a known owner or mandatory route gets a final asynchronous pass.
            // Invalidate any outstanding result before retrying the same generation.
            if (!group.finalClassification && !group.readyGeneration && !head.failure &&
                (directory.Find(head.view.tuple, head.address.Timestamp, head.view.syn, now) ||
                 head.view.tuple.ipv6 || config->Static(head.view.tuple.remoteIp) ||
                 !config->blockedRoutes.processRules.empty() || config->BlocksStatic(head.view.tuple.remoteIp) ||
                 (head.view.tuple.protocol == 17 && head.view.tuple.remotePort == 53 && config->HasBlocks()))) {
                group.finalClassification = true;
                Request(key);
                break;
            }
            const bool unresolved = group.finalClassification && !group.readyGeneration;
            auto packet = Take(group);
            if (unresolved || packet.failure) {
                Drop(packet.view.tuple.protocol == 6 ? "tcp_generation_unresolved" : "classification_unresolved", packet.failure);
                continue;
            }
            if (SyntheticAddress(packet.view.tuple.remoteIp)) {
                Drop("synthetic_resolution_timeout");
                continue;
            }
            if (packet.view.tuple.ipv6) {
                Drop("ipv6_owner_unresolved");
                continue;
            }
            auto result = flows.Expire(packet.view, packet.address.Timestamp, now);
            if (!result.owner && diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.TracksPort(packet.view.tuple))
                diagnostics.ObserveUnowned(packet.view.tuple);
            logger->logLazy(LOGGER_LEVEL_DEBUG, [&] {return std::string("pending_timeout reason=") + result.reason + Describe(packet.view, packet.address);});
            if (result.action == FlowTable::Action::Send && !(diagnostics.enabled.load(std::memory_order_relaxed) &&
                diagnostics.TracksPort(packet.view.tuple) && diagnostics.RejectFallback(packet.view.tuple, result.route))) {
                logger->recordWarning(NetworkWarning::PendingPidFallback);
                Send(packet, result.route, false);
            } else if (std::string_view(result.reason) == "tcp_generation_unresolved") {
                Drop(result.reason, packet.failure ? packet.failure : result.detail);
            } else Drop(result.reason);
        }
        if (group.packets.empty()) RemoveWaiting(key);
        else if (group.finalClassification)
            waitingDeadlines.Set(key, now + std::chrono::milliseconds(100));
        else {waitingDeadlines.Set(key, group.packets.front().received + std::chrono::seconds(5)); Request(key);}
    }
}

void NetworkRuntime::Impl::ResumeRoutes() {
    if (prepared) return;
    size_t budget = routeWaiting.size();
    while (budget-- && !routeWaiting.empty()) {
        auto item = std::move(routeWaiting.front()); routeWaiting.pop_front();
        const auto now = Clock::now();
        const bool stale = item.routingEpoch != routingEpoch && !flows.StillRouted(item.packet, item.route, now);
        const auto found = routes.find(item.route.serverId);
        const bool valid = found != routes.end() && found->second.mtu && found->second.revision == windowsRoutes.Revision();
        if (!stale && !valid && now < item.expires && config->ById(item.route.serverId)) {
            item.routingEpoch = routingEpoch;
            routeWaiting.push_back(std::move(item)); continue;
        }
        routePendingBytes -= item.packet.bytes->size();
        if (!--routePendingServers[item.route.serverId]) routePendingServers.erase(item.route.serverId);
        if (stale) Drop("interface_route_policy_changed");
        else if (valid) {
            if (logger->isEnabled(LOGGER_LEVEL_WARNING)) item.packet.stages.Switch(PacketStages::Count, Clock::now());
            Send(item.packet, item.route, item.dirty, true);
        } else Drop("interface_route_unavailable");
    }
    routeResumeAt = routeWaiting.empty() ? (Clock::time_point::max)() : routeWaiting.front().expires;
}

void NetworkRuntime::Impl::Send(const Packet& packet, const FlowRoute& route, bool dirty, bool resumed,
    uint64_t generation, const OwnerRecord& owner) {
    if (packetIo.UsingWinpk() && !packetIo.winpk.ContextCurrent(packet.address)) {
        Drop("winpk_stale_packet_context");
        return;
    }
    if (diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.TracksPort(packet.view.tuple) &&
        diagnostics.RejectFallback(packet.view.tuple, route)) { Drop("diagnostic_route_unconfirmed"); return; }
    auto* bytes = packet.bytes->data();
    auto address = packet.address;
    if (address.Outbound && !packet.view.tuple.ipv6 &&
        HandleFakeIpConflict(packet.view.tuple.remoteIp, bytes, address, packet.view.length)) return;
    if (route.kind == FlowRoute::Kind::Direct) {
        if (route.translatedIp) TranslateDirect(bytes, packet.view, address, route.translatedIp, false, dirty);
        else if (dirty) CalculateChecksums(bytes, packet.view.length, &address);
        AsyncTunnelSender::Timing timing{packet.captured, packet.waitedForRoute, packet.stages};
        const bool measure = packet.fromTunnel && logger->isEnabled(LOGGER_LEVEL_WARNING);
        if (measure) timing.stages.Switch(PacketStages::Sender, Clock::now());
        if (address.Outbound && route.translatedIp && packet.view.tuple.protocol == 6 && !packet.view.tuple.ipv6)
            SendSyntheticDirectTcp(bytes, packet.view.length, packet.view, address, packet.view.tuple.remoteIp,
                DirectFinPayload(bytes, packet.view), 0, measure ? &timing : nullptr);
        else SendDirectWithSyntheticProof(bytes, packet.view.length, address, packet.view.tuple,
            address.Outbound ? route.translatedIp : 0, measure ? &timing : nullptr, generation, owner);
        return;
    }
    const auto* server = config->ById(route.serverId);
    if (route.kind != FlowRoute::Kind::Tunnel || !server) {Drop("route_server_unavailable"); return;}
    auto ready = routes.find(route.serverId);
    if (ready == routes.end() || !ready->second.mtu || ready->second.revision != windowsRoutes.Revision() ||
        (!resumed && routePendingServers.count(route.serverId))) {
        if (routeWaiting.size() >= 1024 || packet.bytes->size() > 4 * 1024 * 1024 - routePendingBytes) {
            Drop("interface_route_queue_full"); return;
        }
        routeWaiting.push_back({packet, route, dirty, Clock::now() + std::chrono::seconds(5), routingEpoch});
        if (logger->isEnabled(LOGGER_LEVEL_WARNING))
            routeWaiting.back().packet.stages.Switch(PacketStages::Interface, routeWaiting.back().expires - std::chrono::seconds(5));
        routeResumeAt = (std::min)(routeResumeAt, routeWaiting.back().expires);
        routePendingBytes += packet.bytes->size(); ++routePendingServers[route.serverId];
        QueueRouteRefresh(); return;
    }
    if (packet.view.length > 65535) {Drop("tunnel_packet_too_large"); return;}
    auto work = packet.bytes.use_count() == 1 ? packet.bytes : buffers.Copy(bytes, packet.view.length);
    Transmit(work->data(), packet.view, address, route, dirty, *server, ready->second,
        {packet.captured, packet.waitedForRoute, packet.stages});
}

bool NetworkRuntime::Impl::Transmit(uint8_t* work, const PacketView& view, const PacketContext& address, const FlowRoute& route,
    bool dirty, const Server& server, const TunnelRouteCache::Route& ready, AsyncTunnelSender::Timing timing, bool registeredDns, bool* retryPending) {
    if (packetIo.UsingWinpk() && !packetIo.winpk.ContextCurrent(address)) {
        Drop("winpk_stale_packet_context");
        return false;
    }
    if (config->fullRoutingServerId && route.serverId != config->fullRoutingServerId &&
        !diagnostics.MatchesForcedFlow(view.tuple, route.serverId)) {
        Drop("full_routing_wrong_server");
        return false;
    }
    if (route.translatedIp) {Write32(work + 16, route.translatedIp); dirty = true;}
    DiagnosticSession::PacketOptions options;
    if (diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.TracksPort(view.tuple))
        options = diagnostics.Options(view.tuple, server.transport->id, work, view.length);
    if (!options.preserveMss) dirty |= ClampMss(work, view, config->mss);
    const auto& transport = server.transport;
    const auto overheadBytes = transport->session->Overhead();
    if (options.dontFragment) {
        if (view.length + overheadBytes > ready.mtu) {
            diagnostics.RejectBeforeSend(options.session);
            return false;
        }
        Write16(work + 6, 0x4000);
        dirty = true;
    }
    if (!options.preserveMss && view.tuple.protocol == 6 && view.syn) {
        const auto overhead = uint32_t(overheadBytes + view.header + size_t(work[view.header + 12] >> 4) * 4);
        if (ready.mtu > overhead) dirty |= ClampMss(work, view, static_cast<uint16_t>((std::min)(uint32_t(config->mss), ready.mtu - overhead)));
    }
    auto prepare = [&] {
        if (options.probe.run) diagnostics.load.Record(miga::diagnostics::LoadCounters::Selected, options.probe);
        CalculateChecksums(work, view.length, nullptr);
    };
    static const auto addresses = [] {
        std::array<PacketContext, 64> values{};
        for (auto& value : values) {value.Outbound = 1; value.IPChecksum = 1; value.UDPChecksum = 1;}
        return values;
    }();
    auto sendBatch = [&](const uint8_t* data, size_t bytes, size_t count, bool last) {
        const auto* sample = last && timing.received != Clock::time_point{} && logger->isEnabled(LOGGER_LEVEL_WARNING)
            ? &timing : nullptr;
        if (sample) timing.stages.Switch(PacketStages::Sender, Clock::now());
        if (options.session) {
            diagnostics.Submitted(options.session);
            return packetIo.SendTunnelObserved(data, bytes, addresses.data(), count,
                [this, id = options.session, sequence = options.sequence, probe = options.probe](bool success) {
                    diagnostics.Sent(id, success, sequence);
                    if (probe.run) diagnostics.load.Record(miga::diagnostics::LoadCounters::WireSent, probe, success);
                }, sample);
        }
        return packetIo.SendTunnel(data, bytes, addresses.data(), count, sample);
    };
    struct Callbacks {
        decltype(prepare)& before;
        decltype(sendBatch)& send;
    } callbacks{prepare, sendBatch};
    DatagramOutput output{datagram, ready.path.source, transport->destination, transport->localPort, packetId,
        ready.mtu, options.dontFragment, &callbacks,
        [](void* context) { static_cast<Callbacks*>(context)->before(); },
        [](void* context, const uint8_t* data, size_t bytes, size_t count, bool last) {
            return static_cast<Callbacks*>(context)->send(data, bytes, count, last);
        }};
    Buffer icmp;
    const auto backlog = sessionQueues.find(route.serverId);
    bool pending = !retryPending && backlog != sessionQueues.end() && backlog->second.contains(FlowKey::From(view.tuple));
    const auto error = pending ? nullptr : transport->session->Send(work, view.length, view.tuple.localIp, output, icmp, pending);
    if (pending) {
        if (retryPending) { *retryPending = true; return false; }
        if (registeredDns) return false;
        if (sessionWaiting.size() >= 1024 || view.length > 4 * 1024 * 1024 - sessionWaitingBytes) { Drop("session_queue_full"); return false; }
        sessionWaiting.push_back({{buffers.Copy(work, view.length), address, view, Clock::now(),
            timing.received, timing.waitedForRoute}, route, dirty, routingEpoch});
        if (logger->isEnabled(LOGGER_LEVEL_WARNING)) {
            auto& queued = sessionWaiting.back().packet;
            queued.stages = timing.stages;
            queued.stages.Switch(PacketStages::Session, queued.received);
        }
        sessionQueues[route.serverId][FlowKey::From(view.tuple)].push_back(&sessionWaiting.back());
        sessionWaitingBytes += view.length;
        return false;
    }
    if (error) { Drop(error); return false; }
    if (!icmp.empty()) {
        if (registeredDns) return false;
        auto reply = address; reply.Outbound = 0; reply.IPChecksum = 1;
        packetIo.Reinject(icmp.data(), icmp.size(), &reply, 1); return false;
    }
    ++sentTunnel;
    return true;
}

void NetworkRuntime::Impl::DrainSessions() {
    if (prepared) return;
    const auto now = Clock::now();
    size_t budget = 128;
    for (auto it = sessionWaiting.begin(); it != sessionWaiting.end() && budget;) {
        auto& packet = it->packet;
        const auto id = it->route.serverId;
        auto& queues = sessionQueues.at(id);
        const auto flow = queues.find(FlowKey::From(packet.view.tuple));
        if (flow->second.front() != &*it) { ++it; continue; }
        const auto* server = config->ById(id);
        const bool staleContext = packetIo.UsingWinpk() && !packetIo.winpk.ContextCurrent(packet.address);
        const bool stale = staleContext ||
            (it->routingEpoch != routingEpoch && !flows.StillRouted(packet, it->route, now));
        // Transmit may have rewritten these bytes. Let TCP retransmit through current classification.
        const bool currentRouteAllowed = !stale && (packet.view.tuple.ipv6 || !HandleFakeIpConflict(packet.view.tuple.remoteIp,
            packet.bytes->data(), packet.address, packet.view.length));
        if (stale) Drop(staleContext ? "winpk_stale_packet_context" : "session_route_policy_changed");
        else if (currentRouteAllowed && (!server || now - packet.received >= std::chrono::seconds(30))) {
            Drop("session_not_ready");
        } else if (currentRouteAllowed) {
            it->routingEpoch = routingEpoch;
            const auto ready = routes.find(id);
            if (ready == routes.end() || !ready->second.mtu || ready->second.revision != windowsRoutes.Revision()) {
                QueueRouteRefresh();
                ++it;
                continue;
            }
            const auto& tuple = packet.view.tuple;
            if (!(tuple.ipv6 ? server->transport->session->HasAddress6(tuple.local6) :
                  server->transport->session->HasAddress(tuple.localIp))) { ++it; continue; }
            // Address readiness can change during encoding. Keep this node and
            // its original deadline on a second pending result.
            bool pending = false;
            auto timing = AsyncTunnelSender::Timing{packet.captured, packet.waitedForRoute, packet.stages};
            if (logger->isEnabled(LOGGER_LEVEL_WARNING)) timing.stages.Switch(PacketStages::Count, now);
            Transmit(packet.bytes->data(), packet.view, packet.address, it->route, it->dirty,
                *server, ready->second, timing, false, &pending);
            if (pending) { ++it; continue; }
        }
        --budget;
        sessionWaitingBytes -= packet.view.length;
        flow->second.pop_front();
        if (flow->second.empty()) queues.erase(flow);
        if (queues.empty()) sessionQueues.erase(id);
        it = sessionWaiting.erase(it);
    }
}

void NetworkRuntime::Impl::SendCaptured(uint8_t* bytes, const PacketView& view, const PacketContext& address,
    const FlowRoute& route, AsyncTunnelSender::Timing timing) {
    const auto* server = config->ById(route.serverId);
    if (route.kind != FlowRoute::Kind::Tunnel || !server) {Drop("route_server_unavailable"); return;}
    if (view.length > 65535) {Drop("tunnel_packet_too_large"); return;}
    auto ready = routes.find(route.serverId);
    if (ready != routes.end() && ready->second.mtu && ready->second.revision == windowsRoutes.Revision() &&
        !routePendingServers.count(route.serverId)) Transmit(bytes, view, address, route, false, *server, ready->second, timing);
    else Send({buffers.Copy(bytes, view.length), address, view, Clock::now(), timing.received, timing.waitedForRoute}, route, false);
}

void NetworkRuntime::Impl::Inbound(uint8_t* bytes, size_t size, PacketContext address, PacketView view,
    Clock::time_point capturedAt) {
    const Server* remote = nullptr;
    if (view.tuple.protocol == 17) {
        const auto found = config->inboundPorts.find(view.tuple.remotePort);
        if (found != config->inboundPorts.end()) {
            const auto& server = config->servers[found->second];
            if (htonl(view.tuple.localIp) == server.transport->destination &&
                server.transport->session->AcceptsPort(view.tuple.localPort)) remote = &server;
        }
    }
    if (!remote) {
        if (!view.tuple.ipv6 && syntheticDns.Port() && view.tuple.protocol == 17 && view.tuple.remotePort == syntheticDns.Port()) {
            SyntheticResponse(bytes, address, view, 0, capturedAt);
            return;
        }
        if (!view.tuple.ipv6 && HandleFakeIpConflict(view.tuple.localIp, bytes, address, size)) return;
        if (PreserveSystemDns(bytes, view, address.Network.IfIdx, true)) {
            packetIo.SendDirect(bytes, size, address);
            return;
        }
        if (config->fullRoutingServerId && (view.tuple.ipv6 ? (view.tuple.local6[0] & 0xe0) == 0x20 : !Local(view.tuple.localIp))) {
            Drop("full_routing_direct_inbound");
            return;
        }
        FlowTable::ReplyConflict conflict;
        const auto now = Clock::now();
        uint64_t deferredGeneration = 0;
        bool pinned = false;
        const auto original = flows.Inbound(view, address.Timestamp, 0, now, true, &conflict, &deferredGeneration);
        const auto finPayload = original ? DirectFinPayload(bytes, view) : FlowTable::FinPayload{};
        if (original) {
            if (RejectUnknownFakeIp(*original)) return;
            const auto coverage = windowsRoutes.FakeIpRoute(*original);
            if (coverage != false) {
                const auto pin = coverage == true ? ValidateSyntheticDirectPin(view, address, *original, now, finPayload)
                    : std::nullopt;
                if (!pin || pin->revision != windowsRoutes.Revision()) {
                    Drop("synthetic_dns_route_conflict");
                    return;
                }
                pinned = true;
            }
            TranslateDirect(bytes, view, address, *original, true);
        }
        if (conflict != FlowTable::ReplyConflict::None) {
            Drop(view.tuple.protocol == 6 ? "tcp_reply_generation_conflict" : "udp_reply_generation_conflict");
            return;
        }
        if (view.tuple.protocol == 17 && view.tuple.localPort == 53 && config->hasDomainRules) {
            DnsMessage message;
            const bool guarded = message.Read(bytes, view) && !message.addresses6.empty() && config->Domain(message.question);
            auto current = config;
            Packet packet{buffers.Copy(bytes, view.length), address, view, Clock::now()};
            if (!classifierCommands.TryPush([this, packet = std::move(packet), current, guarded]() mutable {
                auto active = published.load();
                if (!active || (guarded && active != current)) return;
                auto response = dns.Response(std::move(packet), 0, *active, Clock::now());
                if (guarded && response) networkCommands.Push([this, packet = std::move(*response), current] {
                    if (!prepared && config == current) Send(packet, {}, false);
                });
            })) ++dnsObservationsLost;
            // An exposed AAAA answer must already have its route in the classifier.
            if (guarded) return;
        }
        if (deferredGeneration && original)
            SendSyntheticDirectTcp(bytes, size, view, address, *original, finPayload, deferredGeneration, nullptr, pinned);
        else SendDirectWithSyntheticProof(bytes, size, address, view.IncomingTuple(), original.value_or(0));
        return;
    }
    const auto serverId = remote->transport->id;
    const bool secondaryInFullRouting = config->fullRoutingServerId && serverId != config->fullRoutingServerId;
    const size_t datagramLength = Read16(bytes + view.header + 4);
    if (datagramLength < 8 || view.header + datagramLength > view.length) {Drop("invalid_tunnel_payload"); return;}
    const auto length = datagramLength - 8;
    const bool adminOnly = secondaryInFullRouting && !diagnostics.enabled.load(std::memory_order_relaxed);
    std::string context;
    auto payload = remote->transport->session->Decode(bytes + view.header + 8, length, view.tuple.localPort,
        adminOnly, decodedPayload, context);
    Deliver(remote,payload,std::move(context),address,capturedAt);
}
void NetworkRuntime::Impl::Deliver(const Server* remote,DecodedPacket payload,std::string context,
                                   PacketContext address,Clock::time_point capturedAt) {
    const auto serverId=remote->transport->id;
    const bool secondaryInFullRouting=config->fullRoutingServerId && serverId!=config->fullRoutingServerId;
    const bool adminOnly=secondaryInFullRouting && !diagnostics.enabled.load(std::memory_order_relaxed);
    if (payload.error) {Drop(payload.error); return;}
    if (!payload.bytes) return;
    if (adminOnly) {Drop("full_routing_wrong_server"); return;}
    auto* inner = payload.bytes;
    size_t innerLength = payload.length;
    if (innerLength < 20) {Drop("invalid_inner_packet"); return;}
    if ((inner[0] >> 4) == 4 && (Read16(inner + 6) & 0x3fff)) {
        context.append(reinterpret_cast<const char*>(&serverId), sizeof(serverId));
        const auto result = innerReassembler.Add(inner, innerLength, innerReassembled, context, &capturedAt);
        if (result == miga::v2::Ipv4Reassembler::Result::Waiting) return;
        if (result == miga::v2::Ipv4Reassembler::Result::Rejected) {Drop("inner_fragment_invalid"); return;}
        inner = innerReassembled.data(); innerLength = innerReassembled.size();
    }
    PacketView decoded;
    if (!decoded.Read(inner, innerLength)) {Drop("invalid_inner_packet"); return;}
    address.IPv6 = decoded.tuple.ipv6;
    const auto interfaceIndex = decoded.tuple.ipv6 ? windowsRoutes.LocalInterface6(decoded.tuple.remote6, address.Network.IfIdx)
        : windowsRoutes.LocalInterface(htonl(decoded.tuple.remoteIp), address.Network.IfIdx);
    if (interfaceIndex != address.Network.IfIdx) {
        address.Network.IfIdx = interfaceIndex;
        address.Network.SubIfIdx = 0;
    }
    if (secondaryInFullRouting && !diagnostics.MatchesForcedFlow(decoded.IncomingTuple(), serverId)) {
        Drop("full_routing_wrong_server");
        return;
    }
    if (!decoded.tuple.ipv6 && syntheticDns.Port() && decoded.tuple.protocol == 17 && decoded.tuple.remotePort == syntheticDns.Port()) {
        SyntheticResponse(inner, address, decoded, remote->transport->id, capturedAt);
        return;
    }
    const auto now = Clock::now();
    const bool legacyDnsResponse = !config->fullRoutingServerId && decoded.tuple.protocol == 17 && decoded.tuple.localPort == 53;
    FlowTable::ReplyConflict conflict;
    auto original = flows.Inbound(decoded, address.Timestamp, serverId, now, true, &conflict);
    const bool tcp = decoded.tuple.protocol == 6;
    bool registeredDnsPath = legacyDnsResponse;
    if (legacyDnsResponse && conflict != FlowTable::ReplyConflict::None) {
        DnsMessage message;
        // A DNS reply still needs to match a query in DnsClassifier. Opaque UDP on port 53 has no exemption.
        registeredDnsPath = message.Read(inner, decoded) && message.response;
        if (registeredDnsPath) original = flows.Reverse(decoded.IncomingTuple(), serverId, address.Timestamp, now);
    }
    if (!registeredDnsPath && (conflict == FlowTable::ReplyConflict::Policy ||
        (conflict == FlowTable::ReplyConflict::Generation && (tcp || (!config->fullRoutingServerId &&
            !(diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.TracksPort(decoded.IncomingTuple()))))))) {
        Drop(tcp ? "tcp_reply_generation_conflict" : "udp_reply_generation_conflict");
        return;
    }
    if (original) {
        if (tcp && SyntheticAddress(*original) &&
            (RejectUnknownFakeIp(*original) || windowsRoutes.FakeIpRoute(*original) != false)) {
            Drop("synthetic_dns_route_conflict");
            return;
        }
        Write32(inner + 12, *original); decoded.tuple.localIp = *original;
    }
    if (!(decoded.tuple.protocol == 6 && (decoded.tcp.flags & 2) && diagnostics.enabled.load(std::memory_order_relaxed) &&
        diagnostics.TracksPort(decoded.IncomingTuple()) &&
        diagnostics.Options(decoded.IncomingTuple(), remote->transport->id).preserveMss)) {
        uint16_t maximum = config->mss;
        if (decoded.tuple.protocol == 6 && decoded.syn) {
            const auto route = routes.find(remote->transport->id);
            const auto overhead = uint32_t(remote->transport->session->Overhead() + decoded.header + size_t(inner[decoded.header + 12] >> 4) * 4);
            if (route != routes.end() && route->second.mtu > overhead)
                maximum = static_cast<uint16_t>((std::min)(uint32_t(maximum), route->second.mtu - overhead));
        }
        ClampMss(inner, decoded, maximum);
    }
    if (registeredDnsPath) {
        Packet packet{buffers.Copy(inner, decoded.length), address, decoded, Clock::now(), capturedAt, false, true};
        if (!classifierCommands.TryPush([this, packet = std::move(packet), serverId]() mutable {
            auto active = published.load();
            if (!active || active->fullRoutingServerId || !active->ById(serverId)) return;
            auto response = dns.Response(std::move(packet), serverId, *active, Clock::now());
            if (response) networkCommands.Push([this, packet = std::move(*response), serverId, version = active->version]() mutable {
                if (config->version != version || config->fullRoutingServerId || !config->ById(serverId)) return;
                flows.Inbound(packet.view, packet.address.Timestamp, serverId, Clock::now());
                Send(packet, {}, true);
            });
        })) Drop("dns_queue_full");
        return;
    }
    CalculateChecksums(inner, decoded.length, &address);
    AsyncTunnelSender::Timing timing{capturedAt, false};
    const auto* sample = logger->isEnabled(LOGGER_LEVEL_WARNING) ? &timing : nullptr;
    if (sample) timing.stages.Switch(PacketStages::Sender, Clock::now());
    miga::diagnostics::Probe loadProbe;
    if (diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.TracksPort(decoded.IncomingTuple()) &&
        diagnostics.load.enabled.load(std::memory_order_relaxed) && miga::diagnostics::ReadProbePacket(inner, decoded.length, loadProbe)) {
        diagnostics.load.Record(miga::diagnostics::LoadCounters::ClientReceived, loadProbe);
        packetIo.ReinjectObserved(inner, decoded.length, &address, 1, [this, loadProbe](bool success) {
            diagnostics.load.Record(miga::diagnostics::LoadCounters::Reinject, loadProbe, success);
        }, sample, true);
    } else packetIo.Reinject(inner, decoded.length, &address, 1, sample, true);
}

void NetworkRuntime::Impl::PacketReceived(uint8_t* bytes, size_t size, PacketContext address, Clock::time_point capturedAt) {
    ++captured;
    if (size >= 20 && (bytes[0] >> 4) == 4 &&
        RejectUnknownFakeIp(Read32(bytes + (address.Outbound ? 16 : 12)))) return;
    if (address.Outbound && address.IPv6 && size >= 40 && bytes[6] == 58) {
        if (size < 48 || bytes[40] != 128 || bytes[41] || Read16(bytes + 4) != size - 40) {
            Drop("invalid_echo6");
            return;
        }
        PacketView view{};
        view.header = 40;
        view.length = size;
        view.tuple.protocol = 58;
        view.tuple.ipv6 = true;
        std::copy_n(bytes + 8, 16, view.tuple.local6.begin());
        std::copy_n(bytes + 24, 16, view.tuple.remote6.begin());
        Defer(bytes, size, address, view, {capturedAt, true});
        return;
    }
    if (size >= 20 && (bytes[0] >> 4) == 4 && bytes[9] == 1) {
        if (HandleFakeIpConflict(Read32(bytes + (address.Outbound ? 16 : 12)), bytes, address, size)) return;
        if (address.Outbound) {
            PacketView view{};
            if (SyntheticAddress(Read32(bytes + 16)) && !config->dnsResolverEnabled) Drop("synthetic_dns_disabled");
            else if (!DirectIp::Read(bytes, size, view) || bytes[view.header] != 8) Drop("invalid_echo");
            else Defer(bytes, size, address, view, {capturedAt, true});
        } else {
            directIp.Restore(bytes, size, address, Clock::now());
            packetIo.Reinject(bytes, size, &address, 1);
        }
        return;
    }
    if (size >= 20 && (bytes[0] >> 4) == 4 && (Read16(bytes + 6) & 0x3fff) && (bytes[9] == 6 || bytes[9] == 17)) {
        const auto result = reassembler.Add(bytes, size, outerReassembled, {}, &capturedAt);
        if (result == miga::v2::Ipv4Reassembler::Result::Rejected) {Drop("ipv4_fragment_invalid"); return;}
        if (result == miga::v2::Ipv4Reassembler::Result::Waiting) return;
        bytes = outerReassembled.data(); size = outerReassembled.size();
        if (config->dnsResolverEnabled) address.TCPChecksum = address.UDPChecksum = 0;
    }
    PacketView view;
    if (!view.Read(bytes, size)) {
        if (address.Outbound && address.IPv6) {Drop("ipv6_invalid_packet"); return;}
        if (size >= 20 && (bytes[0] >> 4) == 4) {
            const auto peer = Read32(bytes + (address.Outbound ? 16 : 12));
            if (HandleFakeIpConflict(peer, bytes, address, size)) return;
            if (SyntheticAddress(peer)) {Drop("synthetic_invalid_packet"); return;}
        }
        if (config->fullRoutingServerId) Drop("full_routing_invalid_packet");
        else packetIo.Reinject(bytes, size, &address, 1);
        return;
    }
    logger->logLazy(LOGGER_LEVEL_DEBUG, [&] {return "packet_received" + Describe(view, address);});
    if (view.tuple.protocol == 17 && (view.tuple.remotePort == BootstrapDnsPort || view.tuple.localPort == BootstrapDnsPort)) {
        const auto tuple = address.Outbound && view.tuple.remotePort == BootstrapDnsPort ? view.tuple : view.IncomingTuple();
        const auto active = bootstrapDnsTuple.load(std::memory_order_acquire);
        if (active && tuple.remotePort == BootstrapDnsPort && BootstrapDnsKey(tuple) == active) {
            if (address.Outbound) packetIo.SendDirect(bytes, view.length, address);
            else packetIo.Reinject(bytes, view.length, &address, 1);
            return;
        }
    }
    if (!view.tuple.ipv6 && view.tuple.protocol == 17 && !(address.Outbound && SyntheticAddress(view.tuple.remoteIp))) {
        const auto tuple = address.Outbound ? view.tuple : view.IncomingTuple();
        if (diagnostics.DirectProbeMatches(tuple)) {
            if (address.Outbound) packetIo.SendDirect(bytes, size, address);
            else packetIo.Reinject(bytes, size, &address, 1);
            return;
        }
        const auto matches = [&](const auto& session) {
            return session && session->IsControlTuple(tuple.remoteIp, tuple.remotePort, tuple.localPort, address.Outbound != 0);
        };
        for (const auto& server : config->servers) {
            if (matches(server.transport->session)) {
                packetIo.Reinject(bytes, size, &address, 1);
                return;
            }
        }
        if (const auto sessions = preparingSessions.load()) {
            for (const auto& candidate : *sessions) {
                if (matches(candidate.lock())) {
                    packetIo.Reinject(bytes, size, &address, 1);
                    return;
                }
            }
        }
    }
    // Invalidate the exemption before allowing a new handshake on a recycled tuple.
    if (address.Outbound && !view.tuple.ipv6 && view.tuple.protocol == 6 && view.syn &&
        SyntheticAddress(view.tuple.remoteIp)) flows.RejectEarlierSyntheticHandshake(view);
    if (!view.tuple.ipv6 && view.tuple.protocol == 6 &&
        ((view.tcp.flags & 5) || ((view.tcp.flags & 2) && !(view.tcp.flags & 16))) &&
        !ResetAck(TcpIdentity(address.Outbound ? view.tuple : view.IncomingTuple()))) {
        Drop("ack_filter_reset_failed");
        return;
    }
    if (!address.Outbound) {Inbound(bytes, size, address, view, capturedAt); return;}
    Outbound(bytes, address, view, true, capturedAt);
}

void NetworkRuntime::Impl::SyntheticResponse(uint8_t* bytes, const PacketContext& address, const PacketView& view,
    size_t server, Clock::time_point capturedAt) {
    if (!config->dnsResolverEnabled) return;
    auto current = config;
    Packet packet{buffers.Copy(bytes, view.length), address, view, Clock::now(), capturedAt};
    if (!classifierCommands.TryPush([this, packet = std::move(packet), current, server] {
        const auto active = published.load();
        if (active != current) return;
        SyntheticDnsResolver::Outputs output;
        uint32_t wakeAddress = 0;
        syntheticDns.SetNetworkRevision(windowsRoutes);
        syntheticDns.Response(packet, server, *current, buffers, Clock::now(), output, wakeAddress);
        if (server && !output.empty()) {
            output.back().packet.captured = packet.captured;
            output.back().packet.fromTunnel = true;
        }
        if (output.empty() && !wakeAddress) return;
        networkCommands.Push([this, current, output = std::move(output), wakeAddress] {
            if (prepared || config != current) return;
            for (const auto& item : output) SendDns(item);
            if (wakeAddress) RetrySynthetic(wakeAddress);
        });
    })) Drop("synthetic_dns_queue_full");
}

void NetworkRuntime::Impl::RetrySynthetic(uint32_t ip) {
    for (auto& [key, group] : waiting)
        if (key.dstIp == ip && !group.readyGeneration) Request(key);
}

bool NetworkRuntime::Impl::PreserveSystemDns(const uint8_t* bytes, const PacketView& view, uint32_t interfaceIndex, bool inbound) {
    const auto& tuple = view.tuple;
    if ((inbound ? tuple.localPort : tuple.remotePort) != 53 || (tuple.protocol != 6 && tuple.protocol != 17)) return false;
    if (tuple.ipv6 && ((inbound ? tuple.local6 : tuple.remote6)[0] & 0xfe) == 0xfc) return true;
    const auto target = inbound ? tuple.localIp : tuple.remoteIp;
    const bool privateAddress = Local(target) || (target & 0xffc00000u) == 0x64400000u ||
        SyntheticDnsStore::Contains(target);
    TunnelRouteCache::DnsEndpoint endpoint{interfaceIndex};
    if (tuple.ipv6) endpoint.ipv6 = inbound ? tuple.local6 : tuple.remote6;
    else endpoint.ipv4 = target;
    DnsMessage message;
    const std::string_view name = message.Read(bytes, view) && message.response == inbound ? message.question : std::string_view{};
    return windowsRoutes.PreserveSystemDns(name, endpoint, !tuple.ipv6 && privateAddress, tuple.protocol == 6);
}

bool NetworkRuntime::Impl::RejectUnknownFakeIp(uint32_t ip) {
    if (!syntheticDns.HistoryUnknown() || !SyntheticDnsStore::CanIssue(ip)) return false;
    Drop("synthetic_dns_history_unknown");
    return true;
}

std::optional<FlowTable::PinnedDirect> NetworkRuntime::Impl::ValidateSyntheticDirectPin(const PacketView& view,
    const PacketContext& address, uint32_t fake, Clock::time_point now, const FlowTable::FinPayload& payload) {
    if (prepared || !config->dnsResolverEnabled || (packetIo.UsingWinpk() && !packetIo.winpk.ContextCurrent(address)))
        return std::nullopt;
    auto tuple = address.Outbound ? view.tuple : view.IncomingTuple();
    tuple.remoteIp = fake;
    // A delivered reset can invalidate the pin for any packet in its generation.
    if ((view.tcp.flags & 1) || (!address.Outbound && (view.tcp.flags & 4)) || flows.HasPendingPeerReset(tuple) ||
        ((view.tcp.flags & 0x16) == 0x10 && (address.Outbound ? flows.HasPendingPeerFin(tuple) : flows.HasPendingClientFin(tuple))))
        packetIo.reinject.Reap();
    auto pin = flows.SyntheticDirectPin(view, address, fake, routingEpoch, now, payload);
    if (!pin) return std::nullopt;
    const auto path = windowsRoutes.EquivalentSyntheticDirectPath(fake, pin->peer, true);
    if (!path || path->path != pin->path) return std::nullopt;
    if (path->revision != pin->revision && windowsRoutes.ChangesSince(pin->revision).NetworkChanged(address.Network.IfIdx))
        return std::nullopt;
    if (path->revision != windowsRoutes.Revision()) return std::nullopt;
    flows.ConfirmSyntheticDirectPath(tuple, pin->generation, path->revision);
    pin->revision = path->revision;
    return pin;
}

bool NetworkRuntime::Impl::HandleFakeIpConflict(uint32_t ip, uint8_t* bytes, PacketContext address, size_t length,
    const PacketView* captured) {
    if (!SyntheticDnsStore::Contains(ip) || ip == SyntheticDnsStore::DiagnosticEchoAddress) return false;
    if (RejectUnknownFakeIp(ip)) return true;
    const auto route = windowsRoutes.FakeIpRoute(ip);
    if (route == false) return false;
    if (syntheticDns.Issued(ip)) {
        if (route == true && captured && address.Outbound) {
            const auto now = Clock::now();
            const auto finPayload = DirectFinPayload(bytes, *captured);
            if (auto pin = ValidateSyntheticDirectPin(*captured, address, ip, now, finPayload)) {
                const auto result = flows.Lookup(*captured, address.Timestamp, now, FlowTable::Observation::Defer);
                if (result.action == FlowTable::Action::Send && result.generation == pin->generation &&
                    result.route.kind == FlowRoute::Kind::Direct && result.route.translatedIp == pin->peer &&
                    !(diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.TracksPort(captured->tuple) &&
                      diagnostics.RejectFallback(captured->tuple, result.route)) && pin->revision == windowsRoutes.Revision()) {
                    TranslateDirect(bytes, *captured, address, pin->peer, false);
                    SendSyntheticDirectTcp(bytes, length, *captured, address, ip, finPayload, pin->generation);
                    return true;
                }
            }
        }
        Drop("synthetic_dns_route_conflict");
        return true;
    }
    if (route != true) return false;
    packetIo.SendDirect(bytes, length, address);
    return true;
}

void NetworkRuntime::Impl::Outbound(uint8_t* bytes, PacketContext address, const PacketView& view,
    bool allowSyntheticDns, Clock::time_point capturedAt, bool waitedForRoute) {
    if (!view.tuple.ipv6 && HandleFakeIpConflict(view.tuple.remoteIp, bytes, address, view.length, &view)) return;
    const bool synthetic = SyntheticAddress(view.tuple.remoteIp);
    if (synthetic && !config->dnsResolverEnabled) {Drop("synthetic_dns_disabled"); return;}
    if (!synthetic && PreserveSystemDns(bytes, view, address.Network.IfIdx)) {
        packetIo.SendDirect(bytes, view.length, address);
        return;
    }
    const auto& remote6 = view.tuple.remote6;
    const bool routerDns = view.tuple.ipv6 && !config->fullRoutingServerId &&
        remote6[0] == 0xfe && (remote6[1] & 0xc0) == 0x80;
    if ((!view.tuple.ipv6 || routerDns) && allowSyntheticDns && config->dnsResolverEnabled && !synthetic &&
        view.tuple.protocol == 17 && view.tuple.remotePort == 53 && !syntheticDns.HistoryUnknown() &&
        windowsRoutes.FakeIpRoute() == false) {
        auto current = config;
        Packet packet{buffers.Copy(bytes, view.length), address, view, Clock::now(), capturedAt, !config->fullRoutingServerId};
        if (!classifierCommands.TryPush([this, packet = std::move(packet), current] {
            const auto active = published.load();
            if (active != current) return;
            SyntheticDnsResolver::Outputs output;
            const auto now = Clock::now();
            const auto owner = directory.Find(packet.view.tuple, packet.address.Timestamp, false, now);
            if (owner && !current->blockedRoutes.processRules.empty() &&
                current->BlocksProcess(owner->owner->process->Name())) return;
            const auto* server = owner ? current->Process(owner->owner->process->Name()) : nullptr;
            syntheticDns.SetNetworkRevision(windowsRoutes);
            const auto handled = !PreserveSystemDns(packet.bytes->data(), packet.view, packet.address.Network.IfIdx) &&
                !syntheticDns.HistoryUnknown() && windowsRoutes.FakeIpRoute() == false &&
                syntheticDns.Query(packet, *current, buffers, now, output,
                    server ? server->transport->id : 0, &windowsRoutes);
            FlushDns(current, {});
            if (handled && output.empty()) return;
            networkCommands.Push([this, packet, current, handled, output = std::move(output), now,
                finished = logger->isEnabled(LOGGER_LEVEL_WARNING) ? Clock::now() : Clock::time_point{}]() mutable {
                if (prepared || config != current) return;
                if (!handled) Outbound(packet.bytes->data(), packet.address, packet.view, false, packet.captured, packet.waitedForRoute);
                else for (auto& item : output) {
                    if (finished != Clock::time_point{} && item.packet.captured != Clock::time_point{} &&
                        logger->isEnabled(LOGGER_LEVEL_WARNING)) {
                        item.packet.stages.Switch(PacketStages::ClassifierQueue, packet.received);
                        item.packet.stages.Switch(PacketStages::Classification, now);
                        item.packet.stages.Switch(PacketStages::ClassifierQueue, finished);
                        item.packet.stages.Switch(PacketStages::Count, Clock::now());
                    }
                    SendDns(item);
                }
            });
        })) Drop("synthetic_dns_queue_full");
        return;
    }
    if (diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.TracksPort(view.tuple))
        diagnostics.ObserveProbe(view.tuple, bytes, view.length);
    if (view.tuple.ipv6 && (view.tuple.remote6[0] & 0xe0) != 0x20) {
        packetIo.SendDirect(bytes, view.length, address);
        return;
    }
    if (!view.tuple.ipv6 && Local(view.tuple.remoteIp)) {
        if (diagnostics.enabled.load(std::memory_order_relaxed) && diagnostics.TracksPort(view.tuple) &&
            diagnostics.RejectFallback(view.tuple, {})) { Drop("diagnostic_destination_local"); return; }
        const bool privateDns = view.tuple.protocol == 17 && view.tuple.remotePort == 53 &&
            PrivateIpv4(view.tuple.remoteIp) &&
            (config->fullRoutingServerId || config->hasDomainRules || !config->processes.empty() || !config->blockedRoutes.processRules.empty());
        if (!privateDns) {
            packetIo.SendDirect(bytes, view.length, address); return;
        }
        if (config->fullRoutingServerId) {
            DnsMessage message;
            if (!message.Read(bytes, view) || message.response) {
                packetIo.SendDirect(bytes, view.length, address); return;
            }
        }
    }
    if (config->fullRoutingServerId && !synthetic) {
        FlowRoute route{FlowRoute::Kind::Tunnel, config->fullRoutingServerId, 0};
        if (diagnostics.enabled.load(std::memory_order_relaxed)) {
            const auto owner = directory.Find(view.tuple, address.Timestamp, view.syn, Clock::now());
            if (owner && diagnostics.Selected(owner->owner->process)) {
                const auto& process = owner->owner->process;
                const bool forced = diagnostics.TracksPort(view.tuple) && diagnostics.Route(process, route, &view.tuple);
                diagnostics.Observe(view.tuple, process, route, forced ? "diagnostic_override" : "full_routing");
            }
            if (diagnostics.TracksPort(view.tuple) && diagnostics.RejectFallback(view.tuple, route)) {
                Drop("diagnostic_route_unconfirmed");
                return;
            }
        }
        SendCaptured(bytes, view, address, route, {capturedAt, waitedForRoute});
        return;
    }
    auto result = flows.Lookup(view, address.Timestamp, Clock::now());
    logger->logLazy(LOGGER_LEVEL_DEBUG, [&] {
        return std::string("route_lookup reason=") + result.reason + Describe(view, address) +
            " generation=" + std::to_string(result.generation) + " server_id=" + std::to_string(result.route.serverId);
    });
    if (result.action == FlowTable::Action::Send && diagnostics.enabled.load(std::memory_order_relaxed)) {
        if (result.owner && diagnostics.Selected(result.owner->owner->process))
            diagnostics.Observe(view.tuple, result.owner->owner->process, result.route, result.reason);
        if ((!result.owner || diagnostics.Selected(result.owner->owner->process)) &&
            diagnostics.TracksPort(view.tuple) && diagnostics.RejectFallback(view.tuple, result.route)) {
            Drop("diagnostic_route_unconfirmed"); return;
        }
    }
    if (result.action == FlowTable::Action::Drop) {Drop(result.reason); return;}
    bool ordered = false;
    if (result.action == FlowTable::Action::Send && result.generation && !waiting.empty()) {
        const auto pending = waiting.find(FlowKey::From(view.tuple));
        ordered = pending != waiting.end() && pending->second.readyGeneration == result.generation;
    }
    if (result.action == FlowTable::Action::Send && !ordered &&
        (synthetic || !(view.tuple.protocol == 17 && view.tuple.remotePort == 53))) {
        if (synthetic && !result.route.translatedIp) {Drop("synthetic_route_unavailable"); return;}
        if (result.route.kind == FlowRoute::Kind::Direct) {
            if (result.route.translatedIp) {
                TranslateDirect(bytes, view, address, result.route.translatedIp, false);
            } else if (!view.tuple.ipv6 && view.tuple.protocol == 6 && view.tcp.flags == 16 &&
                !ackSamples.empty() && view.length == view.header + size_t(bytes[view.header + 12] >> 4) * 4) {
                auto sample = ackSamples.find(TcpIdentity(view.tuple));
                if (sample != ackSamples.end() && sample->second.generation == result.generation) ++sample->second.hits;
            }
            if (result.route.translatedIp && view.tuple.protocol == 6 && !view.tuple.ipv6)
                SendSyntheticDirectTcp(bytes, view.length, view, address, view.tuple.remoteIp, DirectFinPayload(bytes, view));
            else SendDirectWithSyntheticProof(bytes, view.length, address, view.tuple, result.route.translatedIp, nullptr,
                result.generation, result.owner);
        } else SendCaptured(bytes, view, address, result.route, {capturedAt, waitedForRoute});
        return;
    }
    Defer(bytes, view.length, address, view, {capturedAt, waitedForRoute || result.action != FlowTable::Action::Send});
}

bool NetworkRuntime::Impl::ReplyFilter::Add(uint8_t protocol, uint16_t port, uint32_t remoteIp) {
    if (protocol != 6 && protocol != 17) broad = true;
    if (broad) return false;
    if (remoteIp) endpoints.emplace(protocol, port, remoteIp);
    else services.emplace(protocol, port);
    if (services.size() + endpoints.size() + localUdp.size() > Limit) broad = true;
    return !broad;
}

std::string NetworkRuntime::Impl::ReplyFilter::Expression() const {
    if (broad) return DirectIp::Filter;
    std::string filter = std::string("(") + DirectIp::Filter +
        ") and (outbound or ipv6 or icmp or fragment or tcp.Syn or tcp.Fin or tcp.Rst or udp.SrcPort == 53";
    for (auto port : localUdp) filter += " or udp.DstPort == " + std::to_string(port);
    for (auto [protocol, port] : services) {
        filter += protocol == 6 ? " or tcp.SrcPort == " : " or udp.SrcPort == ";
        filter += std::to_string(port);
    }
    for (auto [protocol, port, remoteIp] : endpoints) {
        filter += " or (ip.SrcAddr == " + Ip(remoteIp) +
            (protocol == 6 ? " and tcp.SrcPort == " : " and udp.SrcPort == ") + std::to_string(port) + ")";
    }
    filter += ")";
    if (!acks.empty()) {
        filter += " and (inbound or !ip or fragment or !tcp or !tcp.Ack or tcp.Syn or tcp.Fin"
            " or tcp.Rst or tcp.Urg or tcp.Psh or tcp.PayloadLength > 0 or (";
        bool first = true;
        for (const auto& key : acks) {
            if (!first) filter += " and ";
            first = false;
            filter += "(ip.SrcAddr != " + Ip(key[0]) + " or ip.DstAddr != " + Ip(key[1]) +
                " or tcp.SrcPort != " + std::to_string(key[2]) + " or tcp.DstPort != " + std::to_string(key[3]) + ")";
        }
        filter += "))";
    }
    return filter;
}

bool NetworkRuntime::Impl::UpdateReader(const Configuration& next, uint8_t protocol, uint16_t port, uint32_t remoteIp) {
    // Disabled when using a single legacy handle (also used by the mock driver).
    if (packetIo.ReaderCount() == 0) return true;
    if (protocol && (installed.broad || installed.services.contains({protocol, port}) ||
        installed.endpoints.contains({protocol, port, remoteIp}))) return true;

    const auto makePlan = [&](bool useEndpoints) {
        ReplyFilter plan;
        plan.broad = next.fullRoutingServerId || next.inboundPorts.size() >= ReplyFilter::Limit ||
            flows.RetiredDirectReplyCount() >= ReplyFilter::Limit;
        if (plan.broad) return plan;
        for (const auto& entry : next.inboundPorts) plan.localUdp.insert(entry.first);
        if (auto dnsPort = syntheticDns.Port()) plan.localUdp.insert(dnsPort);
        if (protocol) plan.Add(protocol, port, useEndpoints ? remoteIp : 0);
        // Cover the new wire endpoint before Commit inserts its reverse mapping and the packet is sent.
        flows.DirectReplyEndpoints([&](const FlowKey& wire) {
            return plan.Add(wire.proto, wire.dstPort, useEndpoints && !wire.ipv6 ? wire.dstIp : 0);
        });
        if (!plan.broad) plan.acks = selectedAcks;
        return plan;
    };
    auto plan = makePlan(true);
    if (plan.broad && !plan.endpoints.empty()) plan = makePlan(false);
    if (plan == installed || (plan.broad && installed.broad)) return true;
    // Bound churn during bursts. Widen once and retry narrowing after a quiet period.
    if (packetIo.ReaderCount() >= 2) {
        if (installed.broad) return true;
        plan.broad = true;
    }
    bool opened = !plan.broad && packetIo.AddReader(plan.Expression().c_str());
    if (!opened && !plan.broad && !plan.endpoints.empty()) {
        plan = makePlan(false);
        if (plan == installed) return true;
        if (!plan.broad) opened = packetIo.AddReader(plan.Expression().c_str());
    }
    if (!opened) {
        plan.broad = true;
        if (installed.broad) return true;
        opened = packetIo.AddReader(DirectIp::Filter);
    }
    if (!opened) {
        Error("reply_filter_open_failed", GetLastError());
        return false;
    }
    if (!packetIo.ShutdownPreviousReader()) {
        Error("reply_filter_shutdown_failed", GetLastError());
        if (const auto error = packetIo.DiscardLastReader(); error != ERROR_SUCCESS) {
            Error("divert_close_failed", error);
            Halt();
        }
        return false;
    }
    if (plan.broad) {
        selectedAcks.clear();
        plan.acks.clear();
    }
    installed = std::move(plan);
    refreshAfter = Clock::now() + std::chrono::seconds(5);
    return true;
}

bool NetworkRuntime::Impl::ResetAck(const TcpKey& key) {
    ackSamples.erase(key);
    selectedAcks.erase(key);
    return !installed.acks.contains(key) || UpdateReader(*config);
}

void NetworkRuntime::Impl::RankAcks(Clock::time_point now) {
    rankAfter = now + std::chrono::milliseconds(600);
    if (installed.broad || packetIo.ReaderCount() != 1 || ackSamples.empty()) return;
    // Keep quiet connections eligible when traffic moves between existing sockets.
    std::vector<std::pair<unsigned, TcpKey>> candidates;
    bool refresh = false;
    for (auto it = ackSamples.begin(); it != ackSamples.end();) {
        const auto count = std::exchange(it->second.hits, 0u);
        if (count) it->second.observed = now;
        if (now - it->second.observed >= std::chrono::minutes(1)) {
            if (selectedAcks.erase(it->first)) {
                it->second.observed = now;
                refresh = true;
                ++it;
                continue;
            }
            it = ackSamples.erase(it);
            continue;
        }
        if (count >= 12 && !selectedAcks.contains(it->first)) candidates.emplace_back(count, it->first);
        ++it;
    }
    if (candidates.empty() && !refresh) return;
    constexpr size_t limit = 16;
    if (!selectedAcks.empty() && candidates.size() + selectedAcks.size() > limit) {
        if (!refresh && now < sampleAfter) return;
        // Exempt flows are invisible. Give all contenders one common sample window.
        selectedAcks.clear();
        sampleAfter = now + std::chrono::seconds(5);
    } else {
        std::sort(candidates.rbegin(), candidates.rend());
        for (const auto& candidate : candidates) {
            if (selectedAcks.size() == limit) break;
            selectedAcks.insert(candidate.second);
        }
    }
    if (!UpdateReader(*config)) selectedAcks = installed.acks;
}

bool NetworkRuntime::Impl::AdvanceReader() {
    DWORD error;
    const auto advanced = packetIo.AdvanceReader(error);
    if (error != ERROR_SUCCESS) Error("divert_close_failed", error);
    return advanced;
}

DWORD NetworkRuntime::Impl::CloseDivert(HANDLE& handle) {
    if (handle == INVALID_HANDLE_VALUE) return ERROR_SUCCESS;
    if (api.close(handle)) {
        handle = INVALID_HANDLE_VALUE;
        return ERROR_SUCCESS;
    }
    const auto error = GetLastError();
    Error("divert_close_failed", error);
    return error ? error : ERROR_GEN_FAILURE;
}

bool NetworkRuntime::Impl::Issue(PacketIo::Receive& receive) {
    for (;;) {
        DWORD error;
        if (packetIo.Issue(receive, error)) return true;
        if (error == ERROR_NO_DATA && AdvanceReader()) continue;
        if (error != ERROR_SUCCESS) ReceiveError("network_receive_failed", error);
        return false;
    }
}

void NetworkRuntime::Impl::PublishConfiguration(std::shared_ptr<const Configuration> next) {
    std::lock_guard lock(publicationMutex);
    if (const auto previous = published.load()) {
        for (const auto& server : previous->servers) {
            if (!server.transport->session) continue;
            const auto kept = next && std::any_of(next->servers.begin(), next->servers.end(), [&](const auto& replacement) {
                return replacement.transport == server.transport && replacement.rules.profileId == server.rules.profileId;
            });
            if (!kept) server.transport->session->DisableSessionAdmin();
        }
    }
    if (next && WaitForSingleObject(stop, 0) == WAIT_OBJECT_0) {
        for (const auto& server : next->servers)
            if (server.transport->session) server.transport->session->DisableSessionAdmin();
        next.reset();
    }
    published.store(std::move(next));
}

std::shared_ptr<Transport> NetworkRuntime::Impl::FindAdminTransport(const std::string& profile, const std::string* expectedMirror) const {
    if (const auto active = published.load()) {
        for (const auto& server : active->servers)
            if (server.rules.profileId == profile && server.transport->session &&
                (!expectedMirror || server.rules.mirrorId == *expectedMirror))
                return server.transport;
    }
    return {};
}

bool NetworkRuntime::Impl::MatchesOnlinePortsTarget(const std::string& profile, const std::string& credential,
                                                     const std::string& host) const {
    if (!running.load()) return false;
    const auto active = published.load();
    bool matched = false;
    if (active) for (const auto& server : active->servers) {
        if (server.rules.profileId != profile) continue;
        if (matched || server.rules.credentialId != credential || server.rules.serverIP != host || !server.transport->session)
            return false;
        matched = true;
    }
    return matched && running.load() && published.load() == active;
}

std::string NetworkRuntime::Impl::RequestProfileAdmin(const std::string& profile, const OperationId& operation,
                                                      const Buffer& command, const Fingerprint* fingerprint,
                                                      const OperationId* initiator, const std::string* expectedMirror) {
    if (!running.load()) return R"({"error":"session_changed"})";
    const auto transport = FindAdminTransport(profile, expectedMirror);
    if (!transport) return R"({"error":"profile_not_configured"})";
    if (fingerprint && (!initiator || !transport->session->MatchesAdminIdentity(*fingerprint, *initiator)))
        return R"({"error":"admin_identity_changed"})";
    const auto result = transport->session->RequestSessionAdmin(operation, command);
    // A path change cannot turn a possibly applied mutation into a safe failure.
    if (result == R"({"error":"operation_outcome_unknown"})") return result;
    if (!running.load() || FindAdminTransport(profile, expectedMirror) != transport) return R"({"error":"session_changed"})";
    return result;
}

void NetworkRuntime::Impl::ApplyPrepared() {
    if (!prepared) return;
    if (packetIo.UsingWinpk() && !packetIo.winpk.TopologyCurrent()) return;
    if (packetIo.UsingWinpk() && prepared->config->fullRoutingServerId && packetIo.winpk.HasPpp()) {
        logger->log(LOGGER_LEVEL_ERROR, "winpk_full_routing_with_ppp");
        if (prepared->completion) prepared->completion->set_value(false);
        prepared.reset();
        return;
    }
    packetIo.tunnel.Reap(); packetIo.reinject.Reap();
    if (packetIo.tunnel.Busy() || packetIo.reinject.Busy()) return;
    if (!prepared->config->dnsResolverEnabled) {
        auto& next = *prepared->config;
        next.dnsResolverReservedThrough = (std::max)(next.dnsResolverReservedThrough, syntheticDns.LastAllocated());
        next.dnsResolverReserveRange = next.dnsResolverReservedThrough != 0;
    }
    const bool fullChanged = config->fullRoutingServerId != prepared->config->fullRoutingServerId;
    const bool routingChanged = fullChanged ||
        config->dnsResolverReserveRange != prepared->config->dnsResolverReserveRange ||
        config->dnsResolverEnabled != prepared->config->dnsResolverEnabled;
    const bool samePolicy = SameRoutingPolicy(*config, *prepared->config);
    const bool sameDomains = samePolicy || SameDomainPolicy(*config, *prepared->config);
    selectedAcks.clear();
    ackSamples.clear();
    if (!UpdateReader(*prepared->config)) {
        selectedAcks = installed.acks;
        if (prepared->completion) prepared->completion->set_value(false);
        prepared.reset();
        return;
    }
    config = std::move(prepared->config);
    if (packetIo.UsingWinpk()) packetIo.winpk.SetFullRouting(config->fullRoutingServerId != 0);
    if (!routingChanged && config->HasBlocks()) directIp.Clear();
    ApplyRoutes(*config, std::move(prepared->routes));
    if (routingChanged) {
        // A DNS mode switch does not start new TCP connections. Preserve their
        // existing tunnel and reverse mappings until normal generation expiry.
        if (fullChanged) flows.Clear();
        directIp.Clear();
        dropped += pendingPackets;
        waiting.clear(); waitingPorts.clear(); waitingDeadlines.Clear(); pendingPackets = pendingBytes = 0;
        readyWaiting.clear(); classificationRetries.clear();
    }
    restartBlockedRoutes = config->blockedRoutes;
    restartRules.emplace(); restartRules->reserve(config->servers.size());
    restartFullRoutingProfileId.clear();
    for (const auto& server : config->servers) {
        restartRules->push_back(server.rules);
        if (server.transport->id == config->fullRoutingServerId) restartFullRoutingProfileId = server.rules.profileId;
    }
    restartMss = config->mss; restartLogLevel = config->logLevel;
    restartDnsResolverEnabled = config->dnsResolverEnabled;
    PublishConfiguration(config);
    if (auto sessions = preparingSessions.load()) {
        const auto active = [&](const auto& candidate) {
            const auto session = candidate.lock();
            return !session || std::any_of(config->servers.begin(), config->servers.end(), [&](const auto& server) {
                return server.transport->session == session;
            });
        };
        if (std::all_of(sessions->begin(), sessions->end(), active))
            preparingSessions.compare_exchange_strong(sessions, {});
    }
    if (!samePolicy) {
        ++routingEpoch;
        std::unordered_set<size_t> ids;
        for (const auto& server : config->servers) ids.insert(server.transport->id);
        flows.Servers(ids);
        flows.RecheckRoutes([&](const FlowKey& key, const FlowRoute& route, const OwnerRecord& owner, const RouteEvidence& evidence) {
            return KeepExistingRoute(*config, sameDomains, ownPid, key, route, owner, evidence);
        });
    }
    logger->setLevel(config->logLevel);
    if (prepared->completion) prepared->completion->set_value(true);
    prepared.reset();
    ResumeRoutes();
    for (auto& entry : waiting) {entry.second.outstanding = false; Request(entry.first);}
    logger->log(LOGGER_LEVEL_INFO, "runtime_config_applied version=" + std::to_string(config->version));
}

void NetworkRuntime::Impl::NetworkLoop() {
    std::array<PacketIo::Receive, 2> receive{PacketIo::Receive(packetIo), PacketIo::Receive(packetIo)};
    size_t index = 0;
    const bool useWinpk = packetIo.UsingWinpk();
    if (!useWinpk && !Issue(receive[index])) {Halt(); return;}
    auto checkWinpk = Clock::now();
    bool winpkSettling = false;
    size_t consecutiveBatchErrors = 0;
    uint64_t totalBatchErrors = 0;
    while (WaitForSingleObject(stop, 0) == WAIT_TIMEOUT) {
        if (useWinpk) {
            const auto now = Clock::now();
            if (now >= checkWinpk || !packetIo.winpk.TopologyCurrent()) {
                if (!packetIo.winpk.RefreshTopology(now)) {
                    packetIo.Fail();
                    break;
                }
                checkWinpk = now + std::chrono::milliseconds(500);
            }
            if (!packetIo.winpk.TopologyCurrent()) {
                if (!winpkSettling) {
                    logger->log(LOGGER_LEVEL_WARNING,
                        std::string("winpk_topology_pending reason=") + packetIo.winpk.Diagnostic());
                    winpkSettling = true;
                }
                WaitForSingleObject(stop, WinpkPacketIo::SettlePoll);
                continue;
            }
            if (winpkSettling) {
                logger->log(LOGGER_LEVEL_WARNING, "winpk_topology_restored");
                winpkSettling = false;
            }
        }
        packetIo.tunnel.Reap(); packetIo.reinject.Reap();
        std::function<void()> command;
        for (size_t i = 0; i < 32 && networkCommands.Pop(command); ++i) {command(); command = {};}
        ApplyPrepared();
        if (!prepared) {
            if (!useWinpk) {
                if (const auto tick = Clock::now(); tick >= rankAfter) RankAcks(tick);
            }
            const auto retryCount = (std::min)(classificationRetries.size(), size_t(32));
            for (size_t i = 0; i < retryCount; ++i) {
                const auto key = classificationRetries.front(); classificationRetries.pop_front();
                auto found = waiting.find(key); if (found != waiting.end()) found->second.retryQueued = false;
                Request(key);
            }
            DrainReady(); ExpireWaiting(); DrainSessions();
            if (Clock::now() >= routeResumeAt) ResumeRoutes();
        }
        if (useWinpk) {
            if (!prepared && !packetIo.ReadWinpk([&](auto* bytes, auto length, auto context, auto observed) {
                if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT) return false;
                PacketReceived(bytes, length, context, observed);
                return WaitForSingleObject(stop, 0) == WAIT_TIMEOUT;
            })) break;
        }
        auto& current = receive[index];
        if (const auto error = packetIo.Poll(current); error != ERROR_SUCCESS) {
            if (error == ERROR_NO_DATA && AdvanceReader()) {
                if (!Issue(current)) break;
                continue;
            }
            if (WaitForSingleObject(stop, 0) == WAIT_TIMEOUT ||
                (error != ERROR_OPERATION_ABORTED && error != ERROR_NO_DATA))
                Error("network_receive_failed", error);
            break;
        }
        if (!useWinpk && current.Ready() && !prepared) {
            const auto filled = index;
            index ^= 1;
            if (!Issue(receive[index])) break;
            auto& batch = receive[filled];
            const auto began = Clock::now();
            BatchScope senders(packetIo.reinject, packetIo.tunnel, logger);

            const auto [addressCount, parsed, invalid] = batch.Validate();
            if (parsed) packetIo.RecordReceive();
            batch.Visit(parsed, [this](auto* bytes, auto length, auto context, auto observed) {
                PacketReceived(bytes, length, context, observed);
            });

            if (invalid) {
                ++consecutiveBatchErrors;
                ++totalBatchErrors;
                if (consecutiveBatchErrors == 1) {
                    logger->log(LOGGER_LEVEL_ERROR,
                        "network_batch_invalid addresses=" + std::to_string(addressCount) +
                        " parsed=" + std::to_string(parsed) +
                        " dropped=" + std::to_string(addressCount - parsed) +
                        " reason=" + invalid);
                }
                senders.Finish();
                if (consecutiveBatchErrors >= MaximumConsecutiveBatchErrors) {
                    logger->log(LOGGER_LEVEL_ERROR,
                        "network_batch_unusable consecutive=" + std::to_string(consecutiveBatchErrors) +
                        " total=" + std::to_string(totalBatchErrors));
                    Halt();
                    break;
                }
                continue;
            }
            consecutiveBatchErrors = 0;
            senders.Finish();
            logger->recordDelay(NetworkWarning::BatchProcessing, began);
            continue;
        }
        const auto now = Clock::now();
        const bool busy = packetIo.tunnel.Busy() || packetIo.reinject.Busy() || prepared.has_value();
        const auto due = prepared ? now + std::chrono::milliseconds(10) :
            (std::min)(waitingDeadlines.Next(now + std::chrono::hours(24)), routeResumeAt);
        auto wait = static_cast<DWORD>((std::min)(int64_t(busy ? 10 : INFINITE - 1),
            (std::max)(int64_t(0), std::chrono::duration_cast<std::chrono::milliseconds>(due - now).count())));
        if (!sessionWaiting.empty()) wait = (std::min)(wait, DWORD(20));
        if (!readyWaiting.empty() && !prepared) wait = 0;
        if (!classificationRetries.empty() && !prepared) wait = (std::min)(wait, DWORD(1));
        if (useWinpk) {
            HANDLE events[]{stop, networkCommands.Event(), packetIo.winpk.Event()};
            WaitForMultipleObjects(prepared ? 2 : 3, events, FALSE, (std::min)(wait, DWORD(500)));
        } else {
            HANDLE events[]{stop, receive[index].Event(), networkCommands.Event()};
            if (receive[index].Ready()) WaitForSingleObject(stop, wait);
            else WaitForMultipleObjects(3, events, FALSE, wait);
        }
    }
    Halt();
    for (auto& item : receive) item.Cancel();
    packetIo.tunnel.RequestStop(); packetIo.reinject.RequestStop(); packetIo.tunnel.Drain(); packetIo.reinject.Drain();
}

bool NetworkRuntime::Impl::Start(bool winpk) {
    if (running.load() && WaitForSingleObject(stop, 0) == WAIT_TIMEOUT) return true;
    if (!stop) return false;
    if (Stop() != ERROR_SUCCESS) return false;
    packetIo.ResetStatus();
    WSADATA data{};
    if (WSAStartup(MAKEWORD(2, 2), &data) != 0) return false;
    winsock = true;
    captured.store(0); sentTunnel.store(0); deferred.store(0); dropped.store(0);
    dnsObservationsLost = 0; lastSummary = Clock::now();
    outboundDelay = {}; inboundDelay = {};
    ResetEvent(stop);
    networkCommands.Reset(); classifierCommands.Reset(); windowsCommands.Reset(); socketCommands.Reset();
    if (windowsRoutes.Start() != NO_ERROR || !packetIo.reinject.Reset() || !packetIo.tunnel.Reset()) return false;
    windowsRoutes.FakeIpRoute();
    const auto dnsEnabled = restartRules ? restartDnsResolverEnabled : initial->GetDnsResolverEnabled();
    const auto dnsGuard = syntheticDns.Preflight(dnsEnabled);
    if (!dnsGuard) {
        Error("synthetic_dns_init_failed", ERROR_NOT_READY);
        Stop();
        return false;
    }
    config = Prepare(restartRules ? *restartRules : initial->GetServers(),
        restartRules ? restartBlockedRoutes : initial->GetBlockedRoutes(),
        restartRules ? restartMss : initial->GetTunnelMaxMss(),
        restartRules ? restartLogLevel : initial->GetLogLevel(),
        restartRules ? restartFullRoutingProfileId : initial->GetFullRoutingProfileId(),
        dnsEnabled, *dnsGuard, {}, routes);
    if (!config) return false;
    published.store(config);
    socket = api.open("protocol == 6 or protocol == 17", WINDIVERT_LAYER_SOCKET, 0,
        WINDIVERT_FLAG_SNIFF | WINDIVERT_FLAG_RECV_ONLY);
    if (socket == INVALID_HANDLE_VALUE) {Error("socket_open_failed", GetLastError()); return false;}
    ConfigureProbes();
    socketThread = std::thread([this] {try {SocketLoop();} catch (...) {Error("socket_thread_failed", ERROR_NOT_ENOUGH_MEMORY); Halt();}});
    SeedSockets(winpk);
    if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT) return false;
    if (winpk) {
        const auto state = packetIo.OpenWinpk(config->fullRoutingServerId != 0, stop);
        if (std::strcmp(state, "ready")) {
            logger->log(LOGGER_LEVEL_ERROR, std::string("winpk_open_failed state=") + state);
            packetIo.Fail();
            return false;
        }
    } else {
        if (packetIo.OpenSend()) {
            if (!packetIo.AddReader(DirectIp::Filter)) {
                if (const auto error = packetIo.CloseSend(); error != ERROR_SUCCESS) {
                    Error("divert_close_failed", error);
                    return false;
                }
            } else {
                installed.broad = true;
                UpdateReader(*config);
                if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT) return false;
            }
        }
        if (!packetIo.Active() && !packetIo.OpenCombined(DirectIp::Filter)) {
            Error("network_open_failed", GetLastError());
            return false;
        }
    }
    packetIo.reinject.SetErrorHandler([this](DWORD code) {Error("reinject_send_failed", code);});
    packetIo.tunnel.SetErrorHandler([this](DWORD code) {Error("tunnel_send_failed", code);});
    syntheticRepliesAllowed.store(true);
    running.store(true);
    classifierThread = std::thread([this] {Worker(classifierCommands, &Impl::DnsWait);});
    windowsThread = std::thread([this] {Worker(windowsCommands);});
    maintenanceThread = std::thread([this] {try {Maintenance();} catch (...) {Error("maintenance_thread_failed", ERROR_NOT_ENOUGH_MEMORY); Halt();}});
    networkThread = std::thread([this] {
        try {NetworkLoop();} catch (...) {
            Error("network_thread_failed", ERROR_NOT_ENOUGH_MEMORY); Halt();
            packetIo.tunnel.RequestStop(); packetIo.reinject.RequestStop(); packetIo.tunnel.Drain(); packetIo.reinject.Drain();
        }
    });
    profiles.Start([this](const std::string& profile) {
        const auto active = published.load();
        if (active) for (const auto& server : active->servers)
            if (server.rules.profileId == profile && server.transport->session)
            {
                const auto& session = server.transport->session;
                auto status = session->Details();
                status.mirrorId = server.rules.mirrorId;
                return status;
            }
        return ProtocolProfiles::ProfileStatus{};
    }, [this](const std::string& profile) {
        const auto active = published.load();
        if (active) for (const auto& server : active->servers) {
            if (server.rules.profileId != profile || !server.transport->session) continue;
            const auto access = server.transport->session->OpenDiagnostics();
            if (!access.port) return std::string();
            const auto address = ntohl(server.transport->destination);
            const auto host = std::to_string(address >> 24) + "." + std::to_string((address >> 16) & 255) + "." +
                std::to_string((address >> 8) & 255) + "." + std::to_string(address & 255);
            return DiagnosticSession::Json{{"ok", true}, {"host", host},
                {"port", access.port}, {"fingerprint", access.fingerprint}, {"ticket", access.ticket}}.dump();
        }
        return std::string();
    }, [this](const std::string& profile, const std::string& action) {
        const auto active = published.load();
        if (active) for (const auto& server : active->servers) {
            const auto& session = server.transport->session;
            if (server.rules.profileId != profile || !session) continue;
            if (action.empty()) return session->CompatibilityAction();
            if (action == "try_legacy" && session->RequestCompatibility()) return std::string("accepted");
        }
        return std::string();
    }, [this](const std::string& profile, const OperationId& operation, const Buffer& command) {
        return RequestProfileAdmin(profile, operation, command);
    }, [this](const std::string& profile, uint16_t first, uint16_t last) {
        const auto active = published.load();
        if (active) for (const auto& server : active->servers)
            if (server.rules.credentialId == profile && server.transport->session)
                server.transport->session->SetControlPortRange(first, last);
    }, [this](uint32_t pid, const std::string& host, const std::string& profile) {
        const auto owner = LoadInstalledMigaAgentIdentity(pid);
        std::vector<std::string> result;
        if (!owner || !owner->isAlive())
            return result;
        for (const auto address : ControlEntryAddresses(host, profile))
            result.push_back(Ip(address));
        return result;
    }, [this](const std::string& profile, const std::string& credential, const std::string& host) {
        return MatchesOnlinePortsTarget(profile, credential, host);
    }, [this](const std::string& profile, const OperationId& operation, const Buffer& command,
              const Fingerprint& fingerprint, const OperationId& initiator, const std::string& expectedMirror) {
        return RequestProfileAdmin(profile, operation, command, &fingerprint, &initiator, &expectedMirror);
    });
    diagnostics.Start([this](DWORD pid, const DiagnosticSession::Json& request) {
        using Json = DiagnosticSession::Json;
        const auto target = request.value("target_pid", pid);
        if (target != pid && request.value("mode", "tunnel") != "rules")
            return Json{{"ok", false}, {"error", "external_process_requires_rules_mode"}};
        auto owner = processes.Get(target, LoadWindowsProcessIdentity);
        if (!owner->isAlive()) return Json{{"ok", false}, {"error", "process_unavailable"}};
        const auto profileValue = request.find("profile_id");
        const auto profile = profileValue != request.end() && profileValue->is_string() ? profileValue->get<std::string>() : std::string();
        const auto force = request.value("mode", "tunnel") == "tunnel";
        auto active = published.load();
        const Server* selected = nullptr;
        if (active) for (const auto& item : active->servers) {
            if (profile.empty() || item.rules.profileId != profile) continue;
            if (selected) return Json{{"ok", false}, {"error", "ambiguous_server"}};
            selected = &item;
        }
        if (selected && selected->transport->session && selected->transport->session->Status() == "ready") {
            diagnostics.Configure(owner, selected->transport->id, force);
            return Json{{"ok", true}, {"pid", owner->pid}, {"server_id", selected->transport->id}, {"mode", force ? "tunnel" : "rules"}};
        }
        diagnostics.Configure(owner, 0, false);
        return Json{{"ok", true}, {"pid", owner->pid}, {"local_only", true}, {"mode", "rules"}};
    });
    logger->log(LOGGER_LEVEL_INFO, "network_runtime_started");
    return true;
}

DWORD NetworkRuntime::Impl::Stop() {
    const bool wasRunning = running.load();
    syntheticRepliesAllowed.store(false);
    running.store(false);
    SetEvent(stop);
    PublishConfiguration({});
    profiles.Stop();
    networkCommands.Close(); classifierCommands.Close(); windowsCommands.Close(); socketCommands.Close();
    for (auto* thread : {&networkThread, &socketThread, &classifierThread, &windowsThread, &maintenanceThread})
        if (thread->joinable()) thread->join();
    diagnostics.Stop();
    const bool active = wasRunning || packetIo.Active() || socket != INVALID_HANDLE_VALUE;
    if (active) {lastSummary = Clock::now() - std::chrono::seconds(5); Summary();}
    auto error = windowsRoutes.Stop();
    // The workers have cancelled and joined their overlapped operations.
    if (const auto networkError = packetIo.Close(); networkError != ERROR_SUCCESS) {
        Error("divert_close_failed", networkError);
        if (error == ERROR_SUCCESS) error = networkError;
    }
    if (socket != INVALID_HANDLE_VALUE) {
        api.shutdown(socket, WINDIVERT_SHUTDOWN_RECV);
        const auto code = CloseDivert(socket);
        if (error == ERROR_SUCCESS) error = code;
    }
    ackSamples.clear();
    selectedAcks.clear();
    installed = {};
    networkCommands.Reset(); classifierCommands.Reset(); windowsCommands.Reset(); socketCommands.Reset();
    waiting.clear(); waitingPorts.clear(); waitingDeadlines.Clear(); pendingPackets = pendingBytes = 0;
    readyWaiting.clear(); classificationRetries.clear(); routePendingServers.clear(); routeRefreshPending.store(false); processes.Clear();
    routeResumeAt = (Clock::time_point::max)();
    sessionWaiting.clear(); sessionQueues.clear(); sessionWaitingBytes = 0; reassembler.Clear(); innerReassembler.Clear();
    dropSamples.clear();
    flows.Clear(); directIp.Clear(); directory.Clear(); dns.Clear(); routes.clear(); routeCache.clear(); routeWaiting.clear(); routePendingBytes = 0; prepared.reset(); config.reset();
    preparingSessions.store({});
    syntheticDns.Stop();
    if (winsock) {WSACleanup(); winsock = false;}
    if (active && error == ERROR_SUCCESS) logger->log(LOGGER_LEVEL_INFO, "network_runtime_stopped");
    return error;
}

bool NetworkRuntime::Impl::Reload(const std::string& path, std::string* revision) {
    if (!running.load()) return false;
    auto completion = std::make_shared<std::promise<bool>>();
    auto future = completion->get_future();
    auto loadedRevision = std::make_shared<std::string>();
    if (!classifierCommands.TryPush([this, path, completion, loadedRevision] {
        ConfigManager next(logger);
        if (!next.Load(path)) {completion->set_value(false); return;}
        *loadedRevision = next.GetRevision();
        auto servers = next.GetServers(); const auto mss = next.GetTunnelMaxMss(); const auto level = next.GetLogLevel();
        auto previous = published.load();
        auto fullProfileId = next.GetFullRoutingProfileId();
        const auto resolverEnabled = next.GetDnsResolverEnabled();
        const auto dnsGuard = syntheticDns.Preflight(resolverEnabled);
        if (!dnsGuard) {
            Error("synthetic_dns_init_failed", ERROR_NOT_READY);
            completion->set_value(false);
            return;
        }
        if (!windowsCommands.Push([this, servers = std::move(servers), mss, level, fullProfileId = std::move(fullProfileId), resolverEnabled, dnsGuard, blockedRules = next.GetBlockedRoutes(), previous, completion] {
            Prepared next;
            next.config = Prepare(servers, blockedRules, mss, level, fullProfileId, resolverEnabled, *dnsGuard, previous, next.routes); next.completion = completion;
            if (!next.config) {completion->set_value(false); return;}
            if (!networkCommands.Push([this, next = std::move(next)]() mutable {
                if (prepared) {next.completion->set_value(false); return;}
                prepared.emplace(std::move(next));
            })) completion->set_value(false);
        })) completion->set_value(false);
    })) return false;
    completion.reset();
    try {
        if (!future.get()) return false;
        if (revision) *revision = std::move(*loadedRevision);
        return true;
    } catch (...) { return false; }
}
