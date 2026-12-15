using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

internal static class AdministrationTransportTests
{
    private static void Require(bool condition)
    {
        if (!condition) throw new Exception("Unexpected administration protocol result");
    }

    internal static string SingleUse()
    {
        var invitation = QuickVpsTests.MakeInvitation("example.test", 1, 2);
        var doc = JsonNode.Parse(ProtocolInvitation.Decode(invitation[6..]))!.AsObject();
        doc["client_id"] = Encode("MIGA160123456789"u8.ToArray());
        return "miga2:" + Encode(JsonSerializer.SerializeToUtf8Bytes(doc));
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static async Task RunAsync(string directory)
    {
        var invitation = SingleUse();
        var device = RandomNumberGenerator.GetBytes(32);
        string? registered = null, password = null;
        int claims = 0;
        Task<JsonElement> Send(string value, JsonElement command)
        {
            var identity = ProtocolInvitation.Parse(value);
            Require(identity.Protocol == ServerProtocol.V21);
            if (identity.RequiresClaim)
            {
                if (registered != null) throw new ServerAdminAccessException("Already claimed");
                Require(command.GetProperty("operation").GetString() == "claim" && command.GetProperty("scope").GetString() == "client");
                registered = command.GetProperty("id").GetString();
                password = command.GetProperty("secret").GetString();
                claims++;
                throw new IOException("Dropped reply");
            }
            Require(identity.DeviceBound && command.GetProperty("operation").GetString() == "capabilities");
            var doc = JsonNode.Parse(ProtocolInvitation.Decode(value[6..]))!.AsObject();
            bool valid = identity.ClientId!.ToLowerInvariant() == registered &&
                Convert.ToHexStringLower(ProtocolInvitation.Decode(doc["client_secret"]!.GetValue<string>())) == password;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { management = valid ? 1 : 0 }));
        }
        string bound = await AdminInvitationClaim.BindAsync(invitation, device, Send);
        Require(bound == await AdminInvitationClaim.BindAsync(invitation, device, Send) && claims == 1);
        try { ProtocolInvitation.Parse(bound).EnsureTransferable(); throw new Exception("bound export"); }
        catch (InvalidDataException) { }
        try { await AdminInvitationClaim.BindAsync(invitation, RandomNumberGenerator.GetBytes(32), Send); throw new Exception("second device"); }
        catch (InvalidDataException) { }
        foreach (var siteOnly in new[] { true, false })
        {
            int submissions = 0;
            string? id = null;
            bool available = false;
            var ids = new HashSet<Guid>();
            var channel = new ServerAdminChannel("MIGA", "vpn:test", "localhost",
                JsonSerializer.SerializeToElement(new { vpn_update = true }), (requestId, scope, operation, fields) =>
            {
                Require(requestId != Guid.Empty && ids.Add(requestId) && scope == "vpn");
                if (operation == "update")
                {
                    id = (string)fields!["id"]!;
                    Require(id.Length == 32 && (bool)fields["site_only"]! == siteOnly && fields["channel"] as string is "qa" or "stable");
                    submissions++;
                    throw new IOException();
                }
                Require(operation == "update_status" && fields!.Count == 1 && (string)fields["id"]! == id);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { state = available ? "succeeded" : "unknown" }));
            });
            var job = new ServerUpdateJob();
            try { await job.RunAsync(channel, siteOnly, default, () => Task.FromResult(new string('a', 64))); }
            catch (InvalidOperationException) { }
            Require(job.Pending);
            available = true;
            await job.RunAsync(channel, siteOnly, default);
            Require(submissions == 1 && !job.Pending && ids.Count == 3);
        }
        await VerifyTransferAsync(directory);
        Console.WriteLine("Single-use admin claim, same-device recovery, blocked export, update status and pinned site transfer passed");
    }

    private static async Task VerifyTransferAsync(string directory)
    {
        using var rsa = RSA.Create(2048);
        var certRequest = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var path = Path.Combine(directory, "fixture.msi");
        await File.WriteAllBytesAsync(path, [0, 1, 10, 255]);
        foreach (var scenario in new[] { "ok", "bad-pin", "lost" })
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string pin = scenario == "bad-pin" ? new string('1', 64) : cert.GetCertHashString(HashAlgorithmName.SHA256);
            var key = new string('f', 64);
            int calls = 0;
            var transport = new SiteTransfer("127.0.0.1", (id, scope, operation, _) =>
            {
                Require(id != Guid.Empty && scope == "site" && operation == "open");
                calls++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { port = ((IPEndPoint)listener.LocalEndpoint).Port, key, pin }));
            }, _ => throw new Exception());
            var server = ReceiveAsync();
            try
            {
                using var reply = await transport.ExecuteAsync(["site-update", "--json"], null, [(path, "MIGA.msi")],
                    TimeSpan.FromSeconds(8), timeout.Token);
                Require(scenario == "ok" && reply.RootElement.GetProperty("ok").GetBoolean());
            }
            catch (AuthenticationException) when (scenario == "bad-pin") { }
            catch (InvalidDataException) when (scenario == "lost") { }
            finally { await server; }
            Require(calls == 1);

            async Task ReceiveAsync()
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                using var tls = new SslStream(client.GetStream());
                try
                {
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, timeout.Token);
                    var one = new byte[1];
                    var line = new List<byte>();
                    while (await tls.ReadAsync(one, timeout.Token) == 1)
                    {
                        Require(scenario != "bad-pin");
                        if (one[0] == 10) break;
                        line.Add(one[0]);
                    }
                    if (scenario == "bad-pin") return;
                    using var header = JsonDocument.Parse(line.ToArray());
                    var root = header.RootElement;
                    Require(root.GetProperty("key").GetString() == key && root.GetProperty("files")[0].GetProperty("size").GetInt32() == 4 &&
                        root.GetProperty("args")[0].GetString() == "site-update" && root.GetProperty("stdin").ValueKind == JsonValueKind.Null);
                    byte[] file = new byte[4];
                    await tls.ReadExactlyAsync(file, timeout.Token);
                    Require(file.SequenceEqual(new byte[] { 0, 1, 10, 255 }));
                    if (scenario == "ok") await tls.WriteAsync("{\"ok\":true}\n"u8.ToArray(), timeout.Token);
                }
                catch (Exception error) when (scenario == "bad-pin" && error is IOException or AuthenticationException) { }
            }
        }
    }
}
