#include "runtime/SyntheticDnsStore.h"
#include "runtime/SyntheticDnsWire.h"
#include <algorithm>
#include <bit>
#include <windows.h>
#include <memory>
#include <type_traits>

namespace miga::runtime {
namespace {
constexpr size_t Capacity = SyntheticDnsStore::LastAddress - SyntheticDnsStore::FirstAddress + 1;
constexpr size_t Words = (Capacity + 63) / 64;
constexpr uint64_t Padding = ~uint64_t{0} << (Capacity % 64);
static_assert(Capacity % 64 != 0);

}

// The older 1.3 service had no Tunnel key. On upgrade the installer sets
// Status=idle but copies the old service state into Mode (ServiceState.cpp).
bool SyntheticDnsStore::LegacyRisk(std::wstring_view status, std::wstring_view mode, bool writtenThisBoot) {
    return writtenThisBoot && !(status == L"idle" && mode.empty());
}

bool SyntheticDnsStore::MayHaveLegacyAddresses() {
    HKEY tunnel = nullptr;
    const auto opened = RegOpenKeyExW(HKEY_LOCAL_MACHINE, LR"(SOFTWARE\MIGA\Tunnel)", 0,
        KEY_QUERY_VALUE | KEY_WOW64_64KEY, &tunnel);
    if (opened != ERROR_SUCCESS) return true;
    FILETIME written{}, now{};
    const auto queried = RegQueryInfoKeyW(tunnel, nullptr, nullptr, nullptr, nullptr, nullptr,
        nullptr, nullptr, nullptr, nullptr, nullptr, &written);
    wchar_t status[256]{};
    DWORD size = sizeof(status);
    const auto read = RegGetValueW(tunnel, nullptr, L"Status", RRF_RT_REG_SZ, nullptr, status, &size);
    wchar_t mode[64]{};
    size = sizeof(mode);
    const auto readMode = RegGetValueW(tunnel, nullptr, L"Mode", RRF_RT_REG_SZ, nullptr, mode, &size);
    RegCloseKey(tunnel);
    if (queried != ERROR_SUCCESS || read != ERROR_SUCCESS || readMode != ERROR_SUCCESS) return true;
    GetSystemTimeAsFileTime(&now);
    const auto ticks = [](FILETIME value) {
        return (uint64_t{value.dwHighDateTime} << 32) | value.dwLowDateTime;
    };
    return LegacyRisk(status, mode, ticks(written) + (GetTickCount64() + 2000) * 10000 >= ticks(now));
}

void SyntheticDnsStore::Restore(std::vector<uint64_t> words, SaveHistory save) {
    occupied_ = std::move(words);
    occupied_.back() |= Padding;
    save_ = std::move(save);
    reserved_ = 0;
    for (size_t i = 0; i < Words; ++i) {
        const auto bits = occupied_[i] & (i + 1 == Words ? ~Padding : ~uint64_t{0});
        issued_[i].store(bits, std::memory_order_release);
        reserved_ += std::popcount(bits);
        if (bits) lastAllocated_.store(FirstAddress + static_cast<uint32_t>(64 * i + std::bit_width(bits) - 1));
    }
}

void SyntheticDnsStore::EnableServiceHistory() {
    // Called once by the Windows service before starting any packet workers.
    // A volatile key survives a service restart but not an OS reboot. Store
    // occupancy only, never a DNS name or a binding that could revive a route.
    HKEY key = nullptr;
    historyUnknown_ = true;
    const auto status = RegCreateKeyExW(HKEY_LOCAL_MACHINE, LR"(SOFTWARE\MIGA\SyntheticAddressesV1)",
        0, nullptr, REG_OPTION_VOLATILE, KEY_QUERY_VALUE | KEY_SET_VALUE | KEY_WOW64_64KEY,
        nullptr, &key, nullptr);
    if (status != ERROR_SUCCESS) return;
    const std::shared_ptr<std::remove_pointer_t<HKEY>> handle(key, RegCloseKey);
    std::vector<uint64_t> words(Words);
    DWORD bytes = static_cast<DWORD>(Words * sizeof(uint64_t));
    const auto result = RegGetValueW(key, nullptr, L"Occupied", RRF_RT_REG_BINARY, nullptr, words.data(), &bytes);
    if (result == ERROR_FILE_NOT_FOUND) {
        if (MayHaveLegacyAddresses()) return;
        if (RegSetValueExW(key, L"Occupied", 0, REG_BINARY, reinterpret_cast<const BYTE*>(words.data()),
                static_cast<DWORD>(Words * sizeof(uint64_t))) != ERROR_SUCCESS) return;
    } else if (result != ERROR_SUCCESS || bytes != Words * sizeof(uint64_t)) return;
    historyUnknown_ = false;
    Restore(std::move(words), [handle](std::span<const uint64_t> bitmap) {
        return RegSetValueExW(handle.get(), L"Occupied", 0, REG_BINARY,
            reinterpret_cast<const BYTE*>(bitmap.data()), static_cast<DWORD>(bitmap.size_bytes())) == ERROR_SUCCESS;
    });
}

void SyntheticDnsStore::Clear() {
    if (save_) return;
    names_.clear();
    addresses_.clear();
    occupied_.clear();
    for (auto& word : issued_) word.store(0, std::memory_order_relaxed);
    lastAllocated_.store(0, std::memory_order_relaxed);
}

std::optional<uint32_t> SyntheticDnsStore::FindOrAllocate(std::string_view name, std::string_view scope) {
    if (historyUnknown_) return std::nullopt;
    auto normalized = NormalizeSyntheticDnsName(name);
    if (!normalized)
        return std::nullopt;
    auto key = *normalized + std::string(scope);
    if (const auto found = addresses_.find(key); found != addresses_.end())
        return found->second;
    if (names_.size() + reserved_ >= Capacity)
        return std::nullopt;

    // Preserve the original linear probing order, skipping 64 occupied addresses at a time.
    if (occupied_.empty()) {
        occupied_.resize((Capacity + 63) / 64);
        if constexpr (Capacity % 64 != 0) occupied_.back() = ~uint64_t{0} << (Capacity % 64);
    }
    const auto start = std::hash<std::string>{}(key) % Capacity;
    auto word = start / 64;
    auto freeBits = ~occupied_[word] & (~uint64_t{0} << (start % 64));
    while (!freeBits) {
        if (++word == occupied_.size()) word = 0;
        freeBits = ~occupied_[word];
    }
    const auto bit = std::countr_zero(freeBits);
    const auto address = FirstAddress + static_cast<uint32_t>(word * 64 + bit);
    // Publish to the service history before handing the address to an application.
    if (save_) {
        const auto previous = occupied_[word];
        occupied_[word] |= uint64_t{1} << bit;
        if (!save_(occupied_)) {
            occupied_[word] = previous;
            return std::nullopt;
        }
        // Even if the following map insertion throws, this address is reserved.
        ++reserved_;
        issued_[word].fetch_or(uint64_t{1} << bit, std::memory_order_release);
    }
    names_.emplace(address, *normalized);
    try {
        addresses_.emplace(std::move(key), address);
    } catch (...) {
        names_.erase(address);
        throw;
    }
    occupied_[word] |= uint64_t{1} << bit;
    if (save_) --reserved_;
    else issued_[word].fetch_or(uint64_t{1} << bit, std::memory_order_release);
    lastAllocated_.store((std::max)(LastAllocated(), address), std::memory_order_relaxed);
    return address;
}

bool SyntheticDnsStore::Issued(uint32_t address) const {
    if (!CanIssue(address)) return false;
    const auto offset = address - FirstAddress;
    return (issued_[offset / 64].load(std::memory_order_acquire) & (uint64_t{1} << (offset % 64))) != 0;
}

const std::string* SyntheticDnsStore::Lookup(uint32_t address) const {
    const auto found = names_.find(address);
    return found == names_.end() ? nullptr : &found->second;
}
}
