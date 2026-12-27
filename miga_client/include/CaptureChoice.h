#pragma once

#include "TunnelControl.h"
#include <charconv>
#include <cstdint>
#include <string>
#include <string_view>

namespace miga::service {
struct CaptureChoice {
    int64_t revision = 0;
    std::string preference = "default";
    bool held = false;

    bool WantsFilter() const { return preference == "winpkfilter" && !held; }
    static bool Valid(std::string_view value, bool hold) {
        return value == "winpkfilter" || (!hold && (value == "windivert" || value == "default"));
    }
    static CaptureChoice Parse(const std::wstring& raw) {
        if (!raw.starts_with(L"1:") || raw.find_first_not_of(L"0123456789:abcdefghijklmnopqrstuvwxyz") != std::wstring::npos)
            return {};
        std::string value;
        value.reserve(raw.size());
        for (wchar_t c : raw) value.push_back(static_cast<char>(c));
        const auto colon = value.find(':', 2);
        if (colon == std::string::npos || colon + 3 >= value.size() ||
            !(value.ends_with(":0") || value.ends_with(":1"))) return {};
        CaptureChoice choice;
        const auto end = value.data() + colon;
        const auto [tail, ec] = std::from_chars(value.data() + 2, end, choice.revision);
        if (ec != std::errc{} || tail != end || choice.revision <= 0) return {};
        choice.preference = value.substr(colon + 1, value.size() - colon - 3);
        choice.held = value.back() == '1';
        return Valid(choice.preference, choice.held) ? choice : CaptureChoice{};
    }
    static CaptureChoice Load() { return Parse(ReadSetting(L"CaptureChoice")); }
    std::wstring Encode() const {
        return L"1:" + std::to_wstring(revision) + L":" + std::wstring(preference.begin(), preference.end()) +
            (held ? L":1" : L":0");
    }
    // Shared with the elevated, stopped-service reset. Never lock config.json or an operator-supplied path.
    bool Save(int64_t previous) const {
        if (!Valid(preference, held) || previous < 0 || previous == INT64_MAX || revision != previous + 1) return false;
        HANDLE lease = CreateFileW(L"capture-choice.lock", GENERIC_READ | GENERIC_WRITE | DELETE, 0,
            nullptr, OPEN_ALWAYS, FILE_FLAG_DELETE_ON_CLOSE | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (lease == INVALID_HANDLE_VALUE) return false;
        struct Guard { HANDLE handle; ~Guard(){ CloseHandle(handle); } } guard{lease};
        return Load().revision == previous && WriteSetting(L"CaptureChoice", Encode()) == ERROR_SUCCESS;
    }
};
}
