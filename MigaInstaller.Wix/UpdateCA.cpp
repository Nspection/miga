// Immediate custom actions for the in-app update handshake (Stage 1).
//
// The GUI creates Global\MIGAUpdate-<pid>-<guid>, starts msiexec with
// MIGA_WAIT_EVENT/MIGA_WAIT_PID/MIGA_WAIT_START/MIGA_RELAUNCH=1/MIGA_RELAUNCH_PATH,
// then closes ONLY after UpdateSignal opens and signals that event. UpdateWaitForGui
// waits for the old GUI process (PID + creation time) before InstallValidate, so a
// running old GUI can never be left beside the new files (Stage 0 S1). UpdateRelaunch
// starts the new GUI after InstallFinalize in the interactive session.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <msi.h>
#include <msiquery.h>
#include <bcrypt.h>
#include <wtsapi32.h>
#include <ws2tcpip.h>
#include <userenv.h>
#include <cwchar>
#include <cwctype>
#include <cstdio>
#include <algorithm>
#include <string>
#include <vector>

#pragma comment(lib, "wtsapi32.lib")
#pragma comment(lib, "ws2_32.lib")
#pragma comment(lib, "userenv.lib")
#pragma comment(lib, "bcrypt.lib")

namespace {
constexpr DWORD WaitTimeoutMs = 120000;
constexpr wchar_t EventPrefix[] = L"Global\\MIGAUpdate-";
constexpr wchar_t ExecutableName[] = L"MIGA.exe";

std::wstring PropertyValue(MSIHANDLE install, const wchar_t* name) {
    DWORD length = 0;
    if (MsiGetPropertyW(install, name, L"", &length) != ERROR_MORE_DATA) return std::wstring();
    std::wstring value(length + 1, L'\0');
    DWORD capacity = length + 1;
    const UINT result = MsiGetPropertyW(install, name, value.data(), &capacity);
    if (result != ERROR_SUCCESS) return std::wstring();
    value.resize(capacity);
    return value;
}

void LogFile(const std::wstring& line) {
    wchar_t programData[MAX_PATH]{};
    const DWORD length = GetEnvironmentVariableW(L"ProgramData", programData, MAX_PATH);
    if (length == 0 || length >= MAX_PATH) return;
    std::wstring directory = std::wstring(programData) + L"\\MIGA\\updates";
    CreateDirectoryW((std::wstring(programData) + L"\\MIGA").c_str(), nullptr);
    CreateDirectoryW(directory.c_str(), nullptr);
    const std::wstring path = directory + L"\\ca.log";
    HANDLE file = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                              OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return;
    SYSTEMTIME time{};
    GetLocalTime(&time);
    wchar_t stamp[64]{};
    _snwprintf_s(stamp, _countof(stamp), _TRUNCATE, L"%04u-%02u-%02u %02u:%02u:%02u ",
                 time.wYear, time.wMonth, time.wDay, time.wHour, time.wMinute, time.wSecond);
    std::wstring text = std::wstring(stamp) + line + L"\r\n";
    DWORD written = 0;
    WriteFile(file, text.c_str(), static_cast<DWORD>(text.size() * sizeof(wchar_t)), &written, nullptr);
    CloseHandle(file);
}

UINT Log(MSIHANDLE install, const std::wstring& message) {
    LogFile(message);
    if (const auto record = MsiCreateRecord(1)) {
        MsiRecordSetStringW(record, 0, message.c_str());
        MsiProcessMessage(install, INSTALLMESSAGE_INFO, record);
        MsiCloseHandle(record);
    }
    return ERROR_SUCCESS;
}

UINT Fail(MSIHANDLE install, const wchar_t* operation, DWORD error) {
    wchar_t line[512]{};
    _snwprintf_s(line, _countof(line), _TRUNCATE, L"UpdateCA: %s failed (error %lu)", operation, error);
    LogFile(line);
    if (const auto record = MsiCreateRecord(2)) {
        MsiRecordSetStringW(record, 0, L"UpdateCA: [1] failed (error [2]).");
        MsiRecordSetStringW(record, 1, operation);
        MsiRecordSetInteger(record, 2, static_cast<int>(error));
        MsiProcessMessage(install, INSTALLMESSAGE_ERROR, record);
        MsiCloseHandle(record);
    }
    return ERROR_INSTALL_FAILURE;
}

bool EqualsIgnoreCase(const std::wstring& left, const std::wstring& right) {
    return _wcsicmp(left.c_str(), right.c_str()) == 0;
}

std::wstring TrimTrailingSlash(std::wstring value) {
    while (value.size() > 1 && (value.back() == L'\\' || value.back() == L'/')) value.pop_back();
    return value;
}

std::wstring DirectoryOf(const std::wstring& path) {
    const auto position = path.find_last_of(L"\\/");
    return position == std::wstring::npos ? std::wstring() : path.substr(0, position);
}

std::wstring FileNameOf(const std::wstring& path) {
    const auto position = path.find_last_of(L"\\/");
    return position == std::wstring::npos ? path : path.substr(position + 1);
}

// The relaunch path must be MIGA.exe inside INSTALLFOLDER: the installer never
// launches an arbitrary path supplied on the command line.
bool RelaunchPathAllowed(MSIHANDLE install, const std::wstring& path) {
    if (!EqualsIgnoreCase(FileNameOf(path), ExecutableName)) return false;
    const std::wstring installFolder = TrimTrailingSlash(PropertyValue(install, L"INSTALLFOLDER"));
    if (installFolder.empty()) return false;
    return EqualsIgnoreCase(TrimTrailingSlash(DirectoryOf(path)), installFolder);
}

UINT LaunchInInteractiveSession(MSIHANDLE install, const std::wstring& path) {
    DWORD currentSession = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &currentSession);
    const DWORD activeSession = WTSGetActiveConsoleSessionId();
    wchar_t line[512]{};
    _snwprintf_s(line, _countof(line), _TRUNCATE, L"UpdateRelaunch: current session %lu, active console %lu",
                 currentSession, activeSession);
    LogFile(line);

