namespace {
using RouteChangeCallback = void (CALLBACK*)(PVOID, PMIB_IPFORWARD_ROW2, MIB_NOTIFICATION_TYPE);
using AddressChangeCallback = void (CALLBACK*)(PVOID, PMIB_UNICASTIPADDRESS_ROW, MIB_NOTIFICATION_TYPE);
using InterfaceChangeCallback = void (CALLBACK*)(PVOID, PMIB_IPINTERFACE_ROW, MIB_NOTIFICATION_TYPE);

struct MockWinpk {
    static inline HANDLE adapter = reinterpret_cast<HANDLE>(11);
    static inline HANDLE activeEvent = nullptr;
    static inline DWORD mode = 0, filters = 0;
    static inline bool complete = true, release = true, registerEvent = true;
    static inline unsigned offloadFamily = 0;
    static inline unsigned activations = 0, sends = 0, reads = 0;
    static inline std::array<uint8_t, 6> mac{2, 12, 5, 7, 10, 20};
    static inline RouteChangeCallback routeChanged = nullptr;
    static inline AddressChangeCallback addressChanged = nullptr;
    static inline InterfaceChangeCallback interfaceChanged = nullptr;
    static inline bool failRegisterAddress = false, failCancel = false;

    static WinpkPacketIo::Api Api() {
        WinpkPacketIo::Api api;
        api.open = [](const TCHAR*) -> HANDLE { return reinterpret_cast<HANDLE>(1); };
        api.close = [](HANDLE) { };
        api.loaded = [](HANDLE) -> BOOL { return TRUE; };
        api.version = [](HANDLE) -> DWORD { return MAKELONG(NDISRD_MAJOR_VERSION << 12, NDISRD_MINOR_VERSION); };
        api.adapters = [](HANDLE, TCP_AdapterList* result) -> BOOL {
            result->m_nAdapterCount = 1;
            result->m_nAdapterHandle[0] = adapter;
            std::copy(mac.begin(), mac.end(), result->m_czCurrentAddress[0]);
            return TRUE;
        };
        api.filters = [](HANDLE, DWORD* count) -> BOOL { *count = filters; return TRUE; };
        api.mode = [](HANDLE, ADAPTER_MODE* result) -> BOOL { result->dwFlags = mode; return TRUE; };
        api.setMode = [](HANDLE, ADAPTER_MODE* request) -> BOOL {
            ++activations;
            mode = request->dwFlags;
            return TRUE;
        };
        api.setEvent = [](HANDLE, HANDLE, HANDLE event) -> BOOL {
            if ((event && !registerEvent) || (!event && !release)) return FALSE;
            activeEvent = event;
            return TRUE;
        };
        api.queueSize = [](HANDLE, HANDLE, DWORD* queued) -> BOOL { *queued = 0; return TRUE; };
        api.notifyRoute = [](ADDRESS_FAMILY family, RouteChangeCallback callback, PVOID context, BOOLEAN initial,
            HANDLE* handle) -> DWORD {
            assert(family == AF_UNSPEC && !context && !initial && !routeChanged);
            routeChanged = callback;
            *handle = reinterpret_cast<HANDLE>(101);
            return NO_ERROR;
        };
        api.notifyAddress = [](ADDRESS_FAMILY family, AddressChangeCallback callback, PVOID context, BOOLEAN initial,
            HANDLE* handle) -> DWORD {
            assert(family == AF_UNSPEC && !context && !initial && !addressChanged);
            if (failRegisterAddress) return ERROR_ACCESS_DENIED;
            addressChanged = callback;
            *handle = reinterpret_cast<HANDLE>(102);
            return NO_ERROR;
        };
        api.notifyInterface = [](ADDRESS_FAMILY family, InterfaceChangeCallback callback, PVOID context, BOOLEAN initial,
            HANDLE* handle) -> DWORD {
            assert(family == AF_UNSPEC && !context && !initial && !interfaceChanged);
            interfaceChanged = callback;
            *handle = reinterpret_cast<HANDLE>(103);
            return NO_ERROR;
        };
        api.cancel = [](HANDLE handle) -> DWORD {
            switch (reinterpret_cast<uintptr_t>(handle)) {
            case 101:
                if (failCancel) return ERROR_ACCESS_DENIED;
                routeChanged = nullptr;
                break;
            case 102: addressChanged = nullptr; break;
            case 103: interfaceChanged = nullptr; break;
            default: assert(false);
            }
            return NO_ERROR;
        };
        api.addresses = [](ULONG, ULONG, PVOID, PIP_ADAPTER_ADDRESSES row, PULONG) -> ULONG {
            static IP_ADAPTER_UNICAST_ADDRESS unicast{};
            *row = {};
            row->OperStatus = IfOperStatusUp;
            row->IfType = IF_TYPE_ETHERNET_CSMACD;
            row->PhysicalAddressLength = static_cast<ULONG>(mac.size());
            std::copy(mac.begin(), mac.end(), row->PhysicalAddress);
            row->IfIndex = row->Ipv6IfIndex = 7;
            row->Luid.Value = 12;
            row->Mtu = 1280;
            row->FirstUnicastAddress = &unicast;
            return NO_ERROR;
        };
        api.read = [](HANDLE, PETH_M_REQUEST batch) -> BOOL {
            ++reads;
            batch->dwPacketsSuccess = 1;
            auto& frame = *batch->EthPacket[0].Buffer;
            frame = {};
            frame.m_dwDeviceFlags = PACKET_FLAG_ON_RECEIVE;
            frame.m_Length = 34;
            std::copy(mac.begin(), mac.end(), frame.m_IBuffer);
            frame.m_IBuffer[6] = 4;
            frame.m_IBuffer[12] = 8;
            frame.m_IBuffer[14] = 0x45;
            frame.m_IBuffer[17] = 20;
            if (offloadFamily) {
                const bool ipv6 = offloadFamily == 6;
                frame.m_dwDeviceFlags = PACKET_FLAG_ON_SEND;
                frame.m_Length = 1514;
                auto* ip = frame.m_IBuffer + 14;
                auto* tcp = ip + (ipv6 ? 40 : 20);
                frame.m_IBuffer[12] = ipv6 ? 0x86 : 8;
                frame.m_IBuffer[13] = ipv6 ? 0xdd : 0;
                ip[0] = ipv6 ? 0x60 : 0x45;
                ip[3] = 0;
                ip[ipv6 ? 6 : 9] = IPPROTO_TCP;
                tcp[12] = 0x50;
                tcp[13] = 0x99; // CWR, ACK, PSH, FIN
            }
            return TRUE;
        };
        api.receive = [](HANDLE, PETH_M_REQUEST request) -> BOOL {
            assert(request->dwPacketsNumber == 1 && request->hAdapterHandle == adapter);
            assert(request->dwPacketsSuccess == 0);
            auto* frame = request->EthPacket[0].Buffer;
            assert(frame->m_hAdapter == adapter);
            assert(frame->m_Length == 34 && frame->m_dwDeviceFlags == PACKET_FLAG_ON_RECEIVE);
            assert(frame->m_IBuffer[6] == 4 && frame->m_IBuffer[12] == 8 && frame->m_IBuffer[14] == 0x45);
            ++sends;
            return complete ? TRUE : FALSE;
        };
        return api;
    }
};

struct MockWinpkCleanup {
    struct State {
        HANDLE owner = nullptr;
        HANDLE openHandle = nullptr;
        HANDLE adapter = reinterpret_cast<HANDLE>(11);
        HANDLE event = nullptr;
        DWORD mode = 0, queued = 0, filters = 0;
        ULONG mtu = 1500, mtuOnClose = 0;
        uint64_t luid = 12;
        unsigned opens = 0, closes = 0, modeWrites = 0, eventWrites = 0;
        bool drainOnClose = false, failOpen = false, failQueueRead = false;
        bool extraInterface = false, extraInterfaceOnClose = false, duplicateAdapter = false;
        DWORD interfaceError = NO_ERROR;
    };
    static State state;

