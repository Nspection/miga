#include "runtime/SyntheticDnsStore.h"
#include "runtime/SyntheticDnsWire.h"
#include <algorithm>
#include <bit>

namespace miga::runtime {
namespace {
constexpr uint32_t FirstAddress = SyntheticDnsStore::DiagnosticEchoAddress + 1;
constexpr uint32_t LastAddress = 0xc613fffe;
constexpr size_t Capacity = LastAddress - FirstAddress + 1;
}

void SyntheticDnsStore::Clear() {
    names_.clear();
    addresses_.clear();
    occupied_.clear();
    lastAllocated_.store(0, std::memory_order_relaxed);
}

std::optional<uint32_t> SyntheticDnsStore::FindOrAllocate(std::string_view name, std::string_view scope) {
    auto normalized = NormalizeSyntheticDnsName(name);
    if (!normalized)
        return std::nullopt;
    auto key = *normalized + std::string(scope);
    if (const auto found = addresses_.find(key); found != addresses_.end())
        return found->second;
    if (names_.size() == Capacity)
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
    names_.emplace(address, *normalized);
    try {
        addresses_.emplace(std::move(key), address);
    } catch (...) {
        names_.erase(address);
        throw;
    }
    occupied_[word] |= uint64_t{1} << bit;
    lastAllocated_.store((std::max)(LastAllocated(), address), std::memory_order_relaxed);
    return address;
}

const std::string* SyntheticDnsStore::Lookup(uint32_t address) const {
    const auto found = names_.find(address);
    return found == names_.end() ? nullptr : &found->second;
}
}
