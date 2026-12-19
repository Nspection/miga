#pragma once
#include <array>
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <map>
#include <vector>

// Only used inside an already authenticated MIGA data session. The target's
// datagram is opaque. The original virtual source and UDP port identify replies.
namespace miga::mirror {
using Client = std::array<uint8_t, 16>;
struct Target { uint32_t ip; uint16_t first, last; };
using Grants = std::map<Client, std::vector<Target>>;
constexpr size_t Header = 40;
constexpr size_t Nonce = 16;
enum class Action { Ordinary, Drop, Reply, Forward };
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

// 0.0.0.0:0 is reserved. An unsupported peer never receives a routable
// destination in the IP header. Only a probe is sent before acknowledgement.
inline std::vector<uint8_t> Wrap(uint32_t source, uint16_t from, uint32_t target, uint16_t to,
                                 const uint8_t *bytes, size_t length, bool probe) {
    if (!source || !from || !PublicTarget(target) || !to || !bytes || !length ||
        length > 65499 - Header || (probe && length != Nonce)) return {};
    std::vector<uint8_t> packet(Header + length);
    auto p = packet.data();
    Datagram(p, packet.size(), source, from, 0, 0);
    std::memcpy(p + 28, "MIGA", 4);
    p[32] = 1; p[33] = probe ? 1 : 2;
    Write32(p + 34, target); Write16(p + 38, to);
    std::memcpy(p + Header, bytes, length);
    return packet;
}

// Caller has verified ownership of the virtual source and the active session.
inline Action Handle(const Grants &grants, const Client &client, uint8_t *p, size_t &n) {
    if (!p || n < 20 || p[0] >> 4 != 4 || p[9] != 17 || Read32(p + 16)) return Action::Ordinary;
    if (n <= Header || n > 65499 || p[0] != 0x45 || Read16(p + 2) != n ||
        (Read16(p + 6) & 0xbfff) || Read16(p + 22) || Read16(p + 24) != n - 20 ||
        std::memcmp(p + 28, "MIGA", 4) || p[32] != 1) return Action::Drop;
    const uint32_t source = Read32(p + 12), target = Read32(p + 34);
    const uint16_t from = Read16(p + 20), to = Read16(p + 38);
    auto rules = grants.find(client);
    if (!source || !from || !to || !PublicTarget(target) || rules == grants.end() ||
        std::none_of(rules->second.begin(), rules->second.end(), [&](const Target &t) {
            return t.ip == target && t.first <= to && to <= t.last;
        })) return Action::Drop;
    if (p[33] == 1 && n == Header + Nonce) {
        p[33] = 3;
        Datagram(p, n, 0, 0, source, from);
        return Action::Reply;
    }
    if (p[33] != 2) return Action::Drop;
    std::memmove(p + 28, p + Header, n - Header);
    n -= Header - 28;
    Datagram(p, n, source, from, target, to);
    return Action::Forward;
}
}