    std::wstring command = L"\"" + path + L"\"";
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION information{};
    BOOL created = FALSE;
    if (currentSession != activeSession && activeSession != 0xFFFFFFFF) {
        HANDLE token = nullptr;
        if (WTSQueryUserToken(activeSession, &token)) {
            void* environment = nullptr;
            CreateEnvironmentBlock(&environment, token, FALSE);
            startup.lpDesktop = const_cast<wchar_t*>(L"winsta0\\default");
            created = CreateProcessAsUserW(token, path.c_str(), command.data(), nullptr, nullptr, FALSE,
                                           CREATE_UNICODE_ENVIRONMENT, environment, nullptr, &startup, &information);
            if (!created) {
                wchar_t error[256]{};
                _snwprintf_s(error, _countof(error), _TRUNCATE,
                             L"UpdateRelaunch: CreateProcessAsUser failed (error %lu)", GetLastError());
                LogFile(error);
            }
            if (environment) DestroyEnvironmentBlock(environment);
            CloseHandle(token);
        } else {
            wchar_t error[256]{};
            _snwprintf_s(error, _countof(error), _TRUNCATE,
                         L"UpdateRelaunch: WTSQueryUserToken failed (error %lu)", GetLastError());
            LogFile(error);
        }
    }
    if (!created) {
        startup.lpDesktop = nullptr;
        created = CreateProcessW(path.c_str(), command.data(), nullptr, nullptr, FALSE, 0, nullptr,
                                 DirectoryOf(path).c_str(), &startup, &information);
    }
    if (!created) return Fail(install, L"relaunch MIGA", GetLastError());
    _snwprintf_s(line, _countof(line), _TRUNCATE, L"UpdateRelaunch: started MIGA pid %lu", information.dwProcessId);
    Log(install, line);
    CloseHandle(information.hThread);
    CloseHandle(information.hProcess);
    return ERROR_SUCCESS;
}
}

