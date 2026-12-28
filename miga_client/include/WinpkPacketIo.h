#pragma once

#include "AsyncTunnelSender.h"
#include "Ipv4Batch.h"
#include "ProtocolV2Packets.h"
#include "WinDivertPacketContext.h"
#include "WinpkPppRoutes.h"
#include <iphlpapi.h>
#include <tchar.h>
#include <Common.h>
#include <ndisapi.h>
#include <cstring>
#include <atomic>
#include <memory>
#include <new>
#include <utility>

namespace miga::runtime {
class WinpkPacketIo {
    enum class TopologyIssue {
        None, Changed, AddressQuery, EthernetPending, PppAddressPending, RoutesPending, RouteQuery,
        BindingPending, ForeignInterface, FullPpp, Mtu, Driver, DifferentBinding
    };

public:
    using Clock = AsyncTunnelSender::Clock;
    struct Api {
        decltype(&OpenFilterDriver) open = &OpenFilterDriver;
        decltype(&CloseFilterDriver) close = &CloseFilterDriver;
        decltype(&IsDriverLoaded) loaded = &IsDriverLoaded;
        decltype(&GetDriverVersion) version = &GetDriverVersion;
        decltype(&GetTcpipBoundAdaptersInfo) adapters = &GetTcpipBoundAdaptersInfo;
        decltype(&GetPacketFilterTableSize) filters = &GetPacketFilterTableSize;
        decltype(&GetAdapterMode) mode = &GetAdapterMode;
        decltype(&SetAdapterMode) setMode = &SetAdapterMode;
        decltype(&SetPacketEvent) setEvent = &SetPacketEvent;
        decltype(&GetAdapterPacketQueueSize) queueSize = &GetAdapterPacketQueueSize;
        decltype(&ReadPackets) read = &ReadPackets;
        decltype(&SendPacketsToAdapter) send = &SendPacketsToAdapter;
        decltype(&SendPacketsToMstcp) receive = &SendPacketsToMstcp;
        decltype(&GetAdaptersAddresses) addresses = &GetAdaptersAddresses;
        decltype(&GetIfEntry2) interfaceEntry = &GetIfEntry2;
        decltype(&GetIpForwardTable2) routes = &GetIpForwardTable2;
        decltype(&FreeMibTable) freeTable = &FreeMibTable;
        decltype(&NotifyRouteChange2) notifyRoute = &NotifyRouteChange2;
        decltype(&NotifyUnicastIpAddressChange) notifyAddress = &NotifyUnicastIpAddressChange;
        decltype(&NotifyIpInterfaceChange) notifyInterface = &NotifyIpInterfaceChange;
        decltype(&CancelMibChangeNotify2) cancel = &CancelMibChangeNotify2;
        decltype(&GetBestRoute2) route = &GetBestRoute2;
        decltype(&GetIpNetEntry2) neighbor = &GetIpNetEntry2;
        decltype(&ResetEvent) resetEvent = &ResetEvent;
    } api;

    ~WinpkPacketIo() { Close(); }
    static const char* Probe() {
        WinpkPacketIo io;
        return io.Open(true);
    }

    const char* Open(bool probe = false, bool fullRouting = false, HANDLE stop = nullptr) {
        if (driver_ || cleanupPending_ || routeNotification_ || addressNotification_ || interfaceNotification_) return "busy";
        driver_ = api.open(_T(DRIVER_NAME_A));
        if (!driver_ || !api.loaded(driver_)) return "missing";
        if (api.version(driver_) != MAKELONG(NDISRD_MAJOR_VERSION << 12, NDISRD_MINOR_VERSION))
            return "incompatible";
        if (!probe && !StartNotifications()) {
            IoFailure("notification_registration");
            return "unknown";
        }
        fullRouting_ = fullRouting;
        const auto deadline = Clock::now() + SettleWindow;
        for (;;) {
            binding_ = {};
            ppp_.clear();
            observedGeneration_ = generation_.load();
            topologyIssue_ = Discover(driver_, binding_, ppp_);
            if (!probe && topologyIssue_ == TopologyIssue::None && generation_.load() != observedGeneration_)
                topologyIssue_ = TopologyIssue::Changed;
            if (topologyIssue_ == TopologyIssue::None) break;
            if (probe || !stop || !CanSettle(topologyIssue_) || Clock::now() >= deadline ||
                WaitForSingleObject(stop, SettlePoll) != WAIT_TIMEOUT) return OpenStatus(topologyIssue_);
        }
        topologyAccepted_ = true;
        DWORD queued = 0;
        ADAPTER_MODE mode{binding_.adapter, 0};
        if (!IsUnfiltered() || !api.mode(driver_, &mode) || mode.dwFlags ||
            !api.queueSize(driver_, binding_.adapter, &queued) || queued) return "busy";
        if (probe) return "ready";

        frames_ = std::make_unique<Buffers>();
        ready_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!ready_) return "unknown";
        eventOwned_ = api.setEvent(driver_, binding_.adapter, ready_) != FALSE;
        if (!eventOwned_) return "unknown";
        if (!IsUnfiltered() || !api.mode(driver_, &mode) || mode.dwFlags) return "busy";
        if (stop && WaitForSingleObject(stop, 0) != WAIT_TIMEOUT) return "unknown";
        modeAttempted_ = true;
        mode.dwFlags = Capture;
        modeOwned_ = activated_ = api.setMode(driver_, &mode) != FALSE;
        if (!modeOwned_ || !Check()) {
            IoFailure("driver_open_health");
            return "unknown";
        }
        // A late change is handled before the worker touches the queue.
        return "ready";
    }

