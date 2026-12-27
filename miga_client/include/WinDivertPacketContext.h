#pragma once

#include "runtime/PacketContext.h"
#include <winsock2.h>
#include <windivert.h>

namespace miga::runtime {
inline PacketContext FromWinDivert(const WINDIVERT_ADDRESS& address) {
    PacketContext context;
    context.Timestamp = address.Timestamp;
    context.Network = {address.Network.IfIdx, address.Network.SubIfIdx};
    context.Outbound = address.Outbound;
    context.IPv6 = address.IPv6;
    context.Loopback = address.Loopback;
    context.Impostor = address.Impostor;
    context.Sniffed = address.Sniffed;
    context.IPChecksum = address.IPChecksum;
    context.TCPChecksum = address.TCPChecksum;
    context.UDPChecksum = address.UDPChecksum;
    return context;
}

inline WINDIVERT_ADDRESS ToWinDivert(const PacketContext& context) {
    WINDIVERT_ADDRESS address{};
    address.Timestamp = context.Timestamp;
    address.Network = {context.Network.IfIdx, context.Network.SubIfIdx};
    address.Outbound = context.Outbound;
    address.IPv6 = context.IPv6;
    address.Loopback = context.Loopback;
    address.Impostor = context.Impostor;
    address.Sniffed = context.Sniffed;
    address.IPChecksum = context.IPChecksum;
    address.TCPChecksum = context.TCPChecksum;
    address.UDPChecksum = context.UDPChecksum;
    return address;
}

inline bool CalculateChecksums(void* data, size_t length, PacketContext* context = nullptr) {
    if (!context) return WinDivertHelperCalcChecksums(data, static_cast<UINT>(length), nullptr, 0);
    auto address = ToWinDivert(*context);
    const auto result = WinDivertHelperCalcChecksums(data, static_cast<UINT>(length), &address, 0);
    context->IPChecksum = address.IPChecksum;
    context->TCPChecksum = address.TCPChecksum;
    context->UDPChecksum = address.UDPChecksum;
    return result != FALSE;
}
}