bool Sha256File(const std::wstring& path, std::wstring& hex) {
    hex.clear();
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    std::vector<BYTE> object;
    std::vector<BYTE> digest(32);
    HANDLE file = INVALID_HANDLE_VALUE;
    bool ok = false;
    if (!BCRYPT_SUCCESS(BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0)))
        return false;
    DWORD objectSize = 0;
    DWORD result = 0;
    if (!BCRYPT_SUCCESS(BCryptGetProperty(algorithm, BCRYPT_OBJECT_LENGTH,
                                          reinterpret_cast<PUCHAR>(&objectSize), sizeof(objectSize), &result, 0)))
        goto cleanup;
    object.resize(objectSize);
    if (!BCRYPT_SUCCESS(BCryptCreateHash(algorithm, &hash, object.data(), objectSize, nullptr, 0, 0)))
        goto cleanup;
    file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                       nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        goto cleanup;
    {
        std::vector<BYTE> buffer(64 * 1024);
        DWORD read = 0;
        while (ReadFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &read, nullptr)) {
            if (read == 0) break;
            if (!BCRYPT_SUCCESS(BCryptHashData(hash, buffer.data(), read, 0)))
                goto cleanup;
        }
        if (GetLastError() != ERROR_SUCCESS)
            goto cleanup;
    }
    if (!BCRYPT_SUCCESS(BCryptFinishHash(hash, digest.data(), static_cast<ULONG>(digest.size()), 0)))
        goto cleanup;
    {
        const wchar_t digits[] = L"0123456789abcdef";
        hex.resize(digest.size() * 2);
        for (size_t index = 0; index < digest.size(); ++index) {
            hex[index * 2] = digits[digest[index] >> 4];
            hex[index * 2 + 1] = digits[digest[index] & 0x0F];
        }
    }
    ok = true;
cleanup:
    if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    if (hash != nullptr) BCryptDestroyHash(hash);
    if (algorithm != nullptr) BCryptCloseAlgorithmProvider(algorithm, 0);
    return ok;
}

std::wstring Lower(std::wstring value) {
    std::transform(value.begin(), value.end(), value.begin(),
                   [](wchar_t c) { return static_cast<wchar_t>(std::towlower(c)); });
    return value;
}

bool PendingRenameContains(const std::wstring& value, const std::wstring& text) {
    return value.find(text) != std::wstring::npos;
}

