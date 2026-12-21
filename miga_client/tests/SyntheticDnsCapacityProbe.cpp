// Dedicated Windows lab only. Build alongside SyntheticDnsStore.cpp and SyntheticDnsWire.cpp.
#include "runtime/SyntheticDnsStore.h"

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <psapi.h>
#include <algorithm>
#include <chrono>
#include <cstdio>
#include <fstream>
#include <stdexcept>
#include <vector>

#pragma comment(lib, "psapi.lib")

namespace {
using miga::runtime::SyntheticDnsStore;
using Clock = std::chrono::steady_clock;
constexpr auto first = SyntheticDnsStore::DiagnosticEchoAddress + 1;
constexpr auto capacity = 0xc613fffeu - first + 1;

void Require(bool ok) {
    if (!ok) throw std::runtime_error("Unexpected allocation or lookup");
}

size_t PrivateBytes() {
    PROCESS_MEMORY_COUNTERS_EX info{};
    Require(GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&info),
        sizeof(info)) != 0);
    return info.PrivateUsage;
}

void Measure(bool singleName, std::ofstream& trace) {
    SyntheticDnsStore store;
    std::vector<bool> seen(capacity);
    std::vector<long long> times;
    times.reserve(capacity);
    const auto base = PrivateBytes();
    size_t unique = 0;
    for (unsigned i = 0; i < capacity; ++i) {
        const auto name = singleName ? std::string("one.test") : "host" + std::to_string(i) + ".test";
        const auto scope = singleName ? ":3221225985:167772161:" + std::to_string(i + 1) : ":3221225985:167772161:1";
        const auto start = Clock::now();
        const auto ip = store.FindOrAllocate(name, scope);
        times.push_back(std::chrono::duration_cast<std::chrono::nanoseconds>(Clock::now() - start).count());
        Require(ip && *ip >= first && *ip - first < capacity && !seen[*ip - first]);
        seen[*ip - first] = true;
        trace.write(reinterpret_cast<const char*>(&*ip), sizeof(*ip));
        ++unique;
        Require(store.FindOrAllocate(name, scope) == ip);
        const auto reverse = store.Lookup(*ip);
        Require(reverse && *reverse == name);
        if (unique % 32768 == 0 || unique == capacity) {
            std::sort(times.begin(), times.end());
            const auto pct = [&](size_t p) { return times[(times.size() * p + 99) / 100 - 1]; };
            std::printf("%s,%zu,%zu,%zu,%zu,%lld,%lld,%lld,%lld\n", singleName ? "interfaces" : "names",
                unique, base, PrivateBytes(), times.size(), pct(50), pct(95), pct(99), times.back());
            times.clear();
        }
    }
    Require(!store.FindOrAllocate("overflow.test", ":3221225985:167772161:1"));
    for (unsigned i = 0; i < capacity; ++i) {
        const auto name = singleName ? std::string("one.test") : "host" + std::to_string(i) + ".test";
        const auto scope = singleName ? ":3221225985:167772161:" + std::to_string(i + 1) : ":3221225985:167772161:1";
        const auto ip = store.FindOrAllocate(name, scope);
        Require(ip && *ip >= first && *ip - first < capacity && seen[*ip - first]);
        seen[*ip - first] = false;
        Require(store.Lookup(*ip) && *store.Lookup(*ip) == name);
    }
    store.Clear();
    Require(!store.Lookup(first) && store.FindOrAllocate("overflow.test").has_value());
}
}

int main(int argc, char** argv) try {
    if (argc != 2) return 2;
    std::ofstream trace;
    trace.exceptions(std::ios::badbit | std::ios::failbit);
    trace.open(argv[1], std::ios::binary);
    std::puts("series,occupied,initial_private_bytes,private_bytes,samples,alloc_p50_ns,alloc_p95_ns,alloc_p99_ns,alloc_max_ns");
    Measure(true, trace);
    Measure(false, trace);
    trace.close();
} catch (const std::exception& e) {
    std::fprintf(stderr, "%s\n", e.what());
    return 1;
}
