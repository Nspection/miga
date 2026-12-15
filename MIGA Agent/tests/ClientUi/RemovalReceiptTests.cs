using MIGA_Agent.Services;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class RemovalReceiptTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    internal static async Task RunAsync()
    {
        var id = new string('a', 32);
        var secret = new string('b', 64);
        var token = new string('c', 64);
        var plan = new RemovalPlan(token, "server.example", "", 1, 2);
        var features = JsonSerializer.SerializeToElement(new { removal_receipt = true, removal_preview = true });
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }
        byte[] Signed(string state, string? otherId = null)
        {
            var mac = HMACSHA256.HashData(Convert.FromHexString(secret), Encoding.ASCII.GetBytes((otherId ?? id) + ":" + state));
            return Encoding.ASCII.GetBytes(state + ":" + Convert.ToHexStringLower(mac));
        }
        Check(RemovalReceipt.Verify(id, Convert.FromHexString(secret), Signed("removed", "other")) == null, "wrong receipt id accepted");
        Check(RemovalReceipt.Verify(id, Convert.FromHexString(secret), Signed("unknown")) == null, "unexpected state accepted");

        async Task Exercise(string scenario, RemovalOutcome expected, int expectedCommits)
        {
            var clock = new Clock();
            int commits = 0, prepares = 0, probes = 0, notices = 0;
            var requestIds = new HashSet<Guid>();
            using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
            var channel = new ServerAdminChannel("MIGA", "vpn:fixture", "127.0.0.1", features,
                (guid, scope, operation, fields) =>
                {
                    Check(scope == "lifecycle", "unexpected scope");
                    if (operation == "preview")
                        return Task.FromResult(JsonSerializer.SerializeToElement(new
                        {
                            status = "preview", token = scenario == "revised" ? new string('d', 64) : token,
                            host = plan.Host, site = "", backups = 1, invitations = 2
                        }));
                    Check(guid != Guid.Empty && requestIds.Add(guid) && Equals(fields?["token"], token), "mutation did not use a unique id and original token");
                    if (operation == "prepare")
                    {
                        prepares++;
                        return Task.FromResult(JsonSerializer.SerializeToElement(new { id, key = secret, port }));
                    }
                    Check(operation == "commit" && Equals(fields?["id"], id), "commit unbound to receipt");
                    commits++;
                    return Task.FromException<JsonElement>(new IOException("simulated lost commit response"));
                });
            Task<byte[]> Query(string host, int target, byte[] payload, CancellationToken stop)
            {
                Check(host == "127.0.0.1" && port == target && Encoding.ASCII.GetString(payload) == id, "unexpected data on receipt channel");
                probes++;
                clock.Seconds += 2;
                if (scenario == "spoof") return Task.FromResult(Signed("ready", "other"));
                if (scenario == "silent") throw new SocketException();
                if (commits == 0) return Task.FromResult(Signed("ready"));
                if (scenario == "forged") return Task.FromResult(Signed("removed", "other"));
                return Task.FromResult(Signed(probes < 3 ? "running" : scenario));
            }
            async Task ServeAsync()
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                foreach (var state in new[] { "ready", "removed" })
                {
                    var incoming = await listener.ReceiveAsync(stop.Token);
                    Check(Encoding.ASCII.GetString(incoming.Buffer) == id, "receipt datagram disclosed extra data");
                    await listener.SendAsync(Signed(state), incoming.RemoteEndPoint, stop.Token);
                }
            }
            bool live = scenario == "loopback";
            var server = live ? ServeAsync() : Task.CompletedTask;
            var outcome = await RemovalReceipt.ExecuteAsync(channel, plan, () => true, () => notices++,
                live ? null : Query, live ? null : clock);
            await server;
            Check(outcome == expected && commits == expectedCommits && notices == commits &&
                prepares == (scenario == "revised" ? 0 : 1), $"unexpected removal outcome for {scenario}: {outcome}");
            if (scenario is "spoof" or "silent") Check(probes == 5, "preflight budget not respected");
            if (scenario == "forged") Check(probes == 151, "post-commit timeout not respected");
        }
        await Exercise("revised", RemovalOutcome.Changed, 0);
        await Exercise("spoof", RemovalOutcome.NotStarted, 0);
        await Exercise("silent", RemovalOutcome.NotStarted, 0);
        await Exercise("forged", RemovalOutcome.Unknown, 1);
        await Exercise("failed", RemovalOutcome.Failed, 1);
        await Exercise("partial", RemovalOutcome.Partial, 1);
        await Exercise("changed", RemovalOutcome.Changed, 1);
        await Exercise("removed", RemovalOutcome.Removed, 1);
        await Exercise("loopback", RemovalOutcome.Removed, 1);
        Console.WriteLine("Removal receipt: loopback, plan changes, forged MAC, timeouts, lost response and single commit passed");
    }
}
