#include "runtime/RuntimeConfig.h"
#include <algorithm>

namespace miga::runtime {
Transport::~Transport() { if (session) session->Stop(); if (reservation != INVALID_SOCKET) closesocket(reservation); }

namespace {
constexpr size_t ambiguous = size_t(-1);
constexpr size_t blocked = size_t(-2);

template<class Ranges>
bool Compact(Ranges& ranges) {
    std::sort(ranges.begin(), ranges.end(), [](const auto& a, const auto& b) { return a.first < b.first; });
    size_t count = 0;
    for (const auto& range : ranges) {
        if (count) {
            auto& prev = ranges[count - 1];
            if (prev.owner != range.owner && range.first <= prev.last) return false;
            auto next = prev.last;
            if constexpr (std::is_same_v<decltype(next), uint32_t>) ++next;
            else for (auto it = next.rbegin(); it != next.rend() && ++*it == 0; ++it) {}
            if (prev.owner == range.owner && (range.first <= prev.last || range.first == next)) {
                prev.last = (std::max)(prev.last, range.last);
                continue;
            }
        }
        ranges[count++] = range;
    }
    ranges.resize(count);
    return true;
}

template<class Address>
const Server* Find(const Configuration& cfg, const std::vector<Configuration::Interval<Address>>& ranges,
                   const Address& ip) {
    auto it = std::upper_bound(ranges.begin(), ranges.end(), ip,
        [](const auto& value, const auto& row) { return value < row.first; });
    if (it == ranges.begin()) return nullptr;
    --it;
    return ip <= it->last ? &cfg.servers[it->owner] : nullptr;
}
}

void Configuration::Index() {
    exact.clear(); masks.clear(); ipv4.clear(); ipv6.clear();
    processes.clear(); transports.clear(); inboundPorts.clear();
    hasDomainRules = false;
    for (size_t i = 0; i < servers.size(); ++i) {
        const auto add = [i](auto& table, const auto& key) {
            auto [pos, inserted] = table.emplace(key, i);
            if (!inserted && pos->second != i) pos->second = ambiguous;
        };
        const auto& rules = servers[i].rules;
        for (const auto& name : rules.domainRules) add(exact, name);
        for (const auto& name : rules.wildcardDomainSuffixes) add(masks, name);
        for (const auto& range : rules.staticIPRule.ipRanges) ipv4.push_back({range.startIP, range.endIP, i});
        for (const auto& range : rules.staticIPRule.ranges6) ipv6.push_back({range.first, range.second, i});
        hasDomainRules |= !servers[i].rules.domainRules.empty() || !servers[i].rules.wildcardDomainSuffixes.empty();
        transports.emplace(servers[i].transport->id, i);
        inboundPorts.emplace(servers[i].transport->localPort, i);
        for (const auto& process : servers[i].rules.processRules) processes.emplace(Lower(process), i);
    }
    blockedProcesses.clear();
    for (const auto& process : blockedRoutes.processRules) blockedProcesses.insert(Lower(process));
    for (const auto& name : blockedRoutes.domainRules) exact.insert_or_assign(name, blocked);
    for (const auto& mask : blockedRoutes.wildcardDomainSuffixes) masks.insert_or_assign(mask, blocked);
    const bool domainBlocks = !blockedRoutes.domainRules.empty() || !blockedRoutes.wildcardDomainSuffixes.empty();
    hasBlocks = domainBlocks || !blockedProcesses.empty() ||
        !blockedRoutes.staticIPRule.ipRanges.empty() || !blockedRoutes.staticIPRule.ranges6.empty();
    hasDomainRules |= domainBlocks;
    soleV4Owner = ipv4.empty() ? ambiguous : ipv4.front().owner;
    for (const auto& row : ipv4) if (row.owner != soleV4Owner) { soleV4Owner = ambiguous; break; }
    overlapping4 = !Compact(ipv4);
    overlapping6 = !Compact(ipv6);
}

bool Configuration::NeedsDirectLookup(const Server* domain) const {
    // A synthetic address identifies the name. No competing IP can override it.
    if (domain && (dnsResolverEnabled || domain->rules.explicitDomainPriority)) return false;
    return !blockedRoutes.staticIPRule.ipRanges.empty() ||
        (!ipv4.empty() && (soleV4Owner >= servers.size() || &servers[soleV4Owner] != domain));
}

// Legacy hand-written configurations may overlap. Keep their first-server priority.
const Server* Configuration::Static(uint32_t ip) const {
    // Reuse the compact 8-byte pairs when a single profile owns every interval.
    if (soleV4Owner < servers.size()) {
        const auto& server = servers[soleV4Owner];
        return server.rules.staticIPRule.matches(ip) ? &server : nullptr;
    }
    if (!overlapping4) return Find(*this, ipv4, ip);
    for (const auto& server : servers) if (server.rules.staticIPRule.matches(ip)) return &server;
    return nullptr;
}

const Server* Configuration::Static(const Ip6& ip) const {
    if (!overlapping6) return Find(*this, ipv6, ip);
    for (const auto& server : servers) if (server.rules.staticIPRule.matches6(ip)) return &server;
    return nullptr;
}

std::string Configuration::Lower(std::string value) {
    if (std::all_of(value.begin(), value.end(), [](unsigned char c) { return c < 0x80; })) {
        for (auto& c : value) if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
        return value;
    }
    const int bytes = static_cast<int>(value.size());
    const int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), bytes, nullptr, 0);
    if (length == 0) return value;
    std::wstring wide(length, L'\0');
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), bytes, wide.data(), length)) return value;

    const int lowerLength = LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_LOWERCASE, wide.data(), length,
        nullptr, 0, nullptr, nullptr, 0);
    if (lowerLength == 0) return value;
    std::wstring lower(lowerLength, L'\0');
    if (!LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_LOWERCASE, wide.data(), length,
        lower.data(), lowerLength, nullptr, nullptr, 0)) return value;

    const int resultLength = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, lower.data(), lowerLength,
        nullptr, 0, nullptr, nullptr);
    if (resultLength == 0) return value;
    std::string result(resultLength, '\0');
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, lower.data(), lowerLength,
        result.data(), resultLength, nullptr, nullptr)) return value;
    return result;
}

