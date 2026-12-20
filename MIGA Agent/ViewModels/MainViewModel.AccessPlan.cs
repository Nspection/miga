using System.IO;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

/// <summary>
/// MIGA-32 durable access boundary. A confirmed invitation (or port update) is written
/// to the persisted configuration immediately: the credential is stored in the local
/// service and the profile row gets its real credential reference. Only the fields that
/// influence the VPN/next start (activity, primary, rules, address, ports, protocol)
/// stay in the network draft and require Apply.
/// </summary>
public partial class MainViewModel
{
    private AccessJournal? _accessJournal;

    private AccessJournal AccessLog => _accessJournal ??= new AccessJournal(
        UserStateDirectory.AccessJournalPath(_configService.ConfigFilePath));

    private static ClientConfig CloneConfig(ClientConfig config) =>
        JsonSerializer.Deserialize<ClientConfig>(JsonSerializer.Serialize(config))!;

    private IReadOnlyList<string> KnownAccessIds(ClientConfig config) => config.Servers
        .Select(entry => entry.StoredCredentialId)
        .Concat(Servers.Select(tab => tab.StoredCredentialId))
        .Where(id => id is { Length: 32 })
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private void TryWriteJournal(AccessJournalEntry entry)
    {
        // The journal now lives in the user-writable sidecar directory. A failed write is not
        // swallowed: silently continuing would report access that cannot be recovered.
        AccessLog.Save(entry);
    }

    private static void RequireTransferableInvitation(ProtocolInvitation invitation)
    {
        invitation.EnsureTransferable();
        if (invitation.RequiresClaim)
            throw new InvalidDataException("Добавьте одноразовое приглашение через раздел администрирования.");
    }