    DWORD Close() {
        if (cleanupPending_) {
            if (const auto error = ConfirmReleased(); error != ERROR_SUCCESS) return error;
        }
        if (!driver_) return StopNotifications();
        if (modeAttempted_) {
            ADAPTER_MODE mode{binding_.adapter, 0};
            if (!api.mode(driver_, &mode)) return ERROR_DEVICE_NOT_AVAILABLE;
            if (mode.dwFlags == Capture && modeOwned_) {
                mode.dwFlags = 0;
                // Once the reset is attempted its outcome may be ambiguous.
                // Never repeat the write against a possibly different owner.
                modeOwned_ = false;
                if (!api.setMode(driver_, &mode) || !api.mode(driver_, &mode)) return ERROR_DEVICE_NOT_AVAILABLE;
            }
            if (mode.dwFlags != 0) return ERROR_BUSY;
            modeAttempted_ = modeOwned_ = false;
        }
        if (eventOwned_) {
            if (!api.setEvent(driver_, binding_.adapter, nullptr)) return ERROR_DEVICE_NOT_AVAILABLE;
            eventOwned_ = false;
        }
        DWORD queued = 0;
        if (activated_ && !api.queueSize(driver_, binding_.adapter, &queued)) return ERROR_DEVICE_NOT_AVAILABLE;
        cleanupPending_ = queued != 0;
        ReleaseHandle();
        const auto cancelError = StopNotifications();
        if (cleanupPending_) {
            if (const auto error = ConfirmReleased(); error != ERROR_SUCCESS) return error;
        }
        binding_ = {};
        return cancelError;
    }

    bool Healthy() const {
        ADAPTER_MODE mode{binding_.adapter, 0};
        return IsUnfiltered() && api.mode(driver_, &mode) && mode.dwFlags == Capture;
    }
    bool Check() const {
        DWORD queued = 0;
        return Healthy() && api.queueSize(driver_, binding_.adapter, &queued) &&
            (!queued || SetEvent(ready_));
    }
    bool TopologyCurrent() const { return topologyAccepted_ && generation_.load() == observedGeneration_; }
    bool ContextCurrent(const PacketContext& context) const {
        return TopologyCurrent() && (!context.link.valid || context.link.generation == observedGeneration_);
    }
    bool HasPpp() const { return !ppp_.empty(); }
    void SetFullRouting(bool enabled) { fullRouting_ = enabled; }

    bool RefreshTopology(Clock::time_point now = Clock::now()) {
        if (now >= settleDeadline_) return false;
        auto generation = generation_.load();
        Binding current;
        std::vector<uint64_t> ppp;
        auto issue = Discover(driver_, current, ppp, !ppp_.empty());
        if (issue == TopologyIssue::None && current != binding_)
            issue = current.luid != binding_.luid || current.mac != binding_.mac ?
                TopologyIssue::DifferentBinding : TopologyIssue::BindingPending;
        if (issue != TopologyIssue::None && !CanSettle(issue)) return LoseTopology(issue);
        if (!Check()) return LoseTopology(TopologyIssue::Driver);
        if (generation_.load() != generation) issue = TopologyIssue::Changed;
        if (issue != TopologyIssue::None) return Settle(now, issue);
        if (ppp != ppp_ && generation == observedGeneration_) {
            // Polling also catches a PPP identity change without a notification.
            if (!generation_.compare_exchange_strong(generation, generation + 1)) return Settle(now, TopologyIssue::Changed);
            ++generation;
        }
        if (generation != observedGeneration_ || settleDeadline_ != (Clock::time_point::max)()) {
            if (generation == observedGeneration_) {
                // A paused snapshot invalidates queued frames even if its
                // change notification is missing.
                if (!generation_.compare_exchange_strong(generation, generation + 1))
                    return Settle(now, TopologyIssue::Changed);
                ++generation;
            }
            path_ = {};
            // Driver frames already in the FIFO may carry the previous link
            // headers, even though we have yet to give them a packet context.
            if (!api.queueSize(driver_, binding_.adapter, &discardFrames_)) return LoseTopology(TopologyIssue::Driver);
            ppp_ = std::move(ppp);
            observedGeneration_ = generation;
            readRetry_ = false;
        }
        if (generation_.load() != generation) return Settle(now, TopologyIssue::Changed);
        topologyIssue_ = TopologyIssue::None;
        topologyAccepted_ = true;
        settleDeadline_ = (Clock::time_point::max)();
        return true;
    }
    static constexpr DWORD SettlePoll = 50;
    const char* Diagnostic() const {
        if (ioIssue_) return ioIssue_;
        switch (topologyIssue_) {
        case TopologyIssue::Changed: return "snapshot_changed";
        case TopologyIssue::AddressQuery: return "address_query";
        case TopologyIssue::EthernetPending: return "ethernet_pending";
        case TopologyIssue::PppAddressPending: return "ppp_address_pending";
        case TopologyIssue::RoutesPending: return "routes_pending";
        case TopologyIssue::RouteQuery: return "route_query";
        case TopologyIssue::BindingPending: return "binding_pending";
        case TopologyIssue::ForeignInterface: return "foreign_interface";
        case TopologyIssue::FullPpp: return "full_ppp";
        case TopologyIssue::Mtu: return "ethernet_mtu";
        case TopologyIssue::Driver: return "driver_health";
        case TopologyIssue::DifferentBinding: return "binding_changed";
        default: return "none";
        }
    }
    HANDLE Event() const { return ready_; }
    bool Sent() const { return sent_; }

