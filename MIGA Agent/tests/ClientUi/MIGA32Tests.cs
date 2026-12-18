using System.IO;
using System.Reflection;
using System.ServiceProcess;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

internal static class MIGA32Tests
{
    internal static async Task RunAsync(string directory)
    {
        CheckProjection();
        await CheckImmediateMetadataAsync(directory);
        await CheckLogLevelAndDraftIsolationAsync(directory);
        await CheckNeutralRemovalAsync(directory);
        CheckActivationInvariants();
        await CheckDisableBlockedAsync(directory);
        await CheckAppliedNetworkCacheAsync(directory);
        Console.WriteLine("MIGA-32: network projection, immediate profile/log metadata, neutral removal, draft isolation and reopen passed");
    }

    private static void CheckProjection()
    {
        var id = new string('a', 32);
        var baseline = new ClientConfig
        {
            RoutingMode = "split", PrimaryProfileId = id,
            RuleLists = [new("l1", "Рабочие", ["app.example"], [], [])],
            Servers = [new ServerEntry { ProfileId = id, ConnectionName = "Старое имя", ServerIp = "old.example",
                RedirectDomains = ["work.example"], ControlPorts = new PortRange { Start = 41000, End = 41010 } }]
        };
        var renamed = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        renamed.LogLevel = "debug";
        renamed.Servers[0].ConnectionName = "Новое имя";
        renamed.Servers[0].PackageImportSources = ["source"];
        renamed.Servers[0].LocalAdminOnly = true;
        renamed.RuleLists = [renamed.RuleLists[0] with { Name = "Другое имя списка" }];
        Check(NetworkEditorPlan.NetworkEquals(baseline, renamed), "metadata changed the network projection");
        Check(NetworkEditorPlan.Describe(baseline, renamed).Count == 0, "metadata produced pending changes");

        var mss = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        mss.TunnelMaxMss = 1320;
        Check(!NetworkEditorPlan.NetworkEquals(baseline, mss), "MSS was not included in the network projection");
        Check(NetworkEditorPlan.Describe(baseline, mss).Any(item => item.Text.StartsWith("TCP MSS")) &&
            NetworkEditorPlan.Describe(baseline, mss).All(item => !item.Text.Contains("секрет", StringComparison.OrdinalIgnoreCase)),
            "MSS did not produce a human readable pending change");

        var rules = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        rules.RuleLists = [rules.RuleLists[0] with { Domains = ["changed.example"] }];
        Check(!NetworkEditorPlan.NetworkEquals(baseline, rules), "rule-list content was not included in the network projection");

        var active = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        active.Servers[0].Enabled = false;
        Check(NetworkEditorPlan.Describe(baseline, active).Any(item => item.Key.StartsWith("enabled:")),
            "profile activity did not produce a pending change");
        Check(NetworkEditorPlan.Describe(baseline, baseline).Count == 0, "equal documents produced pending changes");
    }

