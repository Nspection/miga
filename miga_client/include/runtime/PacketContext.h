#pragma once

#include <cstdint>
#include <array>

namespace miga::runtime {
// IP packet metadata shared with routing and DNS. Timestamp uses the QPC
// counter domain of the Windows socket observations.
struct PacketContext {
    int64_t Timestamp = 0;
    struct {
        uint32_t IfIdx = 0;
        uint32_t SubIfIdx = 0;
    } Network;
    bool Outbound : 1 = false;
    bool IPv6 : 1 = false;
    bool Loopback : 1 = false;
    bool Impostor : 1 = false;
    bool Sniffed : 1 = false;
    bool IPChecksum : 1 = false;
    bool TCPChecksum : 1 = false;
    bool UDPChecksum : 1 = false;
    struct {
        uint64_t generation = 0;
        std::array<uint8_t, 14> header{};
        std::array<uint8_t, 16> destination{};
        bool valid = false;
        bool outbound = false;
    } link;
};
}