    /// <summary>
    /// Removes credentials left behind by an interrupted access commit and closes journal
    /// entries whose configuration write already succeeded before the process stopped.
    /// Never touches a credential that is still referenced by the persisted configuration.
    /// </summary>
    private async Task RecoverAccessJournalAsync()
    {
        IReadOnlyList<AccessJournalEntry> entries;
        try { entries = AccessLog.ReadAll(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return; }
        if (entries.Count == 0) return;
        ClientConfig config;
        try { config = (await _configService.ReadSnapshotAsync()).Config; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return; }
        foreach (var entry in entries)
        {
            if (entry.State is AccessJournalState.Completed) continue;
            bool referenced = entry.CredentialRef.Length == 32 && (config.Servers.Any(row =>
                row.ProfileId == entry.CredentialRef || row.CredentialId == entry.CredentialRef) ||
                Servers.Any(tab => tab.StoredCredentialId == entry.CredentialRef));
            if (referenced)
            {
                TryWriteJournal(entry with { State = AccessJournalState.Completed, Error = null });
                continue;
            }
            if (entry.CredentialRef.Length == 32)
            {
                try { await _profileAccess.RemoveUnreferencedAccessAsync(entry.CredentialRef); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or NotSupportedException)
                { /* recovery is best effort; a repeated import stays idempotent by identity */ }
            }
            TryWriteJournal(entry with
            {
                State = AccessJournalState.Failed,
                Error = "Сохранение доступа прервано до записи настроек. Импортируйте приглашение повторно."
            });
        }
    }

    /// <summary>
    /// Persists the access link of every confirmed package invitation and returns the map
    /// placeholder profile id → real profile id. The draft is rewritten to the real ids.
    /// </summary>
    private async Task<Dictionary<string, string>> CommitExchangeAccessAsync(
        ClientConfig disk, IReadOnlyList<ExchangeAccess> access, ClientConfig draft, List<string> replacedCredentials)
    {
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        var journal = new List<AccessJournalEntry>();
        foreach (var item in access)
        {
            var parsed = ProtocolInvitation.Parse(item.Invitation);
            RequireTransferableInvitation(parsed);
            string oldId = item.Target.ProfileId;
            if (oldId is not { Length: > 0 })
                throw new InvalidDataException("Не удалось определить профиль для нового VPN-доступа.");
            var entry = new AccessJournalEntry(Guid.NewGuid().ToString("N"),
                parsed.ServerKeyFingerprint ?? "", parsed.ClientId ?? "", oldId, "", AccessJournalState.Prepared);
            TryWriteJournal(entry);
            string actual = await _profileAccess.ImportNewAsync(item.Invitation.Trim(), KnownAccessIds(disk));
            if (actual.Length != 32)
                throw new InvalidDataException("Локальная служба вернула неверную ссылку на VPN-доступ.");
            mapping[oldId] = actual;
            entry = entry with { CredentialRef = actual, State = AccessJournalState.SecretStored };
            TryWriteJournal(entry);
            journal.Add(entry);
        }

        // Rewrite the visible draft to the real profile ids. Everything the user sees in
        // the preview (activity, rules, primary selection) stays as the network draft.
        foreach (var (oldId, actual) in mapping)
        {
            foreach (var row in draft.Servers.Where(row => row.ProfileId == oldId))
            {
                row.ProfileId = actual;
                row.CredentialId = null;
            }
            UserPackageExchange.RemapProfileId(draft, oldId, actual);
        }
        ClientConfigCodec.Validate(draft);

        // The access part written immediately is network-neutral: profile link + endpoint
        // metadata of a brand-new row, but never its activity, rules or primary selection.
        await _metadataGate.WaitAsync();
        try
        {
            for (int attempt = 0; attempt <= 3; attempt++)
            {
                var snapshot = await _configService.ReadSnapshotAsync();
                var persisted = CloneConfig(snapshot.Config);
                foreach (var item in access)
                {
                    string actual = mapping[item.Target.ProfileId!];
                    var draftRow = draft.Servers.First(row => row.ProfileId == actual);
                    string? replaced = ApplyDurableAccessRow(persisted, item, actual, draftRow);
                    if (replaced is { Length: 32 } && replaced != actual) replacedCredentials.Add(replaced);
                }
                ClientConfigCodec.Validate(persisted);
                bool alreadyApplied = SameConfig(persisted, snapshot.Config);
                if (alreadyApplied) break;
                var revision = await _configService.TrySaveWithRevisionAsync(persisted, snapshot);
                if (revision is null) continue;
                foreach (var entry in journal.ToArray())
                {
                    var written = entry with { State = AccessJournalState.AccessStored };
                    TryWriteJournal(written);
                    journal[journal.IndexOf(entry)] = written;
                }
                // Update the baselines without discarding the network draft.
                _restoringEdits = true;
                try { AcceptActiveConfig(persisted); }
                finally { _restoringEdits = false; }
                break;
            }
            if ((await _configService.ReadSnapshotAsync()).Config.Servers.All(row =>
                    mapping.Values.All(actual => row.ProfileId != actual && row.CredentialId != actual)))
                throw new IOException("Не удалось сохранить доступ: настройки изменились. Повторите импорт.");
        }
        finally { _metadataGate.Release(); }

        foreach (var entry in journal)
            TryWriteJournal(entry with { State = AccessJournalState.Completed, Error = null });
        return mapping;
    }

    private static string? ApplyDurableAccessRow(ClientConfig persisted, ExchangeAccess access, string actual, ServerEntry draftRow)
    {
        // Existing persisted profile (the preview gave it a fresh placeholder id):
        // only the credential link changes; address/ports/protocol/activity stay in draft.
        var previous = !string.IsNullOrEmpty(access.PreviousProfileId)
            ? persisted.Servers.FirstOrDefault(row => row.ProfileId == access.PreviousProfileId) : null;
        if (previous is not null)
        {
            string? previousCredential = previous.StoredCredentialId;
            previous.AccessProtocol = draftRow.AccessProtocol;
            previous.PinnedPort = draftRow.PinnedPort;
            previous.ProfileId = actual;
            previous.CredentialId = null;
            previous.RequiresInvitation = false;
            UserPackageExchange.RemapProfileId(persisted, access.PreviousProfileId!, actual);
            return previousCredential;
        }
        // A revoked row kept its SharedId (the revocation may still be only a draft, so
        // the persisted row can still carry the previous credential). Re-attach the new
        // credential to that same logical row instead of duplicating the SharedId.
        var revoked = !string.IsNullOrEmpty(access.Target.SharedId)
            ? persisted.Servers.FirstOrDefault(row => row.SharedId == access.Target.SharedId) : null;
        if (revoked is not null)
        {
            string? previousCredential = revoked.StoredCredentialId;
            revoked.PinnedPort = draftRow.PinnedPort;
            revoked.AccessProtocol = draftRow.AccessProtocol;
            revoked.ProfileId = actual;
            revoked.CredentialId = null;
            revoked.RequiresInvitation = false;
            return previousCredential;
        }
        if (persisted.Servers.Any(row => row.ProfileId == actual)) return null;
        persisted.Servers.Add(new ServerEntry
        {
            ProfileId = actual,
            SharedId = draftRow.SharedId,
            ConnectionName = draftRow.ConnectionName,
            ServerIp = draftRow.ServerIp,
            ControlPorts = new PortRange { Start = draftRow.ControlPorts.Start, End = draftRow.ControlPorts.End },
            Protocol = draftRow.Protocol,
            PinnedPort = draftRow.PinnedPort,
            AccessProtocol = draftRow.AccessProtocol,
            Enabled = false,
            HiddenFromRoutes = false,
            RequiresInvitation = false,
            LocalAdminOnly = draftRow.LocalAdminOnly,
            PackageImportSources = draftRow.PackageImportSources?.ToList(),
            Binding = new RuleBinding(),
            RedirectProcesses = [],
            RedirectIps = [],
            RedirectDomains = []
        });
        return null;
    }

    /// <summary>
    /// Importing an access must not by itself switch a profile on: when the only network
    /// effect of the preview was "new/returned profile becomes enabled" and it is not the
    /// primary/rule target, the durable access row stays inactive exactly like the design
    /// ("новый сервер сохраняется сразу и не активен"). Any real network delta (primary,
    /// rules, routing mode, changed endpoint) keeps the previewed activity in the draft.
    /// </summary>
    private static void NormalizeNeutralAccessDraft(ClientConfig draft, ClientConfig persisted, IEnumerable<string> actualIds)
    {
        var ids = actualIds.ToHashSet(StringComparer.Ordinal);
        var candidate = CloneConfig(draft);
        foreach (var id in ids)
        {
            var row = candidate.Servers.FirstOrDefault(server => server.ProfileId == id);
            var baseline = persisted.Servers.FirstOrDefault(server => server.ProfileId == id);
            if (row is null || baseline is null) return;
            row.Enabled = baseline.Enabled && !baseline.HiddenFromRoutes;
        }
        // Is the activity of the access rows the only difference the import introduced?
        var changes = NetworkEditorPlan.Describe(candidate, draft);
        if (changes.Count == 0 || changes.Any(item =>
                !item.Key.StartsWith("enabled:", StringComparison.Ordinal) ||
                !ids.Contains(item.Key["enabled:vpn:".Length..]))) return;
        // A row that is selected as primary/full or used by rules must stay active:
        // disabling it would make the draft invalid.
        if (NetworkInvariants.Validate(candidate).Count > 0) return;
        foreach (var id in ids)
        {
            var row = draft.Servers.FirstOrDefault(server => server.ProfileId == id);
            var baseline = persisted.Servers.FirstOrDefault(server => server.ProfileId == id);
            if (row is not null && baseline is not null) row.Enabled = baseline.Enabled && !baseline.HiddenFromRoutes;
        }
    }

    /// <summary>
    /// Metadata is written immediately and independently of the draft. A concurrent rename,
    /// logging change or list rename that happened while the access was being stored must
    /// not be rolled back by the older preview snapshot.
    /// </summary>
    private static void RebaseMetadataFromPersisted(ClientConfig draft, ClientConfig persisted)
    {
        draft.LogLevel = persisted.LogLevel;
        draft.ConfigVersion = persisted.ConfigVersion;
        foreach (var row in draft.Servers)
        {
            var match = !string.IsNullOrEmpty(row.ProfileId)
                ? persisted.Servers.FirstOrDefault(p => p.ProfileId == row.ProfileId)
                : null;
            match ??= !string.IsNullOrEmpty(row.SharedId)
                ? persisted.Servers.FirstOrDefault(p => p.SharedId == row.SharedId) : null;
            if (match is null) continue;
            row.ConnectionName = match.ConnectionName;
            row.PackageImportSources = match.PackageImportSources?.ToList();
            row.LocalAdminOnly = match.LocalAdminOnly;
        }
        for (int index = 0; index < draft.RuleLists.Count; index++)
        {
            var list = draft.RuleLists[index];
            var match = persisted.RuleLists.FirstOrDefault(row => row.Id == list.Id);
            if (match is not null)
                draft.RuleLists[index] = list with
                {
                    Name = match.Name, Source = match.Source, RemoteId = match.RemoteId, Version = match.Version
                };
        }
    }

    /// <summary>
    /// Invitation applied to an existing/new tab ("Добавить/Изменить приглашение"):
    /// confirm → import credential → durable profile link; the tab keeps the visible
    /// network draft (activity, address, ports, rules) for a separate Apply.
    /// </summary>
    private async Task StageInvitationForTabDurablyAsync(ServerTabViewModel tab, ProtocolInvitation invitation, string value)
    {
        await _metadataGate.WaitAsync();
        try
        {
            var snapshot = await _configService.ReadSnapshotAsync();
            var persisted = CloneConfig(snapshot.Config);
            string? actual = null;
            string? replacedCredential = null;
            for (int attempt = 0; attempt <= 3; attempt++)
            {
                var known = KnownAccessIds(persisted);
                actual ??= await _profileAccess.ImportNewAsync(value.Trim(), known);
                if (actual.Length != 32) throw new InvalidDataException("Локальная служба вернула неверную ссылку на VPN-доступ.");

                var candidate = CloneConfig(persisted);
                bool existing = tab.ProfileId is { Length: > 0 } id &&
                    candidate.Servers.Count(row => row.ProfileId == id) == 1;
                if (existing)
                {
                    var row = candidate.Servers.Single(entry => entry.ProfileId == tab.ProfileId);
                    replacedCredential = row.StoredCredentialId;
                    row.CredentialId = actual;
                    row.PinnedPort = invitation.PinnedPort;
                    row.AccessProtocol = invitation.AccessProtocol;
                    if (invitation.FixedTransport) row.MirrorProfileId = row.AdminMirrorProfileId = null;
                    row.RequiresInvitation = false;
                }
                else
                {
                    var revoked = !string.IsNullOrEmpty(tab.SharedId)
                        ? candidate.Servers.FirstOrDefault(entry => entry.SharedId == tab.SharedId && string.IsNullOrEmpty(entry.ProfileId)) : null;
                    if (revoked is not null)
                    {
                        replacedCredential = revoked.StoredCredentialId;
                        revoked.PinnedPort = invitation.PinnedPort;
                        revoked.AccessProtocol = invitation.AccessProtocol;
                        revoked.ProfileId = actual;
                        revoked.CredentialId = null;
                        revoked.RequiresInvitation = false;
                    }
                    else
                    {
                        candidate.Servers.Add(new ServerEntry
                        {
                            ProfileId = actual,
                            SharedId = tab.SharedId,
                            ConnectionName = tab.ConnectionName,
                            ServerIp = invitation.Host,
                            ControlPorts = new PortRange { Start = invitation.FirstPort, End = invitation.LastPort },
                            Protocol = invitation.Protocol,
                            PinnedPort = invitation.PinnedPort,
                            AccessProtocol = invitation.AccessProtocol,
                            Enabled = false,
                            HiddenFromRoutes = false,
                            RequiresInvitation = false,
                            LocalAdminOnly = invitation.DeviceBound
                        });
                    }
                }
                ClientConfigCodec.Validate(candidate);
                if (await _configService.TrySaveWithRevisionAsync(candidate, snapshot) is null)
                {
                    snapshot = await _configService.ReadSnapshotAsync();
                    persisted = CloneConfig(snapshot.Config);
                    continue;
                }
                _restoringEdits = true;
                try
                {
                    AcceptActiveConfig(candidate);
                    if (existing)
                    {
                        tab.CredentialId = actual;
                        tab.SetInvitationForEditing(tab.ProfileId!, invitation);
                        tab.ConnectionStatus = "Приглашение сохранено. Изменения подключения ожидают применения.";
                    }
                    else
                    {
                        tab.CredentialId = null;
                        tab.SetInvitationForEditing(actual, invitation);
                        tab.ConnectionStatus = "Приглашение сохранено. Изменения подключения ожидают применения.";
                    }
                }
                finally { _restoringEdits = false; }
                RefreshEditedRouting(offerSplit: false);
                UpdatePendingEdits();
                if (replacedCredential is { Length: 32 } && replacedCredential != actual)
                    await RemoveUnusedAccessAsync(candidate, replacedCredential);
                return;
            }
            throw new IOException("Не удалось сохранить приглашение: настройки изменяются параллельно. Повторите действие.");
        }
        finally { _metadataGate.Release(); }
    }

}
