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

    internal static async Task<string> ActivateAsync(string value, string requestId)
    {
        var identity = Parse(value);
        if (identity.AccessProtocol == null) return value;
        var body = Body(value);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = timeout.Token;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Parse(identity.Host), identity.FirstPort, token);
            using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
                certificate?.GetCertHashString(HashAlgorithmName.SHA256) == identity.ServerKeyFingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                { TargetHost = identity.Host, EnabledSslProtocols = SslProtocols.Tls13 }, token);
            await tls.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new
            {
                id = body["id"], activation = body["activation"], name = "Windows",
                request_id = requestId
            }), token);
            await tls.WriteAsync("\n"u8.ToArray(), token);
            var buffer = new byte[16384];
            int length = 0;
            while (length < buffer.Length)
            {
                int n = await tls.ReadAsync(buffer.AsMemory(length), token);
                if (n == 0) break;
                length += n;
                if (buffer[length-1] == 10) break;
            }
            using var reply = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (!reply.RootElement.TryGetProperty("config", out var field) || field.GetString() is not string config)
                throw new IOException();
            CheckConfig(config, identity.AccessProtocol, identity.Host, identity.FirstPort);
            body["config"] = config;
            return Encode(body);
        }
        catch (Exception e) when (e is AuthenticationException or IOException or SocketException or
            OperationCanceledException or JsonException or InvalidOperationException)
        {
            throw new IOException("Не удалось активировать AmneziaWG. Проверьте связь, срок и лимит устройств. При потере ответа проверьте список устройств перед повтором.");
        }
    }
}
