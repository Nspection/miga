using System.IO;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

internal static class RoutingOverlapTests
{
    internal static void Run()
    {
        NestedAddressesAndNames();
        ExistingOnlyFallback();
        SourcesAndScopes();
        DuplicateProfileIds();
        VerifyExternalChildren();
        foreach (int count in new[] { 99, 100, 101, 150 }) LargeSelection(count);
        foreach (int count in new[] { 5000, 10000 }) NestedLimit(count).GetAwaiter().GetResult();
        Console.WriteLine("MIGA-24 Windows overlap fixtures passed");
    }

    internal static void Scale()
    {
        var config = Config();
        const int pairs = 5000;
        for (int index = 0; index < pairs; index++)
        {
            int address = 4 * index;
            config.Servers[0].RedirectDomains.Add($"*.group-{index}.example");
            config.Servers[1].RedirectDomains.Add($"app.group-{index}.example");
            config.Servers[0].RedirectIps.Add($"{Ip(address)}-{Ip(address + 2)}");
            config.Servers[1].RedirectIps.Add(Ip(address + 1));
        }

        var first = RulePlan.Create(config);
        Check(first.Conflicts.Count == 10000, "bench topology");
        Measure("unresolved");
        config.Choices = new(1, first.Conflicts.Select(row => row.Choose("profile-b")).ToArray());
        var resolved = RulePlan.Create(config);
        Check(resolved.Warnings.Count == 0 && resolved.Routes[0].RedirectIps.Count == 10000 &&
            resolved.Routes[1].RedirectIps.Count == 5000, "bench compilation");
        Measure("resolved");

        void Measure(string name)
        {
            for (int trial = 1; trial <= 3; trial++)
            {
                var (elapsed, allocated, retained) = CompileSample(config);
                Console.WriteLine($"{name} {trial}: {elapsed.TotalMilliseconds:F1} ms, {allocated / 1048576.0:F1} MiB allocated, {retained / 1048576.0:F1} MiB retained");
            }
        }

        static string Ip(int offset) => $"192.0.{offset / 256}.{offset % 256}";
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (TimeSpan Time, long Allocated, long Retained) CompileSample(ClientConfig config)
    {
        long initial = GC.GetTotalMemory(forceFullCollection: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var plan = RulePlan.Create(config);
        timer.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long retained = GC.GetTotalMemory(forceFullCollection: true) - initial;
        GC.KeepAlive(plan);
        return (timer.Elapsed, allocated, retained);
    }

    private static ClientConfig Config() => new()
    {
        Servers =
        [
            new() { ProfileId = "profile-a", ConnectionName = "VPS", ServerIp = "192.0.2.1" },
            new() { ProfileId = "profile-b", ConnectionName = "VPS", ServerIp = "192.0.2.2" }
        ]
    };

    private static void NestedAddressesAndNames()
    {
        var config = Config();
        var a = config.Servers[0];
        var b = config.Servers[1];
        a.RedirectDomains = ["*.google.com"];
        b.RedirectDomains = ["accounts.google.com", "*.mail.google.com"];
        a.RedirectIps = ["11.0.0.0-11.0.0.255", "11.0.0.64-11.0.0.127", "2001:db8::-2001:db8::ffff"];
        b.RedirectIps = ["11.0.0.96-11.0.0.99", "2001:db8::42"];
        var initial = RulePlan.Create(config);
        Check(initial.Conflicts.Count == 4 && initial.UnsafeWarnings.Count == 4, "category partition");
        var segment = initial.Conflicts.Single(row => row.Category == "ipv4");
        Check(segment.Area == "11.0.0.96-11.0.0.99" && segment.Origins.Length == 3, "all nested sources");
        config.Choices = new(1, initial.Conflicts.Select(row => row.Choose(b.ProfileId!)).ToArray());
        var result = RulePlan.Create(config);
        Check(result.RequiresPolicy && result.Warnings.Count == 0, "domain specificity");
        Check(result.Routes[0].RedirectDomains.SequenceEqual(a.RedirectDomains) &&
            result.Routes[1].RedirectDomains.ToHashSet().SetEquals(b.RedirectDomains), "root and sibling mask preserved");
        Check(result.Routes[1].RedirectIps.ToHashSet().SetEquals(b.RedirectIps) &&
            result.Routes[0].RedirectIps.Contains("11.0.0.0-11.0.0.95") &&
            result.Routes[0].RedirectIps.Contains("11.0.0.100-11.0.0.255"), "address neighbors");
        byte[] bytes = RulePlan.Encode(config, new());
        var fromDisk = ClientConfigCodec.Decode(Encoding.UTF8.GetString(bytes), out bool migrated);
        Check(!migrated && fromDisk.Servers[0].RedirectIps.Count == 3 &&
            fromDisk.Choices?.Items.Length == 4 &&
            RulePlan.Encode(fromDisk, new()).SequenceEqual(bytes), "v3 roundtrip of originals and working rules");
        using var document = JsonDocument.Parse(bytes);
        Check(document.RootElement.GetProperty("config_version").GetInt32() == 3, "version guard");
        config.Servers.Reverse();
        Check(RulePlan.Create(config).Warnings.Count == 0, "profile order independence");
        a.CredentialId = new string('b', 32);
        Check(RulePlan.Create(config).Conflicts.All(row => row.Stale), "credential change invalidates choices");
    }

    private static void ExistingOnlyFallback()
    {
        var config = Config();
        config.Servers[0].RedirectDomains = ["*.example.com"];
        config.Servers[0].RedirectProcesses = ["one.exe", "two.exe"];
        config.Servers[0].RedirectIps = ["192.0.2.0-192.0.2.255"];
        var prior = ClientConfigCodec.Decode(Encoding.UTF8.GetString(RulePlan.Encode(config, new())), out _);
        config.WorkingRoutes = prior.WorkingRoutes;
        config.Servers[1].RedirectProcesses = ["one.exe", "two.exe"];
        config.Servers[1].RedirectDomains = ["one.example.com"];
        config.Servers[1].RedirectIps = ["192.0.2.32-192.0.2.63"];
        var first = RulePlan.Create(config).Conflicts.Single(row => row.Area == "one.exe");
        config.Choices = new(1, [first.Choose("profile-b")], RetainWorkingRoutes: true);
        var partial = RulePlan.Create(config);
        Check(partial.Warnings.Count == 3 && partial.UnsafeWarnings.Count == 0, "partial with previously safe routes");
        Check(partial.Routes[0].RedirectProcesses.SequenceEqual(["two.exe"]) &&
            partial.Routes[0].RedirectDomains.SequenceEqual(["*.example.com"]) &&
            partial.Routes[0].RedirectIps.SequenceEqual(["192.0.2.0-192.0.2.255"]) &&
            partial.Routes[1].RedirectProcesses.SequenceEqual(["one.exe"]), "single working assignment");
        var domain = partial.Conflicts.Single(row => row.Area == "one.example.com");
        Check(RulePlan.DescribeOverlapFallbacks(config)[domain.Key].SequenceEqual([new("one.example.com", 0)]),
            "fallback preview uses the owner of a broader saved domain mask");
        var reopened = ClientConfigCodec.Decode(Encoding.UTF8.GetString(RulePlan.Encode(config, new())), out _);
        Check(RulePlan.Create(reopened).UnsafeWarnings.Count == 0, "partial reopens with the same working rules");
        config.WorkingRoutes = null;
        var blocked = RulePlan.Create(config);
        Check(blocked.HasSafeRoutes && blocked.BlockedRoutes.RedirectProcesses.SequenceEqual(["two.exe"]) &&
            blocked.BlockedRoutes.RedirectDomains.SequenceEqual(["one.example.com"]) &&
            blocked.BlockedRoutes.RedirectIps.SequenceEqual(["192.0.2.32-192.0.2.63"]), "unresolved areas are explicitly blocked");

        using var oldService = JsonDocument.Parse("""{"routing_policy_version":1}""");
        using var currentService = JsonDocument.Parse("""{"routing_policy_version":1,"blocked_routes_version":1}""");
        Check(ClientConfigService.SupportsRoutingPolicy(oldService.RootElement, needsBlocks: false) &&
            !ClientConfigService.SupportsRoutingPolicy(oldService.RootElement, needsBlocks: true) &&
            ClientConfigService.SupportsRoutingPolicy(currentService.RootElement, needsBlocks: true),
            "blocked plans require a separately advertised capability");

        // The compiled broad VPN mask is not a previous safe route for its blocked exception.
        byte[] bytes = RulePlan.Encode(config, new());
        var blockedSnapshot = ClientConfigCodec.Decode(Encoding.UTF8.GetString(bytes), out _);
        Check(RulePlan.Encode(blockedSnapshot, new()).SequenceEqual(bytes), "blocked domain exception survives reload");
        using var json = JsonDocument.Parse(bytes);
        Check(json.RootElement.GetProperty("routing_policy_version").GetInt32() == 2, "block policy rejects older services");

        config.WorkingRoutes = [new(RulePlan.Target(config.Servers[0]), [], [], ["192.0.2.40-192.0.2.49"])];
        var gap = RulePlan.Create(config);
        Check(gap.BlockedRoutes.RedirectIps.SequenceEqual(["192.0.2.32-192.0.2.39", "192.0.2.50-192.0.2.63"]) &&
            gap.Routes[0].RedirectIps.Contains("192.0.2.40-192.0.2.49"), "safe middle of contested range is preserved");
        var fallback = RulePlan.DescribeOverlapFallbacks(config);
        string gapKey = gap.Conflicts.Single(row => row.Area == "192.0.2.32-192.0.2.63").Key;
        Check(fallback[gapKey].SequenceEqual([
            new("192.0.2.32-192.0.2.39", null), new("192.0.2.40-192.0.2.49", 0), new("192.0.2.50-192.0.2.63", null)
        ]) && config.Choices?.Items.Single().Profile == "profile-b", "fallback preview labels each piece without changing staged choices");
        config.Choices = new(1, [], RetainWorkingRoutes: true);
        Check(RulePlan.Create(config).BlockedRoutes.RedirectProcesses.SequenceEqual(["one.exe", "two.exe"]),
            "clearing all choices cannot restore direct traffic");
    }

    private static void SourcesAndScopes()
    {
        var config = Config();
        config.Servers.ForEach(row => row.RedirectProcesses = ["same.exe"]);
        var plain = RulePlan.Create(config).Conflicts.Single();
        config.Choices = new(1, [plain.Choose("profile-a")]);
        config.RoutingState = new(1, true, true);
        var local = new RuleList("11111111-1111-1111-1111-111111111111", "Локальный", ["same.exe"], [], []);
        var remote = new RuleList("22222222-2222-2222-2222-222222222222", "Каталожный", ["same.exe"], [], [],
            "https://example.com", 1, 1);
        config.RuleLists = [local, remote];
        config.Servers[0].Binding = new(false, new() { [local.Id] = true });
        config.Servers[1].Binding = new(false, new() { [remote.Id] = true });
        var lists = RulePlan.Create(config).Conflicts.Single();
        Check(lists.Selected == null && lists.Origins.Select(row => row.Label).ToHashSet().SetEquals([local.Name, remote.Name]), "modes and sources separate");
        config.Choices = new(1, [plain.Choose("profile-a"), lists.Choose("profile-b")]);
        config.RuleLists.Reverse();
        Check(RulePlan.Create(config).Conflicts.Single().Selected == "profile-b", "list order independent");
        config.RuleLists[0] = remote with { Version = 2 };
        Check(RulePlan.Create(config).Conflicts.Single().Selected == "profile-b", "unchanged rule in updated publication");
        config.RuleLists[0] = remote with { RemoteId = 2, Version = 1 };
        Check(RulePlan.Create(config).Conflicts.Single().Stale, "republished catalog source");
        config.RoutingState = new(1, false, true);
        Check(RulePlan.Create(config).Conflicts.Single().Selected == "profile-a", "restored ordinary decision");
    }

    private static void VerifyExternalChildren()
    {
        try { RuleCatalog.Normalize(MIGA_Agent.ViewModels.RedirectKind.Process, ["fixture.exe/children"]); }
        catch (InvalidDataException error) when (error.Message.Contains("наследование")) { return; }
        throw new InvalidOperationException("catalog inheritance silently changed");
    }

    private static void DuplicateProfileIds()
    {
        var config = Config();
        config.Servers.ForEach(row => row.RedirectProcesses = ["same.exe"]);
        config.Servers[1].ProfileId = config.Servers[0].ProfileId;
        var disputed = RulePlan.Create(config).Conflicts.Single();
        config.Choices = new(1, [disputed.Choose("profile-a")]);
        Check(RulePlan.Create(config).Conflicts.Single().Selected == null, "ambiguous identifier cannot pick a random target");

        config.Servers[1].ServerIp = config.Servers[0].ServerIp;
        var duplicate = RulePlan.Create(config);
        Check(duplicate.Conflicts.Count == 0 && duplicate.Routes.Sum(row => row.RedirectProcesses.Count) == 1,
            "the same verified target is compiled once");
    }

    private static void LargeSelection(int count)
    {
        var config = Config();
        var rules = Enumerable.Range(0, count).Select(index => $"process-{index:000}.exe").ToList();
        config.Servers.ForEach(row => row.RedirectProcesses = [.. rules]);
        var plan = RulePlan.Create(config);
        Check(plan.Conflicts.Count == count && plan.Warnings.Count == Math.Min(101, count), "warning limit does not cap conflict scope");
        config.Choices = new(1, plan.Conflicts.Take(100).Select(row => row.Choose("profile-a")).ToArray());
        Check(RulePlan.Create(config).Conflicts.Count(row => row.Selected == null) == Math.Max(0, count - 100), "visible scope");
        config.Choices = new(1, plan.Conflicts.Select(row => row.Choose("profile-b")).ToArray());
        Check(RulePlan.Create(config).Routes[1].RedirectProcesses.Count == count, "all scope");
    }

    private static async Task NestedLimit(int count)
    {
        var config = Config();
        config.Servers[0].RedirectIps = ["192.0.2.0"];
        var directory = Directory.CreateTempSubdirectory("miga-overlap-limit-");
        try
        {
            var store = new ClientConfigService(Path.Combine(directory.FullName, "config.json"));
            await store.SaveAsync(config);
            var original = await store.ReadSnapshotAsync();
            config.Servers[0].RedirectIps = Enumerable.Range(0, count)
                .Select(index => $"{Ip(index)}-{Ip(count * 2 - index)}").ToList();
            var singleOwner = RulePlan.Create(config);
            Check(singleOwner.HasSafeRoutes && singleOwner.Routes[0].RedirectIps.Count == 1,
                $"{count} nested intervals on one VPS should compact");
            config.Servers[1].RedirectIps = [$"{Ip(0)}-{Ip(count * 2)}"];
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var overlapping = RulePlan.Create(config);
            timer.Stop();
            Check(!overlapping.HasSafeRoutes && overlapping.Conflicts.Count == 0 &&
                overlapping.CompilationError?.Contains("вложенных") == true, $"{count} nested intervals need a bounded diagnostic");
            try
            {
                await store.TrySaveAsync(config, original);
                throw new InvalidOperationException("oversized overlap plan was accepted");
            }
            catch (InvalidDataException error) when (error.Message == overlapping.CompilationError) { }
            Check((await store.ReadSnapshotAsync()).Revision == original.Revision,
                "oversized overlap plan changed the previously saved routes");
            Console.WriteLine($"nested {count}: {timer.Elapsed.TotalMilliseconds:F1} ms, bounded before conflict rows, prior routes preserved");
        }
        finally { directory.Delete(recursive: true); }

        static string Ip(int offset) => $"192.0.{offset / 256}.{offset % 256}";
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }
}
