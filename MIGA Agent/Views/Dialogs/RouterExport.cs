using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

internal sealed record RouterTarget(string Id, string Protocol, string Host, int Port, string Certificate, bool Mirror);

internal sealed partial class RouterExport(RouterTarget target, ServerAdminRequest request, string server,
    string actor, string name, string? previous, string? previousLabel = null)
{
    private sealed record Attempt(Guid Request, string Initiator, string Actor, string Name, string? Previous, bool Modern)
    {
        internal string Operation => Previous == null ? "router" : "reissue";

        internal Dictionary<string, object?> Fields(string id, bool query)
        {
            var data = new Dictionary<string, object?> { ["id"] = id };
            if (Previous != null) data["device_id"] = Previous;
            else data["name"] = Name;
            if (Modern) data["initiator"] = Initiator;
            if (query)
            {
                data["request"] = Request.ToString("N");
                data["operation"] = Operation;
            }
            return data;
        }
    }

    private byte[] Purpose => SHA256.HashData(Encoding.UTF8.GetBytes($"router-v1/{server}/{target.Id}"));
    private string Journal => Path.Combine(UserStateDirectory.BaseDirectory, "pending-router", Convert.ToHexString(Purpose));
    private Attempt? pending;
    private string? config, device, address;
    private bool blocked, offline, revokePending;

    private void ReadPending()
    {
        try
        {
            pending = JsonSerializer.Deserialize<Attempt>(ProtectedData.Unprotect(File.ReadAllBytes(Journal),
                Purpose, DataProtectionScope.CurrentUser)) ?? throw new InvalidDataException();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
    }

    private void Begin(bool modern)
    {
        var operation = new Attempt(Guid.NewGuid(), Guid.NewGuid().ToString("N"), actor, name, previous, modern);
        Directory.CreateDirectory(Path.GetDirectoryName(Journal)!);
        using (var stream = new FileStream(Journal, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(operation), Purpose, DataProtectionScope.CurrentUser));
            stream.Flush(true);
        }
        pending = operation;
    }

    private void Complete()
    {
        File.Delete(Journal);
        pending = null;
    }

    private void CheckEndpoint(JsonElement result)
    {
        if (result.GetProperty("id").GetString() != target.Id ||
            result.GetProperty("protocol").GetString() != target.Protocol ||
            result.GetProperty("entry_ip").GetString() != target.Host ||
            result.GetProperty("entry_port").GetInt32() != target.Port)
            throw new InvalidDataException();
    }

    private Task<JsonElement> Query(string operation, Dictionary<string, object?>? data = null) =>
        request(Guid.Empty, "access", operation, data);

    private async Task<JsonElement> CheckRouteAsync()
    {
        var route = await Query("inspect", new() { ["id"] = target.Id });
        if (!Flag(route, "found") || !Flag(route, "issued") || Flag(route, "revoked") ||
            route.GetProperty("id").GetString() != target.Id ||
            route.GetProperty("mode").GetString() != "target" ||
            route.GetProperty("certificate_sha256").GetString()?.ToUpperInvariant() != target.Certificate ||
            route.GetProperty("mirror_ip").GetString() != (target.Mirror ? target.Host : null))
            throw new InvalidDataException();
        if (route.TryGetProperty("entry_port", out _)) CheckEndpoint(route);
        else if (!target.Mirror && ((await Query("ports")).GetProperty(target.Protocol).GetInt32() != target.Port ||
            route.GetProperty("target_ip").GetString() != target.Host)) throw new InvalidDataException();
        return route;
    }

    private static bool Flag(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ToString() is "True" or "1";

    private async Task<JsonElement> FindAsync(string id)
    {
        var fields = new Dictionary<string, object?> { ["id"] = target.Id };
        string last = "";
        JsonElement? match = null;
        do
        {
            var page = await Query("devices", fields);
            string before = last;
            foreach (var row in page.GetProperty("rows").EnumerateArray())
            {
                var key = row.GetProperty("id").GetString()!;
                if (string.CompareOrdinal(key, last) <= 0) throw new InvalidDataException();
                last = key;
                if (key == id) match = row;
            }
            if (page.GetProperty("next").GetString() is not string next) break;
            if (before == last || next != last) throw new InvalidDataException();
            fields["after"] = next;
        } while (true);
        if (match is not { } found || found.GetProperty("kind").GetString() != "router" ||
            found.GetProperty("revoked").GetInt32() != 0) throw new InvalidDataException();
        return found;
    }

    private async Task IssueAsync()
    {
        ReadPending();
        if (pending != null) return;
        var status = await Query("status");
        if (Flag(status, "paused"))
        {
            Notice("VPN приостановлен. Возобновите работу перед выдачей.");
            return;
        }
        await CheckRouteAsync();
        if (previous != null)
        {
            var old = await FindAsync(previous);
            if (old.GetProperty("name").GetString() != name || !Active ||
                !MessageDialog.Confirm(window, previousLabel + "\nСтарый ключ и все его копии перестанут работать. Перевыпустить ключ?", window.Title)) return;
        }
        if (!Active) return;
        Begin(Flag(status, "export_v1"));
        var operation = pending!;
        JsonElement result;
        try
        {
            result = await request(operation.Request, "access", operation.Operation, operation.Fields(target.Id, false));
        }
        catch (SshCommandFailure failure) when (failure.ServerErrorCode is "address_unavailable" or "vpn_paused" or
            "device_revoked" or "mirror_unavailable" or "access_unavailable" or "response_too_large" or "client_revoked")
        {
            Complete();
            Notice(failure.ServerErrorCode switch
            {
                "address_unavailable" => "Свободных IP-адресов нет. Отзовите ненужное устройство и повторите выдачу.",
                "vpn_paused" => "VPN приостановлен.",
                "mirror_unavailable" => "Закреплённое зеркало недоступно.",
                "response_too_large" => "Ответ не помещается в канал управления. Проверьте версию сервера.",
                _ => "Выдача недоступна. Проверьте права и состояние приглашения. Если срок истёк, создайте новое приглашение."
            });
            return;
        }
        string id = result.GetProperty("device_id").GetString()!;
        if (id == previous || !Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException();
        if (operation.Modern)
        {
            CheckEndpoint(result);
            var operationState = await Query("router_status", operation.Fields(target.Id, true));
            CheckEndpoint(operationState);
            if (operationState.GetProperty("state").GetString() != "issued" ||
                operationState.GetProperty("kind").GetString() != "router" ||
                operationState.GetProperty("device_id").GetString() != id ||
                operationState.GetProperty("address").GetString() != result.GetProperty("address").GetString() ||
                operation.Previous != null && (operationState.GetProperty("old_device_id").GetString() != operation.Previous ||
                    !Flag(operationState, "old_revoked"))) throw new InvalidDataException();
        }
        var row = await FindAsync(id);
        var ip = row.GetProperty("address").GetString()!;
        if (operation.Modern && result.GetProperty("address").GetString() != ip) throw new InvalidDataException();
        string text = result.GetProperty("config").GetString()!;
        RouterProfile.Validate(text, target.Protocol, target.Host, target.Port, ip);
        Complete();
        device = id;
        address = ip;
        config = text;
    }

    private async Task RecoverAsync()
    {
        var operation = pending!;
        if (operation.Actor == actor && !operation.Modern && previous != null)
        {
            await FindAsync(previous);
            if (Active && MessageDialog.Confirm(window, previousLabel +
                "\nСтарый сервер не подтверждает результат операции. Вы сверили устройство по ID вручную? Снять блокировку для явного перевыпуска?", window.Title))
            {
                Complete();
                Notice("Ключ не менялся этой проверкой. Для перевыпуска выберите формат.");
            }
            return;
        }
        if (operation.Actor != actor || !operation.Modern)
        {
            Notice("Восстановите исходный способ управления. На старом сервере сверьте устройства вручную по ID. Повторная выдача заблокирована.");
            return;
        }
        var result = await Query("router_status", operation.Fields(target.Id, true));
        if (result.GetProperty("id").GetString() != target.Id) throw new InvalidDataException();
        if (result.GetProperty("state").GetString() == "absent")
        {
            Complete();
            Notice("Операция не выполнена. Можно повторить выдачу.");
            return;
        }
        if (result.GetProperty("state").GetString() is not ("issued" or "revoked") ||
            result.GetProperty("kind").GetString() != "router" ||
            operation.Previous != null && (result.GetProperty("old_device_id").GetString() != operation.Previous ||
                !Flag(result, "old_revoked"))) throw new InvalidDataException();
        var id = result.GetProperty("device_id").GetString();
        if (!Guid.TryParseExact(id, "N", out _) || id == operation.Previous) throw new InvalidDataException();
        Complete();
        blocked = true;
        Notice($"Роутер · ID {id}. " + (result.GetProperty("state").GetString() == "issued"
            ? "Ключ недоступен. Откройте «Устройства» и перевыпустите ключ этого устройства."
            : "Ключ отозван."));
    }

    private async Task<bool> VerifyAsync()
    {
        offline = false;
        try
        {
            await CheckRouteAsync();
            var row = await FindAsync(device!);
            if (row.GetProperty("address").GetString() != address) throw new InvalidDataException();
            revokePending = false;
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or System.Net.Sockets.SocketException ||
            error is IOException and not SshCommandFailure || error is ServerAdminAccessException ||
            error is SshCommandFailure { ServerErrorCode: null or "operation_outcome_unknown" or "session_not_ready" } ||
            error is Renci.SshNet.Common.SshConnectionException)
        {
            offline = true;
            if (revokePending) return false;
        }
        catch (Exception)
        {
            blocked = true;
            config = null;
            Notice("Сервер не подтвердил устройство или вход. Проверьте отзыв, замену ключа и порт в карточке приглашения.");
            return false;
        }
        return Active && config != null;
    }
}
