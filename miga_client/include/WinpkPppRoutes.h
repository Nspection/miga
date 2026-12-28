#pragma once

#include <winsock2.h>
#include <iphlpapi.h>
#include <algorithm>
#include <array>
#include <climits>
#include <cstdint>
#include <map>
#include <span>
#include <utility>

namespace miga::runtime {
// The Ethernet binding can coexist with PPP only if the route table proves
// that PPP does not own the default or cover the Internet address range.
class WinpkPppRoutes {
public:
    enum class Result { Split, Coverage, Unknown };

    static Result Check(const IP_ADAPTER_ADDRESSES* adapters, const MIB_IPFORWARD_TABLE2& routes,
        std::span<const uint64_t> previousPpp) {
        const auto v4 = CheckFamily(adapters, routes, previousPpp, AF_INET, {1}, {223, 255, 255, 255});
        const auto v6 = CheckFamily(adapters, routes, previousPpp, AF_INET6, {0x20},
            {0x3f, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255});
        if (v4 == Result::Coverage || v6 == Result::Coverage) return Result::Coverage;
        if (v4 == Result::Unknown || v6 == Result::Unknown) return Result::Unknown;
        return Result::Split;
    }

    static bool IsPpp(const IP_ADAPTER_ADDRESSES& row) {
        return row.IfType == IF_TYPE_PPP && !row.PhysicalAddressLength;
    }

private:
    using Address = std::array<uint8_t, 16>;
    enum class Source { Absent, LinkLocal, Usable, Unknown };
    struct Choice {
        uint64_t metric = UINT64_MAX;
        bool ppp = false;
    };

    static Source FamilySource(const IP_ADAPTER_ADDRESSES& row, ADDRESS_FAMILY family) {
        Source result = Source::Absent;
        for (auto* item = row.FirstUnicastAddress; item; item = item->Next) {
            const auto& socket = item->Address;
            if (!socket.lpSockaddr || socket.iSockaddrLength < int(sizeof(ADDRESS_FAMILY))) return Source::Unknown;
            if (socket.lpSockaddr->sa_family != family) continue;
            if (socket.iSockaddrLength < int(family == AF_INET ? sizeof(sockaddr_in) : sizeof(sockaddr_in6)))
                return Source::Unknown;
            if (item->DadState != IpDadStatePreferred && item->DadState != IpDadStateDeprecated) {
                result = Source::Unknown;
                continue;
            }
            if (family == AF_INET) {
                const auto& address = reinterpret_cast<const sockaddr_in*>(socket.lpSockaddr)->sin_addr;
                const auto ip = ntohl(address.s_addr);
                if (ip && (ip >> 16) != 0xa9fe) return Source::Usable;
                if (ip && result == Source::Absent) result = Source::LinkLocal;
            } else {
                const auto& ip = reinterpret_cast<const sockaddr_in6*>(socket.lpSockaddr)->sin6_addr;
                if (!IN6_IS_ADDR_UNSPECIFIED(&ip) && !IN6_IS_ADDR_LINKLOCAL(&ip)) return Source::Usable;
                if (IN6_IS_ADDR_LINKLOCAL(&ip) && result == Source::Absent) result = Source::LinkLocal;
            }
        }
        return result;
    }

    static std::pair<Address, Address> Range(const IP_ADDRESS_PREFIX& prefix, unsigned bytes) {
        Address low{}, high{};
        const auto* address = bytes == 4
            ? reinterpret_cast<const uint8_t*>(&prefix.Prefix.Ipv4.sin_addr)
            : prefix.Prefix.Ipv6.sin6_addr.s6_addr;
        for (unsigned i = 0; i < bytes; ++i) {
            const auto bits = std::clamp(int(prefix.PrefixLength) - int(8 * i), 0, 8);
            const auto mask = uint8_t(0xffu << (8 - bits));
            low[i] = address[i] & mask;
            high[i] = low[i] | uint8_t(~mask);
        }
        return {low, high};
    }

