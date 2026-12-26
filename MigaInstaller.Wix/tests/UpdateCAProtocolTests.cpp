#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <msiquery.h>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <string>

namespace {
const HANDLE Process = reinterpret_cast<HANDLE>(1);
const HANDLE Handshake = reinterpret_cast<HANDLE>(2);
const HANDLE Approval = reinterpret_cast<HANDLE>(3);
std::map<std::wstring, std::wstring> properties;
bool processOpened, approvalOpened, handshakeSignaled, processMissing, stalePid, approvedAfterHandshake, preapproved;
DWORD processWait;

void Require(bool condition, const char* message) {
    if (condition) return;
    std::fprintf(stderr, "%s\n", message);
    std::exit(1);
}

UINT FakeProperty(MSIHANDLE, LPCWSTR name, LPWSTR value, LPDWORD size) {
    const auto& text = properties[name];
    if (text.size() >= *size && !text.empty()) {
        *size = static_cast<DWORD>(text.size());
        return ERROR_MORE_DATA;
    }
    if (*size != 0) {
        text.copy(value, text.size());
        value[text.size()] = L'\0';
    }
    *size = static_cast<DWORD>(text.size());
    return ERROR_SUCCESS;
}

DWORD NoLogDirectory(LPCWSTR, LPWSTR, DWORD) { return 0; }
MSIHANDLE NoLogRecord(UINT) { return 0; }

HANDLE FakeOpenProcess(DWORD access, BOOL, DWORD id) {
    Require(id == 123 && (access & SYNCHRONIZE) != 0, "unexpected process identity or access");
    if (processMissing) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return nullptr;
    }
    processOpened = true;
    return Process;
}

BOOL FakeProcessTimes(HANDLE process, LPFILETIME created, LPFILETIME, LPFILETIME, LPFILETIME) {
    Require(process == Process, "times must come from the pinned process handle");
    created->dwHighDateTime = 0;
    created->dwLowDateTime = stalePid ? 90000000 : 40000000;
    return TRUE;
}

HANDLE FakeOpenEvent(DWORD access, BOOL, LPCWSTR name) {
    if (std::wstring(name) == L"Global\\MIGAUpdate-test-approval") {
        Require(access == SYNCHRONIZE, "installer must not request permission to signal approval");
        approvalOpened = true;
        return Approval;
    }
    Require(std::wstring(name) == L"Global\\MIGAUpdate-test" && access == EVENT_MODIFY_STATE,
        "unexpected readiness event name or access");
    return Handshake;
}

BOOL FakeSignal(HANDLE event) {
    Require(event == Handshake, "installer must never signal approval");
    if (properties[L"MIGA_WAIT_APPROVAL"] == L"1")
        Require(approvalOpened && processOpened, "both handles must be pinned before readiness");
    handshakeSignaled = true;
    return TRUE;
}

DWORD FakeWait(HANDLE handle, DWORD timeout) {
    if (handle == Approval) {
        Require(timeout == 0, "approval must be observed before the caller exits");
        return (handshakeSignaled ? approvedAfterHandshake : preapproved) ? WAIT_OBJECT_0 : WAIT_TIMEOUT;
    }
    Require(handle == Process && timeout > 0 && handshakeSignaled, "unexpected wait phase");
    return processWait;
}

BOOL FakeClose(HANDLE) { return TRUE; }

void Reset(bool guarded = true) {
    properties.clear();
    properties[L"MIGA_WAIT_EVENT"] = L"Global\\MIGAUpdate-test";
    properties[L"MIGA_WAIT_PID"] = L"123";
    properties[L"MIGA_WAIT_START"] = L"40000000";
    if (guarded) properties[L"MIGA_WAIT_APPROVAL"] = L"1";
    processOpened = approvalOpened = handshakeSignaled = processMissing = stalePid = approvedAfterHandshake = preapproved = false;
    processWait = WAIT_OBJECT_0;
}
}

#define MsiGetPropertyW FakeProperty
#define GetEnvironmentVariableW NoLogDirectory
#define MsiCreateRecord NoLogRecord
#define OpenProcess FakeOpenProcess
#define GetProcessTimes FakeProcessTimes
#define OpenEventW FakeOpenEvent
#define SetEvent FakeSignal
#define WaitForSingleObject FakeWait
#define CloseHandle FakeClose
#include "../UpdateCA.cpp"

int main() {
    Reset();
    approvedAfterHandshake = true;
    Require(UpdateSignal(1) == ERROR_SUCCESS && !handshakeSignaled, "gated readiness must come from the waiter");
    Require(UpdateWaitForGui(1) == ERROR_SUCCESS, "an approved, exited helper permits installation");

    Reset();
    Require(UpdateWaitForGui(1) == ERROR_INSTALL_FAILURE && handshakeSignaled,
        "a cancelled or crashed helper without approval must block installation");

    Reset();
    processMissing = true;
    Require(UpdateWaitForGui(1) == ERROR_INSTALL_FAILURE && !handshakeSignaled,
        "a helper that disappeared before readiness must block installation");

    Reset();
    stalePid = true;
    Require(UpdateWaitForGui(1) == ERROR_INSTALL_FAILURE && !handshakeSignaled, "reject a reused caller PID");

    Reset();
    preapproved = true;
    Require(UpdateWaitForGui(1) == ERROR_INSTALL_FAILURE && !handshakeSignaled, "reject premature approval");

    Reset();
    approvedAfterHandshake = true;
    processWait = WAIT_TIMEOUT;
    Require(UpdateWaitForGui(1) == ERROR_INSTALL_FAILURE, "approval without process exit must not authorize MSI");

    Reset(false);
    Require(UpdateSignal(1) == ERROR_SUCCESS && handshakeSignaled && UpdateWaitForGui(1) == ERROR_SUCCESS && !approvalOpened,
        "the legacy caller does not need the new approval event");
    std::puts("UpdateCA approval: success, refusal, premature approval, process exit, timeout and legacy passed");
}