extern "C" __declspec(dllexport) UINT WINAPI WritePendingFileRename(MSIHANDLE install) {
    const std::wstring data = PropertyValue(install, L"CustomActionData");
    const auto field = [&data](const wchar_t* name) -> std::wstring {
        const std::wstring prefix = std::wstring(name) + L"=";
        const auto start = data.find(prefix);
        if (start == std::wstring::npos) return std::wstring();
        const auto valueStart = start + prefix.size();
        const auto end = data.find(L';', valueStart);
        return data.substr(valueStart, end == std::wstring::npos ? std::wstring::npos : end - valueStart);
    };
    const std::wstring installFolder = TrimTrailingSlash(field(L"INSTALLFOLDER"));
    const std::wstring expected = Lower(field(L"MIGA_SERVICE_SHA256"));
    if (installFolder.empty() || expected.size() != 64) {
        Log(install, L"UpdateCA: pending rename skipped (not an app-driven service update)");
        return ERROR_SUCCESS;
    }
    const std::wstring target = installFolder + L"\\miga_client.exe";
    std::wstring targetHash;
    if (!Sha256File(target, targetHash)) {
        Log(install, L"UpdateCA: pending rename skipped (service executable is missing)");
        return ERROR_SUCCESS;
    }
    if (Lower(targetHash) == expected) {
        Log(install, L"UpdateCA: pending rename skipped (service already has the target hash)");
        return ERROR_SUCCESS;
    }

    WIN32_FIND_DATAW found{};
    const std::wstring pattern = installFolder + L"\\TBM*.tmp";
    HANDLE search = FindFirstFileW(pattern.c_str(), &found);
    std::wstring pending;
    if (search != INVALID_HANDLE_VALUE) {
        do {
            if ((found.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) continue;
            const std::wstring candidate = installFolder + L"\\" + found.cFileName;
            std::wstring candidateHash;
            if (Sha256File(candidate, candidateHash) && Lower(candidateHash) == expected) {
                pending = candidate;
                break;
            }
        } while (FindNextFileW(search, &found));
        FindClose(search);
    }
    if (pending.empty()) {
        Log(install, L"UpdateCA: pending rename skipped (no TBM image matches the manifest service hash)");
        return ERROR_SUCCESS;
    }

    const std::wstring source = L"\\??\\" + pending;
    const std::wstring destination = L"\\??\\" + target;
    const std::wstring keyPath = L"SYSTEM\\CurrentControlSet\\Control\\Session Manager";
    HKEY key = nullptr;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, keyPath.c_str(), 0, KEY_READ | KEY_WRITE, &key) != ERROR_SUCCESS) {
        LogFile(L"UpdateCA: cannot open Session Manager for pending rename");
        return ERROR_INSTALL_FAILURE;
    }
    DWORD type = 0;
    DWORD bytes = 0;
    std::vector<wchar_t> existing;
    LONG query = RegQueryValueExW(key, L"PendingFileRenameOperations", nullptr, &type,
                                  nullptr, &bytes);
    if (query == ERROR_SUCCESS && type == REG_MULTI_SZ && bytes > 0) {
        existing.resize(bytes / sizeof(wchar_t) + 1);
        query = RegQueryValueExW(key, L"PendingFileRenameOperations", nullptr, &type,
                                 reinterpret_cast<LPBYTE>(existing.data()), &bytes);
        if (query != ERROR_SUCCESS) existing.clear();
    }
    const std::wstring existingText(existing.begin(), existing.end());
    const bool already = PendingRenameContains(existingText, source) && PendingRenameContains(existingText, destination);
    if (already) {
        Log(install, L"UpdateCA: existing pending rename found; verifying TBM hash");
    }

    std::vector<std::wstring> entries;
    if (already) {
        existing.clear();
    }
    for (size_t offset = 0; offset < existing.size();) {
        const std::wstring item(existing.data() + offset);
        if (item.empty()) break;
        entries.push_back(item);
        offset += item.size() + 1;
    }
    entries.push_back(destination);
    entries.push_back(std::wstring());
    entries.push_back(source);
    entries.push_back(destination);
    std::vector<wchar_t> multi;
    for (const auto& entry : entries) {
        multi.insert(multi.end(), entry.begin(), entry.end());
        multi.push_back(L'\0');
    }
    multi.push_back(L'\0');
    const DWORD writeBytes = static_cast<DWORD>(multi.size() * sizeof(wchar_t));
    const LONG write = RegSetValueExW(key, L"PendingFileRenameOperations", 0, REG_MULTI_SZ,
                                      reinterpret_cast<const BYTE*>(multi.data()), writeBytes);
    RegCloseKey(key);
    if (write != ERROR_SUCCESS) {
        LogFile(L"UpdateCA: cannot write PendingFileRenameOperations");
        return ERROR_INSTALL_FAILURE;
    }
    Log(install, L"UpdateCA: wrote PendingFileRenameOperations TBM -> miga_client.exe");
    MsiSetPropertyW(install, L"MsiSystemRebootPending", L"1");
    return ERROR_SUCCESS;
}

extern "C" __declspec(dllexport) UINT WINAPI UpdateSignal(MSIHANDLE install) {
    std::wstring eventName = PropertyValue(install, L"MIGA_WAIT_EVENT");
    if (eventName.empty()) eventName = PropertyValue(install, L"MIGA_UPDATE_EVENT"); // Stage 0 name
    if (eventName.empty()) return ERROR_SUCCESS;
    if (eventName.compare(0, std::wcslen(EventPrefix), EventPrefix) != 0)
        return Fail(install, L"validate MIGA_WAIT_EVENT", ERROR_INVALID_DATA);
    HANDLE event = OpenEventW(EVENT_MODIFY_STATE, FALSE, eventName.c_str());
    if (!event) return Fail(install, L"open update event", GetLastError());
    const BOOL signaled = SetEvent(event);
    const DWORD error = signaled ? ERROR_SUCCESS : GetLastError();
    CloseHandle(event);
    if (!signaled) return Fail(install, L"signal update event", error);
    Log(install, L"UpdateCA: GUI handshake signaled");
    return ERROR_SUCCESS;
}

