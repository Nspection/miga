using System.IO;
using System.Text.Json;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow
{
    private async Task<DateTimeOffset> PreflightAsync(RouteDraft draft, ServerAdminRequest? relay, string? mirror)
    {
        async Task<JsonElement> Check(ServerAdminRequest channel, string label, uint count, bool transit)
        {
            try
            {
                var status = await channel(Guid.Empty, "access", "status", null);
                if (Flag(status, "paused")) throw new ServerAdminAccessException($"{label} · VPN приостановлен.");
                if (status.TryGetProperty("max_sessions", out var max) && count > max.GetUInt32())
                    throw new ServerAdminAccessException($"{label} · требуется подключений — {count}, лимит сервера — {max}. Уменьшите количество или увеличьте лимит.");
                if (!Flag(status, "preflight_v1"))
                {
                    if (relay == null) return status;
                    throw new ServerAdminAccessException($"{label} · обновите MIGA для проверки ресурсов до выдачи через зеркало.");
                }
                var fields = new Dictionary<string,object?> { ["protocol"] = draft.Protocol, ["limit"] = count };
                if (transit) fields["transit"] = true;
                else if (draft.Host != null) fields["mirror_ip"] = draft.Host;
                var result = await channel(Guid.Empty, "access", "preflight", fields);
                uint effective = result.GetProperty("effective_limit").GetUInt32();
                if (!Flag(result, "ok") || effective == 0 || effective > result.GetProperty("max_sessions").GetUInt32() ||
                    count > 0 && effective != count) throw new InvalidDataException();
                return result;
            }
            catch (Exception ex) when (ex is not ServerAdminAccessException && Recoverable(ex))
            {
                throw new ServerAdminAccessException($"{label} · проверка не пройдена. {SshCommandErrors.InvitationMessage(ex)}");
            }
        }

        var target = await Check(request, Title, uint.Parse(draft.Limit, System.Globalization.CultureInfo.InvariantCulture), false);
        var now = target.TryGetProperty("server_time", out var value)
            ? DateTimeOffset.FromUnixTimeSeconds(value.GetInt64()) : DateTimeOffset.UtcNow;
        if (relay != null)
        {
            var peer = await Check(relay, mirror!, target.GetProperty("effective_limit").GetUInt32(), true);
            if (Math.Abs((now - DateTimeOffset.FromUnixTimeSeconds(peer.GetProperty("server_time").GetInt64())).TotalSeconds) > 300)
                throw new ServerAdminAccessException("Время серверов расходится. Проверьте синхронизацию времени.");
        }
        return now;
    }

    private async Task<JsonElement> IssueAsync(Attempt action, ServerAdminRequest? relay, bool continuing)
    {
        string routeId = action.Create.ToString("N");
        var key = new Dictionary<string,object?> { ["id"] = routeId };
        async Task<JsonElement> Inspect(ServerAdminRequest channel, string mode)
        {
            var row = await channel(Guid.Empty, "access", "inspect", key);
            if (row.GetProperty("found").GetBoolean() &&
                (row.GetProperty("id").GetString() != routeId || row.GetProperty("mode").GetString() != mode ||
                 row.GetProperty("issued").ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                throw new InvalidDataException();
            return row;
        }

        async Task<bool> Cancel(ServerAdminRequest channel, JsonElement state)
        {
            if (!Flag(state, "found")) return true;
            if (Flag(state, "issued")) throw new ServerAdminAccessException("Доступ уже выдан. Отмена не выполнялась.");
            if (Flag(state, "revoked")) return !Flag(state, "pending");
            try
            {
                var response = await channel(Guid.NewGuid(), "access", "cancel", new Dictionary<string,object?>(key)
                    { ["revision"] = state.GetProperty("revision").GetUInt64() });
                if (!Flag(response, "ok")) throw new InvalidDataException();
                return true;
            }
            catch (SshCommandFailure ex) when (ex.ServerErrorCode == "mirror_cleanup_pending") { return false; }
        }

        async Task Reconcile(bool rejected)
        {
            var target = await Inspect(request, "target");
            JsonElement peer = default;
            bool peerKnown = relay == null;
            if (relay != null)
            {
                try
                {
                    peer = await Inspect(relay, "mirror");
                    peerKnown = !Flag(peer, "found") || target.TryGetProperty("binding", out var cert) &&
                        cert.GetString() is { Length:64 } binding && MatchesPeer(peer, routeId, binding, true);
                }
                catch (Exception ex) when (Recoverable(ex)) { }
            }
            bool mirrorFound = relay != null && peerKnown && Flag(peer, "found");
            bool issued = Flag(target, "issued") || mirrorFound && Flag(peer, "issued");
            if (!peerKnown && issued)
                throw new ServerAdminAccessException("Целевой сервер подтвердил выдачу. Восстановите управление зеркалом, чтобы получить результат той же операции.");
            if (!peerKnown && (!rejected || !Flag(target, "found")))
                throw new ServerAdminAccessException("Не удалось проверить зеркало. Результат выдачи уточним после восстановления управления. Отмена не выполнялась.");
            if (issued)
            {
                if (Flag(target, "revoked") || mirrorFound && Flag(peer, "revoked"))
                    throw new ServerAdminAccessException("Доступ отозван. Обновите список приглашений.");
                return;
            }
            if (!rejected && !Flag(target, "revoked") && !(mirrorFound && Flag(peer, "revoked"))) return;

            // Target first. An activation racing this cancel must win or reject the revision.
            bool complete;
            try { complete = await Cancel(request, target); }
            catch (Exception ex) when (Recoverable(ex))
            {
                throw new ServerAdminAccessException("Не удалось подтвердить отмену на целевом сервере. Попытка сохранена для сверки.");
            }
            if (!peerKnown || mirrorFound || !complete)
            {
                QueueMirrorCheck(action);
                if (!peerKnown || !await FinishMirrorCheckAsync(action))
                    throw new ServerAdminAccessException("Заготовка отменена на целевом сервере. Очистка зеркала не подтверждена. После восстановления управления проверим её автоматически.");
            }
            else ForgetAttempt();
            throw new ServerAdminAccessException("Выдача не состоялась. Незавершённая настройка отменена.");
        }

        async Task<JsonElement> Step(ServerAdminRequest channel, Guid id, string op, Dictionary<string,object?> fields,
            Func<Task<JsonElement>>? extended = null)
        {
            for (int retry = 0; ; retry++)
            {
                try { return extended == null ? await channel(id, "access", op, fields) : await extended(); }
                catch (Exception ex) when (Recoverable(ex))
                {
                    bool rejected = ex is SshCommandFailure { ServerErrorCode: "invalid_expiry" or "invalid_role" or
                        "invalid_limit" or "invalid_name" or "route_limit" or "route_cycle" or "mirror_limit" or
                        "port_in_use" or "certificate_invalid" or "certificate_expired" or "clock_skew" or "unsupported_protocol" or
                        "transport_profile_unavailable" or "transport_unavailable" };
                    if (op == "reserve" && ex is SshCommandFailure { ServerErrorCode: "vpn_paused" or "permission_denied" } or ServerAdminAccessException)
                        rejected = true;
                    clientIdentity.Text = "Сверяем результат автоматически. Второй доступ не создаётся.";
                    try { await Reconcile(rejected); }
                    catch (ServerAdminAccessException reason) when (rejected)
                    {
                        throw new ServerAdminAccessException($"{SshCommandErrors.InvitationMessage(ex)} {reason.Message}");
                    }
                    if (retry != 0) throw;
                }
            }
        }

        if (continuing) await Reconcile(false);
        var reply = await Step(request, action.Create, "create", action.Options);
        if (relay == null) return reply;
        if (reply.GetProperty("route_id").GetString() != routeId) throw new InvalidDataException();
        clientIdentity.Text = "Целевой сервер подготовлен. Проверяем связь с зеркалом…";
        var reserved = await Step(relay, action.Reserve, "reserve", MirrorTransport.Parameters(reply),
            action.Transport is { MirrorV2: true } ? () => ReserveTransportAsync(action, relay, reply) : null);
        if (reserved.GetProperty("entry_ip").GetString() != action.Draft.Host ||
            reserved.GetProperty("route_id").GetString() != routeId) throw new InvalidDataException();
        clientIdentity.Text = "Места зарезервированы. Проверяем готовность обоих серверов…";
        reservedPort = reserved.TryGetProperty("entry_port", out var port) ? port.GetInt32() : null;
        return await Step(request, action.Commit, "commit", reserved.Deserialize<Dictionary<string,object?>>()!);
    }
}
