using System.IO;
using System.ServiceProcess;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    internal async Task<string?> ReadProfileServerFingerprintAsync(ServerTabViewModel tab)
    {
        if (tab.ProfileId is not { Length: 32 } access || tab.RequiresInvitation) return null;
        try { return ProtocolInvitation.Parse(await ReadExchangeAccessAsync(access)).ServerKeyFingerprint; }
        catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException) { return null; }
    }

    internal async Task<IReadOnlyList<(ServerTabViewModel Profile, string? ClientId)>?> FindVpsProfilesAsync(
        ManagedServerEntry entry, Func<string, int, string, bool> verifyPin)
    {
        if (entry.VerifiedManagement is not { } evidence || !entry.HasManagementContext(evidence.VpnHost, verifyPin))
            return null;
        var profiles = SavedClientProfiles.Where(tab => !tab.RequiresInvitation && tab.ProfileId is { Length: 32 }).ToArray();
        var results = await Task.WhenAll(profiles.Select(async profile =>
        {
            try
            {
                string access = await ReadExchangeAccessAsync(profile.ProfileId!);
                return (Profile: profile, Invitation: ProtocolInvitation.Parse(access));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {
                return (Profile: profile, Invitation: (ProtocolInvitation?)null);
            }
        }));
        var matched = results.Where(row => row.Invitation?.Host == evidence.VpnHost &&
            string.Equals(row.Invitation.ServerKeyFingerprint, evidence.VpnFingerprint, StringComparison.OrdinalIgnoreCase))
            .Select(row => (row.Profile, row.Invitation!.ClientId)).ToArray();
        return matched.Length == 0 && results.Any(row => row.Invitation == null) ? null : matched;
    }

    internal async Task SyncVpsInvitationsAsync(ManagedServerEntry entry, IReadOnlySet<string> activeClientIds,
        Func<string, int, string, bool> verifyPin)
    {
        var context = await ReadExchangeAsync();
        var profiles = await FindVpsProfilesAsync(entry, verifyPin);
        var revoked = profiles?.Where(match => match.ClientId is { } id && !activeClientIds.Contains(id))
            .Select(match => match.Profile.ProfileId!).ToHashSet(StringComparer.Ordinal);
        if (revoked is not { Count: > 0 }) return;

        await StageRevokedProfilesAsync(context, revoked);
    }

    internal async Task<bool> StageRemovedInstallationAsync(string fingerprint)
    {
        var context = await ReadExchangeAsync();
        var revoked = (await ReadAdminCardProfilesAsync())
            .Where(profile => string.Equals(profile.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            .Select(profile => profile.Id).ToHashSet(StringComparer.Ordinal);
        if (revoked.Count == 0) return false;
        await StageRevokedProfilesAsync(context, revoked);
        return true;
    }

    private async Task StageRevokedProfilesAsync(ExchangeContext context, HashSet<string> revoked)
    {
        var config = JsonSerializer.Deserialize<ClientConfig>(JsonSerializer.Serialize(context.Current))!;
        bool restoreFullRouting = config.RoutingMode == "full" && revoked.Contains(config.FullRoutingProfileId);
        string restorePrimary = restoreFullRouting ? config.FullRoutingProfileId : config.PrimaryProfileId;
        foreach (var server in config.Servers.Where(server => server.ProfileId is { } id && revoked.Contains(id)))
        {
            server.SharedId ??= Guid.NewGuid().ToString("D");
            RoutingListsCompiler.BindOrdinaryToSharedIds(config.RoutingLists, [server]);
            if (server.ProfileId == restorePrimary)
                config.PendingPackageRouting ??= new() { Primary = server.SharedId, Split = !restoreFullRouting };
            server.ProfileId = null;
            server.CredentialId = null;
            server.LocalAdminOnly = false;
            server.RequiresInvitation = true;
            server.HiddenFromRoutes = false;
            server.Enabled = false;
        }
        if (restoreFullRouting)
        {
            config.RoutingMode = "split";
            config.FullRoutingProfileId = "";
        }
        if (revoked.Contains(config.PrimaryProfileId))
            config.PrimaryProfileId = config.Servers.FirstOrDefault(HasVpnAccess)?.ProfileId ?? "";

        ClientConfigCodec.Validate(config);
        await StageExchangeAsync(context, new ExchangePreview(config, [], [], 0));
    }

    internal async Task<bool> RemoveLocalProfileAsync(ServerTabViewModel tab, bool hasManagement)
    {
        if (!CanInteractWithConfiguration || _serviceTransitionInProgress || Servers.Any(server => server.IsBusy) || !Servers.Contains(tab))
            return false;

        var snapshot = await _configService.ReadSnapshotAsync();
        var current = CaptureClientConfig(validateMss: false);
        bool neutral = IsNeutralRemoval(tab, snapshot.Config, current);
        if (!ConfirmRemoval(tab, hasManagement, !neutral)) return false;
        if (neutral)
        {
            var removed = await RemoveNeutralProfileAsync(tab, hasManagement);
            if (removed) return true;
            // The profile changed into an affected one between confirmation and CAS.
            if (_dialogService.ShowYesNo("Профиль теперь используется VPN или маршрутами. " +
                "Добавить его удаление в отложенные изменения?", "Удаление влияет на VPN"))
            {
                DiscardProfileTab(tab);
                DropUnusedPendingInvitations();
                UpdatePendingEdits();
                return true;
            }
            return false;
        }
        if (hasManagement)
            return tab.ProfileId is { } id && StageRouteVisibility(tab, id, hidden: true);
        if (_pendingPackageRouting?.Primary == tab.SharedId) _pendingPackageRouting = null;
        DiscardProfileTab(tab);
        DropUnusedPendingInvitations();
        UpdatePendingEdits();
        return true;
    }

    private bool IsNeutralRemoval(ServerTabViewModel tab, ClientConfig persisted, ClientConfig current)
    {
        // Fail closed when AppliedNetwork is unknown or differs from Persisted: we cannot
        // prove that the live tunnel/next-start plan does not use this profile.
        if (_appliedNetwork is not null && !NetworkEditorPlan.NetworkEquals(_appliedNetwork, persisted)) return false;
        if (_pendingPackageRouting is not null || _pendingInvitations.Count > 0) return false;
        if (tab.ProfileId is not { Length: 32 } id || persisted.Servers.FirstOrDefault(row => row.ProfileId == id) is not { } target)
            return false;
        if (target.Enabled || target.HiddenFromRoutes || target.RequiresInvitation ||
            target.RedirectProcesses.Count != 0 || target.RedirectIps.Count != 0 || target.RedirectDomains.Count != 0 ||
            target.Binding.Lists.Values.Any(value => value) ||
            persisted.RoutingState?.Enabled == true || persisted.RuleLists.Count != 0 ||
            tab.RedirectProcesses.Count != 0 || tab.RedirectIps.Count != 0 ||
            tab.RedirectDomains.Count != 0 || _pendingInvitations.ContainsKey(id) || _pendingPortUpdates.ContainsKey(id))
            return false;
        if (persisted.RoutingMode == "full" && persisted.FullRoutingProfileId == id ||
            persisted.PrimaryProfileId == id || current.PrimaryProfileId == id ||
            persisted.RoutingMode == "full" && current.RoutingMode == "full" && current.FullRoutingProfileId == id ||
            current.FullRoutingProfileId == id)
            return false;
        if (persisted.PrimaryProfileId.Length == 0 && persisted.Servers.FirstOrDefault(HasVpnAccess)?.ProfileId == id)
            return false;
        var draftEntry = current.Servers.FirstOrDefault(row => row.ProfileId == id);
        if (draftEntry is null || draftEntry.Enabled != target.Enabled || draftEntry.ServerIp != target.ServerIp ||
            draftEntry.ControlPorts.Start != target.ControlPorts.Start || draftEntry.ControlPorts.End != target.ControlPorts.End ||
            draftEntry.Protocol != target.Protocol || draftEntry.HiddenFromRoutes != target.HiddenFromRoutes ||
            draftEntry.RequiresInvitation != target.RequiresInvitation || draftEntry.CredentialId != target.CredentialId ||
            draftEntry.Binding.Lists.Values.Any(value => value) ||
            !RulesEqual(draftEntry.RedirectProcesses, target.RedirectProcesses) ||
            !RulesEqual(draftEntry.RedirectIps, target.RedirectIps) || !RulesEqual(draftEntry.RedirectDomains, target.RedirectDomains))
            return false;
        return true;
    }

    private async Task<bool> RemoveNeutralProfileAsync(ServerTabViewModel tab, bool hasManagement)
    {
        var profileId = tab.ProfileId;
        if (profileId is not { Length: 32 }) return false;
        await _metadataGate.WaitAsync();
        try
        {
            for (int attempt = 0; attempt <= 3; attempt++)
            {
                var snapshot = await _configService.ReadSnapshotAsync();
                var target = snapshot.Config.Servers.FirstOrDefault(row => row.ProfileId == profileId);
                if (target is null)
                {
                    RemovePersistedTab(tab);
                    return true;
                }
                if (!IsNeutralRemoval(tab, snapshot.Config, CaptureClientConfig(validateMss: false)))
                    return false;
                if (hasManagement)
                {
                    // Preserve the admin/SSH binding: only hide the VPN projection.
                    target.HiddenFromRoutes = true;
                    target.Enabled = false;
                    target.LocalAdminOnly = true;
                }
                else snapshot.Config.Servers.Remove(target);
                ClientConfigCodec.Validate(snapshot.Config);
                if (await _configService.TrySaveWithRevisionAsync(snapshot.Config, snapshot) is null) continue;
                RemovePersistedTab(tab, hasManagement);
                // F2: neutral removal does not touch the tunnel; the applied projection follows
                // the persisted removal so no phantom applied-lag / Apply remains afterwards.
                _appliedNetwork = CloneConfig(snapshot.Config);
                NetworkAppliedState.Save(_configService.ConfigFilePath, snapshot.Config);
                RaisePendingStateChanged();
                _notificationCenterShowNeutral(tab.DisplayName);
                return true;
            }
            throw new IOException("Не удалось подтвердить удаление: настройки изменяются параллельно. Профиль не удалён — повторите действие.");
        }
        finally { _metadataGate.Release(); }
    }

    private void RemovePersistedTab(ServerTabViewModel tab, bool preserveAdmin = false)
    {
        if (_effectiveConfig is { } baseline)
        {
            var target = baseline.Servers.FirstOrDefault(row => tab.ProfileId is { Length: 32 } id && row.ProfileId == id);
            if (target is not null)
            {
                if (!preserveAdmin) baseline.Servers.Remove(target);
                else { target.HiddenFromRoutes = true; target.Enabled = false; target.LocalAdminOnly = true; }
            }
        }
        _pendingPackageRouting = _pendingPackageRouting?.Primary == tab.SharedId ? null : _pendingPackageRouting;
        DiscardProfileTab(tab);
        DropUnusedPendingInvitations();
        UpdatePendingEdits();
    }

    private void _notificationCenterShowNeutral(string name)
    {
        ApplyPreparedError = "";
        // The view model has no notification center; truthful state is already visible:
        // the profile disappeared and no Apply marker was created.
        OnPropertyChanged(nameof(HasPendingVpnChanges));
        OnPropertyChanged(nameof(PendingChanges));
        OnPropertyChanged(nameof(PendingPreviewFirstLine));
        OnPropertyChanged(nameof(PendingPreviewSecondLine));
        OnPropertyChanged(nameof(PendingChangeCount));
        OnPropertyChanged(nameof(WindowTitle));
    }

    private void DiscardProfileTab(ServerTabViewModel tab)
    {
        UnhookTabHandlers(tab);
        Servers.Remove(tab);
        if (ReferenceEquals(SelectedServer, tab)) SelectedServer = Servers.FirstOrDefault();
        RecalculateConflicts();
    }

    private bool ConfirmRemoval(ServerTabViewModel tab, bool hasManagement, bool affected)
    {
        string warning = affected
            ? $"Удалить подключение «{tab.DisplayName}» с этого устройства?\n\n" +
              "Профиль используется VPN или маршрутами. Удаление будет отложенным: изменения вступят в силу после «Применить изменения». Приглашение, SSH и администрирование не изменятся."
            : $"Удалить VPN-профиль «{tab.DisplayName}» с этого устройства?\n\n" +
              "Профиль не используется VPN, приглашение на VPS и администрирование не изменятся. Удаление сохранится сразу.";
        return _dialogService.ShowYesNo(warning, "Удалить подключение с этого устройства");
    }

    private async Task RemoveUnusedAccessAsync(ClientConfig config, params string?[] ids)
    {
        foreach (var id in ids.Distinct())
        {
            if (id is not { Length: 32 } || config.Servers.Any(row => row.StoredCredentialId == id) ||
                Servers.Any(tab => tab.StoredCredentialId == id)) continue;
            try { await _profileAccess.RemoveUnreferencedAccessAsync(id); }
            catch (Exception) { _dialogService.ShowWarning("Подключение удалено. Очистка его сохранённых данных доступа не подтверждена."); }
        }
    }

    private static bool HasVpnAccess(ServerEntry entry) => entry.Enabled && !entry.RequiresInvitation && entry.ProfileId is { Length: > 0 };

    private static bool UsesProfile(ClientConfig config, ServerEntry entry)
    {
        if (!HasVpnAccess(entry)) return false;
        if (config.RoutingMode == "full") return config.FullRoutingProfileId == entry.ProfileId;
        string? primary = config.PrimaryProfileId.Length == 0 ? config.Servers.FirstOrDefault(HasVpnAccess)?.ProfileId : config.PrimaryProfileId;
        return primary == entry.ProfileId || entry.RedirectProcesses.Count != 0 || entry.RedirectDomains.Count != 0 || entry.RedirectIps.Count != 0;
    }
}
