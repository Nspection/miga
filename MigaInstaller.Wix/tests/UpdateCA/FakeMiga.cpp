// Stand-in for MIGA.exe in the per-user custom-action test package.
// The CA relaunches it after InstallFinalize; it records the session and PID so
// the test can prove the GUI came back in the interactive session.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cwchar>
#include <string>

int wmain() {
    wchar_t appData[MAX_PATH]{};
    if (GetEnvironmentVariableW(L"LOCALAPPDATA", appData, MAX_PATH) == 0) return 2;
    const std::wstring directory = std::wstring(appData) + L"\\MIGA-UpdateCA-Test";
    CreateDirectoryW(directory.c_str(), nullptr);
    const std::wstring path = directory + L"\\relaunched.json";

    DWORD session = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &session);
    wchar_t module[MAX_PATH]{};
    GetModuleFileNameW(nullptr, module, MAX_PATH);
    SYSTEMTIME time{};
    GetLocalTime(&time);

    wchar_t json[1024]{};
    _snwprintf_s(json, _countof(json), _TRUNCATE,
                 L"{\"pid\":%lu,\"session\":%lu,\"module\":\"%ls\",\"at\":\"%04u-%02u-%02uT%02u:%02u:%02u\"}\r\n",
                 GetCurrentProcessId(), session, module,
                 time.wYear, time.wMonth, time.wDay, time.wHour, time.wMinute, time.wSecond);
    HANDLE file = CreateFileW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS,
                              FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return 3;
    DWORD written = 0;
    WriteFile(file, json, static_cast<DWORD>(wcslen(json) * sizeof(wchar_t)), &written, nullptr);
    CloseHandle(file);
    return 0;
}
