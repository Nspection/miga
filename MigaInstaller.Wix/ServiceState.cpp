#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <winsvc.h>
#include <msiquery.h>
#include <cwchar>
#include <initializer_list>
#include <vector>

namespace {
constexpr wchar_t ServiceName[] = L"MigaClient";
constexpr ULONGLONG TransitionTimeout = 30'000;

struct ServiceHandle {
    SC_HANDLE value;
    ~ServiceHandle() { if (value) CloseServiceHandle(value); }
};

UINT Fail(MSIHANDLE install, const wchar_t* operation, DWORD error) {
    if (const auto record = MsiCreateRecord(2)) {
        MsiRecordSetStringW(record, 0, L"MigaClient service state: [1] failed (Win32 error [2]).");
        MsiRecordSetStringW(record, 1, operation);
        MsiRecordSetInteger(record, 2, static_cast<int>(error));
        MsiProcessMessage(install, INSTALLMESSAGE_INFO, record);
        MsiCloseHandle(record);
    }
    return ERROR_INSTALL_FAILURE;
}

DWORD StableState(SC_HANDLE service, DWORD& state) {
    const auto deadline = GetTickCount64() + TransitionTimeout;
    SERVICE_STATUS status{};
    for (;;) {
        if (!QueryServiceStatus(service, &status)) return GetLastError();
        state = status.dwCurrentState;
        if (state == SERVICE_RUNNING || state == SERVICE_STOPPED) return ERROR_SUCCESS;
        if (state != SERVICE_START_PENDING && state != SERVICE_STOP_PENDING) return ERROR_INVALID_STATE;
        if (GetTickCount64() >= deadline) return ERROR_SERVICE_REQUEST_TIMEOUT;
        Sleep(100);
    }
}

DWORD ReadStartMode(SC_HANDLE service, DWORD& mode) {
    DWORD bytes = 0;
    if (QueryServiceConfigW(service, nullptr, 0, &bytes)) return ERROR_INVALID_DATA;
    const auto error = GetLastError();
    if (error != ERROR_INSUFFICIENT_BUFFER) return error;
    std::vector<BYTE> buffer(bytes);
    auto config = reinterpret_cast<QUERY_SERVICE_CONFIGW*>(buffer.data());
    if (!QueryServiceConfigW(service, config, bytes, &bytes)) return GetLastError();
    mode = config->dwStartType;
    return ERROR_SUCCESS;
}

UINT SetRunning(MSIHANDLE install, bool running, bool allowAbsent, bool disabled = false) {
    const ServiceHandle manager{OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT)};
    if (!manager.value) return Fail(install, L"open service manager", GetLastError());
    const ServiceHandle service{OpenServiceW(manager.value, ServiceName,
        SERVICE_QUERY_STATUS | (running ? SERVICE_START : SERVICE_STOP) | (disabled ? SERVICE_CHANGE_CONFIG : 0))};
    if (!service.value) {
        const auto error = GetLastError();
        if (allowAbsent && error == ERROR_SERVICE_DOES_NOT_EXIST) return ERROR_SUCCESS;
        return Fail(install, L"open service", error);
    }
    DWORD state = 0;
    if (const auto error = StableState(service.value, state)) return Fail(install, L"query service", error);
    const DWORD expected = running ? SERVICE_RUNNING : SERVICE_STOPPED;
    if (state != expected) {
        if (running) {
            if (!StartServiceW(service.value, 0, nullptr)) {
                const auto error = GetLastError();
                if (error != ERROR_SERVICE_ALREADY_RUNNING) return Fail(install, L"start service", error);
            }
        } else {
            SERVICE_STATUS stopped{};
            if (!ControlService(service.value, SERVICE_CONTROL_STOP, &stopped)) {
                const auto error = GetLastError();
                if (error != ERROR_SERVICE_NOT_ACTIVE) return Fail(install, L"stop service", error);
            }
        }
        if (const auto error = StableState(service.value, state)) return Fail(install, L"wait for service", error);
        if (state != expected) return Fail(install, L"verify service", ERROR_INVALID_STATE);
    }
    if (disabled && !ChangeServiceConfigW(service.value, SERVICE_NO_CHANGE, SERVICE_DISABLED, SERVICE_NO_CHANGE,
        nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr))
        return Fail(install, L"restore disabled startup", GetLastError());
    return ERROR_SUCCESS;
}
}

