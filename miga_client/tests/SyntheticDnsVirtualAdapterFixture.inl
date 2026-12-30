namespace {
constexpr uint32_t physicalInterface = 7, virtualInterface = 25;
constexpr uint32_t originalDns = 0xcb007101, replacementDns = 0xcb007102;

struct VirtualAdapterFixture {
    bool added = false;
    bool ipv6OnlyDns = false;
    bool physicalIpv6Dns = false;
    bool virtualIpv4Dns = false;
    bool nrpt = false;
    uint32_t upstream = originalDns;
    std::wstring suffix;
    sockaddr_in dns{}, gateway{};
    sockaddr_in virtualDns4{};
    IP_ADAPTER_DNS_SERVER_ADDRESS dnsEntry{};
    IP_ADAPTER_DNS_SERVER_ADDRESS virtualDns4Entry{};
    IP_ADAPTER_GATEWAY_ADDRESS_LH gatewayEntry{};
    std::array<sockaddr_in6, 3> virtualDns{};
    std::array<IP_ADAPTER_DNS_SERVER_ADDRESS, 3> virtualDnsEntries{};
};

VirtualAdapterFixture* virtualAdapterFixture = nullptr;
}

ULONG WINAPI VirtualAdapterGetAdaptersAddresses(ULONG family, ULONG flags, PVOID reserved,
    PIP_ADAPTER_ADDRESSES adapters, PULONG bytes) {
    if (!virtualAdapterFixture) return GetAdaptersAddresses(family, flags, reserved, adapters, bytes);
    auto& fixture = *virtualAdapterFixture;
    if (!adapters || *bytes < 2 * sizeof(*adapters)) {
        *bytes = static_cast<ULONG>(2 * sizeof(*adapters));
        return ERROR_BUFFER_OVERFLOW;
    }
    fixture.dns.sin_family = fixture.gateway.sin_family = AF_INET;
    fixture.dns.sin_addr.s_addr = htonl(fixture.upstream);
    fixture.gateway.sin_addr.s_addr = htonl(0xc00002fe);
    fixture.dnsEntry.Address = {reinterpret_cast<sockaddr*>(&fixture.dns), sizeof(fixture.dns)};
    fixture.dnsEntry.Next = nullptr;
    fixture.gatewayEntry.Address = {reinterpret_cast<sockaddr*>(&fixture.gateway), sizeof(fixture.gateway)};
    adapters[0] = {};
    adapters[0].Length = sizeof(*adapters);
    adapters[0].IfIndex = physicalInterface;
    adapters[0].OperStatus = IfOperStatusUp;
    adapters[0].IfType = IF_TYPE_ETHERNET_CSMACD;
    adapters[0].Luid.Value = 37;
    adapters[0].DnsSuffix = fixture.suffix.data();
    adapters[0].FirstDnsServerAddress = &fixture.dnsEntry;
    adapters[0].FirstGatewayAddress = &fixture.gatewayEntry;
    if (fixture.ipv6OnlyDns || fixture.physicalIpv6Dns) {
        for (size_t i = 0; i < fixture.virtualDns.size(); ++i) {
            auto& server = fixture.virtualDns[i];
            server.sin6_family = AF_INET6;
            server.sin6_addr.s6_addr[0] = 0xfe;
            server.sin6_addr.s6_addr[1] = 0xc0;
            server.sin6_addr.s6_addr[6] = 0xff;
            server.sin6_addr.s6_addr[7] = 0xff;
            server.sin6_addr.s6_addr[15] = static_cast<unsigned char>(i + 1);
            auto& entry = fixture.virtualDnsEntries[i];
            entry.Length = sizeof(entry);
            entry.Address = {reinterpret_cast<sockaddr*>(&server), sizeof(server)};
            entry.Next = i + 1 < fixture.virtualDnsEntries.size() ? &fixture.virtualDnsEntries[i + 1] : nullptr;
        }
        if (fixture.physicalIpv6Dns) {
            adapters[0].Ipv6IfIndex = physicalInterface;
            fixture.dnsEntry.Next = fixture.virtualDnsEntries.data();
        }
    }
    if (fixture.added) {
        adapters[0].Next = &adapters[1];
        adapters[1] = {};
        adapters[1].Length = sizeof(*adapters);
        adapters[1].IfIndex = virtualInterface;
        adapters[1].Ipv6IfIndex = virtualInterface;
        adapters[1].OperStatus = IfOperStatusUp;
        adapters[1].IfType = IF_TYPE_TUNNEL;
        adapters[1].Luid.Value = 55;
        if (fixture.ipv6OnlyDns) adapters[1].FirstDnsServerAddress = fixture.virtualDnsEntries.data();
        if (fixture.virtualIpv4Dns) {
            fixture.virtualDns4.sin_family = AF_INET;
            fixture.virtualDns4.sin_addr.s_addr = htonl(0x0aa13d01);
            fixture.virtualDns4Entry.Address = {reinterpret_cast<sockaddr*>(&fixture.virtualDns4), sizeof(fixture.virtualDns4)};
            adapters[1].FirstDnsServerAddress = &fixture.virtualDns4Entry;
        }
    }
    return NO_ERROR;
}

NETIO_STATUS WINAPI VirtualAdapterGetIfEntry2(PMIB_IF_ROW2 row) {
    if (!virtualAdapterFixture) return GetIfEntry2(row);
    row->InterfaceAndOperStatusFlags.HardwareInterface = row->InterfaceLuid.Value == 37;
    return NO_ERROR;
}

BOOL WINAPI VirtualAdapterGetComputerNameExW(COMPUTER_NAME_FORMAT format, LPWSTR name, LPDWORD length) {
    if (!virtualAdapterFixture) return GetComputerNameExW(format, name, length);
    if (!name || !*length) return FALSE;
    name[0] = L'\0';
    *length = 0;
    return TRUE;
}

LSTATUS WINAPI VirtualAdapterRegOpenKeyExW(HKEY root, LPCWSTR path, DWORD options, REGSAM access, PHKEY key) {
    if (!virtualAdapterFixture) return RegOpenKeyExW(root, path, options, access, key);
    if (virtualAdapterFixture->nrpt) {
        *key = HKEY_CURRENT_USER;
        return ERROR_SUCCESS;
    }
    return ERROR_FILE_NOT_FOUND;
}

LSTATUS WINAPI VirtualAdapterRegQueryInfoKeyW(HKEY key, LPWSTR name, LPDWORD nameLength, LPDWORD reserved,
    LPDWORD subkeys, LPDWORD longestSubkey, LPDWORD longestClass, LPDWORD values, LPDWORD longestValueName,
    LPDWORD longestValue, LPDWORD descriptorLength, PFILETIME modified) {
    if (!virtualAdapterFixture) return RegQueryInfoKeyW(key, name, nameLength, reserved, subkeys, longestSubkey,
        longestClass, values, longestValueName, longestValue, descriptorLength, modified);
    if (subkeys) *subkeys = 1;
    return ERROR_SUCCESS;
}

LSTATUS WINAPI VirtualAdapterRegCloseKey(HKEY key) {
    return virtualAdapterFixture ? ERROR_SUCCESS : RegCloseKey(key);
}