extern "C" __declspec(dllexport) UINT WINAPI UpdateWaitForGui(MSIHANDLE install) {
    const std::wstring pidText = PropertyValue(install, L"MIGA_WAIT_PID");
    if (pidText.empty()) return ERROR_SUCCESS;
    wchar_t* end = nullptr;
    const unsigned long parsed = wcstoul(pidText.c_str(), &end, 10);
    if (end == pidText.c_str() || parsed < 5 || parsed > 0xFFFFFFF0UL)
        return Fail(install, L"validate MIGA_WAIT_PID", ERROR_INVALID_DATA);
    const DWORD pid = static_cast<DWORD>(parsed);
    const std::wstring startText = PropertyValue(install, L"MIGA_WAIT_START");
    const ULONGLONG expectedStart = startText.empty() ? 0 : _wcstoui64(startText.c_str(), nullptr, 10);

    HANDLE process = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!process) {
        const DWORD error = GetLastError();
        if (error == ERROR_INVALID_PARAMETER) {
            Log(install, L"UpdateCA: GUI already exited before wait");
            return ERROR_SUCCESS;
        }
        return Fail(install, L"open GUI process", error);
    }
    if (expectedStart != 0) {
        FILETIME creation{}, exitTime{}, kernel{}, user{};
        if (!GetProcessTimes(process, &creation, &exitTime, &kernel, &user)) {
            const DWORD error = GetLastError();
            CloseHandle(process);
            return Fail(install, L"read GUI process times", error);
        }
        ULARGE_INTEGER actual{};
        actual.LowPart = creation.dwLowDateTime;
        actual.HighPart = creation.dwHighDateTime;
        // StartTime is rounded by the caller; allow 2 s while still rejecting PID reuse.
        constexpr ULONGLONG tolerance = 20000000ULL;
        const bool matches = actual.QuadPart > expectedStart ? actual.QuadPart - expectedStart <= tolerance
                                                             : expectedStart - actual.QuadPart <= tolerance;
        if (!matches) {
            CloseHandle(process);
            return Fail(install, L"verify GUI process start time", ERROR_INVALID_DATA);
        }
    }
    Log(install, L"UpdateCA: waiting for the old GUI to exit");
    const DWORD wait = WaitForSingleObject(process, WaitTimeoutMs);
    CloseHandle(process);
    if (wait == WAIT_OBJECT_0) {
        Log(install, L"UpdateCA: old GUI exited; continuing installation");
        return ERROR_SUCCESS;
    }
    if (wait == WAIT_TIMEOUT) return Fail(install, L"wait for GUI exit", ERROR_TIMEOUT);
    return Fail(install, L"wait for GUI exit", GetLastError());
}

extern "C" __declspec(dllexport) UINT WINAPI UpdateRelaunch(MSIHANDLE install) {
    const std::wstring enabled = PropertyValue(install, L"MIGA_RELAUNCH");
    if (enabled != L"1") {
        LogFile(L"UpdateRelaunch: skipped");
        return ERROR_SUCCESS;
    }
    std::wstring path = PropertyValue(install, L"MIGA_RELAUNCH_PATH");
    if (path.empty()) {
        const std::wstring installFolder = TrimTrailingSlash(PropertyValue(install, L"INSTALLFOLDER"));
        if (installFolder.empty()) return Fail(install, L"read MIGA_RELAUNCH_PATH", ERROR_INVALID_DATA);
        path = installFolder + L"\\" + ExecutableName;
    }
    if (!RelaunchPathAllowed(install, path))
        return Fail(install, L"validate MIGA_RELAUNCH_PATH", ERROR_INVALID_DATA);
    if (GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES)
        return Fail(install, L"find relaunch executable", ERROR_FILE_NOT_FOUND);
    return LaunchInInteractiveSession(install, path);
}

