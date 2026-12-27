#include "AsyncTunnelSender.h"
#include <iostream>
#include <string_view>

static uint64_t calls;
extern "C" BOOL WinDivertSendEx(HANDLE, const VOID*, UINT size, UINT* sent, UINT64,
    const WINDIVERT_ADDRESS*, UINT, LPOVERLAPPED) {
    ++calls;
    *sent = size;
    return TRUE;
}

static bool Measure(uint8_t protocol, bool batch) {
    using Clock = AsyncTunnelSender::Clock;
    AsyncTunnelSender sender;
    sender.SetApi({&WinDivertSendEx});
    if (!sender.Reset()) return false;
    std::array<std::array<uint8_t, 1400>, 64> packets{};
    std::array<miga::runtime::PacketContext, 64> addresses{};
    for (size_t i = 0; i < packets.size(); ++i) {
        auto& bytes = packets[i];
        bytes[0] = 0x45;
        bytes[2] = 5;
        bytes[3] = 120;
        bytes[9] = protocol;
        bytes.back() = static_cast<uint8_t>(i);
        addresses[i].Timestamp = static_cast<INT64>(i);
    }
    const HANDLE handle = reinterpret_cast<HANDLE>(1);
    constexpr size_t rounds = 1024;
    constexpr auto count = rounds * 64;
    for (int sample = -1; sample < 7; ++sample) {
        calls = 0;
        const auto start = Clock::now();
        for (size_t r = 0; r < rounds; ++r) {
            if (batch) sender.BeginBatch();
            for (size_t i = 0; i < packets.size(); ++i) {
                if (!sender.SendDirect(handle, packets[i].data(), packets[i].size(), addresses[i])) return false;
            }
            if (batch && !sender.EndBatch()) return false;
        }
        const auto elapsed = std::chrono::duration_cast<std::chrono::nanoseconds>(Clock::now() - start).count();
        auto counters = sender.TakeCounters();
        if (calls != count || counters.directSelected != count || counters.directSubmitted != count ||
            counters.directCompleted != count || counters.failedPackets || sender.Busy()) return false;
        if (sample >= 0) {
            std::cout << MIGA_SENDER_VARIANT << ',' << (protocol == 6 ? "TCP" : "UDP") << ',' << batch << ','
                << sample << ',' << count << ',' << calls << ',' << counters.directCompleted << ','
                << elapsed << ',' << static_cast<double>(elapsed) / count << '\n';
        }
    }
    return true;
}

int main(int argc, char** argv) {
    if (argc != 2 || std::string_view(argv[1]) != "--bench") return 2;
    std::cout << "variant,protocol,batch,sample,packets,calls,completed,elapsed_ns,ns_per_packet\n";
    for (bool batch : {true, false})
        for (uint8_t protocol : {uint8_t{6}, uint8_t{17}})
            if (!Measure(protocol, batch)) return 1;
    return 0;
}
