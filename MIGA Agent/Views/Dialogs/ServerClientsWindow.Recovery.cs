using System.IO;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow
{
    private bool refreshScheduled;
    private int refreshDelay = 3;

    private static bool Recoverable(Exception ex) => ex is IOException or InvalidOperationException or
        OperationCanceledException or TimeoutException or JsonException or KeyNotFoundException or
        InvalidDataException or FormatException or System.Net.Sockets.SocketException;

    private async void ScheduleRefresh()
    {
        if (refreshScheduled || closed || !root.IsLoaded) return;
        refreshScheduled = true;
        await Task.Delay(TimeSpan.FromSeconds(refreshDelay));
        refreshDelay = Math.Min(60, refreshDelay * 2);
        refreshScheduled = false;
        if (closed || !root.IsLoaded) return;
        if (running || !root.IsVisible) { ScheduleRefresh(); return; }
        if (editing)
        {
            if (pendingMirrorChecks.Count != 0) await RunAsync(CheckCancelledMirrorsAsync);
            ScheduleRefresh();
            return;
        }
        await RunAsync(RefreshClientsOnlyAsync);
    }

    private Task RefreshClientsOnlyAsync() => RefreshClientsAsync(syncInvitations: false);

    internal static void ValidateRouteName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new ServerAdminAccessException("Укажите имя без управляющих символов.");
        try
        {
            if (new UTF8Encoding(false, true).GetByteCount(value) > 256)
                throw new ServerAdminAccessException("Сократите имя до 256 байт в UTF-8.");
        }
        catch (EncoderFallbackException)
        {
            throw new ServerAdminAccessException("Исправьте недопустимые символы в имени.");
        }
    }

    private async Task<DateTimeOffset> ServerTimeAsync(ServerAdminRequest channel, string label, bool mirrored = false)
    {
        JsonElement status;
        try { status = await channel(Guid.Empty, "access", "status", null); }
        catch (Exception ex) when (Recoverable(ex))
        {
            throw new ServerAdminAccessException($"{label} · не удалось проверить настройки. {SshCommandErrors.UserMessage(ex)}");
        }
        if (status.TryGetProperty("paused", out var paused) && paused.ValueKind == JsonValueKind.True)
            throw new ServerAdminAccessException($"{label} · VPN приостановлен. Включите его перед выдачей.");
        if (status.TryGetProperty("max_sessions", out var max) && uint.TryParse(limit.Text, out var requested) &&
            requested > max.GetUInt32())
            throw new ServerAdminAccessException($"{label} · количество превышает лимит сервера {max}.");
        if (status.TryGetProperty("recovery_v1", out var feature) && feature.ValueKind == JsonValueKind.True)
            return DateTimeOffset.FromUnixTimeSeconds(status.GetProperty("server_time").GetInt64());
        if (mirrored) throw new ServerAdminAccessException($"{label} · обновите MIGA для безопасной выдачи через зеркало.");
        return DateTimeOffset.UtcNow;
    }

    private bool dependenciesSupported;

    private async Task<string> DependencyWarningAsync(ClientRow row)
    {
        if (row.Role != "admin" || row.Pending) return "";
        string count = "";
        if (dependenciesSupported && row.Route?.Id != row.Id)
        {
            try
            {
                var reply = await request(Guid.Empty, "access", "dependencies",
                    new Dictionary<string,object?> { ["client_id"] = row.Id });
                count = $"Выдано приглашений — {reply.GetProperty("count").GetInt32()}. ";
                if (reply.TryGetProperty("expires_at", out var end) && end.TryGetInt64(out long until) && until > 0)
                    count += $"Срок доступа администратора до {DateTimeOffset.FromUnixTimeSeconds(until).ToLocalTime():g}. ";
            }
            catch (Exception ex) when (Recoverable(ex)) { count = "Не удалось проверить количество выданных приглашений. "; }
        }
        return count + "Администратор потеряет управление. Его приглашения останутся действующими под управлением владельца сервера.\n";
    }

    private void GuardOwnRoute(ClientRow row)
    {
        if (row.Route != null && row.Route.Id != row.Id && observedChannel?.Initiator.StartsWith("vpn:", StringComparison.Ordinal) == true &&
            observedChannel.IsOwnVpnClient(ProtocolInvitation.ParseClientId(row.Id)))
            throw new ServerAdminAccessException("Это текущее подключение администратора. Сначала войдите другим способом, например по SSH.");
    }

    private string RouteDetail(ClientRow row)
    {
        var route = row.Route!;
        string path = route.Target != null ? route.ProtocolLabel : route.Description;
        return $"{row.Name} · {path}\nID {route.Id} · ревизия {row.Revision}" +
            (string.IsNullOrWhiteSpace(route.Actor) ? "" : $" · Автор {route.Actor}") +
            (route.CreatorInactive ? " · Управляет владелец сервера" :
                route.ActorExpires > 0 ? $" · Доступ автора до {DateTimeOffset.FromUnixTimeSeconds(route.ActorExpires).ToLocalTime():g}" : "") +
            (route.Revoked ? "\nСинхронизация продолжится автоматически после восстановления связи." : "");
    }

    internal Func<string, string, bool>? ConfirmRemoval { get; init; }

    private async Task RemoveRouteAsync(ClientRow row)
    {
        if (row.Route is not { Revoked: false } route || !row.Revision.HasValue) return;
        GuardOwnRoute(row);
        var peer = route.Target ?? route.EntryIp;
        var label = !route.Issued ? "Отменить настройку" : route.Target != null ? "Удалить с зеркала" : "Отозвать доступ";
        var detail = !route.Issued ? "Доступ ещё не выдан. Освободим зарезервированные места." :
            route.Target != null ? "На зеркале прекратятся подключения по этому маршруту. Другие доступы сохранятся." :
            "Все устройства по этому приглашению будут отключены. Приглашение перестанет работать.";
        if (peer != null) detail += " Если второй сервер недоступен, завершим синхронизацию автоматически после восстановления связи.";
        detail = await DependencyWarningAsync(row) + detail;
        var question = $"{RouteDetail(row)}\n{detail}";
        if (!(ConfirmRemoval?.Invoke(question, label) ?? MessageDialog.Confirm(DialogOwner, question, label))) return;
        var op = route.Issued ? "revoke" : "cancel";
        try
        {
            await request(Guid.NewGuid(), "access", op, new Dictionary<string,object?> { ["id"] = route.Id, ["revision"] = row.Revision });
        }
        catch (SshCommandFailure ex) when (ex.ServerErrorCode == "mirror_cleanup_pending") { }
        catch (Exception ex) when (Recoverable(ex))
        {
            showList?.Invoke();
            notifications.Show("Приглашения", "Изменение не подтверждено. " + SshCommandErrors.UserMessage(ex), NotificationKind.Warning);
            await RefreshClientsOnlyAsync();
            return;
        }

        showList?.Invoke();
        if (attempt?.Create.ToString("N") == route.Id) ForgetAttempt();
        bool confirmed = peer == null || await SyncRouteAsync(route);
        string done = !route.Issued ? "Настройка отменена" : route.Target != null ? "Транзит закрыт" : "Доступ отозван";
        notifications.Show("Приглашения", confirmed ? done + (peer == null ? "." : ". Оба сервера подтвердили очистку.") :
            $"{done} на этом сервере. {peer} не подтвердил очистку. Синхронизация продолжится автоматически после восстановления связи.",
            confirmed ? NotificationKind.Success : NotificationKind.Warning);
        if (!confirmed) ScheduleRefresh();
        await RefreshClientsAsync();
    }

    private static bool Flag(JsonElement item, string name) =>
        item.TryGetProperty(name, out var flag) && flag.ToString() is "True" or "1";

    private static async Task<bool> ConfirmProofAsync(ServerAdminRequest channel, string id, JsonElement local, JsonElement remote)
    {
        if (!Flag(local, "pending")) return true;
        if (!remote.TryGetProperty("proof", out var proof) || proof.ValueKind != JsonValueKind.String) return false;
        await channel(Guid.NewGuid(), "access", "confirm", new Dictionary<string, object?> { ["id"] = id, ["proof"] = proof.GetString() });
        return true;
    }

    private async Task<bool> SyncRouteAsync(Route route, string? cancelledMirrorId = null)
    {
        var options = Mirrors.Where(m => m.Host == (route.Target ?? route.EntryIp)).Take(2).ToArray();
        if (options.Length != 1 || MirrorChannel == null || cancelledMirrorId != null && options[0].Id != cancelledMirrorId) return false;
        try
        {
            var peer = await MirrorChannel(options[0]);
            var key = new Dictionary<string,object?> { ["id"] = route.Id };
            var mirror = route.Target == null ? peer : request;
            var target = route.Target == null ? request : peer;
            if (route.Binding is { Length: 64 })
            {
                var other = await peer(Guid.Empty, "access", "inspect", key);
                if (cancelledMirrorId != null)
                {
                    if (!other.GetProperty("found").GetBoolean()) return true;
                    if (other.GetProperty("issued").GetBoolean()) return false;
                }
                if (!MatchesPeer(other, route.Id, route.Binding, route.Target == null)) return false;
                if (!Flag(other, "revoked"))
                {
                    var mutation = new Dictionary<string,object?>(key) { ["revision"] = other.GetProperty("revision").GetUInt64() };
                    try { await peer(Guid.NewGuid(), "access", route.Issued ? "revoke" : "cancel", mutation); }
                    catch (SshCommandFailure ex) when (ex.ServerErrorCode == "mirror_cleanup_pending") { }
                    other = await peer(Guid.Empty, "access", "inspect", key);
                }
                var local = await request(Guid.Empty, "access", "inspect", key);
                if (!Flag(local, "revoked") || !Flag(other, "revoked") ||
                    other.GetProperty("id").GetString() != route.Id || local.GetProperty("id").GetString() != route.Id) return false;
                if (await ConfirmProofAsync(request, route.Id, local, other) &&
                    await ConfirmProofAsync(peer, route.Id, other, local)) return true;
            }
            // Legacy servers can still supply a proof. Never mutate a peer identified by address alone.
            if (route.Target != null && route.Binding == null) return false;
            var receipt = await mirror(Guid.NewGuid(), "access", "receipt", key);
            if (receipt.GetProperty("id").GetString() != route.Id) return false;
            await target(Guid.NewGuid(), "access", "confirm", receipt.Deserialize<Dictionary<string,object?>>());
            return true;
        }
        catch (Exception ex) when (Recoverable(ex)) { return false; }
    }

    internal static bool MatchesPeer(JsonElement other, string id, string binding, bool mirror) =>
        other.GetProperty("found").ValueKind == JsonValueKind.True &&
        other.GetProperty("id").GetString() == id && other.GetProperty("mode").GetString() == (mirror ? "mirror" : "target") &&
        binding.Length == 64 && other.GetProperty("binding").GetString() == binding;
}