    static WinpkPacketIo::Api Api() {
        auto api = MockWinpk::Api();
        api.open = [](const TCHAR*) -> HANDLE {
            assert(!state.openHandle);
            ++state.opens;
            if (state.failOpen) return nullptr;
            state.openHandle = reinterpret_cast<HANDLE>(static_cast<uintptr_t>(state.opens + 100));
            if (!state.owner) state.owner = state.openHandle;
            return state.openHandle;
        };
        api.close = [](HANDLE handle) {
            assert(handle && handle == state.openHandle);
            ++state.closes;
            state.openHandle = nullptr;
            if (handle == state.owner && state.drainOnClose) {
                state.queued = 0;
                if (state.mtuOnClose) state.mtu = state.mtuOnClose;
                state.extraInterface = state.extraInterfaceOnClose;
            }
        };
        api.adapters = [](HANDLE handle, TCP_AdapterList* result) -> BOOL {
            assert(handle == state.openHandle);
            result->m_nAdapterCount = 1;
            result->m_nAdapterHandle[0] = state.adapter;
            std::copy(MockWinpk::mac.begin(), MockWinpk::mac.end(), result->m_czCurrentAddress[0]);
            if (state.duplicateAdapter) {
                result->m_nAdapterCount = 2;
                result->m_nAdapterHandle[1] = reinterpret_cast<HANDLE>(99);
                std::copy(MockWinpk::mac.begin(), MockWinpk::mac.end(), result->m_czCurrentAddress[1]);
            }
            return TRUE;
        };
        api.addresses = [](ULONG family, ULONG flags, PVOID reserved, PIP_ADAPTER_ADDRESSES row, PULONG size) -> ULONG {
            const auto result = MockWinpk::Api().addresses(family, flags, reserved, row, size);
            if (result != NO_ERROR) return result;
            row->Mtu = state.mtu;
            row->Luid.Value = state.luid;
            if (state.extraInterface) {
                static IP_ADAPTER_ADDRESSES extra{};
                extra = *row;
                extra.IfIndex = extra.Ipv6IfIndex = 8;
                extra.Luid.Value = 13;
                row->Next = &extra;
            }
            return NO_ERROR;
        };
        api.interfaceEntry = [](PMIB_IF_ROW2 row) -> DWORD {
            if (state.interfaceError) return state.interfaceError;
            if (row->InterfaceLuid.Value != state.luid) return ERROR_NOT_FOUND;
            row->Mtu = state.mtu;
            row->PhysicalAddressLength = static_cast<ULONG>(MockWinpk::mac.size());
            std::copy(MockWinpk::mac.begin(), MockWinpk::mac.end(), row->PhysicalAddress);
            return NO_ERROR;
        };
        api.filters = [](HANDLE handle, DWORD* count) -> BOOL {
            assert(handle == state.openHandle);
            *count = state.filters;
            return TRUE;
        };
        api.mode = [](HANDLE handle, ADAPTER_MODE* result) -> BOOL {
            assert(handle == state.openHandle && result->hAdapterHandle == state.adapter);
            result->dwFlags = state.mode;
            return TRUE;
        };
        api.queueSize = [](HANDLE handle, HANDLE adapter, DWORD* count) -> BOOL {
            assert(handle == state.openHandle && adapter == state.adapter);
            if (state.failQueueRead) return FALSE;
            *count = state.queued;
            return TRUE;
        };
        api.setMode = [](HANDLE handle, ADAPTER_MODE* request) -> BOOL {
            assert(handle == state.openHandle && handle == state.owner);
            ++state.modeWrites;
            state.mode = request->dwFlags;
            return TRUE;
        };
        api.setEvent = [](HANDLE handle, HANDLE, HANDLE event) -> BOOL {
            assert(handle == state.openHandle && handle == state.owner);
            ++state.eventWrites;
            state.event = event;
            return TRUE;
        };
        return api;
    }
};

MockWinpkCleanup::State MockWinpkCleanup::state{};

void WinpkCleanupTests() {
    auto& state = MockWinpkCleanup::state;
    for (const bool newInterface : {false, true}) {
        state = {};
        WinpkPacketIo io;
        io.api = MockWinpkCleanup::Api();
        assert(std::string_view(io.Open()) == "ready");
        state.queued = 2;
        state.drainOnClose = true;
        if (newInterface) state.extraInterfaceOnClose = true;
        else state.mtuOnClose = 1492;
        assert(io.Close() == ERROR_SUCCESS);
        assert(state.opens == 2 && state.closes == 2 && !state.openHandle);
        assert(state.modeWrites == 2 && state.eventWrites == 2 && !state.event);
        assert(std::string_view(io.Open(true)) == (newInterface ? "isolation" : "ready"));
        assert(io.Close() == ERROR_SUCCESS && !state.openHandle);
        assert(state.modeWrites == 2 && state.eventWrites == 2);
    }

    state = {};
    WinpkPacketIo io;
    io.api = MockWinpkCleanup::Api();
    assert(std::string_view(io.Open()) == "ready");
    state.queued = 2;
    state.failQueueRead = true;
    assert(io.Close() == ERROR_DEVICE_NOT_AVAILABLE);
    assert(state.openHandle == state.owner && state.closes == 0);
    assert(state.modeWrites == 2 && state.eventWrites == 2 && !state.event);
    state.failQueueRead = false;

    assert(io.Close() == ERROR_BUSY);
    assert(state.opens == 2 && state.closes == 2 && !state.openHandle);
    assert(std::string_view(io.Open()) == "busy" && std::string_view(io.Open(true)) == "busy");
    assert(state.opens == 2);
    assert(io.Close() == ERROR_BUSY && state.opens == 3 && state.closes == 3);

    state.queued = 0;
    state.mode = MSTCP_FLAG_RECV_LISTEN;
    assert(io.Close() == ERROR_BUSY && !state.openHandle);
    assert(state.mode == MSTCP_FLAG_RECV_LISTEN);
    state.mode = 0;

    state.filters = 1;
    assert(io.Close() == ERROR_BUSY && !state.openHandle);
    assert(state.filters == 1);
    state.filters = 0;

    const auto originalAdapter = state.adapter;
    state.adapter = reinterpret_cast<HANDLE>(12);
    assert(io.Close() == ERROR_BUSY && !state.openHandle);
    state.adapter = originalAdapter;

    state.duplicateAdapter = true;
    assert(io.Close() == ERROR_BUSY && !state.openHandle);
    state.duplicateAdapter = false;

    const auto originalLuid = state.luid;
    state.luid = 20;
    assert(io.Close() == ERROR_NOT_FOUND && !state.openHandle);
    state.luid = originalLuid;

    state.interfaceError = ERROR_ACCESS_DENIED;
    assert(io.Close() == ERROR_ACCESS_DENIED && !state.openHandle);
    assert(std::string_view(io.Open()) == "busy");
    state.interfaceError = NO_ERROR;

    state.failOpen = true;
    assert(io.Close() == ERROR_DEVICE_NOT_AVAILABLE && !state.openHandle);
    assert(state.opens == state.closes + 1);
    state.failOpen = false;

    state.failQueueRead = true;
    assert(io.Close() == ERROR_DEVICE_NOT_AVAILABLE && !state.openHandle);
    assert(std::string_view(io.Open()) == "busy");
    state.failQueueRead = false;

    assert(io.Close() == ERROR_SUCCESS && !state.openHandle);
    assert(state.opens == state.closes + 1 && state.modeWrites == 2 && state.eventWrites == 2);
    const auto probes = state.opens;
    assert(io.Close() == ERROR_SUCCESS && state.opens == probes);
}

void WinpkIoTests() {
    WinpkPacketIo io;
    io.api = MockWinpk::Api();
    MockWinpk::filters = 1;
    assert(std::string_view(io.Open()) == "busy");
    assert(!MockWinpk::activations);
    assert(io.Close() == ERROR_SUCCESS);
    MockWinpk::filters = 0;
    assert(std::string_view(io.Open(true)) == "ready");
    assert(!MockWinpk::activations && !MockWinpk::activeEvent);
    assert(io.Close() == ERROR_SUCCESS);

    MockWinpk::activeEvent = reinterpret_cast<HANDLE>(13);
    MockWinpk::registerEvent = false;
    assert(std::string_view(io.Open()) == "unknown");
    assert(io.Close() == ERROR_SUCCESS);
    assert(MockWinpk::activeEvent == reinterpret_cast<HANDLE>(13) && !MockWinpk::activations);
    MockWinpk::activeEvent = nullptr;
    MockWinpk::registerEvent = true;
    assert(std::string_view(io.Open()) == "ready");
    assert(MockWinpk::activeEvent && MockWinpk::mode);
    bool received = false;
    assert(io.Read([](auto...) { assert(false); return false; }, received));
    assert(!received && !MockWinpk::reads);
    assert(SetEvent(MockWinpk::activeEvent));
    assert(io.Read([&](uint8_t* ip, size_t length, PacketContext context, auto) {
        assert(length == 20 && context.Timestamp && context.Network.IfIdx == 7);
        assert(context.link.valid && !context.Outbound);
        assert(io.Send(ip, length, &context, 1) == WinpkPacketIo::SendResult::Sent);
        MockWinpk::complete = false;
        assert(io.Send(ip, length, &context, 1) == WinpkPacketIo::SendResult::Failed);
        return true;
    }, received));
    assert(received && MockWinpk::reads == 1 && MockWinpk::sends == 2);
    for (unsigned family : {4u, 6u}) {
        MockWinpk::offloadFamily = family;
        size_t segments = 0;
        const auto header = family == 6 ? 40u : 20u;
        assert(SetEvent(MockWinpk::activeEvent));
        assert(io.Read([&](uint8_t* ip, size_t length, PacketContext context, auto) {
            assert(context.Outbound && context.IPv6 == (family == 6) && context.TCPChecksum);
            assert(context.IPChecksum == (family == 4));
            assert(length == (segments == 0 ? 1280 : 220 + header + 20));
            assert(miga::v2::Get32(ip + header + 4) == (segments == 0 ? 0 : 1280 - header - 20));
            assert(ip[header + 13] == (segments == 0 ? 0x90 : 0x19));
            ++segments;
            return true;
        }, received));
        assert(segments == 2);
    }
    MockWinpk::offloadFamily = 0;
    MockWinpk::release = false;
    assert(io.Close() == ERROR_DEVICE_NOT_AVAILABLE);
    assert(!MockWinpk::mode && MockWinpk::activeEvent);
    MockWinpk::release = true;
    assert(io.Close() == ERROR_SUCCESS && !MockWinpk::activeEvent);
    WinpkCleanupTests();
}
struct MockWinpkBatch {
    static inline std::array<INTERMEDIATE_BUFFER*, 5> captured{};
    static inline std::vector<std::vector<unsigned>> writes;
    static inline DWORD available = 0;
    static inline unsigned reads = 0, queueQueries = 0;
    static inline bool fail = false, rawFrame = false;

