using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MIGA_Agent.Services;

internal sealed record RemovalPlan(string Token, string Host, string Site, int Backups, int Invitations)
{
    internal static async Task<RemovalPlan> ReadAsync(ServerAdminRequest request)
    {
        var reply = await request(Guid.Empty, "lifecycle", "preview", null);
        if (reply.GetProperty("status").GetString() != "preview" ||
            reply.GetProperty("token").GetString() is not { Length: 64 } token || !token.All(char.IsAsciiHexDigit) ||
            reply.GetProperty("host").GetString() is not { Length: > 0 and <= 255 } host ||
            reply.GetProperty("site").GetString() is not { Length: <= 260 } site ||
            !reply.GetProperty("backups").TryGetInt32(out int backups) || backups < 0 ||
            !reply.GetProperty("invitations").TryGetInt32(out int invitations) || invitations < 0)
            throw new InvalidDataException("Сервер не подтвердил план удаления.");
        return new(token, host, site, backups, invitations);
    }

    internal string Summary => $"Сервер · {Host}\nПриглашения · {Invitations}\nРезервные копии · {Backups}\n" +
        (Site.Length == 0 ? "Сайт не настроен." : $"Сайт {Site} будет отключён. Данные сохранятся в архиве на VPS.");
}

internal enum RemovalOutcome { NotStarted, Changed, Removed, Partial, Failed, Unknown }

internal static class RemovalReceipt
{
    internal delegate Task<byte[]> Exchange(string host, int port, byte[] id, CancellationToken cancellation);

    private static async Task<byte[]> QueryAsync(string host, int port, byte[] id, CancellationToken cancellation)
    {
        var addresses = await Dns.GetHostAddressesAsync(host.Trim('[', ']'), cancellation);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ??
            addresses.FirstOrDefault() ?? throw new SocketException();
        using var udp = new UdpClient(address.AddressFamily);
        udp.Connect(address, port);
        await udp.SendAsync(id.AsMemory(), cancellation);
        return (await udp.ReceiveAsync(cancellation)).Buffer;
    }

    internal static string? Verify(string id, byte[] key, byte[] packet)
    {
        if (packet.Length is < 70 or > 72 || packet[^65] != (byte)':') return null;
        var state = Encoding.ASCII.GetString(packet, 0, packet.Length - 65);
        if (state is not ("ready" or "running" or "removed" or "partial" or "changed" or "failed")) return null;
        var tag = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(id + ":" + state));
        return CryptographicOperations.FixedTimeEquals(packet.AsSpan(packet.Length - 64),
            Encoding.ASCII.GetBytes(Convert.ToHexStringLower(tag))) ? state : null;
    }

    internal static async Task<RemovalOutcome> ExecuteAsync(ServerAdminChannel channel, RemovalPlan approved,
        Func<bool> current, Action committing, Exchange? exchange = null, TimeProvider? clock = null)
    {
        if (channel.Ssh != null || !channel.Supports("removal_receipt") || !channel.Supports("removal_preview") ||
            !current()) return RemovalOutcome.NotStarted;
        if (await RemovalPlan.ReadAsync(channel.Request) != approved || !current()) return RemovalOutcome.Changed;
        var prepared = await channel.Request(Guid.NewGuid(), "lifecycle", "prepare",
            new Dictionary<string, object?> { ["token"] = approved.Token });
        if (prepared.GetProperty("id").GetString() is not { Length: 32 } id || !id.All(char.IsAsciiHexDigit) ||
            prepared.GetProperty("key").GetString() is not { Length: 64 } encoded || !encoded.All(char.IsAsciiHexDigit) ||
            !prepared.GetProperty("port").TryGetInt32(out int port) || port is < 1 or > 65535)
            return RemovalOutcome.NotStarted;

        var key = Convert.FromHexString(encoded);
        var payload = Encoding.ASCII.GetBytes(id);
        exchange ??= QueryAsync;
        clock ??= TimeProvider.System;
        bool sent = false;
        try
        {
            if (await PollAsync(TimeSpan.FromSeconds(10)) != "ready" || !current()) return RemovalOutcome.NotStarted;
            committing();
            sent = true;
            // The management session can disappear as soon as the command reaches the server.
            // Only the independent receipt can confirm the result. Never resend commit.
            _ = CommitOnceAsync();
            return await PollAsync(TimeSpan.FromMinutes(5)) switch
            {
                "removed" => RemovalOutcome.Removed,
                "partial" => RemovalOutcome.Partial,
                "changed" => RemovalOutcome.Changed,
                "failed" => RemovalOutcome.Failed,
                _ => RemovalOutcome.Unknown
            };
        }
        catch (Exception) { return sent ? RemovalOutcome.Unknown : RemovalOutcome.NotStarted; }
        finally { CryptographicOperations.ZeroMemory(key); }

        async Task CommitOnceAsync()
        {
            try
            {
                await channel.Request(Guid.NewGuid(), "lifecycle", "commit",
                    new Dictionary<string, object?> { ["token"] = approved.Token, ["id"] = id });
            }
            catch (Exception) { /* Continue polling even after a transport failure. */ }
        }

        async Task<string?> PollAsync(TimeSpan timeout)
        {
            var started = clock.GetTimestamp();
            TimeSpan interval = TimeSpan.FromSeconds(2);
            while (clock.GetElapsedTime(started) < timeout)
            {
                if (!sent && !current()) return null;
                var tick = clock.GetTimestamp();
                var remaining = timeout - clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) break;
                var budget = remaining < interval ? remaining : interval;
                using var stop = new CancellationTokenSource(budget, clock);
                try
                {
                    var packet = await exchange(channel.Host, port, payload, stop.Token);
                    var state = Verify(id, key, packet);
                    if (clock.GetElapsedTime(started) >= timeout) return null;
                    if (state != null && (!sent || state is not ("ready" or "running"))) return state;
                }
                catch (Exception error) when (error is SocketException or IOException or OperationCanceledException) { }
                var delay = budget - clock.GetElapsedTime(tick);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, clock);
            }
            return null;
        }
    }
}