    // Capture and submit run on the network worker. Read views are valid
    // only until the next read and never escape the routing callback.
    bool Read(auto&& dispatch, bool& received) {
        if (!TopologyCurrent()) return true;
        if (!ready_ || WaitForSingleObject(ready_, 0) != WAIT_OBJECT_0) return true;
        ioIssue_ = nullptr;
        Request request(binding_.adapter, Capacity);
        for (DWORD i = 0; i < Capacity; ++i) request.packets[i].Buffer = &frames_->receive[i];
        if (!api.resetEvent(ready_)) return IoFailure("event_reset");
        if (!TopologyCurrent()) return true;
        SetLastError(ERROR_SUCCESS);
        if (!api.read(driver_, request.Native())) {
            const auto error = GetLastError();
            if (DriverError(error)) return IoFailure("driver_read");
            if (!TopologyCurrent()) return true;
            DWORD queued = 0;
            if (!api.queueSize(driver_, binding_.adapter, &queued)) return IoFailure("driver_queue");
            if (!TopologyCurrent()) return true;
            if (!queued) {
                readRetry_ = false;
                discardFrames_ = 0;
                return true;
            }
            if (readRetry_) return IoFailure("read_retry");
            readRetry_ = true;
            return SetEvent(ready_) || IoFailure("event_signal");
        }
        readRetry_ = false;
        const auto count = request.success;
        if (count > Capacity) return IoFailure("read_count");
        if (!count) discardFrames_ = 0;
        if (count == Capacity && !SetEvent(ready_)) return IoFailure("event_signal");
        struct ReadScope {
            WinpkPacketIo& owner;
            ~ReadScope() {
                owner.reading_ = false;
                owner.activeFrame_ = nullptr;
                owner.activeLength_ = 0;
                owner.pendingSend_.count = 0;
            }
        } scope{*this};
        reading_ = true;
        const auto observed = Clock::now();
        bool stopped = false;
        const auto skip = (std::min)(count, discardFrames_);
        discardFrames_ -= skip;
        const bool valid = VisitFrames(skip, count, observed, dispatch, received, stopped);
        // Preserve the prefix already accepted by routing. A stop discards
        // the pending tail, and a failed submission is never replayed.
        if (!stopped && !Flush()) return false;
        return valid || (!ioIssue_ && (!TopologyCurrent() || IoFailure("frame")));
    }

    enum class SendResult { Sent, Queued, Rejected, Failed };

