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
#include <msiquery.h>
#include <wtsapi32.h>
#include <userenv.h>
#include <cwchar>
#include <string>

#pragma comment(lib, "wtsapi32.lib")
#pragma comment(lib, "userenv.lib")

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
