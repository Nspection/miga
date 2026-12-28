using System.IO;
using System.ServiceProcess;
using CommunityToolkit.Mvvm.Input;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    private readonly SemaphoreSlim _metadataGate = new(1, 1);
    internal Task? LogLevelSaveTask { get; private set; }

    /// <summary>Rule-list name is metadata; its membership stays in the network draft.</summary>
    internal async Task RenameRuleListImmediatelyAsync(string id, string expectedOldName, string newName)
    {
        newName = newName.Trim();
        if (newName.Length is < 1 or > 100) throw new InvalidOperationException("Введите название списка от 1 до 100 символов.");
        if (!CanInteractWithConfiguration || ApplyConfigurationCommand.IsRunning) throw new InvalidOperationException("Дождитесь завершения текущей операции.");
        await _metadataGate.WaitAsync();
        try
        {
            // A list created in this draft has no persisted name to update yet.
            if (_effectiveConfig is { } saved && !saved.RuleLists.Any(list => list.Id == id))
            {
                int draft = RuleLists.FindIndex(list => list.Id == id && list.Name == expectedOldName);
                if (draft < 0) throw new IOException("Список изменился. Откройте его заново.");
                RuleLists[draft] = RuleLists[draft] with { Name = newName };
                UpdatePendingEdits();
                return;
            }
            for (int attempt = 0; attempt <= 3; attempt++)
            {
                var snapshot = await _configService.ReadSnapshotAsync();
                int index = snapshot.Config.RuleLists.FindIndex(list => list.Id == id);
                if (index < 0) throw new IOException("Список уже удалён. Закройте редактор и откройте его заново.");
                if (!string.Equals(snapshot.Config.RuleLists[index].Name, expectedOldName, StringComparison.Ordinal))
                    throw new IOException("Название списка изменили в другом окне. Введённый текст сохранён — повторите.");
                if (snapshot.Config.RuleLists.Any(list => list.Id != id && list.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Список с таким именем уже есть.");
                snapshot.Config.RuleLists[index] = snapshot.Config.RuleLists[index] with { Name = newName };
                ClientConfigCodec.Validate(snapshot.Config);
                if (await _configService.TrySaveWithRevisionAsync(snapshot.Config, snapshot) is null) continue;
                _restoringEdits = true;
                try
                {
                    if (_effectiveConfig is { } baseline)
                    {
                        int i = baseline.RuleLists.FindIndex(list => list.Id == id);
                        if (i >= 0) baseline.RuleLists[i] = baseline.RuleLists[i] with { Name = newName };
                    }
                    int local = RuleLists.FindIndex(list => list.Id == id);
                    if (local >= 0) RuleLists[local] = RuleLists[local] with { Name = newName };
                }
                finally { _restoringEdits = false; }
                UpdatePendingEdits();
                return;
            }
            throw new IOException("Название списка изменяется параллельно. Повторите действие.");
        }
        finally { _metadataGate.Release(); }
    }

    public ApplyIssue ApplyIssue =>
        ApplyIssue.From(HasUnsavedNetworkDraft, HasAppliedLag, !string.IsNullOrEmpty(ApplyPreparedError));

    public string ApplyActionLabel => _applyingConfiguration ? "Применяем изменения…" :
        ApplyIssue.CanRetry ? "Повторить применение" :
        ApplyIssue.CanApplyPersisted ? "Применить сохранённое" : "Применить изменения";

    [RelayCommand]
    private void DiscardChanges()
    {
        if (!CanInteractWithConfiguration || _serviceTransitionInProgress || !HasUnsavedNetworkDraft) return;
        DiscardNetworkDraft();
    }

    /// <summary>
    /// Saves only the profile name onto the freshly read persisted document. It never
    /// captures the visible network draft, never calls Apply and never reloads the tunnel.
    /// </summary>
    internal async Task RenameProfileImmediatelyAsync(ServerTabViewModel tab, string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 80)
            throw new InvalidOperationException("Введите имя от 1 до 80 символов.");
        var profileId = tab.ProfileId ?? "";
        if (profileId.Length == 0 && string.IsNullOrWhiteSpace(tab.SharedId))
            throw new InvalidOperationException("Сначала сохраните подключение. Имя ещё не записано на диск.");
        if (!CanInteractWithConfiguration || ApplyConfigurationCommand.IsRunning || _serviceTransitionInProgress)
            throw new InvalidOperationException("Дождитесь завершения текущей операции и повторите.");
        if (string.Equals(tab.ConnectionName?.Trim(), name, StringComparison.Ordinal))
        {
            tab.ApplyPersistedName(name);
            return;
        }

        await _metadataGate.WaitAsync();
        try
        {
            var expectedName = tab.ConnectionName?.Trim() ?? "";
            for (int attempt = 0; attempt <= 3; attempt++)
            {
                var snapshot = await _configService.ReadSnapshotAsync();
                var target = snapshot.Config.Servers.FirstOrDefault(entry =>
                    !string.IsNullOrEmpty(profileId) && entry.ProfileId == profileId ||
                    string.IsNullOrEmpty(profileId) && !string.IsNullOrEmpty(tab.SharedId) && entry.SharedId == tab.SharedId);
                if (target is null)
                    throw new InvalidOperationException("Профиль уже удалён или ещё не сохранён. Закройте и откройте список серверов.");
                if (!string.Equals(target.ConnectionName?.Trim(), expectedName, StringComparison.Ordinal) &&
                    !string.Equals(target.ConnectionName?.Trim(), name, StringComparison.Ordinal))
                    throw new IOException("Имя профиля изменили в другом окне. Введённый текст сохранён — нажмите «Повторить».");

                target.ConnectionName = name;
                ClientConfigCodec.Validate(snapshot.Config);
                var revision = await _configService.TrySaveWithRevisionAsync(snapshot.Config, snapshot);
                if (revision is null) continue;

                _restoringEdits = true;
                try
                {
                    if (_effectiveConfig is { } effective)
                    {
                        var baseline = effective.Servers.FirstOrDefault(entry =>
                            !string.IsNullOrEmpty(profileId) && entry.ProfileId == profileId ||
                            string.IsNullOrEmpty(profileId) && !string.IsNullOrEmpty(tab.SharedId) && entry.SharedId == tab.SharedId);
                        if (baseline is not null) baseline.ConnectionName = name;
                    }
                    tab.ApplyPersistedName(name);
                }
                finally { _restoringEdits = false; }
                _ruleComparisons.Remove(tab);
                UpdatePendingEdits();
                return;
            }
            throw new IOException("Имя профиля изменили в другом окне. Введённый текст сохранён — нажмите «Повторить».");
        }
        finally { _metadataGate.Release(); }
    }

    /// <summary>
    /// Logging affects diagnostics only. Persist it immediately without restarting or
    /// reloading the service; the network draft remains untouched.
    /// </summary>
    internal async Task SaveLogLevelImmediatelyAsync(string value)
    {
        if (_restoringEdits || _effectiveConfig is null || _savedLogLevel == value) return;
        try
        {
            await _metadataGate.WaitAsync();
            try
            {
                for (int attempt = 0; attempt <= 3; attempt++)
                {
                    var snapshot = await _configService.ReadSnapshotAsync();
                    if (snapshot.Config.LogLevel == value)
                    {
                        _savedLogLevel = value;
                        AcceptLogLevelBaseline(value);
                        return;
                    }
                    // If another writer changed logging after this editor loaded it, do not
                    // overwrite the newer choice. A CAS retry is only for unrelated edits.
                    if (snapshot.Config.LogLevel != _savedLogLevel && snapshot.Config.LogLevel != value)
                    {
                        throw new IOException("Уровень журнала изменили в другом окне. Выберите значение ещё раз.");
                    }
                    snapshot.Config.LogLevel = value;
                    ClientConfigCodec.Validate(snapshot.Config);
                    if (await _configService.TrySaveWithRevisionAsync(snapshot.Config, snapshot) is null) continue;
                    _savedLogLevel = value;
                    AcceptLogLevelBaseline(value);
                    UpdatePendingEdits();
                    return;
                }
                throw new IOException("Не удалось сохранить уровень журнала. Попробуйте ещё раз.");
            }
            finally { _metadataGate.Release(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            _dialogService.ShowError("Не удалось сохранить уровень журнала. " + error.Message, "Журнал MIGA");
            _restoringEdits = true;
            try { LogLevel = _savedLogLevel; }
            finally { _restoringEdits = false; }
        }
    }

    private void AcceptLogLevelBaseline(string value)
    {
        if (_effectiveConfig is not { } effective) return;
        var copy = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(effective))!;
        copy.LogLevel = value;
        _effectiveConfig = copy;
        OnPropertyChanged(nameof(HasUnsavedNetworkDraft));
        OnPropertyChanged(nameof(HasPendingVpnChanges));
        OnPropertyChanged(nameof(PendingChanges));
        OnPropertyChanged(nameof(PendingPreviewFirstLine));
        OnPropertyChanged(nameof(PendingPreviewSecondLine));
        OnPropertyChanged(nameof(PendingChangeCount));
        OnPropertyChanged(nameof(ApplyActionLabel));
    }

    internal event Action? NetworkDraftDiscarded;

    /// <summary>
    /// Discards only the network draft. Immediately persisted metadata and server facts
    /// are never rolled back. Saved-but-not-applied settings stay visible afterwards.
    /// </summary>
    internal void DiscardNetworkDraft()
    {
        if (_effectiveConfig is not { } persisted) return;
        ClearManualOverrides();
        _pendingInvitations.Clear();
        _pendingPortUpdates.Clear();
        _pendingPackageRouting = persisted.PendingPackageRouting;
        CatalogImports.Discard();
        ClearRoutingDraft();
        NetworkDraftDiscarded?.Invoke();
        ShowClientConfig(persisted, persisted, offerSplit: false);
        // A stale "retry Apply" banner must never describe a discarded draft.
        ApplyPreparedError = "";
        UpdatePendingEdits();
    }
}