    SendResult Queue(const uint8_t* bytes, size_t size, const PacketContext& context) {
        if (!ContextCurrent(context)) return SendResult::Rejected;
        if (!reading_) return Send(bytes, size, &context, 1);
        auto* frame = activeFrame_;
        const bool borrow = frame && frame->m_IBuffer + 14 == bytes && activeLength_ == size &&
            context.link.valid && context.link.outbound == context.Outbound &&
            (!context.Network.IfIdx || context.Network.IfIdx == binding_.index) &&
            SameDestination(bytes, context);
        if (!borrow && (!size || Ipv4BatchPacketLength(bytes, size, 0) != size))
            return SendResult::Rejected;
        if (size > binding_.mtu) return Send(bytes, size, &context, 1);
        if (!MakeRoom(context.Outbound)) return SendResult::Failed;
        if (borrow) PrepareFrame(*frame, size, context.Outbound);
        else {
            frame = &frames_->send[pendingSend_.count];
            if (!Materialize(*frame, bytes, size, context, context.Outbound)) return SendResult::Rejected;
        }
        pendingSend_.packets[pendingSend_.count++].Buffer = frame;
        return SendResult::Queued;
    }

private:
    bool VisitFrames(DWORD first, DWORD count, Clock::time_point observed, auto& dispatch, bool& received, bool& stopped) {
        LARGE_INTEGER timestamp{};
        QueryPerformanceCounter(&timestamp);
        for (DWORD i = first; i < count && TopologyCurrent(); ++i) {
            auto& frame = frames_->receive[i];
            if (frame.m_Length < 14 || frame.m_Length > sizeof(frame.m_IBuffer) || frame.m_8021q ||
                (frame.m_dwDeviceFlags != PACKET_FLAG_ON_SEND && frame.m_dwDeviceFlags != PACKET_FLAG_ON_RECEIVE))
                return false;
            const auto type = (uint16_t(frame.m_IBuffer[12]) << 8) | frame.m_IBuffer[13];
            if (type == 0x8100 || type == 0x88a8) return false;
            auto* ip = frame.m_IBuffer + 14;
            const auto available = frame.m_Length - 14;
            const bool ipv6 = type == 0x86dd;
            const bool outbound = frame.m_dwDeviceFlags == PACKET_FLAG_ON_SEND;
            if (type != 0x0800 && !ipv6) {
                if (!QueueFrame(frame, outbound)) return false;
                continue;
            }
            if (available < (ipv6 ? 40u : 20u) || (ip[0] >> 4) != (ipv6 ? 6 : 4)) return false;
            const auto length = Ipv4BatchPacketLength(ip, available, 0);
            const bool lso = outbound && !(ipv6 ? v2::Get16(ip + 4) : v2::Get16(ip + 2)) &&
                ip[ipv6 ? 6 : 9] == IPPROTO_TCP;
            if (!length && !lso) return false;
            // Neighbor discovery remains on link. Echo and all application
            // traffic are still subject to the shared IP routing policy.
            if (ipv6 && length >= 48 && ip[6] == 58 && ip[7] == 255 && ip[40] >= 133 && ip[40] <= 137) {
                if (!QueueFrame(frame, outbound)) return false;
                continue;
            }
            if (!ipv6 && length && ip[9] == IPPROTO_UDP && !(v2::Get16(ip + 6) & 0x3fff)) {
                const auto header = (ip[0] & 15) * size_t(4);
                if (length >= header + 8) {
                    const auto source = v2::Get16(ip + header);
                    const auto destination = v2::Get16(ip + header + 2);
                    if ((source == 68 && destination == 67) || (source == 67 && destination == 68)) {
                        if (outbound && !CalculateChecksums(ip, length)) return false;
                        if (!QueueFrame(frame, outbound)) return false;
                        continue;
                    }
                }
            }
            PacketContext context{};
            context.Timestamp = timestamp.QuadPart;
            context.Network.IfIdx = binding_.index;
            context.IPv6 = ipv6;
            context.Outbound = outbound;
            context.link.valid = true;
            context.link.outbound = outbound;
            std::copy_n(frame.m_IBuffer, 14, context.link.header.begin());
            context.link.generation = observedGeneration_;
            std::copy_n(ip + (ipv6 ? 24 : 16), ipv6 ? 16 : 4, context.link.destination.begin());
            const bool fragmented = !ipv6 && (v2::Get16(ip + 6) & 0x3fff);
            if (lso || length > binding_.mtu) {
                if (!outbound || fragmented) return false;
                if (!SegmentTcp(ip, lso ? available : length, context, observed, dispatch, stopped)) return false;
                received = true;
                if (stopped) return true;
                continue;
            }
            if (outbound && !CalculateChecksums(ip, length, &context) && !fragmented) return false;
            received = true;
            activeFrame_ = &frame;
            activeLength_ = length;
            const auto keepReading = dispatch(ip, length, context, observed);
            activeFrame_ = nullptr;
            activeLength_ = 0;
            if (!keepReading) {
                stopped = true;
                return true;
            }
        }
        return true;
    }

public:
    SendResult Send(const uint8_t* bytes, size_t size, const PacketContext* contexts, size_t count,
        Clock::time_point* submitted = nullptr) {
        if (!frames_ || !count || count > Capacity || !TopologyCurrent()) return SendResult::Rejected;
        if (!Flush()) return SendResult::Failed;
        if (count == 1 && size > binding_.mtu) {
            if (contexts[0].IPv6) return SendResult::Rejected;
            std::vector<v2::Bytes> parts;
            v2::Bytes icmp;
            if (!v2::FragmentInner(bytes, size, parts, icmp, binding_.mtu) ||
                parts.empty() || parts.size() > Capacity) return SendResult::Rejected;
            Request request(binding_.adapter, static_cast<DWORD>(parts.size()));
            const auto outbound = contexts[0].Outbound;
            for (size_t i = 0; i < parts.size(); ++i) {
                if (!Materialize(frames_->send[i], parts[i].data(), parts[i].size(), contexts[0], outbound))
                    return SendResult::Rejected;
                request.packets[i].Buffer = &frames_->send[i];
            }
            return Submit(request, outbound, submitted);
        }
        const bool outbound = contexts[0].Outbound;
        Request request(binding_.adapter, static_cast<DWORD>(count));
        size_t offset = 0;
        for (size_t i = 0; i < count; ++i) {
            const auto length = Ipv4BatchPacketLength(bytes, size, offset);
            if (!length || !Materialize(frames_->send[i], bytes + offset, length, contexts[i], outbound))
                return SendResult::Rejected;
            request.packets[i].Buffer = &frames_->send[i];
            offset += length;
        }
        if (offset != size) return SendResult::Rejected;
        return Submit(request, outbound, submitted);
    }

private:
    static constexpr DWORD Capture = MSTCP_FLAG_SENT_TUNNEL | MSTCP_FLAG_RECV_TUNNEL;
    static constexpr DWORD Capacity = 64;
    static constexpr auto SettleWindow = std::chrono::milliseconds(750);
    struct Binding {
        HANDLE adapter = nullptr;
        uint32_t index = 0, mtu = 0;
        uint64_t luid = 0;
        std::array<uint8_t, 6> mac{};
        bool operator==(const Binding&) const = default;
    } binding_;
    struct Request {
        HANDLE adapter;
        DWORD count;
        DWORD success = 0;
        NDISRD_ETH_Packet packets[Capacity]{};
        Request(HANDLE handle, DWORD number) : adapter(handle), count(number) {}
        PETH_M_REQUEST Native() {
            static_assert(offsetof(Request, packets) == offsetof(ETH_M_REQUEST, EthPacket));
            return reinterpret_cast<PETH_M_REQUEST>(this);
        }
    };
    struct Buffers {
        std::array<INTERMEDIATE_BUFFER, Capacity> receive, send;
    };
    struct Path {
        uint32_t source = 0, destination = 0;
        std::array<uint8_t, 6> mac{};
        Clock::time_point expires{};
    } path_;
    HANDLE driver_ = nullptr, ready_ = nullptr;
    HANDLE routeNotification_ = nullptr, addressNotification_ = nullptr, interfaceNotification_ = nullptr;
    // Winpk is the only consumer of these notifications. The callbacks use
    // process lifetime storage in case Windows refuses to cancel a handle.
    static inline std::atomic<uint64_t> generation_{1};
    uint64_t observedGeneration_ = 0;
    DWORD discardFrames_ = 0;
    std::vector<uint64_t> ppp_;
    bool fullRouting_ = false, topologyAccepted_ = false;
    TopologyIssue topologyIssue_ = TopologyIssue::None;
    Clock::time_point settleDeadline_ = (Clock::time_point::max)();
    const char* ioIssue_ = nullptr;
    bool modeAttempted_ = false, modeOwned_ = false, eventOwned_ = false;
    bool activated_ = false, readRetry_ = false, cleanupPending_ = false;
    std::unique_ptr<Buffers> frames_;
    Request pendingSend_{nullptr, 0};
    bool reading_ = false, sendOutbound_ = false, sent_ = false;
    INTERMEDIATE_BUFFER* activeFrame_ = nullptr;
    size_t activeLength_ = 0;

