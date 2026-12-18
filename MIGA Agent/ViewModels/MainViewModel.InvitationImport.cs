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
        bool replacementMatches = replacementId == null;
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            ProtocolInvitation? saved = null;
            if (!row.RequiresInvitation && row.StoredCredentialId is { } credential)
            {
                try { saved = ProtocolInvitation.Parse(await _profileAccess.ExportAccessAsync(credential)); }
                catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException)
                { /* An unavailable credential may be a conflict, but cannot prove a matching access. */ }
            }
            if (saved != null && saved.ServerKeyFingerprint == identity.ServerKeyFingerprint && saved.ClientId == identity.ClientId)
                exact.Add((index, saved));
            bool sameServer = saved != null ? saved.ServerKeyFingerprint == identity.ServerKeyFingerprint
                : string.Equals(row.ServerIp, identity.Host, StringComparison.OrdinalIgnoreCase);
            if (sameServer && row.ProfileId == replacementId) replacementMatches = true;
            if ((sameServer || string.Equals(row.ServerIp, identity.Host, StringComparison.OrdinalIgnoreCase)) &&
                (row.ProfileId == replacementId || wantsVpn && !row.HiddenFromRoutes))
                related.Add(index);
        }
        var vpn = exact.Where(match => !rows[match.Index].HiddenFromRoutes).Select(match => (int?)match.Index).FirstOrDefault();
        var management = exact.Where(match => hasAdministration(rows[match.Index], match.Access))
            .Select(match => (int?)match.Index).FirstOrDefault();
        bool addVpn = wantsVpn && vpn == null;
        bool addAdmin = admin && management == null;
        int? target = vpn ?? management ?? exact.Select(match => (int?)match.Index).FirstOrDefault();
        var choices = new List<InvitationImportChoice>();
        bool replace = false;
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
                    if (row.LocalAdminOnly && !Vacant(index)) continue;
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
            choices.Count > 0 ? "У этого VPS уже есть профили. Выберите, куда добавить доступ." : null);
    }

    internal async Task<string?> CommitInvitationAsync(InvitationImportPlan plan, PendingInvitation operation, string value)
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
            var desired = CloneConfig(snapshot.Config);
            bool hadDraft = HasClientEdits;
            var draft = hadDraft || plan.Replace ? CaptureClientConfig(validateMss: false) : null;
            var row = plan.RowIndex is { } index ? desired.Servers[index] : null;
            var previousCredential = row?.StoredCredentialId;
            bool attachNewAccess = row == null || row.RequiresInvitation || previousCredential == null;
            string? id = row?.ProfileId;
            string? shared = row?.SharedId;
            string credential;
            if (previousCredential != null && !plan.Replace && row is { RequiresInvitation: false })
                credential = previousCredential;
            else
            {
                credential = operation.CredentialId ?? await _profileAccess.ImportNewAsync(value, KnownAccessIds(desired));
                if (credential.Length != 32) throw new InvalidDataException("Локальная служба вернула неверную ссылку на VPN-доступ.");
                InvitationImports.Save(operation with { CredentialId = credential });
            }
            if (row == null)
            {
                row = new ServerEntry { ConnectionName = plan.Name, Enabled = false, HiddenFromRoutes = !plan.AddVpn };
                desired.Servers.Add(row);
            }
            if (attachNewAccess)
            {
                row.ServerIp = invitation.Host;
                row.ControlPorts = new() { Start = invitation.FirstPort, End = invitation.LastPort };
                row.Protocol = invitation.Protocol;
            }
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
                    edited.CredentialId = row.CredentialId;
                    edited.RequiresInvitation = false;
                    edited.LocalAdminOnly = row.LocalAdminOnly;
                    if (plan.AddVpn) edited.HiddenFromRoutes = false;
                    if (plan.Replace || attachNewAccess)
                    {
                        edited.ServerIp = invitation.Host;
                        edited.ControlPorts = new() { Start = invitation.FirstPort, End = invitation.LastPort };
                        edited.Protocol = invitation.Protocol;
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
