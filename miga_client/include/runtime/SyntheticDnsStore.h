#pragma once

#include <array>
#include <atomic>
#include <cstdint>
#include <functional>
#include <span>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace miga::runtime {
class SyntheticDnsStore {
public:
    void Clear();
    void EnableServiceHistory();
    bool HistoryUnknown() const { return historyUnknown_; }
    std::optional<uint32_t> FindOrAllocate(std::string_view name, std::string_view scope = {});
    const std::string* Lookup(uint32_t address) const;
    bool Issued(uint32_t address) const;
    uint32_t LastAllocated() const { return lastAllocated_.load(std::memory_order_relaxed); }
    static constexpr uint32_t DiagnosticEchoAddress = 0xc6120001;
    static constexpr uint32_t FirstAddress = DiagnosticEchoAddress + 1;
    static constexpr uint32_t LastAddress = 0xc613fffe;
    static constexpr bool CanIssue(uint32_t address) { return FirstAddress <= address && address <= LastAddress; }
    static constexpr bool Contains(uint32_t address) { return (address & 0xfffe0000u) == 0xc6120000u; }

private:
    friend struct SyntheticDnsStoreTests;
    static bool MayHaveLegacyAddresses();
    static bool LegacyRisk(std::wstring_view status, std::wstring_view mode, bool writtenThisBoot);
    using SaveHistory = std::function<bool(std::span<const uint64_t>)>;
    void Restore(std::vector<uint64_t> words, SaveHistory save);
    SaveHistory save_;
    bool historyUnknown_ = false;
    size_t reserved_ = 0;
    // One bit per address, plus set padding bits in the last word.
    std::vector<uint64_t> occupied_;
    std::array<std::atomic<uint64_t>, 2048> issued_{};
    std::atomic<uint32_t> lastAllocated_{0};
    std::unordered_map<uint32_t, std::string> names_;
    std::unordered_map<std::string, uint32_t> addresses_;
};
}
