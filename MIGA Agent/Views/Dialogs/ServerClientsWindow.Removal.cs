using System.IO;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using MIGA_Agent.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow
{
    private const string RemoveInvitationLabel = "Удалить приглашение";
    private const string WaitingForServer = "Ждём связи с основным сервером";
    private const string WaitingForPeer = "Доступ закрыт на этом сервере. Ждём подтверждения очистки второго сервера.";
    private const string LegacyRemoval = "Для полного удаления обновите MIGA на сервере.";
    private const string RemovalConflict = "Приглашение изменилось. Обновите список и подтвердите удаление заново.";

    private sealed record Removal(Guid Id, ClientRow Row, string Initiator)
    {
        public string? PeerId { get; set; }
        public Guid LegacyId { get; init; } = Guid.NewGuid();
        public Guid PeerOperation { get; init; } = Guid.NewGuid();
        public string? Binding { get; init; }
        public ulong? PeerRevision { get; set; }
        public bool LegacyAccepted { get; set; }
        public bool LegacyUnsupported { get; set; }
        public bool ClosedHere { get; set; }
        public bool ClosedPeer { get; set; }
        public bool PrimaryDenied { get; set; }
        public string Status { get; set; } = "Удаляем приглашение…";
        public bool Stopped { get; set; }
    }

    internal Func<string, string?, Task<ServerAdminRequest>>? BindRemovalRequest { get; init; }
    internal Action<string, string>? SupersedeRevocation { get; init; }
    internal Func<MirrorOption[]>? RemovalMirrors { get; init; }

    private readonly Dictionary<string, Removal> removals = new(StringComparer.Ordinal);
    private readonly HashSet<string> closedRemovals = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> removalWorkers = [];
    private static readonly ConcurrentDictionary<string, byte> RunningRemovalSteps = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Controls.TextBlock removalSummary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly System.Windows.Controls.TextBlock removalDetail = new() { TextWrapping = TextWrapping.Wrap };
    private System.Windows.Controls.Button deleteInvitation = null!;

    private string RemovalPath(Removal item) => JournalPath + ".remove-" +
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(RemovalKey(item.Row))));

    private void SaveRemoval(Removal item)
    {
        if (TargetIdentity == null) return;
        string path = RemovalPath(item);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(item), Purpose, DataProtectionScope.CurrentUser);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private void LoadRemovals()
    {
        if (TargetIdentity == null || !Directory.Exists(Path.GetDirectoryName(JournalPath))) return;
        foreach (string path in Directory.EnumerateFiles(Path.GetDirectoryName(JournalPath)!, Path.GetFileName(JournalPath) + ".remove-*"))
        {
            if (Path.GetFileName(path).Length != Path.GetFileName(JournalPath).Length + ".remove-".Length + 64) continue;
            try
            {
                var item = JsonSerializer.Deserialize<Removal>(ProtectedData.Unprotect(File.ReadAllBytes(path),
                    Purpose, DataProtectionScope.CurrentUser));
                if (item != null && item.Id != Guid.Empty && RemovalPath(item) == path)
                    removals.TryAdd(RemovalKey(item.Row), item);
            }
            catch (Exception error) when (Recoverable(error) || error is CryptographicException or UnauthorizedAccessException)
            {
                notifications.Show("Приглашения", "Не удалось прочитать сохранённое удаление.", NotificationKind.Warning);
            }
        }
    }

    private static string RemovalKey(ClientRow row) => row.Route?.Id ?? row.Id;

    private void UpdateRemovalPresentation()
    {
        var selected = clients.SelectedItem as ClientRow;
        Removal? item = null;
        if (selected != null) removals.TryGetValue(RemovalKey(selected), out item);
        removalDetail.Text = item?.Status ?? "";
        removalSummary.Text = string.Join("\n", removals.Values.Select(value => value.Row.Name + " · " + value.Status));
        removalDetail.Visibility = removalDetail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        removalSummary.Visibility = removalSummary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (deleteInvitation != null)
        {
            deleteInvitation.Visibility = selected is { HasDetails: true } ? Visibility.Visible : Visibility.Collapsed;
            deleteInvitation.IsEnabled = selected is { HasDetails: true, RouteUnconfirmed: false } && item is null or { Stopped: true };
        }
        if (item is { Stopped: false })
            foreach (var action in selectedActions)
                action.IsEnabled = false;
        if (UIElementAutomationPeer.FromElement(removalSummary) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OverlayRemovals(List<ClientRow> rows)
    {
        rows.RemoveAll(row => closedRemovals.Contains(RemovalKey(row)));
        foreach (var item in removals.Values)
        {
            var index = rows.FindIndex(row => RemovalKey(row) == RemovalKey(item.Row));
            if (item.ClosedHere)
            {
                if (index >= 0) rows.RemoveAt(index);
            }
            else if (index < 0 && !item.Stopped)
                rows.Add(item.Row);
        }
        UpdateRemovalPresentation();
    }

    private async Task RemoveInvitationAsync(ClientRow row)
    {
        var key = RemovalKey(row);
        if (row.RouteUnconfirmed || removals.TryGetValue(key, out var previous) && !previous.Stopped) return;
        GuardOwnRoute(row);
        var initiator = observedChannel?.Initiator ?? "ssh";
        if (initiator.StartsWith("vpn:", StringComparison.Ordinal) && row.Route?.Target == null &&
            observedChannel!.IsOwnVpnClient(ProtocolInvitation.ParseClientId(row.Id)))
            throw new ServerAdminAccessException("Удаление текущего приглашения доступно через другое подключение администратора.");
        var message = $"Удалить приглашение «{row.Name}»?\n" +
            (row.Pending || row.Route is { Issued: false }
                ? "Выдача прекратится. По этому приглашению нельзя будет подключиться."
                : "Текущие сеансы завершатся. Повторный вход по этому приглашению станет невозможен.");
        message = await DependencyWarningAsync(row) + message;
        if (!(ConfirmRemoval?.Invoke(message, RemoveInvitationLabel) ??
            MessageDialog.ConfirmAction(DialogOwner, message, RemoveInvitationLabel, "Удалить", "Отмена"))) return;
        var peerHost = row.Route?.Target ?? row.Route?.EntryIp;
        var match = (RemovalMirrors?.Invoke() ?? Mirrors).Where(option => option.Host == peerHost).Take(2).ToArray();
        var item = new Removal(Guid.NewGuid(), row, initiator)
        {
            PeerId = match.Length == 1 ? match[0].Id : null,
            Binding = observedChannel?.RemovalBinding
        };
        SaveRemoval(item);
        removals[key] = item;
        if (row.Route == null) SupersedeRevocation?.Invoke(initiator, row.Id);
        UpdateRemovalPresentation();
        StartRemovalWorkers();
    }

    private bool IsCurrentRemoval(Removal item) =>
        !closed && removals.TryGetValue(RemovalKey(item.Row), out var current) && ReferenceEquals(item, current);

    private void StartRemovalWorkers()
    {
        if (closed || !root.IsLoaded) return;
        foreach (var item in removals.Values.Where(item => !item.Stopped).ToArray())
            _ = RunRemovalAsync(item);
    }

    private async Task RunRemovalAsync(Removal item)
    {
        if (!removalWorkers.Add(item.Id)) return;
        var gate = TargetIdentity == null ? item.Id.ToString("N") : RemovalPath(item);
        int delay = 2;
        try
        {
            while (IsCurrentRemoval(item) && !item.Stopped)
            {
                if (RunningRemovalSteps.TryAdd(gate, 0))
                {
                    try { await AdvanceRemovalAsync(item); }
                    finally { RunningRemovalSteps.TryRemove(gate, out _); }
                }
                if (!IsCurrentRemoval(item) || item.Stopped) break;
                await Task.Delay(TimeSpan.FromSeconds(delay) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500)));
                delay = Math.Min(delay * 2, 60);
            }
        }
        catch (Exception error) when (Recoverable(error) || error is CryptographicException or UnauthorizedAccessException)
        {
            if (!closed) notifications.Show("Приглашения", "Не удалось сохранить состояние удаления.", NotificationKind.Warning);
        }
        finally { removalWorkers.Remove(item.Id); }
    }

    private void RenderRemoval(Removal item)
    {
        if (item.ClosedHere)
        {
            var key = RemovalKey(item.Row);
            closedRemovals.Add(key);
            if (clients.SelectedItem is ClientRow selected && RemovalKey(selected) == key)
                showList?.Invoke();
            if (clients.ItemsSource is ObservableCollection<ClientRow> rows)
            {
                foreach (var row in rows.Where(row => RemovalKey(row) == key).ToArray())
                    rows.Remove(row);
                emptyList.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        UpdateRemovalPresentation();
    }

    private async Task AdvanceRemovalAsync(Removal item)
    {
        var key = RemovalKey(item.Row);
        bool done = false;
        try
        {
            Task<ServerAdminRequest> Channel() => BindRemovalRequest == null ? Task.FromResult(request) :
                BindRemovalRequest(item.Initiator, item.Binding);
            done = item.Row.Route == null ? await RemoveClientAsync(item, await Channel()) : await RemoveAccessAsync(item, Channel);
            if (IsCurrentRemoval(item) && item.ClosedHere && item.Row.Route is { } route && attempt?.Create.ToString("N") == route.Id)
            {
                if (!route.Issued && attempt.Draft.MirrorId != null) QueueMirrorCheck(attempt);
                else ForgetAttempt();
            }
        }
        catch (SshCommandFailure error) when (error.ServerErrorCode is "revision_conflict" or "request_conflict" or "invalid_id" or "access_update_required")
        {
            item.Stopped = true;
            item.Status = RemovalConflict;
        }
        catch (SshCommandFailure error) when (error.ServerErrorCode is "permission_denied" or "admin_identity_changed")
        {
            item.Status = item.ClosedHere
                ? "Доступ закрыт на этом сервере. Нет подтверждённых прав на очистку второго сервера."
                : "Нет подтверждённых прав на удаление приглашения.";
        }
        catch (Exception error) when (Recoverable(error))
        {
            item.Status = item.ClosedHere ? WaitingForPeer : PrimaryRemovalStatus(item);
        }

        if (!IsCurrentRemoval(item)) return;
        if (!done)
        {
            SaveRemoval(item);
            RenderRemoval(item);
            return;
        }
        if (TargetIdentity != null) File.Delete(RemovalPath(item));
        removals.Remove(key);
        item.ClosedHere = true;
        RenderRemoval(item);
        notifications.Show("Приглашения", "Приглашение удалено.", NotificationKind.Success);
    }

    private async Task<bool> RemoveClientAsync(Removal item, ServerAdminRequest channel)
    {
        var read = new Dictionary<string, object?> { ["id"] = item.Row.Id };
        var fields = new Dictionary<string, object?>(read);
        if (item.Row.Revision is { } revision) fields["revision"] = revision;
        var features = await channel(Guid.Empty, "client", "capabilities", null);
        if (Flag(features, "client_delete_v1"))
        {
            var current = await channel(Guid.Empty, "client", "delete_status", read);
            var state = current.GetProperty("state").GetString();
            if (state == "existing")
            {
                if (item.Row.Revision is null || !current.TryGetProperty("revision", out var value) ||
                    value.GetUInt64() != item.Row.Revision)
                    throw new SshCommandFailure("""{"error":"revision_conflict"}""", 1);
                state = (await channel(item.Id, "client", "delete", fields)).GetProperty("state").GetString();
            }
            item.ClosedHere |= state is "blocked" or "removed";
            item.Status = "Сверяем результат удаления…";
            return state == "removed";
        }
        if (item.LegacyUnsupported)
        {
            item.Status = LegacyRemoval;
            return false;
        }
        if (!item.LegacyAccepted)
        {
            try
            {
                var response = await channel(Flag(features, "management") || item.Initiator != "ssh" ? item.LegacyId : Guid.Empty,
                    "client", "revoke", fields);
                item.LegacyAccepted = Flag(response, "ok");
                if (IsCurrentRemoval(item)) SaveRemoval(item);
            }
            catch (SshCommandFailure error) when (error.ServerErrorCode is "client_not_found" or "client_revoked" or "operation_outcome_unknown")
            {
                item.LegacyUnsupported = true;
                item.Status = LegacyRemoval;
                return false;
            }
        }
        var cursors = new HashSet<string>();
        string? cursor = null;
        do
        {
            var page = await channel(Guid.Empty, "client", "list",
                cursor == null ? null : new Dictionary<string, object?> { ["after"] = cursor });
            var rows = page.ValueKind == JsonValueKind.Array && cursor == null ? page : page.GetProperty("clients");
            if (rows.EnumerateArray().Any(row => row.GetProperty("id").GetString() == item.Row.Id))
            {
                item.Status = item.LegacyAccepted ? "Сверяем результат удаления…" : LegacyRemoval;
                return false;
            }
            cursor = page.ValueKind == JsonValueKind.Array ? null : page.GetProperty("next").GetString();
            if (cursor != null && (cursor.Length == 0 || !cursors.Add(cursor))) throw new InvalidDataException();
        } while (cursor != null);
        item.ClosedHere = item.LegacyAccepted;
        item.Status = LegacyRemoval;
        return item.LegacyAccepted;
    }

    private async Task<bool> RemoveAccessAsync(Removal item, Func<Task<ServerAdminRequest>> bind)
    {
        var route = item.Row.Route!;
        var key = new Dictionary<string, object?> { ["id"] = route.Id };
        async Task<(bool Closed, bool Complete)> Apply(ServerAdminRequest send, JsonElement current, Guid operation, ulong? revision)
        {
            var features = await send(Guid.Empty, "access", "status", null);
            if (Flag(features, "route_delete_v1"))
            {
                var progress = await send(Guid.Empty, "access", "delete_status", key);
                var state = progress.GetProperty("state").GetString();
                if (state == "existing")
                {
                    if (!revision.HasValue || current.GetProperty("revision").GetUInt64() != revision)
                        throw new SshCommandFailure("""{"error":"revision_conflict"}""", 1);
                    var fields = new Dictionary<string, object?>(key) { ["revision"] = revision };
                    state = (await send(operation, "access", "delete", fields)).GetProperty("state").GetString();
                }
                return (state is "blocked" or "removed", state == "removed");
            }
            if (!Flag(current, "revoked"))
            {
                if (current.GetProperty("revision").GetUInt64() != revision)
                    throw new SshCommandFailure("""{"error":"revision_conflict"}""", 1);
                try
                {
                    await send(operation, "access", Flag(current, "issued") ? "revoke" : "cancel",
                        new Dictionary<string, object?>(key) { ["revision"] = revision });
                }
                catch (SshCommandFailure error) when (error.ServerErrorCode == "mirror_cleanup_pending") { }
                current = await send(Guid.Empty, "access", "inspect", key);
            }
            return (Flag(current, "revoked"), Flag(current, "revoked") && !Flag(current, "pending"));
        }

        ServerAdminRequest? channel = null;
        (bool Closed, bool Complete) own = (item.ClosedHere, false);
        try
        {
            channel = await bind();
            var local = await channel(Guid.Empty, "access", "inspect", key);
            if (!Flag(local, "found") || local.GetProperty("mode").GetString() != (route.Target == null ? "target" : "mirror") ||
                route.Binding is { Length: 64 } binding && !MatchesPeer(local, route.Id, binding, route.Target != null))
                throw new SshCommandFailure("""{"error":"revision_conflict"}""", 1);
            own = await Apply(channel, local, item.Id, item.Row.Revision);
            item.ClosedHere |= own.Closed;
            item.PrimaryDenied = false;
        }
        catch (SshCommandFailure error) when (error.ServerErrorCode == "permission_denied")
        {
            channel = null;
            item.PrimaryDenied = true;
            item.Status = PrimaryRemovalStatus(item);
        }
        catch (SshCommandFailure error) when (error.ServerErrorCode is "revision_conflict" or "request_conflict" or "admin_identity_changed")
        {
            throw;
        }
        catch (Exception error) when (Recoverable(error))
        {
            channel = null;
            item.Status = item.ClosedHere ? WaitingForPeer : PrimaryRemovalStatus(item);
        }
        var peerHost = route.Target ?? route.EntryIp;
        if (peerHost == null)
        {
            item.Status = own.Closed ? "Доступ закрыт. Завершаем очистку на сервере." :
                item.PrimaryDenied ? PrimaryRemovalStatus(item) : "Сверяем результат удаления…";
            return own.Complete;
        }
        if (!IsCurrentRemoval(item)) return false;
        if (item.ClosedHere)
        {
            item.Status = WaitingForPeer;
            SaveRemoval(item);
            RenderRemoval(item);
        }
        if (MirrorChannel == null || item.PeerId == null && route.Binding is not { Length: 64 })
            return false;
        var candidates = (RemovalMirrors?.Invoke() ?? Mirrors).Where(option => option.Host == peerHost &&
            (item.PeerId == null || option.Id == item.PeerId)).Take(2).ToArray();
        if (candidates.Length != 1) return false;
        var mirror = candidates[0];
        var peerChannel = await MirrorChannel(mirror);
        if (!IsCurrentRemoval(item)) return false;
        var peer = await peerChannel(Guid.Empty, "access", "inspect", key);
        if (!IsCurrentRemoval(item)) return false;
        if (route.Binding is not { Length: 64 } verifiedBinding)
        {
            if (!own.Closed || route.Target != null || channel == null || !LegacyMirrorClosed(peer, route.Id, peerHost))
                return false;
            var receipt = await peerChannel(Guid.Empty, "access", "receipt", key);
            if (receipt.GetProperty("id").GetString() != route.Id) return false;
            await channel(Guid.NewGuid(), "access", "confirm", receipt.Deserialize<Dictionary<string, object?>>());
            var confirmed = await peerChannel(Guid.Empty, "access", "inspect", key);
            return own.Complete && LegacyMirrorClosed(confirmed, route.Id, peerHost);
        }
        if (!MatchesPeer(peer, route.Id, verifiedBinding, route.Target == null)) return false;
        if (item.PeerId == null || item.PeerRevision == null)
        {
            item.PeerId = mirror.Id;
            item.PeerRevision ??= peer.GetProperty("revision").GetUInt64();
            SaveRemoval(item);
        }
        var other = await Apply(peerChannel, peer, item.PeerOperation, item.PeerRevision);
        item.ClosedPeer = other.Closed;
        if (own.Complete && other.Complete) return true;
        if (!own.Closed || !other.Closed || channel == null)
        {
            if (item.ClosedPeer && !item.ClosedHere)
                item.Status = PrimaryRemovalStatus(item);
            return false;
        }
        var localState = await channel(Guid.Empty, "access", "inspect", key);
        peer = await peerChannel(Guid.Empty, "access", "inspect", key);
        await ConfirmProofAsync(channel, route.Id, localState, peer);
        await ConfirmProofAsync(peerChannel, route.Id, peer, localState);
        return false;
    }

    private static string PrimaryRemovalStatus(Removal item) =>
        (item.ClosedPeer ? "Доступ закрыт на втором сервере. " : "") +
        (item.PrimaryDenied ? "Нет подтверждённых прав на основном сервере." : WaitingForServer + ".");

    private static bool LegacyMirrorClosed(JsonElement state, string id, string host) =>
        Flag(state, "found") && Flag(state, "revoked") && state.GetProperty("id").GetString() == id &&
        state.GetProperty("mode").GetString() == "mirror" && state.GetProperty("mirror_ip").GetString() == host &&
        state.GetProperty("pending").ToString() is "False" or "0";
}