    static bool CanSettle(TopologyIssue issue) {
        switch (issue) {
        case TopologyIssue::Changed:
        case TopologyIssue::AddressQuery:
        case TopologyIssue::EthernetPending:
        case TopologyIssue::PppAddressPending:
        case TopologyIssue::RoutesPending:
        case TopologyIssue::RouteQuery:
        case TopologyIssue::BindingPending:
            return true;
        default:
            return false;
        }
    }

    static const char* OpenStatus(TopologyIssue issue) {
        switch (issue) {
        case TopologyIssue::PppAddressPending:
        case TopologyIssue::BindingPending:
        case TopologyIssue::ForeignInterface:
        case TopologyIssue::FullPpp:
        case TopologyIssue::DifferentBinding:
        case TopologyIssue::Changed:
            return "isolation";
        case TopologyIssue::EthernetPending: return "network";
        case TopologyIssue::Mtu: return "mtu";
        default: return "unknown";
        }
    }

    bool Settle(Clock::time_point now, TopologyIssue issue) {
        topologyAccepted_ = false;
        topologyIssue_ = issue;
        if (settleDeadline_ == (Clock::time_point::max)()) settleDeadline_ = now + SettleWindow;
        return true;
    }

    bool LoseTopology(TopologyIssue issue) {
        topologyAccepted_ = false;
        topologyIssue_ = issue;
        return false;
    }

    bool IoFailure(const char* issue) {
        ioIssue_ = issue;
        return false;
    }

    static bool DriverError(DWORD error) {
        return error == ERROR_INVALID_HANDLE || error == ERROR_DEVICE_NOT_CONNECTED ||
            error == ERROR_NOT_READY || error == ERROR_ACCESS_DENIED;
    }

    static VOID CALLBACK RouteChanged(PVOID, PMIB_IPFORWARD_ROW2 row, MIB_NOTIFICATION_TYPE) {
        if (!row || row->InterfaceLuid.Info.IfType != IF_TYPE_SOFTWARE_LOOPBACK) ++generation_;
    }
    static VOID CALLBACK AddressChanged(PVOID, PMIB_UNICASTIPADDRESS_ROW row, MIB_NOTIFICATION_TYPE) {
        if (!row || row->InterfaceLuid.Info.IfType != IF_TYPE_SOFTWARE_LOOPBACK) ++generation_;
    }
    static VOID CALLBACK InterfaceChanged(PVOID, PMIB_IPINTERFACE_ROW row, MIB_NOTIFICATION_TYPE) {
        if (!row || row->InterfaceLuid.Info.IfType != IF_TYPE_SOFTWARE_LOOPBACK) ++generation_;
    }

    bool StartNotifications() {
        return api.notifyRoute(AF_UNSPEC, RouteChanged, nullptr, FALSE, &routeNotification_) == NO_ERROR &&
            api.notifyAddress(AF_UNSPEC, AddressChanged, nullptr, FALSE, &addressNotification_) == NO_ERROR &&
            api.notifyInterface(AF_UNSPEC, InterfaceChanged, nullptr, FALSE, &interfaceNotification_) == NO_ERROR;
    }

