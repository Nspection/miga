#pragma once

#include "NetworkRuntime.h"
#include "DiagnosticSession.h"
#include "ProtocolProfiles.h"
#include "ProtocolV2Packets.h"
#include "runtime/DirectIp.h"
#include "runtime/FlowTable.h"
#include "runtime/DnsClassifier.h"
#include "runtime/SyntheticDnsResolver.h"
#include "runtime/RuntimeMailbox.h"
#include "NetworkPacketIo.h"
#include "TunnelDatagram.h"
#include "WindowsProcessIdentity.h"
#include "Ipv4Batch.h"
#include "runtime/WindowsSnapshot.h"
#include "SyntheticUdpContinuation.h"
#include <future>
#include <list>
#include <set>
#include <tuple>
#include <map>
#include <thread>
#include <string_view>

using namespace miga::runtime;

struct NetworkRuntime::Impl {
    static constexpr size_t MaximumConsecutiveBatchErrors = 32;
    WinDivertApi api;
    using PacketIo = NetworkPacketIo;
    struct Waiting {
        std::deque<Packet> packets;
        uint64_t request = 0;
        size_t candidate = 0, synCount = 0;
        bool outstanding = false;
        uint64_t readyGeneration = 0;
        bool readyQueued = false;
        bool retryQueued = false;
        bool finalClassification = false;
    };
    struct Prepared {
        std::shared_ptr<Configuration> config;
        std::unordered_map<size_t, TunnelRouteCache::Route> routes;
        std::shared_ptr<std::promise<bool>> completion;
    };
    DiagnosticSession diagnostics;
    ProtocolProfiles profiles;
    uint64_t routingEpoch = 0;
    struct SessionWaiting { Packet packet; FlowRoute route; bool dirty; uint64_t routingEpoch; };
    // List nodes stay valid while a different server drains out of order.
    std::list<SessionWaiting> sessionWaiting;
    using SessionFlows = std::unordered_map<FlowKey, std::deque<SessionWaiting*>, FlowKeyHash>;
    std::unordered_map<size_t, SessionFlows> sessionQueues;
    size_t sessionWaitingBytes = 0;
    Buffer decodedPayload, outerReassembled;
    miga::v2::Ipv4Reassembler reassembler, innerReassembler;
    Buffer innerReassembled;
    void DrainSessions();
    ConfigManager* initial;
    Logger* logger;
    std::atomic<bool> running{false};
    HANDLE stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    HANDLE socket = INVALID_HANDLE_VALUE;
    std::thread networkThread, socketThread, classifierThread, windowsThread, maintenanceThread;
    const std::function<bool()> measureDelay = [this] {return logger->isEnabled(LOGGER_LEVEL_WARNING);};
    Mailbox<std::function<void()>, 2048> networkCommands{measureDelay};
    Mailbox<std::function<void()>, 1024> classifierCommands{measureDelay};
    Mailbox<std::function<void()>, 128> windowsCommands{measureDelay}, socketCommands{measureDelay};
    SocketDirectory directory;
    FlowTable flows{directory};
    ProcessIdentityCache processes;
    PacketBufferPool buffers;
    struct PacketDelays {
        uint64_t samples = 0, over50 = 0, maxMicros = 0;
        uint64_t waited = 0, waitedOver100 = 0, waitedMaxMicros = 0;
        PacketStages knownPeak, waitedPeak;
        void Record(std::span<const AsyncTunnelSender::Timing> packets, Clock::time_point submitted);
    } outboundDelay, inboundDelay;
    PacketIo packetIo{api};
    TunnelDatagram datagram;
    TunnelRouteCache windowsRoutes;
    std::atomic<std::shared_ptr<const Configuration>> published;
    std::mutex publicationMutex;
    std::shared_ptr<Configuration> config;
    std::optional<Prepared> prepared;
    std::optional<std::vector<ServerConfig>> restartRules;
    ServerConfig restartBlockedRoutes;
    uint16_t restartMss = 1400;
    std::string restartFullRoutingProfileId;
    bool restartDnsResolverEnabled = false;
    std::atomic<std::shared_ptr<const std::vector<std::weak_ptr<ClientSession>>>> preparingSessions;
    std::atomic<uint64_t> bootstrapDnsTuple{0};
    std::mutex bootstrapDnsMutex;
    int restartLogLevel = LOGGER_LEVEL_WARNING;
    DnsClassifier dns;
    SyntheticDnsResolver syntheticDns;
    SyntheticUdpContinuation syntheticUdp{api, syntheticDns, logger};
    bool serviceHistory = false;
    std::atomic<bool> syntheticRepliesAllowed{false};
    DirectIp directIp;
    std::unordered_map<size_t, TunnelRouteCache::Route> routes, routeCache;
    std::unordered_map<FlowKey, Waiting, FlowKeyHash> waiting;
    std::unordered_multimap<uint32_t, FlowKey> waitingPorts;
    DeadlineIndex<FlowKey, FlowKeyHash> waitingDeadlines;
    size_t pendingPackets = 0, pendingBytes = 0;
    struct RouteWait { Packet packet; FlowRoute route; bool dirty; Clock::time_point expires; uint64_t routingEpoch; };
    std::deque<RouteWait> routeWaiting;
    Clock::time_point routeResumeAt = (Clock::time_point::max)();
    size_t routePendingBytes = 0;
    std::unordered_map<size_t, size_t> routePendingServers;
    std::deque<FlowKey> readyWaiting;
    std::deque<FlowKey> classificationRetries;
    std::atomic<bool> routeRefreshPending{false};
    uint64_t nextRequest = 0, nextConfiguration = 0;
    size_t nextServer = 0;
    uint16_t packetId = 0;
    bool winsock = false;
    DWORD ownPid = GetCurrentProcessId();
    std::atomic<uint64_t> captured{0}, sentTunnel{0}, deferred{0}, dropped{0};
    struct DropSample {uint64_t count = 0; std::chrono::system_clock::time_point first;};
    std::unordered_map<std::string, DropSample> dropSamples;
    uint64_t dnsObservationsLost = 0;
    Clock::time_point lastSummary = Clock::now();
    Impl(ConfigManager* source, Logger* output);
    ~Impl();