    static WinpkPacketIo::Api Api() {
        auto api = MockWinpk::Api();
        api.read = [](HANDLE, PETH_M_REQUEST batch) -> BOOL {
            ++reads;
            batch->dwPacketsSuccess = available;
            if (!available) { SetLastError(ERROR_NO_MORE_ITEMS); return FALSE; }
            for (DWORD i = 0; i < available; ++i) {
                auto* frame = batch->EthPacket[i].Buffer;
                captured[i] = frame;
                *frame = {};
                frame->m_dwDeviceFlags = i == 2 || i == 3 ? PACKET_FLAG_ON_SEND : PACKET_FLAG_ON_RECEIVE;
                frame->m_Length = 42;
                frame->m_IBuffer[12] = 8;
                auto* ip = frame->m_IBuffer + 14;
                ip[0] = 0x45;
                ip[3] = 28;
                ip[5] = static_cast<uint8_t>(i + 1);
                ip[8] = 64;
                ip[9] = IPPROTO_UDP;
                ip[21] = 10;
                ip[23] = 11;
                ip[25] = 8;
                if (rawFrame) {
                    frame->m_IBuffer[13] = 6;
                    frame->m_Flags = 0x35;
                    frame->m_Reserved[0] = 17;
                }
            }
            return TRUE;
        };
        api.queueSize = [](HANDLE, HANDLE, DWORD* queued) -> BOOL { ++queueQueries; *queued = 0; return TRUE; };
        api.send = [](HANDLE, PETH_M_REQUEST request) -> BOOL {
            return Submit(request, PACKET_FLAG_ON_SEND);
        };
        api.receive = [](HANDLE, PETH_M_REQUEST request) -> BOOL {
            return Submit(request, PACKET_FLAG_ON_RECEIVE);
        };
        return api;
    }