    DWORD StopNotifications() {
        DWORD error = NO_ERROR;
        for (auto* handle : {&routeNotification_, &addressNotification_, &interfaceNotification_}) {
            if (!*handle) continue;
            const auto result = api.cancel(*handle);
            if (result == NO_ERROR) *handle = nullptr;
            else if (error == NO_ERROR) error = result;
        }
        return error;
    }

    bool SegmentTcp(const uint8_t* ip, size_t length, PacketContext context, Clock::time_point observed,
        auto& dispatch, bool& stopped) {
        const auto ipv6 = context.IPv6;
        const size_t header = ipv6 ? 40 : (ip[0] & 15) * 4;
        if (header < 20 || length < header + 20 || ip[ipv6 ? 6 : 9] != IPPROTO_TCP) return false;
        const auto* tcp = ip + header;
        const auto tcpHeader = (tcp[12] >> 4) * size_t(4);
        const auto prefix = header + tcpHeader;
        if (tcpHeader < 20 || prefix >= binding_.mtu || prefix >= length || (tcp[13] & 0x26)) return false;
        std::array<uint8_t, MAX_ETHER_FRAME - 14> segment;
        auto identification = ipv6 ? uint16_t{} : v2::Get16(ip + 4);
        for (size_t offset = 0; offset < length - prefix;) {
            const auto chunk = (std::min)(binding_.mtu - prefix, length - prefix - offset);
            auto* bytes = segment.data();
            std::copy_n(ip, prefix, bytes);
            std::copy_n(ip + prefix + offset, chunk, bytes + prefix);
            const auto field = htons(static_cast<uint16_t>(prefix + chunk - (ipv6 ? 40 : 0)));
            std::memcpy(bytes + (ipv6 ? 4 : 2), &field, 2);
            if (!ipv6) {
                const auto id = htons(identification++);
                std::memcpy(bytes + 4, &id, 2);
            }
            const auto sequence = htonl(v2::Get32(tcp + 4) + static_cast<uint32_t>(offset));
            std::memcpy(bytes + header + 4, &sequence, 4);
            if (offset) bytes[header + 13] &= 0x7f; // CWR belongs to the first segment.
            offset += chunk;
            if (offset < length - prefix) bytes[header + 13] &= 0xf6; // FIN and PSH belong to the last segment.
            if (!CalculateChecksums(bytes, prefix + chunk, &context)) return false;
            if (!dispatch(bytes, prefix + chunk, context, observed)) {
                stopped = true;
                return true;
            }
        }
        return true;
    }

    void ReleaseHandle() {
        api.close(std::exchange(driver_, nullptr));
        if (ready_) CloseHandle(std::exchange(ready_, nullptr));
        frames_.reset();
        sent_ = activated_ = readRetry_ = false;
        path_ = {};
        discardFrames_ = 0;
        ppp_.clear();
        topologyAccepted_ = false;
        topologyIssue_ = TopologyIssue::None;
        settleDeadline_ = (Clock::time_point::max)();
        ioIssue_ = nullptr;
    }

    DWORD ConfirmReleased() {
        try {
            // Closing our handle may let the driver release the residual
            // queue. A fresh session only verifies, never clears it.
            const std::unique_ptr<void, decltype(api.close)> probe(api.open(_T(DRIVER_NAME_A)), api.close);
            if (!probe || !api.loaded(probe.get())) return ERROR_DEVICE_NOT_AVAILABLE;
            if (api.version(probe.get()) != MAKELONG(NDISRD_MAJOR_VERSION << 12, NDISRD_MINOR_VERSION))
                return ERROR_NOT_SUPPORTED;

            const auto identity = ConfirmBinding(probe.get());
            if (identity != ERROR_SUCCESS) return identity;

            DWORD filters = 0, queued = 0;
            ADAPTER_MODE mode{binding_.adapter, 0};
            if (!api.filters(probe.get(), &filters) || !api.mode(probe.get(), &mode) ||
                !api.queueSize(probe.get(), binding_.adapter, &queued)) return ERROR_DEVICE_NOT_AVAILABLE;
            if (filters || mode.dwFlags || queued) return ERROR_BUSY;

            binding_ = {};
            cleanupPending_ = false;
            return ERROR_SUCCESS;
        } catch (const std::bad_alloc&) {
            return ERROR_NOT_ENOUGH_MEMORY;
        }
    }

    DWORD ConfirmBinding(HANDLE driver) const {
        if (!binding_.luid || !binding_.adapter) return ERROR_BUSY;

        // Cleanup identifies the former binding without applying the startup
        // policy for MTU, IP addresses, link state or other interfaces.
        MIB_IF_ROW2 row{};
        row.InterfaceLuid.Value = binding_.luid;
        if (const auto error = api.interfaceEntry(&row); error != NO_ERROR) return error;
        if (row.InterfaceLuid.Value != binding_.luid || row.PhysicalAddressLength != binding_.mac.size() ||
            std::memcmp(row.PhysicalAddress, binding_.mac.data(), binding_.mac.size()))
            return ERROR_BUSY;

        TCP_AdapterList adapters{};
        if (!api.adapters(driver, &adapters) || adapters.m_nAdapterCount > ADAPTER_LIST_SIZE)
            return ERROR_DEVICE_NOT_AVAILABLE;
        bool found = false;
        for (DWORD i = 0; i < adapters.m_nAdapterCount; ++i) {
            const bool sameHandle = adapters.m_nAdapterHandle[i] == binding_.adapter;
            const bool sameMac = !std::memcmp(adapters.m_czCurrentAddress[i], binding_.mac.data(), binding_.mac.size());
            if (!sameHandle && !sameMac) continue;
            if (found || !sameHandle || !sameMac) return ERROR_BUSY;
            found = true;
        }
        return found ? ERROR_SUCCESS : ERROR_BUSY;
    }