// ---------------------------------------------------------------------------------------
// MIGA-1 (D5): ValidateUpdateSource.
//
// The trusted packaging system injects the site origin into the Property table of a
// FIRST-INSTALL package (MIGA_UPDATE_SOURCE). This immediate action validates it before
// InstallValidate: a non-empty but malformed value must abort the installation (fail-closed)
// instead of writing an unusable seed. An empty/absent value is the ordinary official MSI.
//
// Accepted origin (identical to the client rules): https://<dns-name|public-ip>[:443], no
// path, query, fragment, userinfo, whitespace or control characters; the host is a lower-case
// normalizable DNS name (or public IP) and is not loopback/private/link-local.
// ---------------------------------------------------------------------------------------
namespace {
bool IsAsciiHostCharacter(wchar_t character) {
    return (character >= L'a' && character <= L'z') || (character >= L'A' && character <= L'Z') ||
           (character >= L'0' && character <= L'9') || character == L'-' || character == L'.';
}

bool IsPrivateIpv4(const std::wstring& host) {
    unsigned a = 0, b = 0, c = 0, d = 0;
    if (swscanf_s(host.c_str(), L"%u.%u.%u.%u", &a, &b, &c, &d) != 4) return false;
    if (a > 255 || b > 255 || c > 255 || d > 255) return true;  // malformed: reject
    if (a == 0 || a == 10 || a == 127) return true;
    if (a == 172 && b >= 16 && b <= 31) return true;
    if (a == 192 && b == 168) return true;
    if (a == 169 && b == 254) return true;
    if (a >= 224) return true;
    return false;
}

bool IsValidLabel(const std::wstring& label) {
    if (label.empty() || label.size() > 63) return false;
    if (label.front() == L'-' || label.back() == L'-') return false;
    for (const wchar_t character : label) {
        const bool alpha = (character >= L'a' && character <= L'z') ||
                           (character >= L'A' && character <= L'Z');
        const bool digit = character >= L'0' && character <= L'9';
        if (!alpha && !digit && character != L'-') return false;
    }
    return true;
}

bool IsPublicIpv6(const std::wstring& host) {
    // The client (System.Uri + IPAddress.TryParse) accepts a public bracketed IPv6 literal and
    // rejects loopback/link-local/site-local/multicast. Match that contract exactly.
    if (host.size() < 3 || host.front() != L'[' || host.back() != L']') return false;
    const std::wstring inner = host.substr(1, host.size() - 2);
    IN6_ADDR address{};
    if (InetPtonW(AF_INET6, inner.c_str(), &address) != 1) return false;
    const bool loopback = IN6_IS_ADDR_LOOPBACK(&address);
    const bool linkLocal = IN6_IS_ADDR_LINKLOCAL(&address);
    const bool siteLocal = IN6_IS_ADDR_SITELOCAL(&address);
    const bool multicast = IN6_IS_ADDR_MULTICAST(&address);
    const bool unspecified = IN6_IS_ADDR_UNSPECIFIED(&address);
    return !(loopback || linkLocal || siteLocal || multicast || unspecified);
}

// Same rules as the client's UpdateOrigin.TryNormalize: https only, port 443, no path,
// query, fragment or userinfo, public host; case-insensitive and one trailing dot are
// normalized (the client lowercases/trims), so they are accepted here as well.
bool ValidUpdateSourceOrigin(const std::wstring& value, std::wstring& reason) {
    if (value.size() > 320) {
        reason = L"the value is longer than 320 characters";
        return false;
    }
    const std::wstring prefix = L"https://";
    if (value.size() <= prefix.size() || _wcsnicmp(value.c_str(), prefix.c_str(), prefix.size()) != 0) {
        reason = L"the value must start with https://";
        return false;
    }
    std::wstring rest = value.substr(prefix.size());
    // A single trailing slash is tolerated; any other path is not.
    if (!rest.empty() && rest.back() == L'/') rest.pop_back();
    if (rest.empty()) {
        reason = L"the host is empty";
        return false;
    }
    for (const wchar_t character : rest) {
        if (character <= 0x20 || character == 0x7f || character == L'/' || character == L'\\' ||
            character == L'?' || character == L'#' || character == L'@') {
            reason = L"the value contains a path, query, fragment or forbidden character";
            return false;
        }
    }
    // Optional :443 suffix; any other port is rejected here (clients require 443).
    std::wstring host = rest;
    const auto colon = rest.find(L':');
    if (colon != std::wstring::npos && rest.front() != L'[') {
        if (rest.compare(colon + 1, std::wstring::npos, L"443") != 0 || colon == 0) {
            reason = L"only the default HTTPS port 443 is allowed";
            return false;
        }
        host = rest.substr(0, colon);
    }
    // IPv6 literal: validated by the same public-address rule as the client and returned
    // before the DNS-name checks (which do not allow ':').
    if (!host.empty() && host.front() == L'[') {
        if (!IsPublicIpv6(host)) {
            reason = L"the IPv6 address must be a public site address";
            return false;
        }
        return true;
    }
    if (host.size() > 253) {
        reason = L"the host is longer than 253 characters";
        return false;
    }
    for (const wchar_t character : host) {
        if (!IsAsciiHostCharacter(character)) {
            reason = L"the host contains a non-ASCII or invalid character";
            return false;
        }
    }
    // The client normalizes one trailing dot and the case; accept those forms and verify the
    // normalized host (so "VPS.Example.COM." and "vps.example.com" behave identically).
    if (!host.empty() && host.back() == L'.') host.pop_back();
    std::wstring lowered = host;
    std::transform(lowered.begin(), lowered.end(), lowered.begin(),
                   [](wchar_t character) { return static_cast<wchar_t>(towlower(character)); });
    if (lowered.empty()) {
        reason = L"the host is empty";
        return false;
    }
    if (lowered == L"localhost" || lowered == L"localhost.localdomain" ||
        (lowered.size() >= 6 && lowered.compare(lowered.size() - 6, 6, L".local") == 0) ||
        (lowered.size() >= 10 && lowered.compare(lowered.size() - 10, 10, L".localhost") == 0)) {
        reason = L"the host must be a public site, not a local name";
        return false;
    }
    if (IsPrivateIpv4(lowered)) {
        reason = L"the host must be a public site address";
        return false;
    }
    const auto labels = [](const std::wstring& name) {
        std::vector<std::wstring> parts;
        std::wstring current;
        for (const wchar_t character : name) {
            if (character == L'.') {
                parts.push_back(current);
                current.clear();
            } else {
                current.push_back(character);
            }
        }
        parts.push_back(current);
        return parts;
    }(lowered);
    if (labels.size() < 2) {
        reason = L"the host must be a fully qualified name or a public IP address";
        return false;
    }
    for (const auto& label : labels) {
        if (!IsValidLabel(label)) {
            reason = L"the host contains an invalid label (empty, too long or starting/ending with '-')";
            return false;
        }
    }
    return true;
}
}  // namespace

