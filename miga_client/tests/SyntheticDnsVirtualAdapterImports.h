#pragma once

#include "../include/TunnelRouteCache.h"

ULONG WINAPI VirtualAdapterGetAdaptersAddresses(ULONG, ULONG, PVOID, PIP_ADAPTER_ADDRESSES, PULONG);
NETIO_STATUS WINAPI VirtualAdapterGetIfEntry2(PMIB_IF_ROW2);
BOOL WINAPI VirtualAdapterGetComputerNameExW(COMPUTER_NAME_FORMAT, LPWSTR, LPDWORD);
LSTATUS WINAPI VirtualAdapterRegOpenKeyExW(HKEY, LPCWSTR, DWORD, REGSAM, PHKEY);
LSTATUS WINAPI VirtualAdapterRegQueryInfoKeyW(HKEY, LPWSTR, LPDWORD, LPDWORD, LPDWORD, LPDWORD, LPDWORD,
    LPDWORD, LPDWORD, LPDWORD, LPDWORD, PFILETIME);
LSTATUS WINAPI VirtualAdapterRegCloseKey(HKEY);

// Forced-include only when compiling the test executable's route-cache object.
#define GetAdaptersAddresses VirtualAdapterGetAdaptersAddresses
#define GetIfEntry2 VirtualAdapterGetIfEntry2
#define GetComputerNameExW VirtualAdapterGetComputerNameExW
#define RegOpenKeyExW VirtualAdapterRegOpenKeyExW
#define RegQueryInfoKeyW VirtualAdapterRegQueryInfoKeyW
#define RegCloseKey VirtualAdapterRegCloseKey