    static BOOL Submit(PETH_M_REQUEST request, DWORD direction) {
        assert(request->hAdapterHandle == MockWinpk::adapter && request->dwPacketsSuccess == 0);
        auto& ids = writes.emplace_back();
        for (DWORD i = 0; i < request->dwPacketsNumber; ++i) {
            const auto* frame = request->EthPacket[i].Buffer;
            assert(frame->m_dwDeviceFlags == direction && frame->m_hAdapter == MockWinpk::adapter);
            if (rawFrame) {
                assert(frame->m_IBuffer[13] == 6 && frame->m_Flags == 0x35 && frame->m_Reserved[0] == 17);
            }
            const auto id = frame->m_IBuffer[19];
            assert(id >= 1 && id <= 6);
            if (id <= 5) assert(frame == captured[id - 1]);
            else assert(std::find(captured.begin(), captured.end(), frame) == captured.end());
            ids.push_back(id);
        }
        return fail ? FALSE : TRUE;
    }
};

void WinpkBatchTests() {
    using Result = WinpkPacketIo::SendResult;
    using Batches = std::vector<std::vector<unsigned>>;
    WinpkPacketIo io;
    io.api = MockWinpkBatch::Api();
    assert(std::string_view(io.Open()) == "ready");
    MockWinpkBatch::available = 5;
    assert(SetEvent(MockWinpk::activeEvent));
    bool received = false;
    int64_t batchTimestamp = 0;
    assert(io.Read([&](uint8_t* ip, size_t length, PacketContext context, auto) {
        assert(io.Queue(ip, length, context) == Result::Queued);
        const auto id = ip[5];
        if (id == 1) batchTimestamp = context.Timestamp;
        assert(batchTimestamp && context.Timestamp == batchTimestamp);
        if (id < 3) assert(!io.Sent() && MockWinpkBatch::writes.empty());
        if (id == 3) assert((MockWinpkBatch::writes == Batches{{1, 2}}));
        if (id == 5) {
            assert((MockWinpkBatch::writes == Batches{{1, 2}, {3, 4}}));
            std::array<uint8_t, 28> reply;
            std::copy_n(ip, length, reply.begin());
            reply[5] = 6;
            assert(io.Send(reply.data(), reply.size(), &context, 1) == Result::Sent);
        }
        return true;
    }, received));
    assert(io.Sent() && received);
    assert((MockWinpkBatch::writes == Batches{{1, 2}, {3, 4}, {5}, {6}}));

    MockWinpkBatch::writes.clear();
    MockWinpkBatch::available = 2;
    assert(SetEvent(MockWinpk::activeEvent));
    auto queue = [&](uint8_t* ip, size_t length, PacketContext context, auto) {
        assert(io.Queue(ip, length, context) == Result::Queued);
        return true;
    };
    assert(io.Read(queue, received));
    assert((MockWinpkBatch::writes == Batches{{1, 2}}));

    MockWinpkBatch::writes.clear();
    MockWinpkBatch::fail = true;
    assert(SetEvent(MockWinpk::activeEvent));
    assert(!io.Read(queue, received));
    assert((MockWinpkBatch::writes == Batches{{1, 2}}));
    MockWinpkBatch::available = 0;
    const auto lastQueries = MockWinpkBatch::queueQueries;
    const auto lastReads = MockWinpkBatch::reads;
    assert(SetEvent(MockWinpk::activeEvent));
    assert(io.Read(queue, received));
    assert(io.Read(queue, received));
    assert(MockWinpkBatch::queueQueries == lastQueries + 1 && MockWinpkBatch::reads == lastReads + 1);
    assert((MockWinpkBatch::writes == Batches{{1, 2}}));
    MockWinpkBatch::writes.clear();
    MockWinpkBatch::fail = false;
    MockWinpkBatch::rawFrame = true;
    MockWinpkBatch::available = 1;
    assert(SetEvent(MockWinpk::activeEvent));
    assert(io.Read([](auto...) { assert(false); return false; }, received));
    assert((MockWinpkBatch::writes == Batches{{1}}));
    MockWinpkBatch::rawFrame = false;
    assert(io.Close() == ERROR_SUCCESS);
}

}
