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
                throw new ServerAdminAccessException($"{label} · проверка не пройдена. {SshCommandErrors.UserMessage(ex)}");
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

        async Task Cancel(ServerAdminRequest channel, JsonElement state)
        {
            if (!Flag(state, "found") || Flag(state, "revoked")) return;
            try
            {
                await channel(Guid.NewGuid(), "access", "cancel", new Dictionary<string,object?>(key)
                    { ["revision"] = state.GetProperty("revision").GetUInt64() });
            }
            catch (SshCommandFailure ex) when (ex.ServerErrorCode == "mirror_cleanup_pending") { }
        }

        async Task Reconcile(bool rejected)
        {
            var target = await Inspect(request, "target");
            var peer = relay == null ? default : await Inspect(relay, "mirror");
            bool mirrorFound = relay != null && Flag(peer, "found");
            if (mirrorFound && (!target.TryGetProperty("binding", out var cert) ||
                cert.GetString() is not { Length:64 } binding || !MatchesPeer(peer, routeId, binding, true)))
                throw new ServerAdminAccessException("Не удалось подтвердить связь записи с зеркалом. Проверьте доступ к обоим серверам.");
            if (Flag(target, "issued") || mirrorFound && Flag(peer, "issued"))
            {
                if (Flag(target, "revoked") || mirrorFound && Flag(peer, "revoked"))
                    throw new ServerAdminAccessException("Доступ отозван. Обновите список приглашений.");
                return;
            }
            if (!rejected && !Flag(target, "revoked") && !(mirrorFound && Flag(peer, "revoked"))) return;

            // Target first. An activation racing this cancel must win or reject the revision.
            await Cancel(request, target);
            if (mirrorFound) await Cancel(relay!, peer);
            ForgetAttempt();
            throw new ServerAdminAccessException("Выдача не состоялась. Незавершённая настройка отменена.");
        }

        async Task<JsonElement> Step(ServerAdminRequest channel, Guid id, string op, Dictionary<string,object?> fields)
        {
            for (int retry = 0; ; retry++)
            {
                try { return await channel(id, "access", op, fields); }
                catch (Exception ex) when (Recoverable(ex))
                {
                    bool rejected = ex is SshCommandFailure { ServerErrorCode: "invalid_expiry" or "invalid_role" or
                        "invalid_limit" or "invalid_name" or "route_limit" or "route_cycle" or "mirror_limit" or
                        "port_in_use" or "certificate_invalid" or "certificate_expired" or "clock_skew" or "unsupported_protocol" };
                    clientIdentity.Text = "Сверяем результат автоматически. Второй доступ не создаётся.";
                    try { await Reconcile(rejected); }
                    catch (ServerAdminAccessException reason) when (rejected)
                    {
                        throw new ServerAdminAccessException($"{SshCommandErrors.UserMessage(ex)} {reason.Message}");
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
        var reserved = await Step(relay, action.Reserve, "reserve", reply.Deserialize<Dictionary<string,object?>>()!);
        if (reserved.GetProperty("entry_ip").GetString() != action.Draft.Host ||
            reserved.GetProperty("route_id").GetString() != routeId) throw new InvalidDataException();
        clientIdentity.Text = "Места зарезервированы. Проверяем готовность обоих серверов…";
        return await Step(request, action.Commit, "commit", reserved.Deserialize<Dictionary<string,object?>>()!);
    }
}
