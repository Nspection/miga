using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Text.Encodings.Web;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

internal static class RoutingListsTests
{
    private static readonly string FirstId = new('a', 32);
    private static readonly string SecondId = new('b', 32);

    internal static async Task RunAsync(string directory)
    {
        await CheckGoldenConfigAsync();
        await CheckCompileAndValidationAsync();
        await CheckSeedAndRestoreAsync();
        await CheckEmptyOrdinaryAndSeedFailureAsync();
        await CheckServerChangeTransactionAsync();
        await CheckDetachAndRemapAsync();
        await CheckDraftAndApplyAsync(directory);
        await CheckPendingDraftRemovalAsync(directory);
        Console.WriteLine("Routing lists: compile, validation, seed, draft and apply passed");
    }

    private static async Task CheckGoldenConfigAsync()
    {
        var expected = Normalize(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "lists-windows-config.json")));
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var actual = Normalize(JsonSerializer.Serialize(GoldenConfig(), options));
        Check(actual == expected, "lists-windows-config.json golden fixture differs from the compiler output");
    }

    private static ClientConfig GoldenConfig()
    {
        const string GoldenFirst = "11111111-1111-4111-8111-111111111111";
        const string GoldenSecond = "22222222-2222-4222-8222-222222222222";
        const string GoldenThird = "33333333-3333-4333-8333-333333333333";
        var library = new RoutingListsDocument
        {
            Version = 1,
            Enabled = true,
            Seeded = true,
            Lists =
            {
                new RouteList
                {
                    Id = "a0000000-0000-4000-8000-000000000001", Name = "openai-work",
                    Server = "vpn:" + GoldenFirst, Enabled = true,
                    Apps = { "chatgpt.exe" }, Ipv4 = { "104.18.32.0-104.18.32.255" },
                    Ipv6 = { "2001:db8::/32" }, Domains = { "openai.com", "*.oaistatic.com" }
                },
                new RouteList
                {
                    Id = "a0000000-0000-4000-8000-000000000002", Name = "berlin-draft",
                    Server = "vpn:" + GoldenSecond, Enabled = false,
                    Apps = { "berlin.exe" }, Ipv4 = { "9.9.9.9" }, Domains = { "example.org" }
                },
                new RouteList
                {
                    Id = "a0000000-0000-4000-8000-000000000003", Name = "later", Enabled = false,
                    Ipv6 = { "::1" }, Domains = { "example.net" }
                }
            },
            Ordinary =
            {
                new OrdinaryRules { Server = "vpn:" + GoldenFirst, Apps = { "legacy.exe" }, Ipv4 = { "8.8.4.4" } },
                new OrdinaryRules { Server = "vpn:" + GoldenSecond, Domains = { "legacy.example" } }
            }
        };
        var config = new ClientConfig
        {
            PrimaryProfileId = GoldenFirst,
            Servers =
            {
                new ServerEntry { ProfileId = GoldenFirst, ServerIp = "8.8.8.8", ConnectionName = "Amsterdam",
                    ControlPorts = new PortRange { Start = 12000, End = 12000 } },
                new ServerEntry { ProfileId = GoldenSecond, ServerIp = "9.9.9.9", ConnectionName = "Berlin",
                    ControlPorts = new PortRange { Start = 12000, End = 12000 } },
                new ServerEntry { ProfileId = GoldenThird, ServerIp = "1.1.1.1", ConnectionName = "Tokyo",
                    ControlPorts = new PortRange { Start = 12000, End = 12000 } }
            },
            RoutingLists = library
        };
        RoutingListsCompiler.Compile(config, library, null);
        return config;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").TrimEnd();

    private static async Task CheckCompileAndValidationAsync()
    {
        var config = Config();
        var library = new RoutingListsDocument
        {
            Enabled = true,
            Seeded = true,
            Lists =
            {
                new RouteList
                {
                    Id = Guid.NewGuid().ToString("D"), Name = "openai-work", Server = "vpn:" + FirstId, Enabled = true,
                    Apps = { "ChatGPT.EXE" }, Ipv4 = { "104.18.32.0/24" }, Ipv6 = { "2001:db8::/32" },
                    Domains = { "OpenAI.com", "*.oaistatic.com" }
                },
                new RouteList
                {
                    Id = Guid.NewGuid().ToString("D"), Name = "openai-work-copy", Server = "vpn:" + FirstId, Enabled = true,
                    Apps = { "chatgpt.exe" }, Ipv4 = { "104.18.32.0-104.18.32.255" }, Domains = { "openai.com" }
                }
            }
        };
        RoutingListsCompiler.Compile(config, library, null);
        var first = config.Servers[0];
        Check(first.RedirectProcesses.SequenceEqual(new[] { "chatgpt.exe" }), "processes are normalized and deduplicated");
        Check(first.RedirectIps.SequenceEqual(new[] { "104.18.32.0-104.18.32.255" }), "CIDR becomes an interval, exact duplicates collapse");
        Check(first.RedirectDomains.SequenceEqual(new[] { "*.oaistatic.com", "openai.com" }), "domains are normalized and deduplicated");
        Check(config.Servers.All(server => server.RedirectProcesses.Count == 0 || server == first), "the second server received no rules");
        Check(config.Servers.All(server => first != server || server.RedirectProcesses.Count == 1), "single server union");

        // IPv6 never reaches redirect_*.
        Check(config.Servers.All(server => server.RedirectProcesses.All(rule => !rule.Contains(':'))), "ipv6 is not compiled");

        // Different servers with the same application are a conflict.
        var conflicting = new RoutingListsDocument
        {
            Enabled = true,
            Lists =
            {
                new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "A", Server = "vpn:" + FirstId, Enabled = true, Apps = { "chat.exe" } },
                new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "B", Server = "vpn:" + SecondId, Enabled = true, Apps = { "chat.exe" } }
            }
        };
        Check(Throws<InvalidDataException>(() => RoutingListsCompiler.Validate(Config(), conflicting)), "apps conflict is rejected");
        conflicting.Lists[1].Apps = new List<string> { "other.exe" };
        RoutingListsCompiler.Validate(Config(), conflicting);
        conflicting.Lists[0].Server = "vpn:" + FirstId;
        conflicting.Lists[1].Server = "vpn:" + FirstId;
        conflicting.Lists[0].Apps = new List<string> { "chat.exe" };
        conflicting.Lists[1].Apps = new List<string> { "chat.exe", "other.exe" };
        RoutingListsCompiler.Validate(Config(), conflicting);
        conflicting.Enabled = false;
        conflicting.Lists[1].Server = "vpn:" + SecondId;
        conflicting.Lists[0].Apps = new List<string> { "chat.exe" };
        conflicting.Lists[1].Apps = new List<string> { "chat.exe" };
        RoutingListsCompiler.Validate(Config(), conflicting);
        conflicting.Enabled = true;
        Check(Throws<InvalidDataException>(() => RoutingListsCompiler.Validate(Config(), conflicting)), "conflict returns when enabled");

        // Overlapping ranges and covering domains are rejected, equal ones produce exact conflicts.
        var overlap = new RoutingListsDocument
        {
            Enabled = true,
            Lists =
            {
                new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "A", Server = "vpn:" + FirstId, Enabled = true,
                    Ipv4 = { "8.8.9.0/24" }, Domains = { "*.openai.com" } },
                new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "B", Server = "vpn:" + SecondId, Enabled = true,
                    Ipv4 = { "8.8.9.128/25" }, Domains = { "chat.openai.com" } }
            }
        };
        var conflicts = RoutingListsCompiler.Conflicts(overlap, Config().Servers);
        Check(conflicts.Count == 1 && !conflicts[0].Exact && conflicts[0].Count == 2, "range and wildcard overlaps are detected");

        // Domains are compared normalized: a non-canonical draft must not slip through the gates.
        var mixedCase = new RoutingListsDocument
        {
            Enabled = true,
            Lists =
            {
                new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "A", Server = "vpn:" + FirstId, Enabled = true,
                    Domains = { "live.example.org" } },
                new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "B", Server = "vpn:" + SecondId, Enabled = true,
                    Domains = { "LIVE.Example.org" } }
            }
        };
        Check(RoutingListsCompiler.Conflicts(mixedCase, Config().Servers).Count == 1,
            "domains are compared after normalization");

        // Duplicate ProfileId makes the binding ambiguous.
        var duplicate = Config();
        duplicate.Servers[1].ProfileId = FirstId;
        Check(Throws<InvalidDataException>(() => RoutingListsCompiler.Validate(duplicate, new RoutingListsDocument
        {
            Enabled = true,
            Lists = { new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "x", Server = "vpn:" + FirstId, Enabled = true } }
        })), "duplicate ProfileId is rejected");

        // Schema is rejected through ClientConfigCodec as well.
        Check(Throws<InvalidDataException>(() => ClientConfigCodec.Decode(
            """{"protocol":2,"routing_lists":{"version":2,"enabled":true,"seeded":true,"lists":[],"ordinary":[]},"servers":[]}""", out _)),
            "bad routing_lists version is rejected");
        Check(Throws<InvalidDataException>(() => ClientConfigCodec.Decode(
            """{"protocol":2,"routing_lists":{"version":1,"enabled":"true","seeded":true,"lists":[],"ordinary":[]},"servers":[]}""", out _)),
            "non-boolean enabled is rejected");
        Check(ClientConfigCodec.Decode(
            """{"protocol":2,"servers":[],"routing_lists":{"version":1,"enabled":false,"seeded":false,"lists":[],"ordinary":[]}}""", out _)
            .RoutingLists is { Enabled: false }, "a disabled library decodes");
        await Task.CompletedTask;
    }

    private static async Task CheckSeedAndRestoreAsync()
    {
        var applied = Config();
        var seeded = RoutingListsCompiler.Seed(applied);
        Check(seeded.Enabled && seeded.Seeded, "seed enables the mode");        Check(seeded.Lists.Count == 2 && seeded.Lists.All(list => list.Server is { } key && key.StartsWith("vpn:")),
            "one bound list per server");
        Check(seeded.Lists.Any(list => list.Name == "Стокгольм") && seeded.Lists.Any(list => list.Name == "Хельсинки"),
            "lists use server names");
        Check(seeded.Lists.All(list => list.Enabled), "servers with rules get enabled lists");
        var empty = new ClientConfig { Servers = { new ServerEntry { ProfileId = FirstId, ServerIp = "empty.example.net" } } };
        Check(!RoutingListsCompiler.Seed(empty).Lists[0].Enabled, "an empty server seeds a disabled list");

        var config = Config();
        var compiled = RoutingListsCompiler.Clone(seeded);
        RoutingListsCompiler.Compile(config, compiled, null);
        Check(config.Servers[0].RedirectProcesses.SequenceEqual(new[] { "original.exe" }), "seed compiles back to the same rules");
        Check(config.Servers[1].RedirectDomains.SequenceEqual(new[] { "backup.example.org" }), "second server keeps its rules");

        // Disabling restores the ordinary set from the applied library.
        var disabled = RoutingListsCompiler.Clone(seeded);
        disabled.Enabled = false;
        var restored = Config();
        RoutingListsCompiler.Compile(restored, disabled, seeded);
        for (int index = 0; index < applied.Servers.Count; index++)
        {
            Check(restored.Servers[index].RedirectProcesses.SequenceEqual(applied.Servers[index].RedirectProcesses), "disabling restores processes");
            Check(restored.Servers[index].RedirectIps.SequenceEqual(applied.Servers[index].RedirectIps), "disabling restores addresses");
            Check(restored.Servers[index].RedirectDomains.SequenceEqual(applied.Servers[index].RedirectDomains), "disabling restores domains");
        }
        Check(RoutingListsCompiler.SameList(seeded.Lists[0], seeded.Lists[0]), "same list equals itself");
        Check(!RoutingListsCompiler.SameList(seeded.Lists[0], seeded.Lists[1]), "different lists are not equal");
        Check(RoutingListsCompiler.IsPending(seeded, null, seeded.Lists[0].Id), "a list absent from the applied library is pending");

        // Legacy ordinary rules with non-public ranges stay routable after enabling lists.
        var legacy = Config();
        legacy.Servers[0].RedirectIps = new List<string> { "192.0.2.1" };
        legacy.Servers[0].RedirectDomains = new List<string> { "LIVE.Example.org" };
        var legacySeed = RoutingListsCompiler.Seed(legacy);
        var legacyList = legacySeed.Lists.Single(list => list.Server == "vpn:" + FirstId);
        Check(legacyList.Ipv4.SequenceEqual(new[] { "192.0.2.1" }), "non-public ranges are kept in the list");
        Check(legacyList.Domains.SequenceEqual(new[] { "live.example.org" }), "seed canonicalizes domains");
        Check(legacySeed.Ordinary.Single(rules => rules.Server == "vpn:" + FirstId).Ipv4.Contains("192.0.2.1"),
            "non-public ranges are preserved in the inactive set");
        var legacyCompiled = Config();
        legacyCompiled.Servers[0].RedirectIps = new List<string> { "192.0.2.1" };
        RoutingListsCompiler.Compile(legacyCompiled, legacySeed, null);
        Check(legacyCompiled.Servers[0].RedirectIps.SequenceEqual(new[] { "192.0.2.1" }),
            "enabling lists keeps the non-public range");
        var legacyRestored = Config();
        legacyRestored.Servers[0].RedirectIps = new List<string> { "192.0.2.1" };
        var legacyDisabled = RoutingListsCompiler.Clone(legacySeed);
        legacyDisabled.Enabled = false;
        RoutingListsCompiler.Compile(legacyRestored, legacyDisabled, legacySeed);
        Check(legacyRestored.Servers[0].RedirectIps.SequenceEqual(new[] { "192.0.2.1" }),
            "disabling lists restores the non-public range exactly");

        // Overlapping ordinary servers keep working in ordinary mode; only enabling lists is refused.
        var overlapping = Config();
        overlapping.Servers[1].RedirectIps = new List<string> { "8.8.9.7" };
        var overlappingSeed = RoutingListsCompiler.Seed(overlapping);
        overlappingSeed.Enabled = false;
        RoutingListsCompiler.Validate(overlapping, overlappingSeed);
        RoutingListsCompiler.Compile(overlapping, overlappingSeed, null);
        Check(overlapping.Servers[1].RedirectIps.SequenceEqual(new[] { "8.8.9.7" }),
            "a disabled library leaves ordinary rules untouched");
        overlappingSeed.Enabled = true;
        Check(Throws<InvalidDataException>(() => RoutingListsCompiler.Validate(overlapping, overlappingSeed)),
            "enabling overlapping servers is refused with a clear error");

        // Seed never drops unparsable legacy rules silently.
        var invalid = Config();
        invalid.Servers[0].RedirectDomains = new List<string> { "bad domain" };
        bool droppedReported = false;
        try { RoutingListsCompiler.Seed(invalid); }
        catch (InvalidDataException error) { droppedReported = error.Message.Contains("bad domain"); }
        Check(droppedReported, "seed reports rules it cannot transfer");

        // Private ranges are editable, like they are routable in ordinary mode.
        var editable = new RoutingListsViewModel();
        editable.Enable(Config());
        var requiredList = editable.Lists.Single(list => list.Server == "vpn:" + FirstId);
        var added = editable.SaveEntries(requiredList.Id, RedirectKind.Ip, new[] { "192.0.2.1" }, Config().Servers);
        Check(added.Count == 0 && requiredList.Ipv4.Contains("192.0.2.1"), "a private range can be added to a list");
        var replaced = editable.ReplaceHosts(requiredList.Id, new[] { "192.0.2.1" }, Config().Servers);
        Check(replaced.Count == 0 && requiredList.Ipv4.SequenceEqual(new[] { "192.0.2.1" }),
            "a private range can replace the host set");

        // Pending draft edits survive detach/remap and are not overwritten by the applied library.
        var pending = new RoutingListsViewModel();
        var appliedLibrary = RoutingListsCompiler.Seed(Config());
        pending.Enable(Config());
        pending.Accept(appliedLibrary);
        var pendingList = pending.Draft!.Lists.Single(list => list.Server == "vpn:" + FirstId);
        pending.Rename(pendingList.Id, "renamed-draft");
        pending.DetachServer("vpn:" + FirstId);
        Check(pending.Draft.Lists.Single(list => list.Id == pendingList.Id) is { Name: "renamed-draft", Server: null },
            "detach keeps pending list edits");
        Check(pending.Applied!.Lists.Single(list => list.Id == pendingList.Id).Server == "vpn:" + FirstId,
            "detach does not touch the applied library");
        pending.RemapServer("vpn:" + SecondId, "vpn:remapped");
        Check(pending.Draft.Lists.Any(list => list.Server == "vpn:remapped"), "remap follows the pending draft");
        Check(pending.Applied.Lists.Any(list => list.Server == "vpn:" + SecondId), "remap does not touch applied");

        // Per-list caps: 10 001 entries must fail with the server-specific text, not the generic schema error.
        var limited = new RoutingListsViewModel();
        limited.Enable(Config());
        var limitedList = limited.Lists.Single(list => list.Server == "vpn:" + FirstId);
        var tooMany = Enumerable.Range(0, 10001).Select(index => $"rule{index}.example.com").ToArray();
        string saveFailure = FailureMessage(() => limited.SaveEntries(limitedList.Id, RedirectKind.Domain, tooMany, Config().Servers));
        Check(saveFailure.Contains("больше 10 000") && saveFailure.Contains("Домены") && saveFailure.Contains("Стокгольм"),
            "SaveEntries enforces the per-list cap with a specific message");
        string replaceFailure = FailureMessage(() => limited.ReplaceHosts(limitedList.Id, tooMany, Config().Servers));
        Check(replaceFailure.Contains("больше 10 000") && replaceFailure.Contains("Домены") && replaceFailure.Contains("Стокгольм"),
            "ReplaceHosts enforces the per-list cap with a specific message");
        await Task.CompletedTask;
    }

    private static Task CheckEmptyOrdinaryAndSeedFailureAsync()
    {
        var applied = Config();
        var library = RoutingListsCompiler.Seed(applied);
        library.Enabled = true;
        library.Seeded = true;
        library.Ordinary.Clear();
        applied.RoutingLists = library;
        var view = new RoutingListsViewModel();
        view.RestoreDraft(library);
        view.Enable(applied);
        Check(view.Draft!.Ordinary.Count == 0, "an empty Ordinary list is valid for an applied library");

        var invalid = Config();
        invalid.Servers[0].RedirectDomains = new List<string> { "bad domain" };
        var failing = new RoutingListsViewModel();
        bool threw = false;
        try { failing.Enable(invalid); }
        catch (InvalidDataException error) { threw = error.Message.Contains("bad domain"); }
        Check(threw && failing.Draft == null, "seed failure leaves the draft untouched");
        Check(!failing.IsEnabled, "seed failure leaves the lists toggle off");

        var limitView = new RoutingListsViewModel();
        limitView.Enable(Config());
        var limitList = limitView.Draft!.Lists.First();
        limitList.Apps = Enumerable.Range(0, RoutingListsCompiler.MaxEntries)
            .Select(index => $"app{index}.exe").ToList();
        bool limit = false;
        try { limitView.ReplaceEntry(limitList.Id, RedirectKind.Process, "missing.exe", "new.exe", Config().Servers); }
        catch (InvalidDataException) { limit = true; }
        Check(limit, "ReplaceEntry enforces the final entry limit");
        return Task.CompletedTask;
    }

    private static Task CheckServerChangeTransactionAsync()
    {
        string a = new('a', 32), b = new('b', 32), c = new('c', 32), d = new('d', 32);
        var rows = new[]
        {
            new ServerEntry { ProfileId = a, ServerIp = "8.8.8.8", ConnectionName = "A" },
            new ServerEntry { ProfileId = b, ServerIp = "9.9.9.9", ConnectionName = "B" },
            new ServerEntry { ProfileId = c, ServerIp = "1.1.1.1", ConnectionName = "C" },
            new ServerEntry { ProfileId = d, ServerIp = "2.2.2.2", ConnectionName = "D" },
        };
        var listA = new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "A", Server = "vpn:" + a,
            Enabled = false, Apps = { "one.exe" }, Domains = { "d.example" } };
        var listB = new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "B", Server = "vpn:" + b,
            Enabled = true, Apps = { "one.exe" } };
        var listC = new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "C", Server = "vpn:" + c,
            Enabled = true, Domains = { "d.example" } };
        var library = new RoutingListsDocument { Version = 1, Enabled = true, Seeded = true };
        library.Lists.AddRange(new[] { listA, listB, listC });
        var view = new RoutingListsViewModel();
        view.RestoreDraft(library);
        var partial = view.ResolveServerChange(listA.Id, "vpn:" + d,
            new[] { new RoutingListsViewModel.ServerFix(RoutingListsViewModel.ServerFixKind.DisableOther, listB.Id) }, rows);
        Check(partial.Count > 0, "a remaining conflict must block the server move");
        Check(view.Draft!.Lists.Single(item => item.Id == listA.Id).Server == "vpn:" + a &&
              view.Draft.Lists.Single(item => item.Id == listB.Id).Enabled,
            "a partial server resolution must not write anything");
        var completed = view.ResolveServerChange(listA.Id, "vpn:" + d, new[]
        {
            new RoutingListsViewModel.ServerFix(RoutingListsViewModel.ServerFixKind.DisableOther, listB.Id),
            new RoutingListsViewModel.ServerFix(RoutingListsViewModel.ServerFixKind.DisableOther, listC.Id),
        }, rows);
        Check(completed.Count == 0, "resolving every conflict must succeed");
        Check(view.Draft!.Lists.Single(item => item.Id == listA.Id) is { Enabled: true } moved &&
              moved.Server == "vpn:" + d &&
              !view.Draft.Lists.Single(item => item.Id == listB.Id).Enabled &&
              !view.Draft.Lists.Single(item => item.Id == listC.Id).Enabled,
            "the completed server move is published once");
        return Task.CompletedTask;
    }

    private static async Task CheckDetachAndRemapAsync()
    {
        var library = new RoutingListsDocument
        {
            Enabled = true,
            Lists =
            {
                new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "A", Server = "vpn:" + FirstId, Enabled = true },
                new RouteList { Id = Guid.NewGuid().ToString("D"), Name = "B", Server = "vpn:" + SecondId, Enabled = true }
            },
            Ordinary =
            {
                new OrdinaryRules { Server = "vpn:" + FirstId, Apps = { "first.exe" } },
                new OrdinaryRules { Server = "vpn:" + SecondId, Apps = { "second.exe" } }
            }
        };
        RoutingListsCompiler.DetachServer(library, "vpn:" + FirstId);
        Check(library.Lists[0].Server == null && library.Lists[1].Server == "vpn:" + SecondId, "detach clears one binding");
        Check(library.Ordinary.Count == 1 && library.Ordinary[0].Server == "vpn:" + SecondId, "detach removes the ordinary record");
        RoutingListsCompiler.RemapServer(library, "vpn:" + SecondId, "vpn:" + FirstId);
        Check(library.Lists[1].Server == "vpn:" + FirstId && library.Ordinary[0].Server == "vpn:" + FirstId,
            "remap moves both lists and ordinary");
        await Task.CompletedTask;
    }

    private static async Task CheckDraftAndApplyAsync(string directory)
    {
        var settings = new ClientConfigService(Path.Combine(directory, "routing-lists.json"));
        var applied = Config();
        await settings.SaveAsync(applied);
        var runtime = new Runtime(ServiceControllerStatus.Running, settings);
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        var model = new MainViewModel(runtime, settings, dialogs, new Profiles());
        await model.Initialization;
        model.Lists.Enable(await settings.LoadAsync());
        var draftPath = settings.ConfigFilePath + ".draft.json";
        Check(File.Exists(draftPath), "enabling lists creates a draft instead of writing config.json");
        Check((await settings.LoadAsync()).RoutingLists == null, "config.json is unchanged before Apply");
        // A restart before Apply must keep the prepared draft file and restore it into the view model.
        var restarted = new MainViewModel(new Runtime(ServiceControllerStatus.Running, settings), settings, dialogs, new Profiles());
        await restarted.Initialization;
        Check(File.Exists(draftPath), "restart must not delete the prepared draft");
        Check(restarted.Lists.Draft is { Enabled: true } && restarted.Lists.Draft.Lists.Count == 2,
            "restart restores the lists draft");

        // Apply writes routing_lists and compiled rules together.
        Check(await model.SaveAndApplyConfigurationAsync(), "apply failed");
        var written = await settings.LoadAsync();
        Check(written.RoutingLists is { Enabled: true, Seeded: true } && written.RoutingLists.Lists.Count == 2,
            "apply writes the library");
        Check(written.Servers[0].RedirectProcesses.SequenceEqual(new[] { "original.exe" }) &&
            written.Servers[1].RedirectDomains.SequenceEqual(new[] { "backup.example.org" }),
            "apply writes the compiled union");
        Check(!File.Exists(draftPath), "apply clears the draft");

        // A restart after Apply must keep the mode and the library; the next Apply must not drop it.
        var afterRestart = new MainViewModel(new Runtime(ServiceControllerStatus.Running, settings), settings, dialogs, new Profiles());
        await afterRestart.Initialization;
        Check(afterRestart.Lists.IsEnabled && afterRestart.Lists.Draft is { Seeded: true } &&
            afterRestart.Lists.Draft.Lists.Count == 2, "restart keeps lists mode and library");
        Check(await afterRestart.SaveAndApplyConfigurationAsync(), "apply after restart failed");
        var afterRestartConfig = await settings.LoadAsync();
        Check(afterRestartConfig.RoutingLists is { Enabled: true } && afterRestartConfig.RoutingLists.Lists.Count == 2,
            "apply after restart does not drop the library");

        // v1 exchange is refused in lists mode on this platform too.
        var package = new UserPackage("windows", new List<SharedServer>
        {
            new("11111111-1111-4111-8111-111111111111", "Row", "8.8.8.8", 12000, 12000,
                new List<string>(), new List<string>(), new List<string>(), null)
        }, null);
        bool importRefused = false;
        try { await UserPackageExchange.PlanAsync(afterRestartConfig, package, false, false, _ => Task.FromResult("")); }
        catch (InvalidDataException error) { importRefused = error.Message == RoutingListsCompiler.OrdinaryImportRequired; }
        Check(importRefused, "v1 import is refused while lists mode is applied");
        bool exportRefused = false;
        try
        {
            await UserPackageExchange.ExportAsync(afterRestartConfig, new List<ServerEntry>(), new List<ServerEntry>(),
                false, _ => Task.FromResult(""));
        }
        catch (InvalidDataException error) { exportRefused = error.Message == RoutingListsCompiler.ListsExportUnavailable; }
        Check(exportRefused, "lists export is refused until v2");

        // A pending change keeps config.json untouched until the next Apply.
        var secondList = written.RoutingLists!.Lists.Single(list => list.Server == "vpn:" + SecondId);
        var listId = secondList.Id;
        // Gates compare normalized domains: a non-canonical draft value must still be detected.
        var pendingList = model.Lists.Find(listId)!;
        pendingList.Domains.Add("LIVE.Example.org");
        Check(model.Lists.SetListEnabled(listId, true, written.Servers).Count > 0,
            "gate 1 compares domains after normalization");
        pendingList.Domains.Remove("LIVE.Example.org");
        model.Lists.SetListEnabled(listId, false, written.Servers);
        Check((await settings.LoadAsync()).RoutingLists!.Lists.Single(list => list.Id == listId).Enabled,
            "disabling a list did not change config.json before Apply");
        Check(await model.SaveAndApplyConfigurationAsync(), "second apply failed");
        var disabledSecond = (await settings.LoadAsync()).Servers.Single(server => server.ProfileId == SecondId);
        Check(disabledSecond.RedirectProcesses.Count == 0, "a disabled list is not compiled");

        // A conflict blocks Apply and leaves the file untouched.
        var draftBefore = await File.ReadAllTextAsync(settings.ConfigFilePath);
        var conflicting = model.Lists.Find(listId)!;
        conflicting.Apps.Add("original.exe");
        conflicting.Enabled = true;
        Check(model.Lists.ConflictsFor(listId, written.Servers).Count > 0, "the conflict is visible before Apply");
        Check(!await model.SaveAndApplyConfigurationAsync(), "conflicting Apply must fail");
        Check(await File.ReadAllTextAsync(settings.ConfigFilePath) == draftBefore, "failed Apply leaves config.json untouched");
        Check(!string.IsNullOrEmpty(model.ApplyPreparedError), "failed Apply reports an error");
        conflicting.Apps.Remove("original.exe");

        // Disabling the mode restores ordinary rules and keeps the library.
        model.Lists.Disable();
        Check(await model.SaveAndApplyConfigurationAsync(), "disable apply failed");
        var restored = await settings.LoadAsync();
        Check(restored.RoutingLists is { Enabled: false } && restored.RoutingLists.Lists.Count == 2,
            "disabling keeps the library");
        Check(restored.Servers[0].RedirectProcesses.SequenceEqual(new[] { "original.exe" }) &&
            restored.Servers[1].RedirectProcesses.SequenceEqual(new[] { "backup.exe" }),
            "disabling restores the ordinary rules");
        model.Lists.Enable(restored);
        Check(model.Lists.Draft!.Seeded && model.Lists.Draft.Lists.Count == 2, "re-enabling does not reseed");
    }

    private static async Task CheckPendingDraftRemovalAsync(string directory)
    {
        var settings = new ClientConfigService(Path.Combine(directory, "routing-lists-remove.json"));
        await settings.SaveAsync(Config());
        var runtime = new Runtime(ServiceControllerStatus.Running, settings);
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        var model = new MainViewModel(runtime, settings, dialogs, new Profiles());
        await model.Initialization;
        model.Lists.Enable(await settings.LoadAsync());
        Check(await model.SaveAndApplyConfigurationAsync(), "preparing an applied library for removal failed");

        var pending = model.Lists.Draft!.Lists.Single(list => list.Server == "vpn:" + FirstId);
        model.Lists.Rename(pending.Id, "pending-name");
        var draftPath = settings.ConfigFilePath + ".draft.json";
        Check(File.Exists(draftPath), "pending edits did not create a draft file");

        var tab = model.Servers.Single(server => server.ProfileId == FirstId);
        Check(await model.RemoveLocalProfileAsync(tab, hasManagement: false), "profile removal failed");
        var draftList = model.Lists.Draft!.Lists.Single(list => list.Id == pending.Id);
        Check(draftList is { Name: "pending-name", Server: null }, "removal lost the pending name or kept the binding");
        var appliedList = model.Lists.Applied!.Lists.Single(list => list.Id == pending.Id);
        Check(appliedList.Server == null && appliedList.Name == "Стокгольм", "removal touched the applied library incorrectly");
        Check(model.Lists.IsPending(pending.Id), "removal did not keep the pending state");

        var disk = await settings.LoadAsync();
        Check(disk.Servers.All(server => server.ProfileId != FirstId), "profile stayed in config.json");
        Check(disk.RoutingLists!.Lists.Single(list => list.Id == pending.Id).Server == null,
            "config.json kept the removed profile binding");
        Check(File.Exists(draftPath) && (await File.ReadAllTextAsync(draftPath)).Contains("pending-name"),
            "removal discarded the pending draft file");
    }

    private static string FailureMessage(Action action)
    {
        try { action(); return ""; }
        catch (Exception error) { return error.Message; }
    }

    private static ClientConfig Config() => new()
    {
        PrimaryProfileId = FirstId,
        Servers =
        {
            new ServerEntry
            {
                ProfileId = FirstId, ServerIp = "first.example.net", ConnectionName = "Стокгольм",
                RedirectProcesses = { "original.exe" }, RedirectDomains = { "live.example.org" }, RedirectIps = { "8.8.9.7" }
            },
            new ServerEntry
            {
                ProfileId = SecondId, ServerIp = "second.example.net", ConnectionName = "Хельсинки",
                RedirectProcesses = { "backup.exe" }, RedirectDomains = { "backup.example.org" }, RedirectIps = { "9.9.9.7" }
            }
        }
    };

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public class Dialogs : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.ReturnType == typeof(bool) ? true : null;
    }

    private sealed class Runtime(ServiceControllerStatus status, ClientConfigService config) : ILocalServiceManager
    {
        public List<ClientConfig> Applied { get; } = [];
        public ServiceControllerStatus? GetStatus() => status;
        public async Task<bool> HasAppliedConfigurationAsync(string path, string revision) =>
            status == ServiceControllerStatus.Running && (await config.ReadSnapshotAsync()).Revision == revision;
        public void Start() => status = ServiceControllerStatus.Running;
        public void Stop() => status = ServiceControllerStatus.Stopped;
        public Task StopAsyncForTest() { Stop(); return Task.CompletedTask; }
        public void ReloadConfig() => throw new InvalidOperationException("reload didn't check for acknowledgement");
        public async Task ReloadAndWaitForAppliedConfigurationAsync(string configPath, string revision, CancellationToken token)
        {
            var snapshot = await config.ReadSnapshotAsync();
            Check(snapshot.Revision == revision, "sent wrong revision");
            Applied.Add(snapshot.Config);
        }
    }

    private sealed class Profiles : IClientProfileAccess
    {
        public Task<string> GetStatusAsync(string id) => Task.FromResult("ready");
        public Task<string> ImportNewAsync(string value, IReadOnlyList<string> known) => throw new InvalidOperationException();
    }
}
