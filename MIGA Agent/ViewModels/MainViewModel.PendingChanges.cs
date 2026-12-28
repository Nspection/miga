using System.IO;
using System.ServiceProcess;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string _applyPreparedError = "";

    private ClientConfig? _effectiveConfig;
    private bool _restoringEdits;
    private PendingEdits? _pendingOptions;
    private readonly Dictionary<string, ServerEntry> _ruleProfilesById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServerEntry> _ruleProfilesByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<ServerTabViewModel, (RuleProfileVersion Version, bool Changed)> _ruleComparisons = new();

    private readonly record struct RuleProfileVersion(long Rules, string? ProfileId, string? SharedId,
        string ServerIp, int PortStart, int PortEnd, string ConnectionName);

    internal string ClientLogPath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_configService.ConfigFilePath))!, "session.log");

    private sealed record OptionBases(int? Mss, string? Log, bool? Dns, string? Maximum);
    private sealed record PendingEdits(bool RulesChanged, string? Mss, string? Log, bool? Dns, OptionBases? Bases = null, string? Maximum = null)
    {
        public bool IsEmpty => !RulesChanged && Mss is null && Log is null && Dns is null && Maximum is null;
    }

    internal static string RuleProfileKey(ServerEntry entry) => !string.IsNullOrEmpty(entry.SharedId) ? "shared:" + entry.SharedId :
        !string.IsNullOrEmpty(entry.ProfileId) ? "vpn:" + entry.ProfileId :
        $"placeholder:{entry.ServerIp}:{entry.ControlPorts.Start}:{entry.ControlPorts.End}:{entry.ConnectionName}";

    private ServerEntry? FindRuleProfile(ServerEntry row)
    {
        if (row.ProfileId is { Length: > 0 } id && _ruleProfilesById.TryGetValue(id, out var profile))
            return profile;
        return _ruleProfilesByKey.GetValueOrDefault(RuleProfileKey(row));
    }

    private bool HasRuleChanges(ServerTabViewModel tab)
    {
        var version = new RuleProfileVersion(tab.RulesVersion, tab.ProfileId, tab.SharedId,
            tab.ServerIp, tab.ControlPortsStart, tab.ControlPortsEnd, tab.ConnectionName);
        if (_ruleComparisons.TryGetValue(tab, out var comparison) && comparison.Version == version)
            return comparison.Changed;

        var entry = tab.ToServerEntry();
        bool changed = FindRuleProfile(entry) is { } previous &&
            (!RulesEqual(previous.RedirectProcesses, entry.RedirectProcesses) ||
             !RulesEqual(previous.RedirectDomains, entry.RedirectDomains) ||
             !RulesEqual(previous.RedirectIps, entry.RedirectIps));
        _ruleComparisons[tab] = (version, changed);
        return changed;
    }

    private static bool RulesEqual(IReadOnlyCollection<string> left, IReadOnlyCollection<string> right) =>
        left.Count == right.Count && left.Order(StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(right.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    private PendingEdits GetPendingEdits()
    {
        if (_effectiveConfig is not { } active) return new(false, null, null, null);
        bool libraryChanged = !RuleLists.SequenceEqual(active.RuleLists) &&
            !SameConfig(new() { RuleLists = RuleLists }, new() { RuleLists = active.RuleLists });
        bool rulesChanged = UsingRoutingLibrary != (active.RoutingState?.Enabled == true) || libraryChanged || SavedClientProfiles.Any(tab =>
            HasRuleChanges(tab) || FindRuleProfile(tab.ToServerEntry(false)) is { } original &&
            (original.Binding.Manual != tab.RuleBinding.Manual || !original.Binding.Lists.OrderBy(x => x.Key)
                .SequenceEqual(tab.RuleBinding.Lists.OrderBy(x => x.Key))));
        string mss = TunnelMaxMss;
        bool dns = DnsResolverEnabled;
        string? pendingMss = int.TryParse(mss, out int value) && value == active.TunnelMaxMss ? null : mss;
        // Logging is metadata and is written immediately, outside the network draft.
        string? pendingLog = null;
        bool? pendingDns = dns == active.DnsResolverEnabled ? null : dns;
        string? maximum = MaxProtocolVersion == active.MaxProtocolVersion ? null : MaxProtocolVersion;
        var bases = new OptionBases(
            pendingMss is null ? null : _pendingOptions?.Mss != null ? _pendingOptions.Bases?.Mss : active.TunnelMaxMss,
            pendingLog is null ? null : _pendingOptions?.Log != null ? _pendingOptions.Bases?.Log : active.LogLevel,
            pendingDns is null ? null : _pendingOptions?.Dns != null ? _pendingOptions.Bases?.Dns : active.DnsResolverEnabled,
            maximum is null ? null : _pendingOptions?.Maximum != null ? _pendingOptions.Bases?.Maximum : active.MaxProtocolVersion);
        return new(rulesChanged, pendingMss, pendingLog, pendingDns, bases, maximum);
    }

    private IReadOnlyList<string> PendingOptionConflicts(PendingEdits edits)
    {
        if (_effectiveConfig is not { } active) return [];
        var conflicts = new List<string>();
        if (edits.Maximum is { } maximum && edits.Bases?.Maximum != active.MaxProtocolVersion)
            conflicts.Add(Describe("Версия протокола", active.MaxProtocolVersion, maximum, edits.Bases?.Maximum));
        if (edits.Mss is { } mss && edits.Bases?.Mss != active.TunnelMaxMss)
            conflicts.Add(Describe("TCP MSS", active.TunnelMaxMss.ToString(), mss, edits.Bases?.Mss?.ToString()));
        if (edits.Dns is { } dns && edits.Bases?.Dns != active.DnsResolverEnabled)
            conflicts.Add(Describe("Встроенный DNS", OnOff(active.DnsResolverEnabled), OnOff(dns),
                edits.Bases?.Dns is { } oldDns ? OnOff(oldDns) : null));
        return conflicts;

        static string Describe(string name, string current, string edited, string? basis) =>
            $"{name} · действует: {current} · новое значение: {edited} · исходное: {basis ?? "не сохранено"}";
        static string OnOff(bool value) => value ? "включён" : "выключен";
    }

    private void UpdatePendingEdits()
    {
        if (_restoringEdits || _effectiveConfig is null) return;
        ReconcileActivation();
        var edits = GetPendingEdits();
        _pendingOptions = edits with { RulesChanged = false };
        RaisePendingStateChanged();
        NotifyHomeStatus();
    }


    /// <summary>Unpersisted VPN/next-start edits. Metadata is never included.</summary>
    public bool HasUnsavedNetworkDraft
    {
        get
        {
            if (_effectiveConfig is null) return false;
            if (_pendingInvitations.Count != 0 || _pendingPortUpdates.Count != 0) return true;
            if (HasUnconfiguredNetworkDraft) return true;
            ClientConfig candidate;
            try { candidate = CaptureClientConfig(); }
            catch { return true; }
            return !NetworkEditorPlan.NetworkEquals(_effectiveConfig, candidate);
        }
    }

    /// <summary>
    /// Saved configuration that the service/tunnel has not confirmed yet. It is not a
    /// user draft: the user may apply it, but there is nothing to discard.
    /// </summary>
    public bool HasAppliedLag => !_restoringEdits && (_appliedNetwork is not null
        ? _effectiveConfig is not null && !NetworkEditorPlan.NetworkEquals(_appliedNetwork, _effectiveConfig)
        : ReconnectRequired || _exchangeNeedsReload);

    /// <summary>The one source of truth for Apply visibility, title and the pending list.</summary>
    public bool HasPendingVpnChanges => HasUnsavedNetworkDraft || HasAppliedLag;

    public IReadOnlyList<PendingChange> PendingChanges
    {
        get
        {
            if (_effectiveConfig is not { } active) return [];
            var changes = NetworkEditorPlan.Describe(active, CaptureClientConfig()).ToList();
            if (changes.Count == 0 && (_pendingInvitations.Count != 0 || _pendingPortUpdates.Count != 0))
                changes = [new PendingChange("access", "Изменения доступа ожидают применения", PendingChangeSource.Draft)];
            if (changes.Count == 0 && HasUnconfiguredNetworkDraft)
                changes = [new PendingChange("unconfigured-profile", "Новое подключение ожидает сохранения", PendingChangeSource.Draft)];
            // F9: saved-not-applied rows are shown TOGETHER with the draft rows (each tagged
            // with its own Source), not only when there is no draft.
            if (HasAppliedLag)
            {
                var saved = _appliedNetwork is not null && _effectiveConfig is not null
                    ? NetworkEditorPlan.AsAppliedLag(NetworkEditorPlan.Describe(_appliedNetwork, _effectiveConfig)).ToList()
                    : [];
                if (saved.Count == 0)
                    saved.Add(new PendingChange("saved-network", "Сохранённые сетевые настройки ожидают применения к текущему подключению", PendingChangeSource.PersistedNotApplied));
                foreach (var item in saved)
                    if (!changes.Any(existing => existing.Source == PendingChangeSource.PersistedNotApplied &&
                            existing.Key == item.Key && existing.Text == item.Text))
                        changes.Add(item);
            }
            return changes;
        }
    }

    public int PendingChangeCount => PendingChanges.Count;
    public string PendingPreviewFirstLine => PendingChanges.FirstOrDefault()?.Text ?? "";

    public string PendingPreviewSecondLine
    {
        get
        {
            var changes = PendingChanges;
            if (changes.Count < 2) return "";
            return changes[1].Text + (changes.Count > 2 ? "…" : "");
        }
    }

    public string PendingSummaryText => string.Join(Environment.NewLine, PendingChanges.Select(item =>
        (item.Source == PendingChangeSource.PersistedNotApplied ? "Сохранено, ждёт применения: " : "Ожидает применения: ") + item.Text));

    /// <summary>MIGA-32 §3.9.5: deterministic reconnect hint shown beside the pending list.</summary>
    public string PendingReconnectText
    {
        get
        {
            if (!HasPendingVpnChanges) return "";
            if (_localState != ServiceControllerStatus.Running)
                return "VPN выключен — применится при следующем подключении";
            return "Потребуется переподключение VPN";
        }
    }

    private bool HasUnconfiguredNetworkDraft => Servers.Any(tab => !tab.CanShareProfile &&
        (tab.RedirectProcesses.Count != 0 || tab.RedirectIps.Count != 0 || tab.RedirectDomains.Count != 0 ||
         !string.IsNullOrWhiteSpace(tab.ServerIp)));

    private void RaisePendingStateChanged()
    {
        OnPropertyChanged(nameof(HasUnsavedNetworkDraft));
        OnPropertyChanged(nameof(HasAppliedLag));
        OnPropertyChanged(nameof(HasPendingVpnChanges));
        OnPropertyChanged(nameof(PendingChanges));
        OnPropertyChanged(nameof(PendingPreviewFirstLine));
        OnPropertyChanged(nameof(PendingPreviewSecondLine));
        OnPropertyChanged(nameof(PendingChangeCount));
        OnPropertyChanged(nameof(PendingSummaryText));
        OnPropertyChanged(nameof(PendingReconnectText));
        OnPropertyChanged(nameof(ApplyActionLabel));
        OnPropertyChanged(nameof(ApplyIssue));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(WindowTitle));
        ApplyConfigurationCommand.NotifyCanExecuteChanged();
    }

    private bool HasClientEdits => HasUnsavedNetworkDraft || _pendingInvitations.Count != 0;
    private bool HasPreparedChanges => !_restoringEdits && HasPendingVpnChanges;
    internal bool NeedsCloseConfirmation => HasUnsavedNetworkDraft;

    private async Task<bool> CommitSettingsAsync(bool saveOnly = false, bool reportRoutingErrors = true,
        IReadOnlyDictionary<string, List<RulePlan.Fallback>>? shownFallbacks = null)
    {
        // F11: the same gate that serializes immediate metadata (rename/log/list/access)
        // now spans the whole save+reload/rollback, so metadata cannot slip between the
        // snapshot read, the CAS write and the service hand-off of a long Apply.
        await _metadataGate.WaitAsync();
        try
        {
            var mustCommit = saveOnly ? HasUnsavedNetworkDraft : HasPendingVpnChanges;
            if (mustCommit && !await CommitPreparedConfigurationAsync(saveOnly, reportRoutingErrors, shownFallbacks)) return false;
            return true;
        }
        finally { _metadataGate.Release(); }
    }

    private void AcceptActiveConfig(ClientConfig config)
    {
        _effectiveConfig = config;
        _ruleProfilesById.Clear();
        _ruleProfilesByKey.Clear();
        _ruleComparisons.Clear();
        foreach (var entry in config.Servers)
        {
            if (entry.ProfileId is { Length: > 0 } id) _ruleProfilesById.TryAdd(id, entry);
            _ruleProfilesByKey.TryAdd(RuleProfileKey(entry), entry);
        }
        _savedLogLevel = config.LogLevel;
        if (_savedMaxProtocolVersion != config.MaxProtocolVersion)
        {
            _savedMaxProtocolVersion = config.MaxProtocolVersion;
            OnPropertyChanged(nameof(DirectAdminAllowed));
        }
        _savedTunnelMaxMss = config.TunnelMaxMss.ToString();
        _savedDnsResolverEnabled = config.DnsResolverEnabled;
        _savedRoutingMode = config.RoutingMode;
        _savedFullRoutingProfileId = config.FullRoutingProfileId;
        _savedPrimaryProfileId = config.PrimaryProfileId;
        NotifyClientSettingsChanged();
    }

    private void ObserveNegotiatedProtocols(ClientConfig current)
    {
        var upgraded = current.Servers.Where(server => ProtocolCatalog.Current.IsUpgrade(server.Protocol) && server.ProfileId != null)
            .GroupBy(server => server.ProfileId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Protocol, StringComparer.Ordinal);
        if (upgraded.Count == 0) return;
        foreach (var tab in Servers)
            if (tab.ProfileId is { } id && upgraded.TryGetValue(id, out var negotiated) && !_pendingInvitations.ContainsKey(id))
                tab.ObserveNegotiatedProtocol(negotiated);
        foreach (var server in _effectiveConfig?.Servers ?? [])
            if (server.ProfileId is { } profile && upgraded.TryGetValue(profile, out var version)) server.Protocol = version;
    }

    private void RebaseExternalOptions(ClientConfig current)
    {
        ObserveNegotiatedProtocols(current);
        if (_effectiveConfig is not { } effective || SameConfig(effective, current)) return;
        if (!NetworkEditorPlan.NetworkEquals(WithoutOptions(effective), WithoutOptions(current)))
            throw new IOException("Действующая конфигурация изменилась. Правки остались в открытом окне.");

        var pending = GetPendingEdits();
        _restoringEdits = true;
        try
        {
            AcceptActiveConfig(current);
            MaxProtocolVersion = pending.Maximum ?? current.MaxProtocolVersion;
            TunnelMaxMss = pending.Mss ?? current.TunnelMaxMss.ToString();
            LogLevel = pending.Log ?? current.LogLevel;
            DnsResolverEnabled = pending.Dns ?? current.DnsResolverEnabled;
            _pendingOptions = pending with { RulesChanged = false };
        }
        finally { _restoringEdits = false; }
        UpdatePendingEdits();

        static ClientConfig WithoutOptions(ClientConfig config) => new()
        {
            ConfigVersion = config.ConfigVersion,
            RoutingState = config.RoutingState,
            Choices = config.Choices,
            KeepSplitAfterLastProfile = config.KeepSplitAfterLastProfile,
            RoutingMode = config.RoutingMode,
            FullRoutingProfileId = config.FullRoutingProfileId,
            PrimaryProfileId = config.PrimaryProfileId,
            PendingPackageRouting = config.PendingPackageRouting,
            RuleLists = config.RuleLists,
            Servers = config.Servers
        };
    }

    private async Task<bool> CommitPreparedConfigurationAsync(bool saveOnly, bool reportRoutingErrors,
        IReadOnlyDictionary<string, List<RulePlan.Fallback>>? shownFallbacks)
    {
        if (saveOnly && _pendingInvitations.Count != 0)
        {
            _dialogService.ShowWarning("Для замены VPN-доступа нажмите «Применить изменения» или отмените замену.");
            return false;
        }
        var previous = await _configService.ReadSnapshotAsync();
        RebaseExternalOptions(previous.Config);
        if (!ValidateClientSettings()) return false;
        RefreshEditedRouting(offerSplit: false);
        var conflictingOptions = PendingOptionConflicts(GetPendingEdits());
        if (conflictingOptions.Count > 0 && !_dialogService.ShowIssuesConfirmation("Общие настройки требуют подтверждения",
            "Заменить указанные значения текущими правками?", conflictingOptions)) return false;
        EnsureProfilesCanBeSaved();
        var desired = CaptureClientConfig();
        await UpdateServiceStatusAsync(reportError: false);
        bool running = _localState == ServiceControllerStatus.Running;
        bool previousApplied = running && previous.Revision is { } priorRevision &&
            await _localService.HasAppliedConfigurationAsync(_configService.ConfigFilePath, priorRevision);
        var (deferredBaseline, hasDeferredSnapshot) = running && !previousApplied
            ? await ReadDeferredRoutingBaselineAsync(previous) : (null, false);
        bool deferredRouting = running && !previousApplied && (hasDeferredSnapshot ||
            AppliedRoutingConfig is { } known && !NetworkEditorPlan.NetworkEquals(known, previous.Config) ||
            await _localService.ReadAppliedConfigurationRevisionAsync(_configService.ConfigFilePath) is { } activeRevision &&
            !string.Equals(activeRevision, previous.Revision, StringComparison.OrdinalIgnoreCase));
        if (previousApplied)
        {
            _confirmedRoutingSnapshot = previous;
            _confirmedRoutingAtOpen = previous.Config;
        }
        else if (deferredBaseline != null) _confirmedRoutingAtOpen = deferredBaseline.Config;
        var routingBasis = running ? AppliedRoutingConfig : previous.Config;
        UseRoutingFallbacks(desired, routingBasis);
        if (running && shownFallbacks is { Count: > 0 })
        {
            var currentFallbacks = RulePlan.DescribeOverlapFallbacks(desired, PlanAppliedRoutes());
            if (shownFallbacks.Any(row => !row.Value.SequenceEqual(currentFallbacks.GetValueOrDefault(row.Key) ?? [])))
            {
                ApplyPreparedError = "Прогноз маршрутов изменился. Проверьте его и нажмите «Применить» ещё раз.";
                return false;
            }
        }
        var plan = RulePlan.Create(desired);
        if (!plan.HasSafeRoutes)
        {
            SaveRoutingDraft(desired, previous.Config);
            ApplyPreparedError = "Черновик сохранён. Прежние маршруты действуют. " +
                (plan.CompilationError ?? "Выберите сервер для участков без безопасного прежнего маршрута.");
            if (!saveOnly && reportRoutingErrors)
                _dialogService.ShowWarning(ApplyPreparedError +
                    (plan.UnsafeWarnings.Count == 0 ? "" : " " + string.Join(", ", plan.UnsafeWarnings.Take(5))));
            return saveOnly;
        }
        if (plan.Warnings.Count == 0 && desired.Choices?.RetainWorkingRoutes == true)
            desired.Choices = desired.Choices with { RetainWorkingRoutes = false };
        var invariantProblems = NetworkInvariants.Validate(desired);
        if (invariantProblems.Count > 0)
        {
            ApplyPreparedError = "Нельзя применить: конфигурация не согласована. " + string.Join(" ", invariantProblems);
            _dialogService.ShowWarning(ApplyPreparedError, "Нельзя применить");
            return false;
        }
        ClientConfigCodec.Validate(desired);
        if (desired.Choices != null)
            SaveRoutingDraft(desired, previous.Config);
        // F7/W41: save-on-close must never take the service path. Visibility/metadata changes
        // are persisted for the next start; the running tunnel is reloaded only by an explicit Apply.
        bool applyToService = !saveOnly;
        bool replacedActiveAccess = previous.Config.Servers.Any(row => HasVpnAccess(row) &&
            row.ProfileId is { } profileId && _pendingInvitations.ContainsKey(profileId));
        bool reconnect = applyToService && running && (ReconnectRequired || replacedActiveAccess) &&
            previous.Config.Servers.Any(HasVpnAccess);
        bool stopWithoutRoute = applyToService && running && previous.Config.Servers.Any(HasVpnAccess) &&
            !desired.Servers.Any(HasVpnAccess) && desired.Servers.Any(entry => entry.HiddenFromRoutes &&
                previous.Config.Servers.Any(old => old.ProfileId == entry.ProfileId && HasVpnAccess(old)));
        if (applyToService && deferredRouting && deferredBaseline == null)
        {
            ApplyPreparedError = "Не удалось подтвердить текущую конфигурацию туннеля. Попробуйте применить изменения позже.";
            if (reportRoutingErrors) _dialogService.ShowWarning(ApplyPreparedError);
            return false;
        }

        bool committed = false;
        var replacementCredentials = new List<AccessJournalEntry>();
        try
        {
            foreach (var row in desired.Servers.Where(row => row.ProfileId != null && _pendingInvitations.ContainsKey(row.ProfileId)))
            {
                if (!previous.Config.Servers.Any(active => active.ProfileId == row.ProfileId &&
                    active.StoredCredentialId == row.StoredCredentialId && !active.RequiresInvitation))
                    throw new IOException("Действующий VPN-доступ изменился. Откройте приглашение заново.");
                string value = _pendingInvitations[row.ProfileId!];
                var identity = ProtocolInvitation.Parse(value);
                var entry = new AccessJournalEntry(Guid.NewGuid().ToString("N"), identity.ServerKeyFingerprint ?? "",
                    identity.ClientId ?? "", row.ProfileId!, "", AccessJournalState.Prepared);
                TryWriteJournal(entry);
                // Explicit replacement needs a new credential even when the client ID
                // stayed the same. The installed service accepts an empty reuse list.
                string credential = await _profileAccess.ImportNewAsync(value, []);
                if (credential.Length != 32) throw new InvalidDataException("Получена неверная ссылка на VPN-доступ.");
                entry = entry with { CredentialRef = credential, State = AccessJournalState.SecretStored };
                replacementCredentials.Add(entry);
                TryWriteJournal(entry);
                row.CredentialId = row.ProfileId == credential ? null : credential;
            }
            ClientConfigCodec.Validate(desired);
            if (replacementCredentials.Count != 0)
                plan = RulePlan.Create(desired);
            bool changed = previous.RequiresMigration || !SameConfig(previous.Config, desired) ||
                desired.Choices?.RetainWorkingRoutes == true && RoutingPlanChanged(previous.Config, desired, plan);
            if (!changed && previous.Revision == null && !_exchangeNeedsReload)
            {
                return true;
            }
            if (saveOnly && changed && running)
            {
                var baseline = previousApplied ? previous : deferredBaseline;
                bool baselineSaved = baseline != null && await SaveDeferredRoutingBaselineAsync(baseline);
                if (!baselineSaved && (desired.Choices != null || previous.Config.Choices != null ||
                    RoutingPlanChanged(previous.Config, desired, plan)))
                {
                    ApplyPreparedError = "Не удалось сохранить сведения о действующих маршрутах. Примените изменения или оставьте их в открытом окне.";
                    _dialogService.ShowWarning(ApplyPreparedError);
                    return false;
                }
            }

            var revision = (changed || previous.Revision == null
                ? await _configService.TrySavePreparedRoutingAsync(desired, previous) : previous.Revision) ??
                throw new IOException("Конфигурация изменилась во время сохранения. Правки остались в открытом окне.");
            var written = new ClientConfigSnapshot(desired, revision, false);

            if (applyToService)
            {
                bool success = stopWithoutRoute ? await StopLocalServiceAsync() : reconnect
                    ? await RestartTunnelAsync(revision)
                    : _windowsService.Matches(false) || _localState == ServiceControllerStatus.Stopped || _localState == ServiceControllerStatus.Running &&
                        await ReloadLocalServiceAsync(expectedRevision: revision, reportOutcome: false);
                if (!success)
                {
                    string? recoveryError = null;
                    if (deferredBaseline != null)
                        recoveryError = await RecoverDeferredRoutingAsync(deferredBaseline, previous, written, reconnect);
                    else if (changed || deferredRouting)
                    {
                        if (deferredRouting) _exchangeNeedsReload = true;
                        var restoredRevision = changed ? await RestoreConfigurationAsync(previous, written) : previous.Revision!;
                        if (!deferredRouting)
                        {
                            if (reconnect || stopWithoutRoute && _localState == ServiceControllerStatus.Stopped)
                                _exchangeNeedsReload = !await RestartTunnelAsync(restoredRevision);
                            else if (_localState == ServiceControllerStatus.Running)
                            {
                                _exchangeNeedsReload = !await ReloadLocalServiceAsync(expectedRevision: restoredRevision, reportOutcome: false);
                                if (!_exchangeNeedsReload) RecordAppliedNetwork(previous.Config);
                            }
                        }
                    }
                    ApplyPreparedError = recoveryError ?? (_exchangeNeedsReload
                        ? "Локальная служба не подтвердила восстановление прежней конфигурации. Правки остались в открытом окне."
                        : "Локальная служба не подтвердила применение. Правки остались в открытом окне.");
                    if (reportRoutingErrors) _dialogService.ShowWarning(ApplyPreparedError);
                    UpdatePendingEdits();
                    return false;
                }
                _runningRoutingMode = _localState == ServiceControllerStatus.Running ? desired.RoutingMode : null;
                ResetHomeSessionStatus();
                _confirmedRoutingSnapshot = await ReadSavedRoutingSnapshotAsync(revision);
            }

            committed = true;
            ClearRoutingDraft();
            desired.WorkingDomainBlocks = plan.BlockedRoutes.RedirectDomains;
            desired.WorkingRoutes = plan.Routes.Select((route, index) => new WorkingRoute(
                RulePlan.Target(desired.Servers[index]), route.RedirectProcesses.ToArray(),
                route.RedirectDomains.ToArray(), route.RedirectIps.ToArray())).ToArray();
            CatalogImports.Discard();
            _restoringEdits = true;
            try
            {
                foreach (var tab in Servers)
                {
                    if (tab.ProfileId is { } id && _pendingInvitations.ContainsKey(id))
                        tab.CredentialId = desired.Servers.Single(row => row.ProfileId == id).CredentialId;
                    tab.MarkClean();
                }
                RestoreRoutingLibrary(desired);
                AcceptActiveConfig(desired);
                if (applyToService)
                {
                    RecordAppliedNetwork(desired);
                    ClearDeferredRoutingBaseline();
                }
                else if (desired.Choices != null && (_confirmedRoutingAtOpen ?? _appliedNetwork) is { } confirmed)
                    NetworkAppliedState.Save(_configService.ConfigFilePath, confirmed);
            }
            finally { _restoringEdits = false; }
            ClearManualOverrides();
            // Access (invitations, credentials, port packages) was written durably at
            // confirmation time; the draft now only carries the network delta.
            _pendingInvitations.Clear();
            _pendingPortUpdates.Clear();
            DropUnusedPendingInvitations();
            _exchangeNeedsReload = false;
            _pendingOptions = null;
            ApplyPreparedError = "";
            UpdatePendingEdits();
            foreach (var entry in replacementCredentials)
                TryWriteJournal(entry with { State = AccessJournalState.Completed });

            if (applyToService || _localState == ServiceControllerStatus.Stopped)
                await RemoveUnusedAccessAsync(desired, previous.Config.Servers.Select(entry => entry.StoredCredentialId).ToArray());
            return true;
        }
        finally
        {
            if (!committed && replacementCredentials.Count != 0 && !_exchangeNeedsReload)
            {
                var disk = (await _configService.ReadSnapshotAsync()).Config;
                await RemoveUnusedAccessAsync(disk, replacementCredentials.Select(entry => entry.CredentialRef).ToArray());
            }
        }
    }

    private async Task<ClientConfigSnapshot?> ReadSavedRoutingSnapshotAsync(string revision)
    {
        if (_localState != ServiceControllerStatus.Running) return null;
        try
        {
            var saved = await _configService.ReadSnapshotAsync();
            return saved.Revision == revision ? saved : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read back the applied routing snapshot: {0}", error.Message);
            return null;
        }
    }

    private static bool RoutingPlanChanged(ClientConfig previous, ClientConfig desired, RulePlan desiredPlan)
    {
        if (previous.RoutingMode != desired.RoutingMode || previous.FullRoutingProfileId != desired.FullRoutingProfileId ||
            PrimaryTransport(previous) != PrimaryTransport(desired)) return true;

        var previousPlan = RulePlan.Create(previous);
        if (!SameRules(previousPlan.BlockedRoutes, desiredPlan.BlockedRoutes)) return true;

        var previousRoutes = RoutesByTarget(previous, previousPlan);
        var desiredRoutes = RoutesByTarget(desired, desiredPlan);
        return previousRoutes.Length != desiredRoutes.Length || previousRoutes.Zip(desiredRoutes).Any(pair =>
            pair.First.Transport != pair.Second.Transport || !SameRules(pair.First.Rules, pair.Second.Rules));

        static RouteTransport? PrimaryTransport(ClientConfig config)
        {
            bool full = config.RoutingMode == "full";
            string id = full ? config.FullRoutingProfileId : config.PrimaryProfileId;
            var eligible = config.Servers.Where(server => HasVpnAccess(server) && (full || !server.HiddenFromRoutes));
            var server = eligible.FirstOrDefault(row => row.ProfileId == id) ?? (full ? null : eligible.FirstOrDefault());
            return server == null ? null : Transport(config, server);
        }

        static (RouteTransport Transport, ServerEntry Rules)[] RoutesByTarget(ClientConfig config, RulePlan plan) => plan.Routes
            .Select((rules, index) => (Server: config.Servers[index], Rules: rules))
            .Where(pair => pair.Rules.RedirectProcesses.Count != 0 || pair.Rules.RedirectDomains.Count != 0 ||
                pair.Rules.RedirectIps.Count != 0)
            .Select(pair => (Transport: Transport(config, pair.Server), pair.Rules))
            .OrderBy(pair => pair.Transport.Server.Target, StringComparer.Ordinal).ToArray();

        static RouteTransport Transport(ClientConfig config, ServerEntry server)
        {
            // A mirror can supply VPN access even when it has no active routes of its own.
            var mirror = server.MirrorProfileId is { } id ? config.Servers.FirstOrDefault(row =>
                row.ProfileId == id && !row.HiddenFromRoutes && !row.RequiresInvitation) : null;
            return new(Endpoint(server), config.MaxProtocolVersion, server.MirrorProfileId,
                mirror == null ? null : Endpoint(mirror));
        }

        static TransportEndpoint Endpoint(ServerEntry server) => new(RulePlan.Target(server), server.Protocol,
            server.ControlPorts.Start, server.ControlPorts.End, server.PinnedPort);

        static bool SameRules(ServerEntry left, ServerEntry right) =>
            RulesEqual(left.RedirectProcesses, right.RedirectProcesses) &&
            RulesEqual(left.RedirectDomains, right.RedirectDomains) &&
            RulesEqual(left.RedirectIps, right.RedirectIps);
    }

    private readonly record struct RouteTransport(TransportEndpoint Server, string MaxProtocolVersion,
        string? MirrorProfileId, TransportEndpoint? Mirror);

    private readonly record struct TransportEndpoint(string Target, ServerProtocol Protocol, int PortStart, int PortEnd,
        int PinnedPort);

    private async Task<string> RestoreConfigurationAsync(ClientConfigSnapshot original, ClientConfigSnapshot written) =>
        await _configService.TryRestoreAsync(original, written) ??
        throw new IOException("Не удалось восстановить конфигурацию. Правки остались в открытом окне.");

    private async Task<string?> RecoverDeferredRoutingAsync(ClientConfigSnapshot baseline, ClientConfigSnapshot previous,
        ClientConfigSnapshot written, bool reconnect)
    {
        // A rejected reload can leave the old receipt after activating the new plan.
        _exchangeNeedsReload = true;
        bool recovered = false;
        string? recoveryError = null;
        try
        {
            var recoveryRevision = await RestoreConfigurationAsync(baseline, written);
            try
            {
                await UpdateServiceStatusAsync(reportError: false);
                recovered = !reconnect && _localState == ServiceControllerStatus.Running &&
                    await ReloadLocalServiceAsync(expectedRevision: recoveryRevision, reportOutcome: false);
                if (!recovered && (await _configService.ReadSnapshotAsync()).Revision == recoveryRevision)
                    recovered = await RestartTunnelAsync(recoveryRevision);
            }
            finally
            {
                await RestoreConfigurationAsync(previous, new(baseline.Config, recoveryRevision, false));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not restore the deferred routing configuration: {0}", error.Message);
            recoveryError = "Не удалось восстановить конфигурацию на диске. Правки остались в открытом окне.";
        }

        if (recovered)
        {
            _exchangeNeedsReload = false;
            RecordAppliedNetwork(baseline.Config);
            return recoveryError;
        }

        try
        {
            var current = await _configService.ReadSnapshotAsync();
            if (current.Revision is { } revision && revision != baseline.Revision && revision != written.Revision &&
                await _localService.HasAppliedConfigurationAsync(_configService.ConfigFilePath, revision))
            {
                _confirmedRoutingSnapshot = current;
                _confirmedRoutingAtOpen = current.Config;
                _exchangeNeedsReload = false;
                return recoveryError;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not confirm the current routing configuration: {0}", error.Message);
        }

        await UpdateServiceStatusAsync(reportError: false);
        bool stopped = _localState == ServiceControllerStatus.Stopped && !_cleanupPending || await StopLocalServiceAsync();
        return "Локальная служба не подтвердила восстановление прежней конфигурации. " +
            (stopped ? "Туннель остановлен. " : "Не удалось остановить туннель. ") +
            "Правки остались в открытом окне.";
    }

    private async Task<bool> RestartTunnelAsync(string revision)
    {
        if (_localState != ServiceControllerStatus.Stopped && !await StopLocalServiceAsync()) return false;
        return await StartLocalServiceAsync(revision);
    }

}