    void Error(const char* event, DWORD code);
    void ReceiveError(const char* event, DWORD error);
    static std::string Ip(uint32_t ip);
    static std::string Describe(const SocketTuple& tuple);
    static std::string Describe(const PacketView& packet, const PacketContext& address);
    void Halt();
    void SeedSockets(bool verifyExistingIpv4 = false);
    void ConfigureProbes();
    void Drop(const char* reason, const char* detail = nullptr);
    static uint64_t BootstrapDnsKey(const SocketTuple& tuple);
    static std::optional<uint32_t> BootstrapHosts(std::string_view contents, std::string_view name);
    std::vector<uint32_t> ResolveBootstrapIpv4(std::string_view name);
    std::vector<uint32_t> ControlEntryAddresses(std::string_view host, const std::string& profile);
    std::shared_ptr<Configuration> Prepare(const std::vector<ServerConfig>& servers, const ServerConfig& blockedRules, uint16_t mss, int level,
        const std::string& fullRoutingProfileId, bool dnsResolverEnabled, uint32_t dnsResolverReservedThrough,
        const std::shared_ptr<const Configuration>& previous, std::unordered_map<size_t, TunnelRouteCache::Route>& ready);
    DWORD DnsWait();
    Clock::time_point nextDnsPoll{};
    void SendDns(const DnsClassifier::Output& item);
    bool SendDirectWithSyntheticProof(const uint8_t* bytes, size_t size, const PacketContext& address,
        const SocketTuple& tuple, uint32_t translated, const AsyncTunnelSender::Timing* timing = nullptr,
        uint64_t generation = 0, const OwnerRecord& owner = {});
    void SendSyntheticDirectTcp(const uint8_t* bytes, size_t size, const PacketView& view,
        const PacketContext& address, uint32_t fake, const FlowTable::FinPayload& payload,
        uint64_t deferredGeneration = 0, const AsyncTunnelSender::Timing* timing = nullptr, bool pinned = false);
    void FlushDns(const std::shared_ptr<const Configuration>& current, SyntheticDnsResolver::Outputs output);
    void Worker(auto& mailbox, DWORD (Impl::*nextWait)() = nullptr) {
        HANDLE events[]{stop, mailbox.Event()};
        while (WaitForSingleObject(stop, 0) == WAIT_TIMEOUT) {
            std::function<void()> action;
            size_t budget = 32;
            while (budget-- && mailbox.Pop(action)) {
                try { action(); } catch (...) { Error("runtime_task_failed", ERROR_NOT_ENOUGH_MEMORY); }
                action = {};
                if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT) return;
            }
            DWORD timeout = INFINITE;
            if (nextWait) {
                try { timeout = (this->*nextWait)(); }
                catch (...) { Error("runtime_task_failed", ERROR_NOT_ENOUGH_MEMORY); timeout = 100; }
            }
            WaitForMultipleObjects(2, events, FALSE, timeout);
        }
    }
    void RefreshRoutes();
    void ApplyRoutes(const Configuration& current, std::unordered_map<size_t, TunnelRouteCache::Route> updates);
    void QueueRouteRefresh();
    void Maintenance();
    void Summary();
    void SocketLoop();
    void RetryPort(uint32_t port);
    void Request(const FlowKey& key);
    void RemoveWaiting(const FlowKey& key);
    Packet Take(Waiting& group);
    void Classified(const FlowKey& key, const RouteDecision& decision, bool dnsQuery,
        std::vector<DnsClassifier::Output> output, const std::string& processName,
        Clock::time_point started = {}, Clock::time_point finished = {});
    void ScheduleReady(const FlowKey& key, Waiting& group);
    void DrainReady();
    void Defer(const uint8_t* bytes, size_t size, const PacketContext& address, const PacketView& view,
        AsyncTunnelSender::Timing timing);
    void ExpireWaiting();
    void ResumeRoutes();
    void Send(const Packet& packet, const FlowRoute& route, bool dirty, bool resumed = false,
        uint64_t generation = 0, const OwnerRecord& owner = {});
    bool Transmit(uint8_t* work, const PacketView& view, const PacketContext& address, const FlowRoute& route,
        bool dirty, const Server& server, const TunnelRouteCache::Route& ready, AsyncTunnelSender::Timing timing, bool registeredDns = false, bool* retryPending = nullptr);
    void SendCaptured(uint8_t* bytes, const PacketView& view, const PacketContext& address, const FlowRoute& route,
        AsyncTunnelSender::Timing timing);
    void Deliver(const Server*,DecodedPacket,std::string,PacketContext,Clock::time_point);
    void Inbound(uint8_t* bytes, size_t size, PacketContext address, PacketView view, Clock::time_point capturedAt);
    void PacketReceived(uint8_t* bytes, size_t size, PacketContext address, Clock::time_point capturedAt = Clock::now());
    bool PreserveSystemDns(const uint8_t* bytes, const PacketView& view, uint32_t interfaceIndex, bool inbound = false);
    bool RejectUnknownFakeIp(uint32_t ip);
    bool HandleFakeIpConflict(uint32_t ip, uint8_t* bytes, PacketContext address, size_t length,
        const PacketView* captured = nullptr);
    std::optional<FlowTable::PinnedDirect> ValidateSyntheticDirectPin(const PacketView& view, const PacketContext& address,
        uint32_t fake, Clock::time_point now, const FlowTable::FinPayload& payload);
    void Outbound(uint8_t* bytes, PacketContext address, const PacketView& view, bool allowSyntheticDns,
        Clock::time_point capturedAt, bool waitedForRoute = false);
    void SyntheticResponse(uint8_t* bytes, const PacketContext& address, const PacketView& view,
        size_t server, Clock::time_point capturedAt);
    void RetrySynthetic(uint32_t ip);
    bool SyntheticAddress(uint32_t ip) const {
        return syntheticDns.Issued(ip) || (SyntheticDnsResolver::Contains(*config, ip) &&
            windowsRoutes.FakeIpRoute(ip) != true);
    }
    using TcpKey = std::array<uint32_t, 4>;
    static TcpKey TcpIdentity(const SocketTuple& tuple) {
        return {tuple.localIp, tuple.remoteIp, tuple.localPort, tuple.remotePort};
    }
    struct AckSample {
        uint64_t generation;
        unsigned hits;
        Clock::time_point observed = Clock::now();
    };
    std::map<TcpKey, AckSample> ackSamples;
    std::set<TcpKey> selectedAcks;
    Clock::time_point rankAfter{}, sampleAfter{};
    void RankAcks(Clock::time_point now);
    bool ResetAck(const TcpKey& key);
    struct ReplyFilter {
        std::set<TcpKey> acks;
        static constexpr size_t Limit = 64;
        std::set<std::pair<uint8_t, uint16_t>> services;
        std::set<std::tuple<uint8_t, uint16_t, uint32_t>> endpoints;
        std::set<uint16_t> localUdp;
        bool broad = false;
        bool Add(uint8_t protocol, uint16_t port, uint32_t remoteIp = 0);
        std::string Expression() const;
        bool operator==(const ReplyFilter&) const = default;
    };
    ReplyFilter installed;
    Clock::time_point refreshAfter{};
    bool UpdateReader(const Configuration& next, uint8_t protocol = 0, uint16_t port = 0, uint32_t remoteIp = 0);
    bool AdvanceReader();
    DWORD CloseDivert(HANDLE& handle);
    bool Issue(PacketIo::Receive& receive);
    void ApplyPrepared();
    void PublishConfiguration(std::shared_ptr<const Configuration> next);
    std::shared_ptr<Transport> FindAdminTransport(const std::string& profile, const std::string* expectedMirror = nullptr) const;
    bool MatchesOnlinePortsTarget(const std::string& profile, const std::string& credential, const std::string& host) const;
    std::string RequestProfileAdmin(const std::string& profile, const OperationId& operation,
                                    const Buffer& command, const Fingerprint* fingerprint = nullptr,
                                    const OperationId* initiator = nullptr, const std::string* expectedMirror = nullptr);
    void NetworkLoop();
    bool Start(bool winpk);
    DWORD Stop();
    bool Reload(const std::string& path, std::string* revision = nullptr);
};