const Server* Configuration::Process(const std::string& name) const {
    auto found = processes.find(Lower(name));
    return found == processes.end() ? nullptr : &servers[found->second];
}

size_t Configuration::DomainOwner(const std::string& name) const {
    auto key = Lower(name);
    const auto found = exact.find(key);
    size_t owner = found == exact.end() ? servers.size() : found->second;
    // Only a resolved plan can represent a deliberate exception to a wider mask.
    const bool resolved = HasBlocks() || (!servers.empty() && servers.front().rules.explicitDomainPriority);
    if (resolved && found != exact.end()) return owner;
    for (;;) {
        if (const auto mask = masks.find(key); mask != masks.end()) {
            if (resolved) return mask->second;
            if (owner != servers.size() && owner != mask->second) return ambiguous;
            owner = mask->second;
        }
        const auto dot = key.find('.');
        if (dot == std::string::npos) break;
        key.erase(0, dot + 1);
    }
    return owner;
}

const Server* Configuration::Domain(const std::string& name) const {
    const auto owner = DomainOwner(name);
    return owner < servers.size() ? &servers[owner] : nullptr;
}

bool Configuration::BlocksDomain(const std::string& name) const {
    return (!blockedRoutes.domainRules.empty() || !blockedRoutes.wildcardDomainSuffixes.empty()) &&
        DomainOwner(name) == blocked;
}

bool Configuration::BlocksProcess(const std::string& name) const {
    return !blockedProcesses.empty() && blockedProcesses.contains(Lower(name));
}

const Server* Configuration::ById(size_t id) const {
    auto found = transports.find(id);
    return found == transports.end() ? nullptr : &servers[found->second];
}

bool PrivateIpv4(uint32_t ip) {
    return (ip >> 24) == 10 || (ip & 0xfff00000) == 0xac100000 || (ip >> 16) == 0xc0a8;
}

bool Local(uint32_t ip) {
    return PrivateIpv4(ip) || (ip >> 24) == 127 || (ip >> 16) == 0xa9fe || (ip >> 28) == 14 || ip == 0xffffffff;
}

uint16_t Read16(const uint8_t* data) { return static_cast<uint16_t>((uint16_t(data[0]) << 8) | data[1]); }

uint32_t Read32(const uint8_t* data) {
    return (uint32_t(data[0]) << 24) | (uint32_t(data[1]) << 16) | (uint32_t(data[2]) << 8) | data[3];
}

void Write16(uint8_t* data, uint16_t value) { data[0] = uint8_t(value >> 8); data[1] = uint8_t(value); }

void Write32(uint8_t* data, uint32_t value) {
    data[0] = uint8_t(value >> 24); data[1] = uint8_t(value >> 16); data[2] = uint8_t(value >> 8); data[3] = uint8_t(value);
}

bool ClampMss(uint8_t* data, const PacketView& view, uint16_t maximum) {
    if (view.tuple.protocol != 6 || !view.syn) return false;
    const auto end = view.header + (size_t(data[view.header + 12] >> 4) * 4);
    for (size_t offset = view.header + 20; offset < end;) {
        const auto type = data[offset];
        if (!type) break;
        if (type == 1) { ++offset; continue; }
        if (offset + 2 > end) break;
        const auto size = data[offset + 1];
        if (size < 2 || offset + size > end) break;
        if (type == 2 && size == 4) {
            if (Read16(data + offset + 2) <= maximum) return false;
            Write16(data + offset + 2, maximum);
            return true;
        }
        offset += size;
    }
    return false;
}

}
