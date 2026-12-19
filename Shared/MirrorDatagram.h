#pragma once
#include <array>
#include <algorithm>
#include <cstdint>
#include <cstring>

#include <vector>

// Only used inside an already authenticated MIGA data session. The target's
// datagram is opaque. The original virtual source and UDP port identify replies.
namespace miga::mirror {
constexpr size_t Header = 28;
inline uint16_t Read16(const uint8_t *p) { return uint16_t(p[0] << 8 | p[1]); }
inline uint32_t Read32(const uint8_t *p) { return (uint32_t(Read16(p)) << 16) | Read16(p + 2); }
inline void Write16(uint8_t *p, uint16_t v) { p[0] = uint8_t(v >> 8); p[1] = uint8_t(v); }
inline void Write32(uint8_t *p, uint32_t v) { Write16(p, uint16_t(v >> 16)); Write16(p + 2, uint16_t(v)); }

inline bool PublicTarget(uint32_t ip) {
    const auto a = ip >> 24, b = ip >> 16;
    return a && a != 10 && a != 127 && a < 224 && b != 0xa9fe && b != 0xc0a8 &&
        (b & 0xfff0) != 0xac10 && (b & 0xffc0) != 0x6440 && (b & 0xfffe) != 0xc612 &&
        ip >> 8 != 0xc00000 && ip >> 8 != 0xc00002 && ip >> 8 != 0xc63364 && ip >> 8 != 0xcb0071;
}

inline void Datagram(uint8_t *p, size_t size, uint32_t source, uint16_t from, uint32_t target, uint16_t to) {
    std::memset(p, 0, 28);
    p[0] = 0x45; p[8] = 64; p[9] = 17;
    Write16(p + 2, uint16_t(size));
    Write32(p + 12, source); Write32(p + 16, target);
    Write16(p + 20, from); Write16(p + 22, to); Write16(p + 24, uint16_t(size - 20));
    uint32_t sum = 0;
    for (int i = 0; i < 20; i += 2) sum += Read16(p + i);
    while (sum >> 16) sum = (sum & 65535) + (sum >> 16);
    Write16(p + 10, uint16_t(~sum));
}

}