    static Result CheckFamily(const IP_ADAPTER_ADDRESSES* first, const MIB_IPFORWARD_TABLE2& routes,
        std::span<const uint64_t> previousPpp, ADDRESS_FAMILY family, const Address& internetFirst,
        const Address& internetLast) {
        struct Interface {
            ULONG index, metric;
            Source source;
            bool active, ppp;
        };
        std::map<uint64_t, Interface> interfaces;
        for (auto* row = first; row; row = row->Next) {
            if (!row->Luid.Value) continue;
            const bool active = row->OperStatus == IfOperStatusUp && row->IfType != IF_TYPE_SOFTWARE_LOOPBACK;
            const bool v4 = family == AF_INET;
            const auto source = active ? FamilySource(*row, family) : Source::Absent;
            if (source == Source::Unknown || !interfaces.emplace(row->Luid.Value, Interface{
                v4 ? row->IfIndex : row->Ipv6IfIndex, v4 ? row->Ipv4Metric : row->Ipv6Metric,
                source, active, IsPpp(*row)}).second)
                return Result::Unknown;
        }

        Choice defaultRoute;
        std::map<std::pair<Address, Address>, Choice> prefixes;
        const unsigned bytes = family == AF_INET ? 4 : 16;
        for (ULONG i = 0; i < routes.NumEntries; ++i) {
            const auto& route = routes.Table[i];
            const auto& prefix = route.DestinationPrefix;
            if (prefix.Prefix.si_family != AF_INET && prefix.Prefix.si_family != AF_INET6) return Result::Unknown;
            if (!route.ValidLifetime || prefix.Prefix.si_family != family) continue;
            if (prefix.PrefixLength > bytes * 8) return Result::Unknown;
            const auto range = Range(prefix, bytes);
            const auto match = interfaces.find(route.InterfaceLuid.Value);
            const bool departing = std::find(previousPpp.begin(), previousPpp.end(), route.InterfaceLuid.Value) !=
                previousPpp.end() && (match == interfaces.end() || !match->second.active);
            if (departing && family == AF_INET6 && range.first[0] >= 0xfc && range.second[0] < 0xfe)
                return Result::Unknown; // ULA routes can also outlive their PPP adapter snapshot.
            if (range.second < internetFirst || internetLast < range.first) continue;
            if (route.InterfaceLuid.Info.IfType == IF_TYPE_SOFTWARE_LOOPBACK) continue;
            if (match == interfaces.end()) return Result::Unknown;
            const auto& link = match->second;
            if (!link.active) {
                if (departing) return Result::Unknown;
                continue;
            }
            if (family == AF_INET && range.first[0] == 169 && range.first[1] == 254 &&
                range.second[0] == 169 && range.second[1] == 254)
                continue;
            if (!link.index || route.InterfaceIndex != link.index || link.source != Source::Usable ||
                route.Metric == ULONG_MAX || link.metric == ULONG_MAX)
                return Result::Unknown;

            auto& chosen = prefix.PrefixLength ? prefixes[range] : defaultRoute;
            const auto cost = uint64_t(route.Metric) + link.metric;
            if (cost < chosen.metric) chosen = {cost, link.ppp};
            else if (cost == chosen.metric && link.ppp) chosen.ppp = true;
        }
        if (defaultRoute.ppp) return Result::Coverage;

        // Grouping exact prefixes applies Windows' metric tie-break at the
        // same prefix length. Count a tie as possible PPP coverage, and do
        // not let isolated, more specific Ethernet routes legitimize an
        // otherwise full PPP tunnel.
        auto uncovered = internetFirst;
        bool pppInternetRoute = false;
        for (const auto& [range, choice] : prefixes) {
            if (!choice.ppp) continue;
            pppInternetRoute = true;
            if (range.first > uncovered) break;
            if (range.second < uncovered) continue;
            if (range.second >= internetLast) return Result::Coverage;
            uncovered = range.second;
            for (unsigned i = bytes; i && !++uncovered[i - 1]; --i) {}
        }
        // Require a usable Ethernet fallback for a family with Internet
        // prefixes on PPP. Private IPv6 ULA and on-link routes can coexist
        // even on machines without an Internet route for that family.
        if (pppInternetRoute && defaultRoute.metric == UINT64_MAX) return Result::Unknown;
        return Result::Split;
    }
};
}