    private static async Task CheckImmediateMetadataAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "immediate-rename");
        var runtime = new Runtime(store, ServiceControllerStatus.Running);
        var dialogs = DispatchProxy.Create<IDialogService, Decisions>();
        var model = new MainViewModel(runtime, store, dialogs);
        await model.Initialization;
        var tab = model.Servers.Single();
        var before = await store.ReadSnapshotAsync();
        int starts = runtime.Starts, stops = runtime.Stops, applied = runtime.Applied;

        model.TunnelMaxMss = "1320";
        Check(model.HasUnsavedNetworkDraft && model.HasPendingVpnChanges && model.NeedsCloseConfirmation &&
            model.WindowTitle == "MIGA (изменено)", "network draft was not visible in state/title");
        await model.RenameProfileImmediatelyAsync(tab, "Рабочий профиль");
        var after = await store.ReadSnapshotAsync();
        Check(after.Revision != before.Revision && after.Config.Servers.Single().ConnectionName == "Рабочий профиль" &&
            after.Config.TunnelMaxMss == before.Config.TunnelMaxMss && tab.ConnectionName == "Рабочий профиль",
            "rename was not persisted immediately or captured the network draft");
        Check(model.NeedsCloseConfirmation && model.PendingChanges.Any(item => item.Text.StartsWith("TCP MSS")) &&
            model.PendingChanges.All(item => !item.Text.Contains("Рабочий профиль", StringComparison.Ordinal)) &&
            runtime.Starts == starts && runtime.Stops == stops && runtime.Applied == applied,
            "rename polluted the network pending list or touched the tunnel");

        model.TunnelMaxMss = before.Config.TunnelMaxMss.ToString();
        Check(!model.HasUnsavedNetworkDraft && !model.HasPendingVpnChanges && !model.NeedsCloseConfirmation &&
            model.WindowTitle == "MIGA" && model.PendingChanges.Count == 0 && !model.ApplyConfigurationCommand.CanExecute(null),
            "reverting the last network draft did not clear Apply/title/close prompt");

        var reopened = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await reopened.Initialization;
        Check(reopened.Servers.Single().ConnectionName == "Рабочий профиль" && !reopened.HasPendingVpnChanges &&
            !reopened.NeedsCloseConfirmation && !reopened.ApplyConfigurationCommand.CanExecute(null),
            "persisted rename was lost or reappeared as pending after reopen");

        // A rename without a draft must not prompt on close.
        ((Decisions)(object)dialogs).CloseCalls = 0;
        var confirmModel = new MainViewModel(runtime, store, dialogs);
        await confirmModel.Initialization;
        await confirmModel.RenameProfileImmediatelyAsync(confirmModel.Servers.Single(), "Второе имя");
        Check(!confirmModel.NeedsCloseConfirmation && ((Decisions)(object)dialogs).CloseCalls == 0 &&
            (await store.LoadAsync()).Servers.Single().ConnectionName == "Второе имя",
            "a metadata-only rename still required a close decision");
    }

    private static async Task CheckLogLevelAndDraftIsolationAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "immediate-log");
        var runtime = new Runtime(store, ServiceControllerStatus.Running);
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        model.TunnelMaxMss = "1300";
        model.LogLevel = "warning";
        Check(model.LogLevelSaveTask is not null, "log-level immediate save was not scheduled");
        await model.LogLevelSaveTask!;
        Check((await store.LoadAsync()).LogLevel == "warning" && model.LogLevel == "warning" &&
            model.TunnelMaxMss == "1300" && model.PendingChanges.Any(item => item.Text.StartsWith("TCP MSS")) &&
            model.PendingChanges.All(item => !item.Text.Contains("журнал", StringComparison.OrdinalIgnoreCase)) &&
            runtime.Starts == 0 && runtime.Stops == 0 && runtime.Applied == 0,
            "immediate logging save lost the independent draft, required Apply or reloaded the service");
        model.TunnelMaxMss = "1400";
        Check(!model.HasPendingVpnChanges && !model.NeedsCloseConfirmation && !model.ApplyConfigurationCommand.CanExecute(null),
            "logging-only save left a pending network change");

        // Theme is an independent preference store and never enters network pending.
        model.SaveThemePreference = _ => { };
        model.SaveThemeImmediately(ThemePreference.Selected == "Dark" ? "Light" : "Dark");
        Check(!model.HasPendingVpnChanges && !model.NeedsCloseConfirmation && !model.ApplyConfigurationCommand.CanExecute(null),
            "theme save created network pending changes");
    }

    private static async Task<ClientConfigService> CreateStoreAsync(string directory, string name)
    {
        var store = new ClientConfigService(Path.Combine(directory, name + ".json"));
        var id = new string('a', 32);
        await store.SaveAsync(new ClientConfig
        {
            RoutingMode = "full", FullRoutingProfileId = id, PrimaryProfileId = id,
            Servers = [new ServerEntry { ProfileId = id, CredentialId = id, ConnectionName = "Исходное имя", ServerIp = "test.example" }]
        });
        return store;
    }

    private static async Task CheckNeutralRemovalAsync(string directory)
    {
        var store = new ClientConfigService(Path.Combine(directory, "neutral-remove.json"));
        var main = new string('a', 32);
        var unused = new string('b', 32);
        await store.SaveAsync(new ClientConfig
        {
            RoutingMode = "full", FullRoutingProfileId = main, PrimaryProfileId = main,
            Servers =
            [
                new ServerEntry { ProfileId = main, CredentialId = main, ConnectionName = "Рабочий", ServerIp = "work.example" },
                new ServerEntry { ProfileId = unused, CredentialId = unused, ConnectionName = "Резерв", ServerIp = "idle.example", Enabled = false }
            ]
        });
        var runtime = new Runtime(store, ServiceControllerStatus.Running);
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        var tab = model.Servers.Single(item => item.ProfileId == unused);
        int starts = runtime.Starts, stops = runtime.Stops, applied = runtime.Applied;
        model.TunnelMaxMss = "1300";
        Check(await model.RemoveLocalProfileAsync(tab, hasManagement: false), "neutral removal was refused");
        var saved = await store.ReadSnapshotAsync();
        Check(saved.Config.Servers.Count == 1 && saved.Config.Servers.Single().ProfileId == main &&
            model.Servers.Count == 1 && model.PendingChanges.Any(item => item.Text.StartsWith("TCP MSS")) &&
            runtime.Starts == starts && runtime.Stops == stops && runtime.Applied == applied,
            "neutral removal was not immediate, was not durable, disturbed another draft or touched the tunnel");
        model.DiscardNetworkDraft();
        Check((await store.LoadAsync()).Servers.Count == 1 && (await store.LoadAsync()).TunnelMaxMss == 1400 &&
            !model.HasPendingVpnChanges && model.Servers.Count == 1,
            "discarding the unrelated draft restored the immediately removed profile");

        // Enabled profiles are loaded by the Windows service and never qualify as neutral.
        var activeStore = await CreateStoreAsync(directory, "active-not-neutral");
        var activeModel = new MainViewModel(new Runtime(activeStore, ServiceControllerStatus.Stopped),
            activeStore, DispatchProxy.Create<IDialogService, Decisions>());
        await activeModel.Initialization;
        Check(await activeModel.RemoveLocalProfileAsync(activeModel.Servers.Single(), false), "affected removal did not enter the draft path");
        Check((await activeStore.LoadAsync()).Servers.Count == 1 && activeModel.HasUnsavedNetworkDraft && activeModel.NeedsCloseConfirmation,
            "an enabled profile was deleted immediately instead of entering the network draft");
    }

    private static void CheckActivationInvariants()
    {
        var a = new string('a', 32);
        var b = new string('b', 32);
        var baseline = new ClientConfig
        {
            RoutingMode = "split", PrimaryProfileId = a,
            Servers =
            [
                new ServerEntry { ProfileId = a, Enabled = true, ServerIp = "a.example" },
                new ServerEntry { ProfileId = b, Enabled = false, ServerIp = "b.example" }
            ]
        };
        var draft = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        draft.Servers[1].Enabled = true;
        draft.Servers[1].RedirectDomains = ["work.example"];
        draft.PrimaryProfileId = b;
        var reasons = NetworkInvariants.Reasons(baseline, draft, b);
        Check(reasons.Primary && reasons.RuleRefs.Count == 1 && !reasons.Base && reasons.DesiredEnabled,
            "PRIMARY+RULE did not activate the reserve");
        draft.Servers[1].RedirectDomains.Clear();
        Check(NetworkInvariants.Reasons(baseline, draft, b).DesiredEnabled, "PRIMARY was lost after removing RULE");
        draft.PrimaryProfileId = a;
        Check(!NetworkInvariants.Reasons(baseline, draft, b).DesiredEnabled, "stale autoactivation survived after reasons disappeared");
        Check(NetworkInvariants.Reasons(baseline, draft, b, manualOverride: true).DesiredEnabled,
            "manual activation was lost after auto reasons disappeared");
        var invalid = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        invalid.Servers[1].RedirectDomains = ["work.example"];
        Check(NetworkInvariants.Validate(invalid).Any(line => line.Contains("ссыл")), "rule on inactive server passed validator");
        invalid = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        invalid.PrimaryProfileId = b;
        Check(NetworkInvariants.Validate(invalid).Any(line => line.Contains("Основной сервер")), "inactive primary passed validator");
        invalid.Servers.RemoveAt(1);
        Check(NetworkInvariants.Validate(invalid).Any(line => line.Contains("отсутствующий")), "deleted primary passed validator");
    }

    private static async Task CheckDisableBlockedAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "disable-invariants");
        var config = await store.LoadAsync();
        var a = new string('a', 32);
        var b = new string('b', 32);
        config.Servers.Add(new ServerEntry { ProfileId = b, CredentialId = b, ConnectionName = "Резерв", ServerIp = "b.example", Enabled = false });
        await store.SaveAsync(config);
        var model = new MainViewModel(new Runtime(store, ServiceControllerStatus.Stopped), store,
            DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        var primary = model.Servers.Single(tab => tab.ProfileId == a);
        primary.Enabled = false;
        Check(primary.Enabled, "primary server was disabled");
        var reserve = model.Servers.Single(tab => tab.ProfileId == b);
        reserve.Enabled = true;
        Check(model.AssignRoutingRules(RedirectKind.Domain, reserve, [], "work.example", (_, _) => true, out _),
            "rule through reserve was rejected");
        reserve.Enabled = false;
        Check(reserve.Enabled, "rule-used server was disabled");
        reserve.RedirectDomains.Clear();
        reserve.Enabled = false;
        Check(!reserve.Enabled, "unused reserve could not be disabled after removing its rules");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public class Decisions : DispatchProxy
    {
        public int CloseCalls { get; set; }
        public UnsavedChangesDecision CloseDecision { get; set; } = UnsavedChangesDecision.Cancel;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IDialogService.ShowUnsavedChangesDialog)) { CloseCalls++; return CloseDecision; }
            if (method?.Name == nameof(IDialogService.ShowIssuesConfirmation)) return true;
            return method?.ReturnType == typeof(bool) ? true : null;
        }
    }

    private static async Task CheckAppliedNetworkCacheAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "applied-network");
        var runtime = new Runtime(store, ServiceControllerStatus.Stopped);
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        model.TunnelMaxMss = "1300";
        Check(await model.SaveAndApplyConfigurationAsync() && !model.HasAppliedLag, "initial Apply did not record applied network");
        var reopenDecisions = DispatchProxy.Create<IDialogService, Decisions>();
        ((Decisions)(object)reopenDecisions).CloseDecision = UnsavedChangesDecision.Save;
        var closing2 = new MainViewModel(runtime, store, reopenDecisions);
        await closing2.Initialization;
        closing2.TunnelMaxMss = "1320";
        Check(await closing2.ConfirmClosingAsync() && (await store.LoadAsync()).TunnelMaxMss == 1320,
            "save-on-close did not persist only the network");
        var reopened = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await reopened.Initialization;
        Check(reopened.HasAppliedLag && reopened.HasPendingVpnChanges && !reopened.HasUnsavedNetworkDraft &&
            !reopened.NeedsCloseConfirmation && reopened.PendingChanges.Any(item => item.Text.StartsWith("TCP MSS") && item.Source == PendingChangeSource.PersistedNotApplied) &&
            reopened.ApplyConfigurationCommand.CanExecute(null),
            "MSS saved on close disappeared from applied-lag after reopen");
        Check(await reopened.SaveAndApplyConfigurationAsync() && !reopened.HasAppliedLag && !reopened.HasPendingVpnChanges,
            "Apply saved did not converge applied network");
    }

    private sealed class Runtime(ClientConfigService config, ServiceControllerStatus status) : ILocalServiceManager
    {
        private ServiceControllerStatus _status = status;
        public int Applied { get; private set; }
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public string? AppliedMode { get; private set; }
        public ServiceControllerStatus? GetStatus() => _status;
        public void Start() { Starts++; _status = ServiceControllerStatus.Running; AppliedMode = config.LoadAsync().GetAwaiter().GetResult().RoutingMode; }
        public void Stop() { Stops++; _status = ServiceControllerStatus.Stopped; }
        public void ReloadConfig() => throw new InvalidOperationException();
        public async Task<bool> HasAppliedConfigurationAsync(string path, string revision) =>
            _status == ServiceControllerStatus.Running && (await config.ReadSnapshotAsync()).Revision == revision;
        public Task<string?> ReadAppliedRoutingModeAsync(string path) => Task.FromResult(AppliedMode);
        public async Task ReloadAndWaitForAppliedConfigurationAsync(string path, string revision, CancellationToken token)
        {
            Check((await config.ReadSnapshotAsync()).Revision == revision, "service received the wrong revision");
            Applied++;
            AppliedMode = (await config.LoadAsync()).RoutingMode;
        }
    }
}
