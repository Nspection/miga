using System.Diagnostics;
using System.IO;
using System.Text.Json;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow
{
    private async Task<JsonElement> ReserveTransportAsync(Attempt action, ServerAdminRequest relay, JsonElement offer)
    {
        var plan = action.Transport ?? throw new InvalidDataException();
        var reply = await MirrorTransport.CallAsync(relay, action.Reserve, "reserve",
            new() { ["mode"] = plan.Mode, ["managed"] = plan.Managed, ["params"] = offer });
        if (MirrorTransport.ReadString(reply, "phase") != "reserved" ||
            MirrorTransport.ReadString(reply, "mode") != plan.Mode ||
            MirrorTransport.Flag(reply, "managed") != plan.Managed)
            throw new InvalidDataException();
        return reply.GetProperty("reservation");
    }

    private async Task<JsonElement> IssueTransportAsync(Attempt action, ServerAdminRequest? relay, bool continuing)
    {
        string route = action.Create.ToString("N");
        var plan = action.Transport ?? throw new InvalidDataException();
        JsonElement status = default;
        var clock = Stopwatch.StartNew();
        try
        {
            if (continuing)
            {
                try { status = await MirrorTransport.ReadAsync(request, "status", route); }
                catch (SshCommandFailure error) when (error.ServerErrorCode == "access_not_found") { }
            }
            string? phase = MirrorTransport.ReadString(status, "phase");
            if (phase == "revoked") throw new ServerAdminAccessException("Доступ отозван. Обновите список приглашений.");
            if (phase is null or "created")
            {
                if (relay == null) throw new ServerAdminAccessException("Восстановите управление зеркалом, чтобы продолжить эту выдачу.");
                clientIdentity.Text = "Проверяем связь и настройки обоих серверов…";
                JsonElement prepared;
                try
                {
                    prepared = await MirrorTransport.CallAsync(request, action.Create, "create",
                        new() { ["mode"] = plan.Mode, ["params"] = action.Options });
                }
                catch (SshCommandFailure error) when (MirrorTransport.MutationRejected(error.ServerErrorCode) ||
                    error.ServerErrorCode is "invalid_name" or "invalid_limit" or "invalid_expiry" or "invalid_role" or "vpn_paused" or "route_limit")
                {
                    var check = await request(Guid.Empty, "access", "inspect", new Dictionary<string, object?> { ["id"] = route });
                    if (check.TryGetProperty("found", out var found) && found.ValueKind == JsonValueKind.False) ForgetAttempt();
                    throw new ServerAdminAccessException(SshCommandErrors.InvitationMessage(error));
                }
                if (MirrorTransport.ReadString(prepared, "phase") != "created" ||
                    MirrorTransport.ReadString(prepared, "mode") != plan.Mode)
                    throw new InvalidDataException();
                if (plan.Managed && !MirrorTransport.Flag(prepared, "managed"))
                    throw new ServerAdminAccessException("Сервер не подтвердил выбранный профиль. Отмените незавершённую настройку, чтобы изменить параметры.");
                var offer = prepared.GetProperty("offer");
                if (MirrorTransport.ReadString(offer, "route_id") != route) throw new InvalidDataException();

                var reserved = plan.MirrorV2 ? await ReserveTransportAsync(action, relay, offer)
                    : await relay(action.Reserve, "access", "reserve", MirrorTransport.Parameters(offer));
                if (MirrorTransport.ReadString(reserved, "entry_ip") != action.Draft.Host ||
                    MirrorTransport.ReadString(reserved, "route_id") != route)
                    throw new InvalidDataException();
                reservedPort = reserved.GetProperty("entry_port").GetInt32();
                clientIdentity.Text = "Места зарезервированы. Проверяем готовность обоих серверов…";
                status = await MirrorTransport.CallAsync(request, action.Commit, "commit",
                    new() { ["managed"] = plan.Managed, ["params"] = reserved });
            }
            if (MirrorTransport.ReadString(status, "id") != route ||
                MirrorTransport.ReadString(status, "request_id") != action.Commit.ToString("N"))
                throw new InvalidDataException();

            for (var delay = 300; !MirrorTransport.ConfirmedIssue(status, action.Commit) &&
                clock.Elapsed < TimeSpan.FromSeconds(15); delay = Math.Min(2000, delay * 2))
            {
                if (MirrorTransport.ReadString(status, "phase") is not ("commit_pending" or "issued")) break;
                await Task.Delay(delay);
                status = await MirrorTransport.ReadAsync(request, "status", route, action.Commit);
            }
            if (!MirrorTransport.ConfirmedIssue(status, action.Commit))
            {
                string message = MirrorTransport.ReadString(status, "phase") switch
                {
                    "issued" => MirrorTransport.PartialResult,
                    "revoked" => "Доступ отозван. Обновите список приглашений.",
                    _ => "Серверы не подтвердили связь. Приглашение пока не выдано. Проверьте результат."
                };
                throw new ServerAdminAccessException(message);
            }
            if (reservedPort == null)
            {
                var endpoint = await request(Guid.Empty, "access", "inspect", new Dictionary<string, object?> { ["id"] = route });
                if (!Flag(endpoint, "found") || !Flag(endpoint, "issued") || Flag(endpoint, "revoked") ||
                    MirrorTransport.ReadString(endpoint, "id") != route || MirrorTransport.ReadString(endpoint, "mode") != "target" ||
                    MirrorTransport.ReadString(endpoint, "mirror_ip") != action.Draft.Host ||
                    MirrorTransport.ReadString(endpoint, "entry_ip") != action.Draft.Host)
                    throw new InvalidDataException();
                reservedPort = endpoint.GetProperty("entry_port").GetInt32();
            }
            var result = await MirrorTransport.ReadAsync(request, "status", route, recover: true);
            if (!MirrorTransport.ConfirmedIssue(result, action.Commit)) throw new InvalidDataException();
            return result;
        }
        catch (SshCommandFailure error) when (MirrorTransport.Reason(error.ServerErrorCode) is { } reason)
        {
            throw new ServerAdminAccessException(reason + " " + MirrorTransport.CheckResult);
        }
        catch (Exception error) when (error is not ServerAdminAccessException && Recoverable(error))
        {
            throw new ServerAdminAccessException(MirrorTransport.CheckResult);
        }
    }
}