// Test seam: validates a raw origin value with the exact rules used by the MSI action.
// Returns 1 when accepted, 0 when rejected; `reason` receives a short ASCII explanation.
extern "C" __declspec(dllexport) int WINAPI ValidateUpdateSourceValue(const wchar_t* value, wchar_t* reason,
                                                                     unsigned long capacity) {
    if (value == nullptr) return 0;
    std::wstring why;
    const bool accepted = ValidUpdateSourceOrigin(std::wstring(value), why);
    if (reason != nullptr && capacity > 0) {
        const std::wstring message = accepted ? std::wstring(L"ok") : why;
        const unsigned long copied = static_cast<unsigned long>(std::min<size_t>(message.size(), capacity - 1));
        std::wmemcpy(reason, message.c_str(), copied);
        reason[copied] = L'\0';
    }
    return accepted ? 1 : 0;
}
extern "C" __declspec(dllexport) UINT WINAPI ValidateUpdateSource(MSIHANDLE install) {
    const std::wstring value = PropertyValue(install, L"MIGA_UPDATE_SOURCE");
    if (value.empty()) {
        Log(install, L"ValidateUpdateSource: no site origin in this package (official source)");
        return ERROR_SUCCESS;
    }
    std::wstring reason;
    if (!ValidUpdateSourceOrigin(value, reason)) {
        const std::wstring text =
            L"Недопустимый адрес источника обновлений MIGA: укажите https://<сайт> без пути, параметров и пароля. "
            L"Установка остановлена.";
        const std::wstring detail = L"ValidateUpdateSource: rejected MIGA_UPDATE_SOURCE (" + reason + L")";
        Log(install, detail);
        if (const auto record = MsiCreateRecord(2)) {
            MsiRecordSetStringW(record, 0, text.c_str());
            MsiRecordSetStringW(record, 1, value.c_str());
            MsiProcessMessage(install, INSTALLMESSAGE_ERROR, record);
            MsiCloseHandle(record);
        }
        return ERROR_INSTALL_FAILURE;
    }
    Log(install, L"ValidateUpdateSource: accepted the site origin from the package");
    return ERROR_SUCCESS;
}

