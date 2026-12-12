#pragma once
#include <windows.h>
#include <algorithm>
#include <string>

namespace miga::runtime {
inline std::string LowerProcessName(std::string value) {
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

}
