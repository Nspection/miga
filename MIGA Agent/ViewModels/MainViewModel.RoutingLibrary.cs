using System.IO;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    private RoutingState? _routingState;
    private RoutingChoices? _routingChoices;
    private ClientConfig? _plannedAppliedRouting;
    private RulePlan? _appliedRoutingPlan;

    private sealed record RoutingDraft(string Base, ClientConfig Config);

    private string RoutingDraftPath =>
        Path.Combine(UserStateDirectory.ForConfig(_configService.ConfigFilePath, create: false), "routing-draft.json");

    private static string RoutingDraftBase(ClientConfig config) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(NetworkEditorPlan.NetworkFingerprint(config))));

    private ClientConfig? LoadRoutingDraft(ClientConfig active)
    {
        try
        {
            string path = RoutingDraftPath;
            if (!File.Exists(path)) return null;
            var draft = System.Text.Json.JsonSerializer.Deserialize<RoutingDraft>(File.ReadAllText(path));
            if (draft == null || draft.Base != RoutingDraftBase(active)) return null;
            ClientConfigCodec.Validate(draft.Config);
            foreach (var row in draft.Config.Servers)
                if (active.Servers.FirstOrDefault(server => RuleProfileKey(server) == RuleProfileKey(row)) is { } saved)
                    row.ConnectionName = saved.ConnectionName;
            draft.Config.LogLevel = active.LogLevel;
            return draft.Config;
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or InvalidDataException)
        {
            _dialogService.ShowWarning("Черновик пересечений сохранён, но не удалось его прочитать. Рабочие маршруты сохранены.");
            return null;
        }
    }

    private void SaveRoutingDraft(ClientConfig draft, ClientConfig active)
    {
        string path = RoutingDraftPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(
                new RoutingDraft(RoutingDraftBase(active), draft)));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void ClearRoutingDraft()
    {
        try { File.Delete(RoutingDraftPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal RoutingChoices? StagedRoutingChoices => _routingChoices;
    internal IEnumerable<RoutingChoice> SavedActiveRoutingChoices => _effectiveConfig is { RoutingMode: "split" } saved
        ? (saved.Choices?.Items ?? []).Where(choice => choice.Lists == (saved.RoutingState?.Enabled ?? saved.RuleLists.Count > 0))
        : [];
    private ClientConfig? _confirmedRoutingAtOpen;
    private ClientConfigSnapshot? _confirmedRoutingSnapshot;

    private string DeferredRoutingBaselinePath =>
        Path.Combine(UserStateDirectory.ForConfig(_configService.ConfigFilePath, create: false), "deferred-routing-baseline.json");

    private async Task<(ClientConfigSnapshot? Confirmed, bool HasDeferredSnapshot)> ReadDeferredRoutingBaselineAsync(ClientConfigSnapshot disk)
    {
        var cached = _confirmedRoutingSnapshot;
        bool hasDeferredSnapshot = cached?.Revision is { } cachedRevision && cachedRevision != disk.Revision;
        try
        {
            if (cached?.Revision is { } revision && hasDeferredSnapshot &&
                await _localService.HasAppliedConfigurationAsync(_configService.ConfigFilePath, revision))
                return (cached, true);
            var baseline = await ClientConfigService.ReadSnapshotAsync(DeferredRoutingBaselinePath);
            if (baseline.Revision is not { } savedRevision || savedRevision == disk.Revision)
                return (null, hasDeferredSnapshot);
            // The snapshot signals deferral even if its bytes cannot be trusted for recovery.
            hasDeferredSnapshot = true;
            bool confirmed = await _localService.HasAppliedConfigurationAsync(_configService.ConfigFilePath, savedRevision);
            return (confirmed ? baseline : null, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read the deferred routing baseline: {0}", error.Message);
            return (null, hasDeferredSnapshot);
        }
    }

    private async Task<bool> SaveDeferredRoutingBaselineAsync(ClientConfigSnapshot baseline)
    {
        try
        {
            // Canonical configuration stores credential references. Do not copy arbitrary
            // input files or legacy configurations that may still contain access material.
            if (!ClientConfigService.HasCanonicalBytes(baseline) || baseline.OriginalBytes is not { } bytes)
                return false;
            string path = DeferredRoutingBaselinePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes);
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not save the deferred routing baseline: {0}", error.Message);
            return false;
        }
    }

    private void ClearDeferredRoutingBaseline()
    {
        try { File.Delete(DeferredRoutingBaselinePath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private ClientConfig? AppliedRoutingConfig => _confirmedRoutingAtOpen ?? _appliedNetwork ??
        (_localState == System.ServiceProcess.ServiceControllerStatus.Running ? null : _effectiveConfig);

    internal RulePlan? PlanAppliedRoutes()
    {
        var config = AppliedRoutingConfig;
        if (!ReferenceEquals(_plannedAppliedRouting, config))
        {
            _plannedAppliedRouting = config;
            _appliedRoutingPlan = config == null ? null : RulePlan.Create(config);
        }
        return _appliedRoutingPlan;
    }

    internal ClientConfig OverlapFallbackSnapshot()
    {
        var snapshot = RoutingSnapshot();
        var applied = AppliedRoutingConfig;
        UseRoutingFallbacks(snapshot, applied);
        return snapshot;
    }

    private static void UseRoutingFallbacks(ClientConfig desired, ClientConfig? baseline)
    {
        bool safe = baseline != null && RulePlan.Create(baseline).HasSafeRoutes;
        desired.WorkingRoutes = safe ? baseline!.WorkingRoutes : null;
        desired.WorkingDomainBlocks = safe ? baseline!.WorkingDomainBlocks : null;
    }

    internal async Task<bool> ApplyRoutingChoicesAsync(RoutingChoices choices,
        IReadOnlyDictionary<string, List<RulePlan.Fallback>>? shownFallbacks = null)
    {
        _routingChoices = choices;
        ListsChanged();
        bool success = await SaveAndApplyConfigurationAsync(reportRoutingErrors: false, shownFallbacks: shownFallbacks);
        if (!success && ApplyPreparedError.Length == 0)
            ApplyPreparedError = "Назначения остались в черновике. Прежние маршруты сохранены.";
        return success;
    }
    private bool _keepSplitAfterLastProfile;
    public bool HasRoutingLibrary => _routingState != null;
    public bool UsingRoutingLibrary => _routingState?.Enabled == true;
    public bool CanEditOrdinaryRules => !UsingRoutingLibrary;

    private void RestoreRoutingLibrary(ClientConfig config)
    {
        _keepSplitAfterLastProfile = config.KeepSplitAfterLastProfile;
        _routingState = config.RoutingState;
        _routingChoices = config.Choices;
        NotifyLibraryChanged();
    }

    private void NotifyLibraryChanged()
    {
        _routingOverviewPlan = null;
        OnPropertyChanged(nameof(HasRoutingLibrary));
        OnPropertyChanged(nameof(UsingRoutingLibrary));
        OnPropertyChanged(nameof(CanEditOrdinaryRules));
    }

    private void CaptureRoutingLibrary(ClientConfig config, bool includeRules)
    {
        config.KeepSplitAfterLastProfile = _keepSplitAfterLastProfile;
        if (includeRules)
        {
            config.RoutingState = _routingState;
            config.Choices = _routingChoices;
            config.WorkingRoutes = _effectiveConfig?.WorkingRoutes;
            config.WorkingDomainBlocks = _effectiveConfig?.WorkingDomainBlocks;
        }
    }

    internal void SwitchRoutingLibrary(bool enabled)
    {
        if (!CanInteractWithConfiguration || enabled == UsingRoutingLibrary) return;
        var config = CaptureClientConfig(validateMss: false);
        if (enabled && _routingState?.Seeded != true && config.RuleLists.Count == 0)
        {
            foreach (var server in config.Servers)
            {
                if (server.ProfileId == null || server.RequiresInvitation) continue;
                var id = UserPackageCodec.StableId("miga-list/seed/vpn:" + server.ProfileId);
                var name = string.IsNullOrWhiteSpace(server.ConnectionName) ? server.ServerIp : server.ConnectionName.Trim();
                var list = new RuleList(id, name,
                    RuleCatalog.Normalize(RedirectKind.Process, [.. server.RedirectProcesses]),
                    RuleCatalog.Normalize(RedirectKind.Domain, [.. server.RedirectDomains]),
                    RuleCatalog.Normalize(RedirectKind.Ip, [.. server.RedirectIps]));
                config.RuleLists.Add(list);
                server.Binding = new(false, new() { [id] = list.Count != 0 });
            }
        }
        config.RoutingState = new(1, enabled, true);
        ClientConfigCodec.Validate(config);
        var tabs = SavedClientProfiles.ToArray();
        for (int i = 0; i < tabs.Length; i++) tabs[i].RuleBinding = config.Servers[i].Binding;
        RuleLists = config.RuleLists;
        _routingState = config.RoutingState;
        _routingChoices = config.Choices;
        NotifyLibraryChanged();
        RecalculateConflicts();
        UpdatePendingEdits();
        NotifyHomeStatus();
    }
}
