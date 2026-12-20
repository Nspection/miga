using System.IO;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    private InvitationImportJournal? _invitationImportJournal;
    internal string InvitationConfigPath => _configService.ConfigFilePath;
    internal InvitationImportJournal InvitationImports => _invitationImportJournal ??= new(_configService.ConfigFilePath);

    internal async Task<InvitationImportPlan> PlanInvitationAsync(string value, string name, InvitationImportSource source,
        string? choice, string? replacementId, Func<ServerEntry, ProtocolInvitation, bool> hasAdministration)
    {
        var invitation = ProtocolInvitation.Parse(value);
        var identity = invitation.RequiresClaim && AdminInvitationClaim.TryDerive(value) is { } bound
            ? ProtocolInvitation.Parse(bound) : invitation;
        bool admin = invitation.RequiresClaim || invitation.DeviceBound;
        bool wantsVpn = !admin || source == InvitationImportSource.MyServers;
        var snapshot = await _configService.ReadSnapshotAsync();
        var rows = snapshot.Config.Servers;
        var exact = new List<(int Index, ProtocolInvitation Access)>();
        var related = new List<int>();
        var administratorRows = new HashSet<int>();
        bool replacementMatches = replacementId == null;
        int? replacementIndex = null;
        int? vacantSelection = null;
        bool installedBoundCredential = false;
        bool changedVpn = false;
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            ProtocolInvitation? saved = null;
            bool matchesVpn = false;
            if (!row.RequiresInvitation && row.StoredCredentialId is { } credential)
            {
                try
                {
                    var stored = await _profileAccess.ExportAccessAsync(credential);
                    saved = ProtocolInvitation.Parse(stored);
                    if (invitation.DeviceBound && saved.DeviceBound &&
                        saved.ServerKeyFingerprint == identity.ServerKeyFingerprint && saved.ClientId == identity.ClientId)
                        installedBoundCredential |= AdminInvitationClaim.SameCredentials(value, stored);
                    if (!admin) matchesVpn = InvitationImportJournal.SameVpnInvitation(value, stored) &&
                        string.Equals(row.ServerIp, identity.Host, StringComparison.OrdinalIgnoreCase) &&
                        row.ControlPorts.Start == identity.FirstPort && row.ControlPorts.End == identity.LastPort;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException)
                { /* An unavailable credential may be a conflict, but cannot prove a matching access. */ }
            }
            if ((admin || matchesVpn) && saved != null && saved.ServerKeyFingerprint == identity.ServerKeyFingerprint && saved.ClientId == identity.ClientId)
                exact.Add((index, saved));
            if (!admin && !matchesVpn && saved != null && saved.ServerKeyFingerprint == identity.ServerKeyFingerprint &&
                saved.ClientId == identity.ClientId && !row.HiddenFromRoutes) changedVpn = true;
            if (saved != null && hasAdministration(row, saved)) administratorRows.Add(index);
            bool sameServer = saved != null ? saved.ServerKeyFingerprint == identity.ServerKeyFingerprint
                : string.Equals(row.ServerIp, identity.Host, StringComparison.OrdinalIgnoreCase);
            bool selectedRow = replacementId != null && (row.ProfileId == replacementId || row.SharedId == replacementId);
            if (selectedRow && row.RequiresInvitation) vacantSelection = index;
            if (selectedRow && (sameServer || !admin && (identity.FixedTransport || row.FixedTransport)))
            {
                replacementMatches = true;
                if (saved == null || administratorRows.Contains(index)) replacementIndex = index;
            }
            if ((sameServer || selectedRow && !admin || !identity.FixedTransport && !row.FixedTransport && string.Equals(row.ServerIp, identity.Host, StringComparison.OrdinalIgnoreCase)) &&
                (selectedRow || wantsVpn && !row.HiddenFromRoutes))
                related.Add(index);
        }
        if (invitation.DeviceBound && !installedBoundCredential)
            throw new InvalidDataException("Этот доступ не подтверждён на данном устройстве. Запросите новое одноразовое приглашение.");
        var vpn = exact.Where(match => !rows[match.Index].HiddenFromRoutes).Select(match => (int?)match.Index).FirstOrDefault();
        var management = exact.Where(match => administratorRows.Contains(match.Index))
            .Select(match => (int?)match.Index).FirstOrDefault();
        bool addVpn = wantsVpn && vpn == null;
        bool addAdmin = admin && management == null;
        int? target = vpn ?? management ?? exact.Select(match => (int?)match.Index).FirstOrDefault();
        var choices = new List<InvitationImportChoice>();
        bool replace = false;
        if (!admin && vacantSelection is { } vacant && target == null)
        {
            if (replacementMatches)
                return new(snapshot, invitation, name, true, false, vacant, false, false, []);
            return new(snapshot, invitation, name, true, false, choice == "update-profile" ? vacant : null, false, false,
                [new("update-profile", $"Добавить доступ в «{UserPackageExchange.DisplayName(rows[vacant])}» и обновить адрес"),
                 new("separate", "Добавить приглашение отдельно")],
                "Адрес приглашения отличается от прежнего адреса выбранного профиля.");
        }
        if (admin && replacementIndex is { } selected && (target != selected || addAdmin))
        {
            var previous = rows[selected];
            choices.Add(new("replace-admin", $"Заменить доступ администратора · {UserPackageExchange.DisplayName(previous)}"));
            choices.Add(new("separate", "Сохранить текущий доступ и добавить приглашение отдельно"));
            var plan = new InvitationImportPlan(snapshot, invitation, name, false, addAdmin || choice != "separate",
                target, false, exact.Count != 0, choices, "Выберите, что сделать с существующим административным доступом.");
            if (choice != "replace-admin") return plan;
            // An administration-only profile can keep its row ID. A visible VPN must
            // keep its credential, so move only the role to the new administration row.
            return previous.HiddenFromRoutes && target == null
                ? plan with { RowIndex = selected, Replace = true }
                : plan with { ReplaceAdministrationId = previous.ProfileId };
        }
        if (!replacementMatches && (addVpn || addAdmin))
            return new(snapshot, invitation, name, addVpn, addAdmin, target, false, exact.Count != 0,
                [new("separate", "Добавить приглашение отдельно")], "Это приглашение относится к другому VPS.");
        if (target == null && addVpn && related.Count > 0)
        {
            bool Vacant(int index) => rows[index].RequiresInvitation || string.IsNullOrEmpty(rows[index].StoredCredentialId);
            string Key(int index) => UserPackageExchange.ExchangeId(rows[index]);
            if (related.Count == 1 && Vacant(related[0]) &&
                rows[related[0]].ControlPorts.Start == invitation.FirstPort &&
                rows[related[0]].ControlPorts.End == invitation.LastPort) target = related[0];
            else
            {
                choices.Add(new("separate", "Сохранить текущие данные и добавить отдельный профиль"));
                foreach (int index in related)
                {
                    var row = rows[index];
                    if ((admin || administratorRows.Contains(index)) && !Vacant(index)) continue;
                    choices.Add(new(Key(index), $"{(Vacant(index) ? "Добавить доступ в" : "Заменить доступ в")} «{UserPackageExchange.DisplayName(row)}» · {row.ServerIp} · №{index + 1}"));
                }
                int indexSelected = related.FirstOrDefault(index => Key(index) == choice, -1);
                if (indexSelected >= 0 && choices.Any(item => item.Key == choice))
                {
                    target = indexSelected;
                    replace = !Vacant(indexSelected);
                }
            }
        }
        return new(snapshot, invitation, name, addVpn, addAdmin, target, replace, exact.Count != 0, choices,
            choices.Count == 0 ? null : changedVpn
                ? "Приглашение меняет адрес, порты или реквизиты сохранённого доступа. Выберите, куда его добавить."
                : "У этого VPS уже есть профили. Выберите, куда добавить доступ.");
    }

    internal Task<ClientConfigSnapshot> ReadDeviceSnapshotAsync() => _configService.ReadSnapshotAsync();

    internal async Task<bool> CanAddDeviceAsync(ClientConfigSnapshot snapshot, string fingerprint, AdminCardProfile? grant)
    {
        if (!CanInteractWithConfiguration || ApplyConfigurationCommand.IsRunning || _serviceTransitionInProgress) return false;
        bool found = grant == null;
        foreach (var row in snapshot.Config.Servers)
        {
            if (row.RequiresInvitation || row.StoredCredentialId is not { } credential) continue;
            var access = ProtocolInvitation.Parse(await _profileAccess.ExportAccessAsync(credential));
            if (!string.Equals(access.ServerKeyFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase)) continue;
            if (!row.HiddenFromRoutes) return false;
            if (grant == null) continue;
            if (row.ProfileId == grant.Id && credential == grant.Profile.StoredCredentialId &&
                access.ClientId == grant.ClientId && ManagedServerEntry.SameHost(grant.Host, access.Host))
                found = true;
        }
        return found;
    }

    internal async Task<bool> SaveDeviceAccessAsync(ClientConfigSnapshot snapshot, ServerEntry? target,
        AdminCardProfile? grant, string name, string value, ServerAdminRequest? readGrant = null,
        (bool Explicit, string? Id) mirror = default)
    {
        var invitation = ProtocolInvitation.Parse(value);
        if (invitation.FixedTransport) mirror = (true, null);
        if (invitation.RequiresClaim || grant == null && invitation.DeviceBound ||
            target != null && (!snapshot.Config.Servers.Contains(target) || !target.RequiresInvitation ||
                !ManagedServerEntry.SameHost(target.ServerIp, invitation.Host))) throw new InvalidDataException();
        var rows = snapshot.Config.Servers;
        if (mirror.Id != null && (!mirror.Explicit || !rows.Any(candidate =>
            candidate.ProfileId == mirror.Id && !candidate.HiddenFromRoutes &&
            !candidate.RequiresInvitation && candidate.MirrorProfileId == null &&
            !ManagedServerEntry.SameHost(candidate.ServerIp, invitation.Host))))
            throw new InvalidDataException("Проверьте доступность выбранного зеркала.");
        if (grant != null)
        {
            var source = rows.Single(row => row.ProfileId == grant.Id && row.HiddenFromRoutes &&
                !row.RequiresInvitation && row.StoredCredentialId == grant.Profile.StoredCredentialId);
            if (grant.ClientId != invitation.ClientId || grant.Fingerprint != invitation.ServerKeyFingerprint ||
                !ManagedServerEntry.SameHost(grant.Host, invitation.Host) || _pendingInvitations.ContainsKey(grant.Id) ||
                _pendingPortUpdates.ContainsKey(grant.Id)) throw new InvalidDataException();
            if (readGrant == null || !await ServerAdministration.IsAdminClientAsync(readGrant, grant.ClientId,
                requireActive: true)) return false;
            target ??= source;
        }
        var plan = new InvitationImportPlan(snapshot, invitation, name, true, false,
            target == null ? null : rows.IndexOf(target), false, grant != null, []);
        var pending = new PendingInvitation(InvitationImportJournal.Id(invitation), value, name,
            InvitationImportSource.LocalIssue, null, null, plan.Effects, SetMirror: mirror.Explicit, MirrorId: mirror.Id);
        if (grant != null)
            return await CommitInvitationAsync(plan, pending, value, grant) == grant.Id;

        if (InvitationImports.Read(pending.Id) is { Completed: false } previous)
        {
            if (previous.Effects != pending.Effects || previous.Value != value) throw new InvalidDataException();
            pending = mirror.Explicit ? previous with { SetMirror = true, MirrorId = mirror.Id } : previous;
        }
        InvitationImports.Save(pending);
        var id = await CommitInvitationAsync(plan, pending, value);
        InvitationImports.Save(pending with { Completed = true, Value = "" });
        return id != null;
    }

    internal async Task<string?> CommitInvitationAsync(InvitationImportPlan plan, PendingInvitation operation, string value, AdminCardProfile? grant = null)
    {
        if (!CanInteractWithConfiguration || ApplyConfigurationCommand.IsRunning || _serviceTransitionInProgress)
            throw new InvalidOperationException("Дождитесь завершения текущей операции.");
        _exchangeBusy = true;
        NotifyHomeStatus();
        await _metadataGate.WaitAsync();
        try
        {
            var snapshot = await _configService.ReadSnapshotAsync();
            if (snapshot.Revision != plan.Snapshot.Revision)
                throw new IOException("Настройки изменились. Продолжите импорт, чтобы проверить действия.");
            var invitation = ProtocolInvitation.Parse(value);
            if (plan.DeferredVpnReplacement)
            {
                var existing = snapshot.Config.Servers[plan.RowIndex!.Value];
                var tab = Servers.SingleOrDefault(item => item.ProfileId == existing.ProfileId &&
                    item.StoredCredentialId == existing.StoredCredentialId);
                if (tab?.ProfileId is not { } profileId)
                    throw new IOException("Профиль изменился. Откройте приглашение заново.");
                if (_pendingInvitations.TryGetValue(profileId, out var staged) && staged != value)
                    throw new InvalidOperationException("Сначала примените или отмените подготовленную замену доступа.");
                _pendingInvitations[profileId] = value;
                _pendingPortUpdates.Remove(profileId);
                tab.SetInvitationForEditing(profileId, invitation);
                if (operation.SetMirror) tab.MirrorProfileId = operation.MirrorId;
                tab.ConnectionStatus = "Замена приглашения ожидает применения.";
                UpdatePendingEdits();
                return profileId;
            }
            var desired = CloneConfig(snapshot.Config);
            bool hadDraft = HasClientEdits;
            var draft = hadDraft || plan.Replace ? CaptureClientConfig(validateMss: false) : null;
            var row = plan.RowIndex is { } index ? desired.Servers[index] : null;
            var previousCredential = row?.StoredCredentialId;
            bool attachNewAccess = row == null || row.RequiresInvitation || previousCredential == null;
            string? id = row?.ProfileId;
            string? shared = row?.SharedId;
            string credential;
            if (grant != null && attachNewAccess)
            {
                // Reuse the administration identity while retaining the vacant row's shared ID and rules.
                foreach (var config in draft == null ? new[] { desired } : new[] { desired, draft })
                {
                    var hidden = config.Servers.Single(item => item.ProfileId == grant.Id);
                    if (!AdministrationOnly(config, hidden) || hidden.Binding.Lists.Count != 0)
                        throw new InvalidOperationException("Проверьте правила скрытого профиля.");
                    config.Servers.Remove(hidden);
                }
                row!.ProfileId = grant.Id;
                row.LocalAdminOnly = grant.Profile.LocalAdminOnly;
                credential = grant.Profile.StoredCredentialId!;
            }
            else if (previousCredential != null && !plan.Replace && row is { RequiresInvitation: false })
                credential = previousCredential;
            else
            {
                // The plan already matched full credentials. Older service versions
                // deduplicate the supplied candidates by client ID and server key alone.
                credential = operation.CredentialId ?? await _profileAccess.ImportNewAsync(value, []);
                if (credential.Length != 32) throw new InvalidDataException("Локальная служба вернула неверную ссылку на VPN-доступ.");
                InvitationImports.Save(operation with { CredentialId = credential });
            }
            if (row == null)
            {
                row = new ServerEntry { ConnectionName = plan.Name, Enabled = false, HiddenFromRoutes = !plan.AddVpn };
                desired.Servers.Add(row);
            }
            if (attachNewAccess || plan.Replace)
            {
                row.ServerIp = invitation.Host;
                row.ControlPorts = new() { Start = invitation.FirstPort, End = invitation.LastPort };
                row.Protocol = invitation.Protocol;
                row.PinnedPort = invitation.PinnedPort;
                row.AccessProtocol = invitation.AccessProtocol;
                if (invitation.FixedTransport) row.AdminMirrorProfileId = row.MirrorProfileId = null;
            }
            if (operation.SetMirror && plan.AddVpn) row.MirrorProfileId = operation.MirrorId;
            if (operation.SetMirror && plan.AddAdministration) row.AdminMirrorProfileId = operation.MirrorId;
            row.ProfileId ??= credential;
            row.CredentialId = row.ProfileId == credential ? null : credential;
            row.RequiresInvitation = false;
            row.LocalAdminOnly |= plan.AddAdministration;
            if (plan.AddVpn) row.HiddenFromRoutes = false;
            ClientConfigCodec.Validate(desired);
            if (await _configService.TrySaveWithRevisionAsync(desired, snapshot) == null)
                throw new IOException("Настройки изменились. Продолжите импорт, чтобы проверить действия.");

            if (draft != null)
            {
                var edited = draft.Servers.FirstOrDefault(item => id != null && item.ProfileId == id ||
                    shared != null && item.SharedId == shared);
                if (edited == null) draft.Servers.Add(row);
                else
                {
                    edited.ProfileId = row.ProfileId;
                    if (operation.SetMirror && plan.AddVpn) edited.MirrorProfileId = row.MirrorProfileId;
                    if (operation.SetMirror && plan.AddAdministration) edited.AdminMirrorProfileId = row.AdminMirrorProfileId;
                    edited.CredentialId = row.CredentialId;
                    edited.RequiresInvitation = false;
                    edited.LocalAdminOnly = row.LocalAdminOnly;
                    if (plan.AddVpn) edited.HiddenFromRoutes = false;
                    if (plan.Replace || attachNewAccess)
                    {
                        edited.ServerIp = invitation.Host;
                        edited.ControlPorts = new() { Start = invitation.FirstPort, End = invitation.LastPort };
                        edited.Protocol = invitation.Protocol;
                        edited.PinnedPort = row.PinnedPort;
                        edited.AccessProtocol = row.AccessProtocol;
                        if (invitation.FixedTransport) edited.AdminMirrorProfileId = edited.MirrorProfileId = null;
                    }
                }
            }
            var unconfigured = Servers.Where(tab => tab.IsDirty && !tab.CanShareProfile).ToArray();
            ShowClientConfig(draft ?? desired, desired);
            foreach (var tab in unconfigured)
            {
                HookTabHandlers(tab);
                Servers.Add(tab);
            }
            DropUnusedPendingInvitations();
            UpdatePendingEdits();
            if (plan.Replace && previousCredential != null && previousCredential != credential)
                await RemoveUnusedAccessAsync(desired, previousCredential);
            return row.ProfileId;
        }
        finally
        {
            _metadataGate.Release();
            _exchangeBusy = false;
            NotifyHomeStatus();
        }
    }
}
