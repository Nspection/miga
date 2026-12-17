// Feed the same catalog to the original per-server search and both indexed alternatives.
static void RouteIndexBenchmark(const std::filesystem::path& folder) {
    Logger logger;
    logger.enable(LOGGER_LEVEL_NONE, false);
    ConfigManager config(&logger, [](const std::string& id, ProfileEndpoint& endpoint) {
        endpoint.host = "192.0.2.1";
        return id == "a";
    });
    Configuration applied;
    for (int mask : {1, 2, 4, 3, 5, 6, 7, 0, 7}) {
        const auto file = folder / ("matrix-" + std::to_string(mask) + ".json");
        assert(config.Load(file.string()) && config.GetServers().size() == 1);
        applied.servers = {{config.GetServers().front(), std::make_shared<Transport>()}};
        applied.servers.front().transport->id = 1;
        applied.Index();
        assert(bool(applied.Domain("discord.com")) == bool(mask & 4));
        assert(bool(applied.Domain("chatgpt.com")) == bool(mask & 2));
        assert(bool(applied.Domain("www.youtube.com")) == bool(mask & 1));
        assert(bool(applied.Static(0x5b69c001)) == bool(mask & 4));
        assert(!applied.Domain("outside.invalid") && !applied.Static(0xffffffff));
        std::cout << "applied mask=" << mask << " intervals=" << applied.ipv4.size() << std::endl;
    }

    struct Node {
        std::unordered_map<std::string, Node> children;
        bool exact = false, mask = false;
    };
    const auto walk = [](Node& root, std::string name, bool insert, bool mask) {
        auto* node = &root;
        for (;;) {
            auto dot = name.rfind('.');
            auto label = name.substr(dot + 1);
            if (insert) node = &node->children[label];
            else {
                const auto child = node->children.find(label);
                if (child == node->children.end()) return false;
                node = &child->second;
                if (node->mask) return true;
            }
            if (dot == std::string::npos) break;
            name.resize(dot);
        }
        if (insert) (mask ? node->mask : node->exact) = true;
        return node->exact;
    };
    const auto sample = [](auto query, int batch = 1) {
        std::vector<long long> nanos;
        for (int i = -100; i < 1000; ++i) {
            const auto start = Clock::now();
            int hits = 0;
            for (int j = 0; j < batch; ++j) hits += query((i + j) % 2 == 0);
            const auto elapsed = Clock::now() - start;
            assert(hits == (batch == 1 ? int(i % 2 == 0) : batch / 2));
            if (i >= 0) nanos.push_back(std::chrono::duration_cast<std::chrono::nanoseconds>(elapsed).count() / batch);
        }
        std::sort(nanos.begin(), nanos.end());
        std::cout << ' ' << nanos[500] << '/' << nanos[950];
    };
    std::cout << "rows owners index_us legacy_domain hash trie legacy_ip global_ip (ns p50/p95)\n";
    for (int n : {1426, 3918, 10000, 50000, 100000}) for (int count : {1, 3}) {
        if (n == 3918 && count > 1) continue;
        const std::string prefix = n == 3918 ? "all" : "";
        Configuration cfg;
        cfg.servers.resize(count);
        for (auto& server : cfg.servers) server.transport = std::make_shared<Transport>();
        Node trie;
        const auto add = [&](const std::string& pattern, int i) {
            const bool mask = pattern.starts_with("*.");
            auto name = pattern.substr(mask ? 2 : 0);
            auto& rules = cfg.servers[i % count].rules;
            (mask ? rules.wildcardDomainSuffixes : rules.domainRules).push_back(name);
            walk(trie, name, true, mask);
        };
        std::ifstream patterns(folder / (prefix + "patterns.txt")), ranges(folder / (prefix + "numeric.txt"));
        int d = 0, r = 0;
        for (std::string name; patterns >> name;) add(name, d++);
        uint32_t first, last, hit = 0;
        while (ranges >> first >> last) {
            hit = last;
            cfg.servers[r++ % count].rules.staticIPRule.ipRanges.push_back({first, last});
        }
        assert(d + r == (n == 3918 ? 3918 : 1426));
        const int extra = (n - d - r) / 2;
        for (int i = 0; i < extra; ++i) add("*.d" + std::to_string(d + i) + ".example", d + i);
        for (auto i = r; i < n - d - extra; ++i) {
            uint32_t ip = i * 2;
            cfg.servers[i % count].rules.staticIPRule.ipRanges.push_back({ip, ip});
            hit = ip;
        }
        for (auto& server : cfg.servers) server.rules.staticIPRule.Normalize();
        const auto begin = Clock::now();
        cfg.Index();
        const auto us = std::chrono::duration_cast<std::chrono::microseconds>(Clock::now() - begin).count();
        std::cout << n << ' ' << count << ' ' << us;
        const auto name = [](bool ok) {return ok ? "discord.com" : "outside.invalid";};
        sample([&](bool ok) {
            bool found = false;
            for (const auto& s : cfg.servers) found |= s.rules.IsDomainRedirect(name(ok));
            return found;
        });
        sample([&](bool ok) {return cfg.Domain(name(ok)) != nullptr;});
        sample([&](bool ok) {return walk(trie, name(ok), false, false);});
        sample([&](bool ok) {
            for (const auto& s : cfg.servers) if (s.rules.staticIPRule.matches(ok ? hit : UINT32_MAX)) return true;
            return false;
        }, 100);
        sample([&](bool ok) {return cfg.Static(ok ? hit : UINT32_MAX) != nullptr;}, 100);
        std::cout << std::endl;
    }
}
