using System.IO;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;

internal static class RuleListTests
{
    internal static void Run()
    {
        Check(RuleCatalog.ResolveSource(null) == "https://45.90.16.221");
        Check(RuleCatalog.ResolveSource("") == "https://45.90.16.221");
        Check(RuleCatalog.ResolveSource("  ") == "https://45.90.16.221");
        Check(RuleCatalog.ResolveSource("", "https://portal.example.org") == "https://portal.example.org");
        // Explicitly saved old default stays a manual choice and is never migrated/overwritten.
        Check(RuleCatalog.ResolveSource("https://miga.exzod.dev") == "https://miga.exzod.dev");
        Check(RuleCatalog.ResolveSource(" https://example.org/rules ") == "https://example.org/rules");
        Check(!RuleCatalog.Valid(RuleCatalog.ResolveSource("http://example.org")));
        var sourceDir = Directory.CreateTempSubdirectory("miga-rule-source-");
        try
        {
            var file = Path.Combine(sourceDir.FullName, "rules-source");
            var store = new InMemoryUpdateSourceStore();
            Check(RuleCatalog.ReadSource(file, store) == "https://45.90.16.221");
            File.WriteAllText(file, "");
            Check(RuleCatalog.ReadSource(file, store) == "https://45.90.16.221");
            File.WriteAllText(file, "https://miga.exzod.dev");
            Check(RuleCatalog.ReadSource(file, store) == "https://miga.exzod.dev");
            var previousFileName = RuleCatalog.FileName;
            try
            {
                RuleCatalog.FileName = file;
                RuleCatalog.Save("https://miga.exzod.dev");
                Check(File.ReadAllText(file) == "https://miga.exzod.dev");
                RuleCatalog.Save("");
                Check(File.ReadAllText(file).Length == 0 &&
                      RuleCatalog.ReadSource(file, store) == "https://45.90.16.221");
            }
            finally { RuleCatalog.FileName = previousFileName; }
            File.Delete(file);
            Check(RuleCatalog.ResolveSource(null, "https://portal.example.org") == "https://portal.example.org");
        }
        finally { sourceDir.Delete(recursive: true); }

        Check(Ipv6Range.TryParse("2001:db8::7/126", out var prefix) && prefix.ToString() == "2001:db8::4-2001:db8::7");
        Check(!Ipv6Range.TryParse("2001:db8::1/129", out _) && !Ipv6Range.TryParse("2001:db8::2-2001:db8::1", out _));
        Check(!Ipv6Range.TryParse("2001:db8::1-8.8.8.8", out _));
        var compact = RulePlan.Create(new ClientConfig { Servers = [
            new ServerEntry { RedirectIps = ["1.1.1.1-1.1.1.5", "1.1.1.3", "1.1.1.6", "1.1.1.8"],
                RedirectDomains = ["a.example.org", "*.b.example.org", "*.example.org", "example.org"] }
        ] });
        Check(compact.Routes.Single().RedirectIps.SequenceEqual(["1.1.1.1-1.1.1.6", "1.1.1.8"]));
        Check(compact.Routes.Single().RedirectDomains.SequenceEqual(["*.example.org"]));
        var dual = RulePlan.Create(new ClientConfig { Servers = [
            new ServerEntry { RedirectIps = ["2001:db8::/126", "8.8.8.8"] },
            new ServerEntry { RedirectIps = ["2001:db8::2-2001:db8::5"] }
        ] });
        Check(dual.Routes[0].RedirectIps.SequenceEqual(["8.8.8.8", "2001:db8::-2001:db8::1"]));
        Check(dual.Routes[1].RedirectIps.SequenceEqual(["2001:db8::4-2001:db8::5"]));

        var a = new ServerEntry { ProfileId = "a", ServerIp = "example.org", ConnectionName = "A",
            RedirectIps = ["1.1.1.1-1.1.1.10"], RedirectProcesses = ["one.exe", "two.exe"], RedirectDomains = ["*.example.org"] };
        var b = new ServerEntry { ProfileId = "b", ServerIp = "example.net", ConnectionName = "B" };
        var config = new ClientConfig { Servers = [a, b] };
        var legacy = JsonSerializer.SerializeToNode(config)!;
        legacy.AsObject().Remove("rule_lists");
        foreach (var server in legacy["servers"]!.AsArray()) server!.AsObject().Remove("rule_binding");
        var migrated = ClientConfigCodec.Decode(legacy.ToJsonString(), out _);
        Check(migrated.Servers[0].Binding.Manual && migrated.Servers[0].RedirectProcesses.Count == 2);
        var list = new RuleCatalog.Result(1, "Test", 2, "windows", "Author", ["ONE.EXE"], ["chat.example.org"],
            ["1.1.1.4-1.1.1.6"]).ToList("https://example.org");
        var renamed = list with { Name = "Renamed", Source = "https://example.org/rules", Version = 4 };
        Check(RuleCatalog.LocalCopy([renamed], "https://EXAMPLE.org:443/rules/", 1) == renamed);
        Check(RuleCatalog.LocalCopy([renamed], "https://example.org/rules", 2) == null);
        Check(RuleCatalog.LocalCopy([renamed], "https://other.example.org/rules", 1) == null);
        Check(RuleCatalog.LocalCopy([renamed], "https://example.org/Rules", 1) == null);
        Check(RuleCatalog.LocalCopy([renamed], "https://example.org:8443/rules", 1) == null);
        Check(RuleCatalog.LocalCopy([], "https://example.org/rules", 1) == null);
        var shared = new RuleCatalog.Result(2, "Shared", 3, "universal", "Author", [], ["*.example.org"], ["8.8.8.8"]);
        Check((shared with { Apps = null }).Compatible);
        var common = shared.ToList("https://example.org");
        Check(common.RemoteId == 2 && common.Version == 3 && common.Apps.Length == 0 &&
            common.Domains.Single() == "*.example.org" && common.Ips.Single() == "8.8.8.8");
        Check(!(shared with { Platform = "android" }).Compatible);
        Check(!(shared with { Apps = ["foo.exe"] }).Compatible);
        var imports = new CatalogImports();
        string key = new('a', 64);
        imports.Stage(list, null);
        Check(imports.Committed([list]).Length == 0);
        imports.Stage(list, key);
        imports.Discard();
        Check(imports.Committed([list]).Length == 0);
        imports.Stage(list, key);
        Check(imports.Committed([]).Length == 0);
        imports.Stage(list, key);
        Check(imports.Committed([list with { RemoteId = 5 }]).Length == 0);
        imports.Stage(list, key);
        var receipt = imports.Committed([list with { Name = "edited" }]).Single();
        Check(receipt.Id == list.RemoteId && receipt.Source == list.Source && receipt.Key == key);
        Check(imports.Committed([list with { Version = 3 }]).Length == 0);
        string device = CatalogImports.Fingerprint(key, "device");
        Check(device.Length == 64 && device == CatalogImports.Fingerprint(key, "device"));
        Check(device != CatalogImports.Fingerprint(key, "other") && device != CatalogImports.Fingerprint(new('b', 64), "device"));
        config.RuleLists.Add(list);
        a.Binding.Lists[list.Id] = false;
        b.Binding.Lists[list.Id] = true;
        ClientConfigCodec.Validate(config);
        var plan = RulePlan.Create(config);
        Check(plan.Warnings.Count == 3 && plan.Routes[0].RedirectProcesses.SequenceEqual(["two.exe"]));
        Check(plan.Routes[0].RedirectIps.SequenceEqual(["1.1.1.1-1.1.1.3", "1.1.1.7-1.1.1.10"]));
        Check(plan.Routes[1].RedirectIps.Count == 0);
        try { RulePlan.Encode(config, new()); throw new Exception("Ambiguous plan accepted"); }
        catch (InvalidDataException) { }
        a.Binding = a.Binding with { Manual = false };
        var saved = RulePlan.Encode(config, new());
        var restored = ClientConfigCodec.Decode(System.Text.Encoding.UTF8.GetString(saved), out _);
        Check(restored.Servers[0].RedirectIps.SequenceEqual(a.RedirectIps) && restored.Servers[1].RedirectProcesses.Count == 0);
        Check(restored.RuleLists.Single().Version == 2 && restored.Servers[1].Binding.Lists[list.Id]);
        a.Binding.Lists[list.Id] = true;
        try { ClientConfigCodec.Validate(config); throw new Exception("Duplicate activation"); } catch (InvalidDataException) { }
        b.Enabled = false;
        ClientConfigCodec.Validate(config);
        Check(RulePlan.Create(config).Warnings.Count == 0);
        a.Binding = a.Binding with { Manual = false };
        Check(RulePlan.Create(config).Routes[0].RedirectProcesses.SequenceEqual(["one.exe"]));
        if (Environment.GetEnvironmentVariable("MIGA_BENCH") is { } folder) CatalogMatrix(folder);
        CompositionTests.Limits();
        Console.WriteLine("Rule lists passed");
    }