    bool IsUnfiltered() const {
        DWORD filters = 0;
        return api.filters(driver_, &filters) && !filters;
    }

    TopologyIssue Discover(HANDLE driver, Binding& binding, std::vector<uint64_t>& ppp,
        bool verifyDepartingPpp = false) const {
        ULONG size = 16 * 1024;
        std::vector<uint8_t> data(size);
        auto* row = reinterpret_cast<IP_ADAPTER_ADDRESSES*>(data.data());
        auto result = api.addresses(AF_UNSPEC, GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST |
            GAA_FLAG_SKIP_DNS_SERVER, nullptr, row, &size);
        if (result == ERROR_BUFFER_OVERFLOW) {
            data.resize(size);
            row = reinterpret_cast<IP_ADAPTER_ADDRESSES*>(data.data());
            result = api.addresses(AF_UNSPEC, GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST |
                GAA_FLAG_SKIP_DNS_SERVER, nullptr, row, &size);
        }
        if (result != NO_ERROR)
            return result == ERROR_NO_DATA ? TopologyIssue::EthernetPending : TopologyIssue::AddressQuery;
        auto pending = TopologyIssue::None;
        bool ethernetSeen = false;
        const auto* first = row;
        for (; row; row = row->Next) {
            if (row->OperStatus != IfOperStatusUp || row->IfType == IF_TYPE_SOFTWARE_LOOPBACK) continue;
            if (WinpkPppRoutes::IsPpp(*row)) {
                if (fullRouting_) return TopologyIssue::FullPpp;
                if (!row->Luid.Value || !row->FirstUnicastAddress) pending = TopologyIssue::PppAddressPending;
                else ppp.push_back(row->Luid.Value);
                continue;
            }
            if (row->IfType != IF_TYPE_ETHERNET_CSMACD || ethernetSeen) return TopologyIssue::ForeignInterface;
            ethernetSeen = true;
            if (!row->IfIndex ||
                (row->Ipv6IfIndex && row->Ipv6IfIndex != row->IfIndex) || row->PhysicalAddressLength != 6) {
                pending = TopologyIssue::BindingPending;
                continue;
            }
            if (!row->FirstUnicastAddress) pending = TopologyIssue::EthernetPending;
            if (row->Mtu < 1280 || row->Mtu > 1500 || row->Mtu > MAX_ETHER_FRAME - 14) return TopologyIssue::Mtu;
            binding.index = row->IfIndex;
            binding.luid = row->Luid.Value;
            binding.mtu = row->Mtu;
            std::copy_n(row->PhysicalAddress, 6, binding.mac.begin());
        }
        if (pending != TopologyIssue::None) return pending;
        if (!binding.index) return TopologyIssue::EthernetPending;
        if (std::all_of(binding.mac.begin(), binding.mac.end(), [](uint8_t value) { return value == 0; }))
            return TopologyIssue::BindingPending;
        if (!ppp.empty() || verifyDepartingPpp) {
            if (!binding.luid) return TopologyIssue::BindingPending;
            std::sort(ppp.begin(), ppp.end());
            PMIB_IPFORWARD_TABLE2 raw = nullptr;
            const auto error = api.routes(AF_UNSPEC, &raw);
            const std::unique_ptr<MIB_IPFORWARD_TABLE2, decltype(api.freeTable)> routes(raw, api.freeTable);
            if (error != NO_ERROR || !routes) return TopologyIssue::RouteQuery;
            const auto split = WinpkPppRoutes::Check(first, *routes, ppp_);
            if (split == WinpkPppRoutes::Result::Coverage) return TopologyIssue::FullPpp;
            if (split != WinpkPppRoutes::Result::Split) return TopologyIssue::RoutesPending;
        }

        TCP_AdapterList adapters{};
        if (!api.adapters(driver, &adapters) || adapters.m_nAdapterCount > ADAPTER_LIST_SIZE)
            return TopologyIssue::Driver;
        for (DWORD i = 0; i < adapters.m_nAdapterCount; ++i) {
            if (std::memcmp(adapters.m_czCurrentAddress[i], binding.mac.data(), binding.mac.size())) continue;
            if (binding.adapter) return TopologyIssue::ForeignInterface;
            binding.adapter = adapters.m_nAdapterHandle[i];
        }
        return binding.adapter ? TopologyIssue::None : TopologyIssue::BindingPending;
    }

