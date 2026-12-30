namespace {
constexpr uint32_t physicalInterface = 7, virtualInterface = 25;
constexpr uint32_t originalDns = 0xcb007101, replacementDns = 0xcb007102;

struct VirtualAdapterFixture {
    bool added = false;
    bool nrpt = false;
    uint32_t upstream = originalDns;
    std::wstring suffix;
    sockaddr_in dns{}, gateway{};
    IP_ADAPTER_DNS_SERVER_ADDRESS dnsEntry{};
    IP_ADAPTER_GATEWAY_ADDRESS_LH gatewayEntry{};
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
    if (fixture.added) {
        adapters[0].Next = &adapters[1];
        adapters[1] = {};
        adapters[1].Length = sizeof(*adapters);
        adapters[1].IfIndex = virtualInterface;
        adapters[1].OperStatus = IfOperStatusUp;
        adapters[1].IfType = IF_TYPE_TUNNEL;
        adapters[1].Luid.Value = 55;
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
