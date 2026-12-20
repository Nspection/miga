using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace MIGA_Agent.Models;

internal static class AccessInvitation
{
    internal static JsonObject Body(string value) =>
        JsonNode.Parse(ProtocolInvitation.Decode(value[7..]))!.AsObject();

    internal static string Encode(JsonObject body) =>
        "miga37:" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(body)).TrimEnd('=').Replace('+','-').Replace('/','_');

    internal static string Inner(string value) => value.StartsWith("miga37:", StringComparison.Ordinal)
        ? Body(value)["invitation"]!.GetValue<string>() : value;

    internal static ProtocolInvitation Parse(string value)
    {
        try
        {
            if (value.Length > 8192) throw new FormatException();
            var body = Body(value);
            var protocol = body["protocol"]!.GetValue<string>();
            if (protocol == "miga")
            {
                var port = body["mirror_port"]!.GetValue<int>();
                if (port is < 1024 or > 65535 || body.Count != 3) throw new FormatException();
                var identity = ProtocolV2Invitation.Parse(Inner(value));
                if (!IPAddress.TryParse(identity.Host, out var entry) || entry.AddressFamily != AddressFamily.InterNetwork ||
                    entry.ToString() != identity.Host || IPAddress.IsLoopback(entry) || entry.Equals(IPAddress.Any)) throw new FormatException();
                return identity with { PinnedPort = port, CredentialDigest = Digest(Inner(value)) };
            }
            var host = body["host"]!.GetValue<string>();
            var endpoint = body["port"]!.GetValue<int>();
            var id = body["id"]!.GetValue<string>();
            var pin = body["certificate_sha256"]!.GetValue<string>();
            if (protocol is not ("awg2" or "awg31") || endpoint is < 1024 or > 65535 ||
                !IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                ip.ToString() != host || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) ||
                id.Length != 32 || pin.Length != 64 || !(id + pin).All(char.IsAsciiHexDigitLower) ||
                ProtocolInvitation.Decode(body["activation"]!.GetValue<string>()).Length != 32 || body.Count != 7)
                throw new FormatException();
            return new(host, endpoint, endpoint)
            {
                AccessProtocol = protocol, CredentialDigest = Digest(body["activation"]!.GetValue<string>()), PinnedPort = body["pinned"]!.GetValue<bool>() ? endpoint : 0,
                ServerKeyFingerprint = pin.ToUpperInvariant(), ClientId = id.ToUpperInvariant()
            };
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or
            NullReferenceException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("Проверьте формат и версию приглашения MIGA.");
        }
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static void CheckConfig(string config, string protocol, string host, int port)
    {
        var lines = config.Split('\n', StringSplitOptions.TrimEntries);
        if (config.Length > 8192 || lines.Count(l => l.StartsWith("Endpoint", StringComparison.OrdinalIgnoreCase)) != 1 ||
            !lines.Contains($"Endpoint = {host}:{port}") || lines.Count(l => l == "[Peer]") != 1 ||
            lines.Any(l => l.StartsWith("HeaderProtectionKey")) != (protocol == "awg31"))
            throw new InvalidDataException("Сервер вернул другой маршрут или протокол AmneziaWG.");
    }

    internal static string ActivationHelper(string folder, string protocol)
    {
        var name = protocol switch { "awg2" => "migaawg20.exe", "awg31" => "migaawg31.exe", _ => throw new InvalidDataException() };
        var path = Path.Combine(folder, name);
        if (!File.Exists(path) || !File.Exists(Path.Combine(folder, "miga_client.exe")))
            throw new IOException("Компоненты AmneziaWG установлены не полностью. Восстановите MIGA полным установщиком.");
        return path;
    }

    private static async Task<JsonDocument> ReadActivationAsync(Stream input, CancellationToken token)
    {
        var buffer = new byte[16384];
        int length = 0;
        while (length < buffer.Length)
        {
            int n = await input.ReadAsync(buffer.AsMemory(length), token);
            if (n == 0) break;
            length += n;
            if (buffer[length - 1] == 10) return JsonDocument.Parse(buffer.AsMemory(0, length));
        }
        throw new IOException();
    }

    internal static async Task<JsonDocument> ActivateWithHelperAsync(string exe, ProtocolInvitation identity,
        Dictionary<string,object?> request, CancellationToken token)
    {
        var start = new ProcessStartInfo(exe, "--activate-tls13")
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        using var cancellation = token.Register(Stop);
        try
        {
            var discard = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                host = identity.Host, port = identity.FirstPort, pin = identity.ServerKeyFingerprint, request
            });
            await process.StandardInput.BaseStream.WriteAsync(bytes, token);
            await process.StandardInput.BaseStream.WriteAsync("\n"u8.ToArray(), token);
            process.StandardInput.Close();
            var result = await ReadActivationAsync(process.StandardOutput.BaseStream, token);
            try
            {
                await process.WaitForExitAsync(token);
                await discard;
                if (process.ExitCode != 0 || process.StandardOutput.BaseStream.ReadByte() != -1) throw new IOException();
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally { Stop(); }
    }

    private static async Task<JsonDocument> ActivateWithSystemTlsAsync(ProtocolInvitation identity,
        Dictionary<string,object?> data, CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Parse(identity.Host), identity.FirstPort, token);
        using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
            certificate?.GetCertHashString(HashAlgorithmName.SHA256) == identity.ServerKeyFingerprint);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            { TargetHost = identity.Host, EnabledSslProtocols = SslProtocols.Tls13 }, token);
        await tls.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(data), token);
        await tls.WriteAsync("\n"u8.ToArray(), token);
        return await ReadActivationAsync(tls, token);
    }

    internal static async Task<string> ActivateAsync(string value, string requestId, string? recoverId)
    {
        var identity = Parse(value);
        if (identity.AccessProtocol == null) return value;
        var body = Body(value);
        var helper = ActivationHelper(AppContext.BaseDirectory, identity.AccessProtocol);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = timeout.Token;
            var data = new Dictionary<string,object?>
            {
                ["id"] = body["id"], ["activation"] = body["activation"], ["name"] = "Windows",
                ["request_id"] = requestId
            };
            if (recoverId != null) data["recover_id"] = recoverId;
            using var reply = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                ? await ActivateWithSystemTlsAsync(identity, data, token)
                : await ActivateWithHelperAsync(helper, identity, data, token);
            if (recoverId != null && reply.RootElement.TryGetProperty("error", out var error) &&
                error.GetString() == "activation_unavailable")
            {
                return await ActivateAsync(value, requestId, null);
            }
            if (!reply.RootElement.TryGetProperty("config", out var field) || field.GetString() is not string config)
                throw new IOException();
            CheckConfig(config, identity.AccessProtocol, identity.Host, identity.FirstPort);
            body["config"] = config;
            return Encode(body);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or AuthenticationException or IOException or SocketException or
            OperationCanceledException or JsonException or InvalidOperationException)
        {
            throw new IOException("Не удалось активировать AmneziaWG. Проверьте связь, срок и лимит устройств. При потере ответа проверьте список устройств перед повтором.");
        }
    }
}
