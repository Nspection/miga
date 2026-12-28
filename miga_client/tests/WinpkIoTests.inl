namespace {
struct MockWinpk {
    static inline HANDLE adapter = reinterpret_cast<HANDLE>(11);
    static inline HANDLE activeEvent = nullptr;
    static inline DWORD mode = 0, filters = 0;
    static inline bool complete = true, release = true, registerEvent = true;
    static inline unsigned offloadFamily = 0;
    static inline unsigned activations = 0, sends = 0, reads = 0;
    static inline std::array<uint8_t, 6> mac{2, 12, 5, 7, 10, 20};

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
}
struct MockWinpkBatch {
    static inline std::array<INTERMEDIATE_BUFFER*, 5> captured{};
    static inline std::vector<std::vector<unsigned>> writes;
    static inline DWORD available = 0;
    static inline unsigned reads = 0, queueQueries = 0;
    static inline DWORD failedDirection = 0;
    static inline bool rawFrame = false;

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
            assert(id >= 1 && id <= 71);
            if (id <= 5) assert(frame == captured[id - 1]);
            else assert(std::find(captured.begin(), captured.end(), frame) == captured.end());
            ids.push_back(id);
        }
        return direction == failedDirection ? FALSE : TRUE;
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
        assert(!io.Sent() && MockWinpkBatch::writes.empty());
        if (id == 5) {
            std::array<uint8_t, 28> reply;
            std::copy_n(ip, length, reply.begin());
            reply[5] = 6;
            assert(io.Send(reply.data(), reply.size(), &context, 1) == Result::Sent);
        }
        return true;
    }, received));
    assert(io.Sent() && received);
    assert((MockWinpkBatch::writes == Batches{{3, 4}, {1, 2, 5}, {6}}));

    auto queue = [&](uint8_t* ip, size_t length, PacketContext context, auto) {
        assert(io.Queue(ip, length, context) == Result::Queued);
        return true;
    };
    MockWinpkBatch::writes.clear();
    assert(SetEvent(MockWinpk::activeEvent));
    assert(io.Read(queue, received));
    assert((MockWinpkBatch::writes == Batches{{3, 4}, {1, 2, 5}}));

    // The outbound capacity flush must leave the independent inbound
    // storage intact. Reusing the source array must not change queued bytes.
    MockWinpkBatch::writes.clear();
    MockWinpkBatch::available = 3;
    assert(SetEvent(MockWinpk::activeEvent));
    std::vector<unsigned> fullBatch;
    for (unsigned id = 6; id < 70; ++id) fullBatch.push_back(id);
    assert(io.Read([&](uint8_t* ip, size_t length, PacketContext context, auto observed) {
        if (ip[5] == 2) return queue(ip, length, context, observed);
        std::array<uint8_t, 28> copy;
        std::copy_n(ip, length, copy.begin());
        if (!context.Outbound) {
            copy[5] = 71;
            assert(io.Queue(copy.data(), copy.size(), context) == Result::Queued);
        } else {
            for (unsigned id = 6; id <= 70; ++id) {
                copy[5] = static_cast<uint8_t>(id);
                assert(io.Queue(copy.data(), copy.size(), context) == Result::Queued);
            }
            assert(MockWinpkBatch::writes == Batches{fullBatch});
        }
        return true;
    }, received));
    assert((MockWinpkBatch::writes == Batches{fullBatch, {70}, {71, 2}}));

    MockWinpkBatch::available = 5;
    MockWinpkBatch::writes.clear();
    assert(SetEvent(MockWinpk::activeEvent));
    assert(io.Read([&](uint8_t* ip, size_t length, PacketContext context, auto observed) {
        queue(ip, length, context, observed);
        return ip[5] != 3;
    }, received));
    assert(MockWinpkBatch::writes.empty());

    MockWinpkBatch::failedDirection = PACKET_FLAG_ON_SEND;
    assert(SetEvent(MockWinpk::activeEvent));
    assert(!io.Read(queue, received));
    assert((MockWinpkBatch::writes == Batches{{3, 4}}));

    MockWinpkBatch::writes.clear();
    MockWinpkBatch::failedDirection = PACKET_FLAG_ON_RECEIVE;
    assert(SetEvent(MockWinpk::activeEvent));
    assert(!io.Read(queue, received));
    assert((MockWinpkBatch::writes == Batches{{3, 4}, {1, 2, 5}}));

    MockWinpkBatch::available = 0;
    const auto lastQueries = MockWinpkBatch::queueQueries;
    const auto lastReads = MockWinpkBatch::reads;
    assert(SetEvent(MockWinpk::activeEvent));
    assert(io.Read(queue, received));
    assert(io.Read(queue, received));
    assert(MockWinpkBatch::queueQueries == lastQueries + 1 && MockWinpkBatch::reads == lastReads + 1);
    assert((MockWinpkBatch::writes == Batches{{3, 4}, {1, 2, 5}}));
    MockWinpkBatch::writes.clear();
    MockWinpkBatch::failedDirection = 0;
    MockWinpkBatch::rawFrame = true;
    MockWinpkBatch::available = 1;
    assert(SetEvent(MockWinpk::activeEvent));
    assert(io.Read([](auto...) { assert(false); return false; }, received));
    assert((MockWinpkBatch::writes == Batches{{1}}));
    MockWinpkBatch::rawFrame = false;
    assert(io.Close() == ERROR_SUCCESS);
}

}
