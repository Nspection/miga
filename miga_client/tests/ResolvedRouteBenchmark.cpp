// Offline CPU benchmark. Build with the same optimizations for master and candidate.
#include "runtime/RuntimeConfig.h"
#include <algorithm>
#include <cstdlib>
#include <chrono>
#include <iostream>

using namespace miga::runtime;
using Timer = std::chrono::steady_clock;

template<class Query>
static void Measure(const char* name, Query query) {
    constexpr unsigned attempts = 200000;
    std::vector<double> samples;
    for (unsigned pass = 0; pass < 8; ++pass) {
        unsigned hits = 0;
        const auto start = Timer::now();
        for (unsigned i = 0; i < attempts; ++i) hits += query(i);
        auto duration = std::chrono::duration<double, std::nano>(Timer::now() - start);
        if (hits != attempts) std::abort();
        if (pass) samples.push_back(duration.count() / attempts);
    }
    std::sort(samples.begin(), samples.end());
    std::cout << " " << name << "_ns=" << samples[3] << " min=" << samples.front() << " max=" << samples.back();
}

int main() {
    for (unsigned size : {100u, 10000u, 30000u}) {
        Configuration plan;
        plan.servers.resize(3);
        for (size_t i = 0; i < plan.servers.size(); ++i) {
            auto& server = plan.servers[i];
            server.transport = std::make_shared<Transport>();
            server.transport->id = i + 1;
#ifdef MIGA_RESOLVED_PLAN
            server.rules.explicitDomainPriority = true;
#endif
        }
        std::vector<std::string> names;
        for (unsigned i = 0; i < size; ++i) {
            auto& rules = plan.servers[i % 3].rules;
            const auto suffix = "s" + std::to_string(i) + ".example.org";
            names.push_back("service." + suffix);
            if (i & 1) rules.domainRules.push_back(names.back());
            else rules.wildcardDomainSuffixes.push_back(suffix);
            const uint32_t ip = 0x0b000000 + i * 4;
            rules.staticIPRule.ipRanges.push_back({ip, ip + 2});
        }
#ifdef MIGA_RESOLVED_PLAN
        // Exact names and more specific masks must override this wider mask.
        plan.servers[2].rules.wildcardDomainSuffixes.push_back("example.org");
#endif
        const auto start = Timer::now();
        plan.Index();
        if (plan.overlapping4 || plan.ipv4.size() != size) std::abort();
        std::cout << "rules_each=" << size << " index_us="
                  << std::chrono::duration_cast<std::chrono::microseconds>(Timer::now()-start).count();
        Measure("domain", [&](unsigned i) {
            auto j = (i * 7919u) % size;
            return plan.Domain(names[j]) == &plan.servers[j % 3];
        });
        Measure("ip", [&](unsigned i) {
            auto j = (i * 7919u) % size;
            return plan.Static(0x0b000000 + j * 4 + 1) == &plan.servers[j % 3];
        });
        Measure("miss", [&](unsigned i) {
            return !plan.Static(0x0b000000 + (i % size) * 4 + 3);
        });
        std::cout << std::endl;
    }
}
