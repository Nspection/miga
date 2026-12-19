using System.IO;
using System.Text.Json;
using MIGA_Agent.Updater;

namespace MIGA_Agent.Services;

internal sealed class ServerUpdateJob
{
    private string? pending;
    internal string? Initiator { get; private set; }
    internal bool Pending => pending != null;

    internal async Task RunAsync(ServerAdminChannel channel, bool siteOnly, CancellationToken token,
        Func<Task<string>>? getHash = null, int polls = 100)
    {
        if (!channel.Supports("vpn_update") || (Pending && channel.Initiator != Initiator))
            throw new InvalidOperationException("Проверьте доступ к обновлениям через исходное приглашение.");
        if (pending == null)
        {
            var hash = await (getHash ?? ServerBundle.HashAsync)();
            token.ThrowIfCancellationRequested();
            pending = Guid.NewGuid().ToString("N");
            Initiator = channel.Initiator;
            var fields = new Dictionary<string, object?>
            {
                ["id"] = pending, ["sha256"] = hash, ["channel"] = UpdateOptions.BuildChannel, ["site_only"] = siteOnly
            };
            // Loss of the reply may mean the service is already restarting.
            try { if (Completed(await channel.Request(Guid.NewGuid(), "vpn", "update", fields))) return; }
            catch (Exception) when (Pending && !token.IsCancellationRequested) { }
        }
        for (int i = 0; i < polls; i++)
        {
            if (i > 0) await Task.Delay(3000, token);
            token.ThrowIfCancellationRequested();
            try
            {
                var reply = await channel.Request(Guid.NewGuid(), "vpn", "update_status",
                    new Dictionary<string, object?> { ["id"] = pending });
                if (Completed(reply)) return;
                if (reply.GetProperty("state").GetString() == "unknown") break;
            }
            catch (Exception) when (Pending && !token.IsCancellationRequested && i < 4) { }
        }
        throw new InvalidOperationException("Исход обновления неизвестен. Подключитесь по тому же приглашению и проверьте результат.");
    }

    private bool Completed(JsonElement reply)
    {
        var state = reply.GetProperty("state").GetString();
        if (state is not ("succeeded" or "failed")) return false;
        pending = Initiator = null;
        if (state == "failed") throw new InvalidOperationException("Сервер сообщил об ошибке обновления. Проверьте журнал MIGA.");
        return true;
    }
}
