using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Views.Dialogs;

internal static class Router41Tests
{
    private static void Require(bool condition)
    {
        if (!condition) throw new Exception("MIGA-41 assertion failed");
    }

    public class RouterSsh : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Require(method?.Name == nameof(ISshManager.ExecuteWithInputAsync));
            Require(((string)args![0]!).StartsWith("miga-server access router_status --json --request-id "));
            using var json = JsonDocument.Parse((byte[])args[1]!);
            Require(json.RootElement.GetProperty("operation").GetString() == "router");
            return Task.FromResult("""{"state":"absent"}""");
        }
    }

    internal static void Run()
    {
        var state = Directory.CreateTempSubdirectory("miga-41-");
        UserStateDirectory.BaseOverride = state.FullName;
        try
        {
            var ssh = ServerAdministration.ViaSsh(DispatchProxy.Create<ISshManager, RouterSsh>());
            var status = ssh(Guid.Empty, "access", "router_status", new Dictionary<string, object?> { ["operation"] = "router" }).GetAwaiter().GetResult();
            Require(status.GetProperty("state").GetString() == "absent");
            foreach (bool modern in new[] { false, true })
            {
                var key = Convert.ToBase64String(Enumerable.Repeat((byte)3, 32).ToArray());
                string protocol = modern ? "awg31" : "awg2";
                string headers = modern ? $"H1 = 1\nH2 = 2\nH3 = 3\nH4 = 4\nHeaderProtectionKey = {key}" :
                    "H1 = 101101\nH2 = 202202\nH3 = 303303\nH4 = 404404";
                var text = $"[Interface]\nPrivateKey = {key}\nAddress = 10.1.0.2/32\nDNS = 1.1.1.1\nMTU = 1280\n" +
                    $"Jc = 4\nJmin = 40\nJmax = 80\nS1 = 32\nS2 = 24\nS3 = 16\nS4 = 12\n{headers}\n\n" +
                    $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.2:25000\nPersistentKeepalive = 25\n";
                void Verify(string config) => RouterProfile.Validate(config, protocol, "192.0.2.2", 25000, "10.1.0.2");
                Verify(text);
                foreach (var invalid in new[] { "", text[..^2], text.Replace("PrivateKey", "Key"), text.Replace(key, "bad"),
                    text.Replace("192.0.2.2", "192.0.2.3"), text.Replace("25000", "24999"), text.Replace("H1 =", "H2 ="),
                    text.Replace("10.1.0.2", "10.1.0.3"), text + "[Peer]\n", text + "Endpoint = 192.0.2.2:25000\n" })
                {
                    try { Verify(invalid); throw new Exception("Invalid profile accepted"); }
                    catch (InvalidDataException) { }
                }
                var path = Path.Combine(state.FullName, "test.conf");
                File.WriteAllText(path, "old");
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try { RouterProfile.Save(path, text); throw new Exception("Locked destination replaced"); }
                    catch (IOException) { }
                }
                Require(File.ReadAllText(path) == "old" && state.GetFiles().Length == 1);
                RouterProfile.Save(path, text);
                Require(File.ReadAllBytes(path).SequenceEqual(Encoding.UTF8.GetBytes(text)));
                TestIssue(protocol, text);
                TestRecoveryAndTrust(protocol);
            }
            foreach (string reply in new[] { "mirror_server_busy", "mirror_invitation_busy", "server_busy", "invitation_busy" })
            {
                try { DirectServerAdminSession.WaitForReadyAsync(new StringReader(reply), default).GetAwaiter().GetResult(); throw new Exception(); }
                catch (ServerAdminAccessException ex) { Require(ex.Message.Contains(reply.StartsWith("mirror") ? "зеркал" : "VPS")); }
            }
            Require(SessionSummary.Format(JsonSerializer.SerializeToElement(new { own = 1, transit = 0, total = 1, max_sessions = 4 })).Contains("Всего 1 / 4"));
            Require(SessionSummary.Format(JsonSerializer.SerializeToElement(new { own = 1, transit = (int?)null, total = 1 })).Contains("Всего Нет данных"));
            Console.WriteLine("PASS router41 profiles, malformed input, atomic save, operation recovery, limits, statistics");
        }
        finally { state.Delete(true); }
    }

    private static void TestRecoveryAndTrust(string protocol)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(RouterExport);
        var id = Guid.NewGuid().ToString("N");
        var target = new RouterTarget(id, protocol, "192.0.2.2", 25000, new string('A',64), false)
            { TargetHost = "192.0.2.2", InvitationName = "Дом", TargetName = "NewYork" };
        var first = new string('1', 32);
        var second = new string('2', 32);
        var spaced = " Keenetic ";
        var mode = "empty";
        bool consent = false;
        int mutations = 0;
        string question = "";
        Task<JsonElement> Request(Guid op, string scope, string action, IReadOnlyDictionary<string, object?>? fields)
        {
            if (mode == "unbound")
                return ServerAdministration.ViaSsh(DispatchProxy.Create<ISshManager, RouterSsh>(), () => false)(op,scope,action,fields);
            if (mode == "identity") throw new IOException("transport", new SshHostIdentityChangedException());
            if (mode == "timeout") throw new TimeoutException();
            if (action is "router" or "reissue")
            {
                mutations++;
                throw new IOException();
            }
            if (action == "devices")
            {
                if (mode == "empty") return Task.FromResult(JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>(), next = (string?)null }));
                bool more = !fields!.ContainsKey("after");
                if (!more && mode == "page-failure") throw new IOException();
                return Task.FromResult(JsonSerializer.SerializeToElement(new {
                    rows = new[] { new { id = more ? first : second, name = spaced, address = more ? "10.1.0.2" : "10.1.0.3", kind = "router", revoked = 0 } },
                    next = more ? first : null }));
            }
            object response = action switch
            {
                "inspect" => new { id, mode = "target", target_ip = target.Host, issued = true, found = true, mirror_ip = (string?)null, certificate_sha256 = target.Certificate },
                "ports" => new Dictionary<string, int> { [protocol] = target.Port },
                "status" => new { export_v1 = false },
                _ => throw new Exception("Unexpected legacy operation")
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(response));
        }
        RouterExport Open(string? previous = null)
        {
            var export = new RouterExport(target, Request, "test", "ssh", spaced, previous)
                { Confirmation = value => { question = value; return consent; } };
            type.GetField("selected", flags)!.SetValue(export, true);
            return export;
        }
        var current = Open();
        void Run(string method) => ((Task)type.GetMethod(method, flags)!.Invoke(current, null)!).GetAwaiter().GetResult();
        object? Field(string field) => type.GetField(field, flags)!.GetValue(current);
        try { Run("IssueAsync"); throw new Exception(); }
        catch (IOException) { }
        current = Open();
        Run("IssueAsync");
        Run("RecoverAsync");
        Require(mutations == 1 && Field("manualReview") is string list && list.Contains("Список пуст"));
        Run("FinishManualReviewAsync");
        Require(Field("pending") != null);
        mode = "page-failure";
        try { Run("RecoverAsync"); throw new Exception(); }
        catch (IOException) { }
        Require(Field("manualReview") == null && Field("pending") != null);
        mode = "empty";
        consent = true;
        Run("RecoverAsync");
        Run("FinishManualReviewAsync");
        Require(Field("pending") == null && mutations == 1);
        consent = false;
        mode = "duplicates";
        current = Open(second);
        Run("IssueAsync");
        Require(question.Contains(second) && !question.Contains(first) && question.Contains(spaced) && question.Contains("10.1.0.3") && mutations == 1);
        foreach (var failure in new[] { "unbound", "identity" })
        {
            current = Open();
            type.GetField("config", flags)!.SetValue(current, "fixture");
            mode = "timeout";
            Run("VerifyAsync");
            Require(Field("offline") is true && Field("config") is string);
            mode = failure;
            Run("VerifyAsync");
            Require(Field("blocked") is true && Field("config") == null && Field("offline") is false);
        }
    }

    private static void TestIssue(string protocol, string text)
    {
        string id = Guid.NewGuid().ToString("N"), device = new string('b', 32);
        var target = new RouterTarget(id, protocol, "192.0.2.2", 25000, new string('A', 64), true);
        int mutations = 0;
        Guid operation = Guid.Empty;
        bool lost = true, revoked = false, disconnected = false;
        string? revokedId = null;
        int requests = 0, nextPages = 0;
        Task<JsonElement> Request(Guid op, string scope, string action, IReadOnlyDictionary<string, object?>? fields)
        {
            Require(scope == "access");
            requests++;
            if (disconnected) throw new TimeoutException();
            if (action == "devices" && revokedId != null)
            {
                if (fields!.ContainsKey("after"))
                {
                    Require((string?)fields["after"] == revokedId);
                    nextPages++;
                    throw new TimeoutException();
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(new {
                    rows = new[] { new { id = revokedId, name = "Keenetic", kind = "router", address = "10.1.0.2", revoked = 1 } },
                    next = revokedId
                }));
            }
            if (action == "router")
            {
                Require(fields!["id"] as string == id && fields.ContainsKey("initiator"));
                operation = op;
                mutations++;
                if (lost) throw new IOException();
            }
            if (action == "router_status") Require(fields!["request"] as string == operation.ToString("N"));
            object value = action switch
            {
                "status" => new { export_v1 = true, paused = false },
                "inspect" => new { found = true, issued = true, id, mode = "target", protocol, entry_ip = target.Host, entry_port = target.Port,
                    mirror_ip = target.Host, certificate_sha256 = target.Certificate },
                "router" => new { id, device_id = device, protocol, entry_ip = target.Host, entry_port = target.Port, address = "10.1.0.2", config = text },
                "router_status" => new { id, device_id = device, kind = "router", state = "issued", protocol, entry_ip = target.Host, entry_port = target.Port, address = "10.1.0.2" },
                "devices" => new { rows = new[] { new { id = device, kind = "router", revoked = revoked ? 1 : 0, address = "10.1.0.2" } }, next = (string?)null },
                _ => throw new Exception("Unexpected operation")
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(value));
        }
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(RouterExport);
        RouterExport Open()
        {
            var export = new RouterExport(target, Request, "test", "ssh", "Keenetic", null);
            type.GetField("selected", Flags)!.SetValue(export, true);
            return export;
        }
        var current = Open();
        void Run(string method) => ((Task)type.GetMethod(method, Flags)!.Invoke(current, null)!).GetAwaiter().GetResult();
        object? Field(string name) => type.GetField(name, Flags)!.GetValue(current);
        try { Run("IssueAsync"); throw new Exception(); }
        catch (IOException) { }
        current = Open();
        Run("IssueAsync");
        Require(mutations == 1 && Field("pending") != null);
        Run("RecoverAsync");
        Require(Field("pending") == null && Field("config") == null && Field("blocked") is true);
        lost = false;
        current = Open();
        Run("IssueAsync");
        Require(mutations == 2 && Field("config") as string == text);
        revokedId = new string('a',32);
        Run("VerifyAsync");
        Require(nextPages == 1 && Field("offline") is true && Field("config") as string == text && Field("blocked") is false);
        revokedId = null;
        Run("VerifyAsync");
        Require(Field("offline") is false && Field("config") as string == text);
        var view = (System.Windows.Controls.ContentControl)Field("view")!;
        view.Content = "fixture";
        revokedId = device;
        Run("VerifyAsync");
        Require(nextPages == 1 && Field("config") == null && Field("blocked") is true && Field("offline") is false && view.Content == null);
        Require(((System.Windows.Controls.TextBlock)Field("message")!).Text == "Устройство отозвано. Экспорт заблокирован.");
        disconnected = true;
        int before = requests;
        foreach (string format in new[] { "text", "qr", "copy", "file" })
            ((Task)type.GetMethod("FormatAsync", Flags)!.Invoke(current, [format])!).GetAwaiter().GetResult();
        Run("VerifyAsync");
        Require(requests == before && mutations == 2 && Field("config") == null && view.Content == null);
        Console.WriteLine($"PASS {protocol} exact-ID revocation on first page, same-name neighbor timeout, no export or reissue after disconnect");
        disconnected = false;
        revokedId = null;
        current = Open();
        Run("IssueAsync");
        revoked = true;
        Run("VerifyAsync");
        Require(Field("config") == null && Field("blocked") is true);
    }
}