extern "C" __declspec(dllexport) UINT WINAPI CaptureServiceState(MSIHANDLE install) {
    wchar_t disabled[2]{};
    DWORD length = ARRAYSIZE(disabled);
    const auto property = MsiGetPropertyW(install, L"RollbackDisabled", disabled, &length);
    if (property != ERROR_SUCCESS || length != 0)
        return Fail(install, L"require rollback for upgrade", property ? property : ERROR_INSTALL_REJECTED);

    const ServiceHandle manager{OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT)};
    if (!manager.value) return Fail(install, L"open service manager", GetLastError());
    // Immediate MSI actions may run with a filtered user token after UAC.
    auto handle = OpenServiceW(manager.value, ServiceName, SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG);
    const bool restricted = !handle && GetLastError() == ERROR_ACCESS_DENIED;
    if (restricted) handle = OpenServiceW(manager.value, ServiceName, SERVICE_QUERY_STATUS);
    const ServiceHandle service{handle};
    if (!service.value) {
        const auto error = GetLastError();
        if (error == ERROR_SERVICE_DOES_NOT_EXIST) return ERROR_SUCCESS;
        return Fail(install, L"open previous service", error);
    }
    DWORD state = 0;
    if (const auto error = StableState(service.value, state)) return Fail(install, L"capture service state", error);
    DWORD startMode = 0;
    if (restricted) {
        DWORD size = sizeof(startMode);
        const auto error = RegGetValueW(HKEY_LOCAL_MACHINE, L"SYSTEM\\CurrentControlSet\\Services\\MigaClient",
                                        L"Start", RRF_RT_REG_DWORD, nullptr, &startMode, &size);
        if (error != ERROR_SUCCESS)
            return Fail(install, L"read startup mode from registry", static_cast<DWORD>(error));
        if (size != sizeof(startMode) || startMode < SERVICE_AUTO_START || startMode > SERVICE_DISABLED)
            return Fail(install, L"validate startup mode from registry", ERROR_INVALID_DATA);
    } else if (const auto error = ReadStartMode(service.value, startMode)) {
        return Fail(install, L"capture startup mode", error);
    }
    if (startMode == SERVICE_DISABLED) {
        if (const auto error = MsiSetPropertyW(install, L"MigaPriorServiceDisabled", L"1"))
            return Fail(install, L"save disabled startup", error);
        if (const auto error = MsiSetPropertyW(install, L"MigaPriorServiceState", L"stopped"))
            return Fail(install, L"save service state", error);
        for (const auto name : {L"RestoreOldMigaService", L"RestoreNewMigaService"}) {
            if (const auto error = MsiSetPropertyW(install, name, L"disabled"))
                return Fail(install, L"save disabled startup", error);
        }
        return ERROR_SUCCESS;
    }
    const auto value = state == SERVICE_RUNNING ? L"running" : L"stopped";
    for (const auto name : {L"MigaPriorServiceState", L"RestoreOldMigaService"}) {
        if (const auto error = MsiSetPropertyW(install, name, value))
            return Fail(install, L"save service state", error);
    }
    return MsiSetPropertyW(install, L"RestoreNewMigaService", L"running");
}

extern "C" __declspec(dllexport) UINT WINAPI RestoreServiceState(MSIHANDLE install) {
    wchar_t value[9]{};
    DWORD length = ARRAYSIZE(value);
    if (const auto error = MsiGetPropertyW(install, L"CustomActionData", value, &length))
        return Fail(install, L"read service state", error);
    if (std::wcscmp(value, L"running") == 0) return SetRunning(install, true, false);
    if (std::wcscmp(value, L"stopped") == 0) return SetRunning(install, false, false);
    if (std::wcscmp(value, L"disabled") == 0) return SetRunning(install, false, false, true);
    return Fail(install, L"validate service state", ERROR_INVALID_DATA);
}

extern "C" __declspec(dllexport) UINT WINAPI StopReplacementService(MSIHANDLE install) {
    return SetRunning(install, false, true);
}
