#pragma once

#include "RuntimeTypes.h"
#include "../ConfigManager.h"
#include "../TunnelRouteCache.h"
#include "../ClientProtocol.h"
#include <cctype>

namespace miga::runtime {
struct Transport {
    size_t id = 0;
    uint32_t destination = 0;
    uint16_t localPort = 0;
    SOCKET reservation = INVALID_SOCKET;
    std::shared_ptr<ClientSession> session;
    bool ReadyForDns() const { return session && session->Status() == "ready"; }
    ~Transport();
};
struct Server {
    ServerConfig rules;
    std::shared_ptr<Transport> transport;
};
struct Configuration {
    uint64_t version = 0;
    uint16_t mss = 1400;
    int logLevel = LOGGER_LEVEL_WARNING;
    std::vector<Server> servers;
    ServerConfig blockedRoutes;
    std::unordered_set<std::string> blockedProcesses;
    bool hasBlocks = false;
    bool HasBlocks() const { return hasBlocks; }
    // A real address does not identify a name. Only legacy clients without
    // synthetic resolution rely on the old shared DNS-to-address cache.
    bool LegacyDnsMapping() const {
        return !dnsResolverEnabled && !HasBlocks() &&
            (servers.empty() || !servers.front().rules.explicitDomainPriority);
    }
    bool BlocksProcess(const std::string& name) const;
    bool BlocksDomain(const std::string& name) const;
    bool BlocksStatic(uint32_t ip) const { return blockedRoutes.staticIPRule.matches(ip); }
    bool BlocksStatic(const Ip6& ip) const { return blockedRoutes.staticIPRule.matches6(ip); }
    size_t DomainOwner(const std::string& name) const;
    std::unordered_map<std::string, size_t> processes;
    std::unordered_map<size_t, size_t> transports;
    std::unordered_map<uint16_t, size_t> inboundPorts;
    bool dnsResolverEnabled = false;
    bool dnsResolverReserveRange = false;
    uint32_t dnsResolverReservedThrough = 0xc613ffff;
    bool hasDomainRules = false;
    size_t fullRoutingServerId = 0;
    template<class Address> struct Interval {
        Address first, last;
        size_t owner;
    };
    std::vector<Interval<uint32_t>> ipv4;
    std::vector<Interval<Ip6>> ipv6;
    size_t soleV4Owner = size_t(-1);
    bool overlapping4 = false, overlapping6 = false;
    std::unordered_map<std::string, size_t> exact, masks;
    bool NeedsDirectLookup(const Server* domain) const;
    const Server* Static(uint32_t ip) const;
    const Server* Static(const Ip6& ip) const;
    void Index();
    static std::string Lower(std::string value);
    const Server* Process(const std::string& name) const;
    const Server* Domain(const std::string& name) const;
    const Server* ById(size_t id) const;
};
bool PrivateIpv4(uint32_t ip);
bool Local(uint32_t ip);
uint16_t Read16(const uint8_t* data);
uint32_t Read32(const uint8_t* data);
void Write16(uint8_t* data, uint16_t value);
void Write32(uint8_t* data, uint32_t value);
bool ClampMss(uint8_t* data, const PacketView& view, uint16_t maximum);
}