    bool RouteMac(const uint8_t* packet, uint8_t* mac) {
        uint32_t source, destination;
        std::memcpy(&source, packet + 12, sizeof(source));
        std::memcpy(&destination, packet + 16, sizeof(destination));
        const auto now = Clock::now();
        if (path_.source != source || path_.destination != destination || now >= path_.expires) {
            SOCKADDR_INET remote{}, local{}, selected{};
            remote.Ipv4.sin_family = local.Ipv4.sin_family = AF_INET;
            remote.Ipv4.sin_addr.s_addr = destination;
            local.Ipv4.sin_addr.s_addr = source;
            MIB_IPFORWARD_ROW2 route{};
            if (api.route(nullptr, 0, &local, &remote, 0, &route, &selected) != NO_ERROR ||
                route.InterfaceLuid.Value != binding_.luid || selected.Ipv4.sin_addr.s_addr != source)
                return false;
            MIB_IPNET_ROW2 neighbor{};
            neighbor.InterfaceLuid = route.InterfaceLuid;
            neighbor.Address = route.NextHop.Ipv4.sin_addr.s_addr ? route.NextHop : remote;
            if (api.neighbor(&neighbor) != NO_ERROR || neighbor.PhysicalAddressLength != 6 ||
                neighbor.State < NlnsStale || neighbor.IsUnreachable)
                return false;
            path_ = {source, destination, {}, now + std::chrono::seconds(1)};
            std::copy_n(neighbor.PhysicalAddress, 6, path_.mac.begin());
        }
        std::copy(path_.mac.begin(), path_.mac.end(), mac);
        return true;
    }

    bool Materialize(INTERMEDIATE_BUFFER& frame, const uint8_t* ip, size_t length,
        const PacketContext& context, bool outbound) {
        if (!ContextCurrent(context) || context.Outbound != outbound || length > binding_.mtu ||
            (context.Network.IfIdx && context.Network.IfIdx != binding_.index)) return false;
        const bool ipv6 = (ip[0] >> 4) == 6;
        const bool sameLink = context.link.valid && context.link.outbound == outbound;
        auto* ethernet = frame.m_IBuffer;
        if (outbound && !(sameLink && SameDestination(ip, context))) {
            if (ipv6 || !RouteMac(ip, ethernet)) return false;
            std::copy(binding_.mac.begin(), binding_.mac.end(), ethernet + 6);
        } else if (sameLink) {
            std::copy(context.link.header.begin(), context.link.header.end(), ethernet);
        } else if (context.link.valid) {
            std::copy_n(context.link.header.begin() + 6, 6, ethernet);
            std::copy_n(context.link.header.begin(), 6, ethernet + 6);
        } else {
            if (outbound) return false;
            std::copy(binding_.mac.begin(), binding_.mac.end(), ethernet);
            std::copy(binding_.mac.begin(), binding_.mac.end(), ethernet + 6);
        }
        ethernet[12] = ipv6 ? 0x86 : 0x08;
        ethernet[13] = ipv6 ? 0xdd : 0;
        std::copy_n(ip, length, ethernet + 14);
        PrepareFrame(frame, length, outbound);
        return true;
    }

    static bool SameDestination(const uint8_t* ip, const PacketContext& context) {
        const bool ipv6 = (ip[0] >> 4) == 6;
        return ipv6 == context.IPv6 &&
            !std::memcmp(ip + (ipv6 ? 24 : 16), context.link.destination.data(), ipv6 ? 16 : 4);
    }

    void PrepareFrame(INTERMEDIATE_BUFFER& frame, size_t length, bool outbound) const {
        frame.m_hAdapter = binding_.adapter;
        frame.m_Length = static_cast<DWORD>(14 + length);
        frame.m_dwDeviceFlags = outbound ? PACKET_FLAG_ON_SEND : PACKET_FLAG_ON_RECEIVE;
        frame.m_Flags = frame.m_8021q = frame.m_FilterID = 0;
        std::fill(std::begin(frame.m_Reserved), std::end(frame.m_Reserved), 0);
    }

    bool MakeRoom(bool outbound) {
        if (pendingSend_.count && (pendingSend_.count == Capacity || sendOutbound_ != outbound) && !Flush()) return false;
        sendOutbound_ = outbound;
        return true;
    }

    bool QueueFrame(INTERMEDIATE_BUFFER& frame, bool outbound) {
        if (!MakeRoom(outbound)) return false;
        frame.m_hAdapter = binding_.adapter;
        pendingSend_.packets[pendingSend_.count++].Buffer = &frame;
        return true;
    }

    bool Flush() {
        if (!pendingSend_.count) return true;
        const auto sent = Submit(pendingSend_, sendOutbound_);
        pendingSend_.count = 0;
        return sent != SendResult::Failed;
    }

    SendResult Submit(Request& request, bool outbound, Clock::time_point* submitted = nullptr) {
        if (!TopologyCurrent()) return SendResult::Rejected;
        const auto fn = outbound ? api.send : api.receive;
        request.adapter = binding_.adapter;
        if (submitted) *submitted = Clock::now();
        // The adapter-bound send IOCTL has no output buffer. FALSE leaves
        // packet acceptance unknown, so the request must never be retried.
        SetLastError(ERROR_SUCCESS);
        if (fn(driver_, request.Native())) {
            sent_ = true;
            return SendResult::Sent;
        }
        const auto error = GetLastError();
        if (!TopologyCurrent() && !DriverError(error)) return SendResult::Rejected;
        IoFailure(outbound ? "driver_send" : "driver_inject");
        return SendResult::Failed;
    }
};
}