    private static void CatalogMatrix(string folder)
    {
        var rows = JsonSerializer.Deserialize<RuleCatalog.Result[]>(File.ReadAllBytes(Path.Combine(folder, "all.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var lists = rows.Where(row => row.Id is 2 or 3 or 4).OrderBy(row => row.Id)
            .Select(row => row.ToList(RuleCatalog.DefaultSource)).ToList();
        Check(lists.Count == 3 && lists.All(list => list.Version == 3));
        var server = new ServerEntry { ProfileId = "a", ServerIp = "example.org", ConnectionName = "A" };
        var config = new ClientConfig { Servers = [server], RuleLists = lists, RoutingState = new(1, true, true) };
        foreach (int mask in new[] { 1, 2, 4, 3, 5, 6, 7, 0, 7 })
        {
            for (int i = 0; i < lists.Count; ++i) server.Binding.Lists[lists[i].Id] = (mask & (1 << i)) != 0;
            var encoded = RulePlan.Encode(config, new());
            var restored = ClientConfigCodec.Decode(System.Text.Encoding.UTF8.GetString(encoded), out _);
            Check(restored.RuleLists.Count == 3 && RulePlan.Encode(restored, new()).SequenceEqual(encoded));
            var plan = RulePlan.Create(restored);
            var route = plan.Routes.Single();
            Check(plan.Warnings.Count == 0);
            Check(route.RedirectDomains.Contains("*.discord.com") == ((mask & 4) != 0));
            Check((route.RedirectIps.Count > 0) == (mask != 0));
            File.WriteAllBytes(Path.Combine(folder, $"matrix-{mask}.json"), encoded);
            Console.WriteLine($"v3 mask={mask} domains={route.RedirectDomains.Count} ip={route.RedirectIps.Count}");
        }
    }

    private static void Check(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new Exception($"Rule list assertion failed at line {line}");
    }
}
