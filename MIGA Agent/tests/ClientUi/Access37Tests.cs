using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using MIGA_Agent.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Views.Dialogs;
using MIGA_Agent.ViewModels;

internal static class Access37Tests
{
    internal static async Task CheckHelpersAsync(string folder)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var certRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var ephemeral = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(5));
        using var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), (string?)null);
        foreach (var version in new[] { "20", "31" })
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var identity = new ProtocolInvitation("127.0.0.1", port, port)
            {
                ServerKeyFingerprint = cert.GetCertHashString(HashAlgorithmName.SHA256)
            };
            var helper = Path.GetFullPath(Path.Combine(folder, $"migaawg{version}.exe"));
            var test = AccessInvitation.ActivateWithHelperAsync(helper, identity,
                new() { ["id"] = "fixture", ["recover_id"] = new string('a',64) }, timeout.Token);
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13, ServerCertificate = cert
            }, timeout.Token);
            using var input = new StreamReader(tls);
            using var data = JsonDocument.Parse(await input.ReadLineAsync(timeout.Token) ?? throw new IOException());
            if (data.RootElement.GetProperty("recover_id").GetString() != new string('a',64)) throw new IOException();
            await tls.WriteAsync("{\"config\":\"fixture\"}\n"u8.ToArray(), timeout.Token);
            using var result = await test;
            if (result.RootElement.GetProperty("config").GetString() != "fixture") throw new IOException();
            Console.WriteLine($"PASS MIGA Windows → migaawg{version}.exe → loopback TLS 1.3");
        }
    }

    internal static async Task RunAsync()
    {
        static void Assert(bool condition)
        {
            if (!condition) throw new Exception("MIGA-37 fixture failed");
        }
        static string B64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+','-').Replace('/','_');
        const string host = "192.0.2.12";
        var secret = B64(new byte[32]);
        var client = new byte[16];
        "MIGA16"u8.CopyTo(client);
        var inner = "miga2:" + B64(JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 2, host, ports = new[] { 12000, 12002 }, protocol = "2.1", client_id = B64(client),
            client_secret = secret, server_key = secret, server_secret = secret
        }));
        var pinned = AccessInvitation.Encode(new JsonObject { ["protocol"]="miga", ["mirror_port"]=24123, ["invitation"]=inner });
        Assert(!AdminInvitationClaim.SameCredentials(inner,pinned));
        var local = ProtocolInvitation.Parse(pinned);
        var state = JsonSerializer.SerializeToElement(new { found = true, mode = "target", revoked = 1, client_id = B64(client) });
        Assert(MainViewModel.ConfirmedRevocation(local, local.ServerKeyFingerprint!, state));
        Assert(!MainViewModel.ConfirmedRevocation(local, "other", state));
        Assert(!MainViewModel.ConfirmedRevocation(local, local.ServerKeyFingerprint!, JsonSerializer.SerializeToElement(new { found=false })));
        ClientProfileAccess.CheckActivationSupport(JsonSerializer.SerializeToElement(new { ok=true, awg_activation_v1=true }));
        foreach (var old in new[] { """{"ok":false}""", """{"ok":true}""", """{"ok":true,"awg_activation_v1":false}""" })
        {
            using var unsupported = JsonDocument.Parse(old);
            try { ClientProfileAccess.CheckActivationSupport(unsupported.RootElement); throw new Exception(); }
            catch (IOException) { }
        }
        var bound = await AdminInvitationClaim.BindAsync(pinned, new byte[32], (value, command) =>
        {
            Assert(ProtocolInvitation.Parse(value).PinnedPort == 24123);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { management = 1 }));
        });
        Assert(ProtocolInvitation.Parse(bound).DeviceBound);
        foreach (var version in new[] { "awg2", "awg31" })
        foreach (bool fixedPath in new[] { true, false })
        {
            var body = new JsonObject
            {
                ["protocol"]=version, ["host"]=host, ["port"]=24123, ["pinned"]=fixedPath,
                ["id"]=new string('a',32), ["activation"]=secret, ["certificate_sha256"]=new string('b',64)
            };
            var text = AccessInvitation.Encode(body);
            var parsed = ProtocolInvitation.Parse(text);
            Assert(parsed.FixedTransport && parsed.AccessProtocol == version && parsed.PinnedPort == (fixedPath ? 24123 : 0));
            Assert(InvitationWindow.CreateQrBitmap(text).PixelWidth > 0);
            var revoked = JsonSerializer.SerializeToElement(new { found=true, mode="target", revoked=true,
                id=new string('a',32), certificate_sha256=new string('b',64) });
            Assert(MainViewModel.ConfirmedRevocation(parsed, "target", revoked));
            Assert(!MainViewModel.ConfirmedRevocation(parsed with { ClientId=new string('c',32) }, "target", revoked));
            Assert(!MainViewModel.ConfirmedRevocation(parsed with { ServerKeyFingerprint=new string('c',64) }, "target", revoked));
            if (fixedPath && version == "awg31")
            {
                var helper = Path.Combine(AppContext.BaseDirectory, "ClientUiTests.exe");
                foreach (var check in new[] { "ok", "fail", "oversize", "wait" })
                {
                    using var timeout = new CancellationTokenSource(check == "wait" ? 500 : 8000);
                    try
                    {
                        using var reply = await AccessInvitation.ActivateWithHelperAsync(helper, parsed,
                            new() { ["check"] = check }, timeout.Token);
                        Assert(check == "ok" && reply.RootElement.GetProperty("config").GetString() == "fixture");
                    }
                    catch (IOException) when (check is "fail" or "oversize") { }
                    catch (OperationCanceledException) when (check == "wait") { }
                }
                try { AccessInvitation.ActivationHelper(AppContext.BaseDirectory, version); throw new Exception(); }
                catch (IOException) { }
            }
            var config = (version == "awg31" ? "HeaderProtectionKey = x\n" : "") + "[Peer]\nEndpoint = 192.0.2.12:24123\n";
            AccessInvitation.CheckConfig(config,version,host,24123);
            try { AccessInvitation.CheckConfig(config,version,host,24124); throw new Exception(); } catch (InvalidDataException) { }
            body["config"] = "private";
            try { ProtocolInvitation.Parse(AccessInvitation.Encode(body)); throw new Exception(); } catch (InvalidDataException) { }
        }
        Assert(ServerClientsWindow.RouterDeviceName("  Роутер дома  ") == "Роутер дома");
        foreach (var invalidName in new[] { "  ", new string('я', 129) })
        {
            try { ServerClientsWindow.RouterDeviceName(invalidName); throw new Exception(); }
            catch (ServerAdminAccessException) { }
        }
        Assert(ServerClientsWindow.DeviceTraffic(JsonSerializer.SerializeToElement(new { rx = 41, tx = 72 })) ==
            "Отправлено 41 Б · Получено 72 Б");
        var option = new MirrorOption("mirror", "Finland", host);
        foreach (var valid in new[] { new string('Я',128), new string('Я',127) + "A", "A😀Я" })
            ServerClientsWindow.ValidateRouteName(valid);
        foreach (var invalid in new[] { "", " ", "a\nb", new string('Я',128) + "A" })
        {
            try { ServerClientsWindow.ValidateRouteName(invalid); throw new Exception(); }
            catch (ServerAdminAccessException) { }
        }
        var binding = new string('a',64);
        var partner = JsonSerializer.SerializeToElement(new { found = true, id = "test", mode = "mirror", binding });
        Assert(ServerClientsWindow.MatchesPeer(partner, "test", binding, true));
        Assert(!ServerClientsWindow.MatchesPeer(partner, "other", binding, true));
        Assert(!ServerClientsWindow.MatchesPeer(partner, "test", binding, false));
        Assert(!ServerClientsWindow.MatchesPeer(partner, "test", new string('b',64), true));
        var calls = new List<string>();
        long serverTime = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        Guid reserveId = Guid.Empty, commitId = Guid.Empty;
        string routeId = "";
        bool inspectMirror = false;
        foreach (string reason in new[] { "permission_denied", "vpn_paused" })
        {
            var failure = new SshCommandFailure(JsonSerializer.Serialize(new { error=reason }), 42);
            Assert(failure.Message.Contains("reason=" + reason) && failure.Message.Contains("Код завершения 42"));
            string message = SshCommandErrors.InvitationMessage(failure);
            Assert(!message.Contains(reason) && !message.Contains("Код завершения") && !message.Contains("reason="));
        }
        string scenario = "zero";
        bool peerStatus = false;
        var request = ServerAdministration.ViaVpn((id, command) =>
        {
            Assert(command.GetProperty("scope").GetString() == "access");
            var operation = command.GetProperty("operation").GetString()!;
            calls.Add(operation);
            if (operation == "transport_capabilities") throw new SshCommandFailure("""{"error":"unknown_operation"}""");
            var data = command.GetProperty("params");
            if (operation == "status")
            {
                var max = scenario == "zero" && peerStatus ? 5 : 10;
                peerStatus = !peerStatus;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { recovery_v1 = true, preflight_v1 = true, server_time = serverTime, max_sessions = max }));
            }
            if (operation == "preflight")
            {
                bool mirror = data.TryGetProperty("transit", out _);
                if (scenario == "busy" && mirror) throw new SshCommandFailure("""{"error":"port_in_use"}""");
                if (scenario == "zero") Assert(!mirror && data.GetProperty("limit").GetInt32() == 0);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, effective_limit = scenario == "zero" ? 10 : 1, server_time = serverTime, max_sessions=10 }));
            }
            if (operation == "inspect")
            {
                bool peer = inspectMirror;
                inspectMirror = !peer;
                Assert(data.GetProperty("id").GetString() == routeId);
                if (peer && scenario is "denied" or "uncertain" or "already-issued")
                    throw new SshCommandFailure("""{"error":"permission_denied"}""");
                return Task.FromResult(JsonSerializer.SerializeToElement(new { found = !peer || scenario == "lost",
                    mode = peer ? "mirror" : "target", id = routeId, issued = commitId != Guid.Empty || scenario == "already-issued", revoked = scenario == "recovered" ? 1 : 0, revision = 2, binding, target_ip="192.0.2.10", mirror_ip=host, pending=0 }));
            }
            if (operation == "cancel")
            {
                Assert(data.GetProperty("id").GetString() == routeId && data.GetProperty("revision").GetInt32() == 2);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { ok=true }));
            }
            if (operation == "create")
            {
                routeId = id.ToString("N");
                Assert(data.GetProperty("mirror_ip").GetString() == host);
                Assert(Math.Abs(data.GetProperty("expires_at").GetInt64() - (serverTime + 7 * 86400)) <= 2);
            }
            if (operation == "reserve")
            {
                if (scenario == "paused") throw new SshCommandFailure("""{"error":"vpn_paused"}""");
                if (scenario is "denied" or "already-issued") throw new SshCommandFailure("""{"error":"permission_denied"}""");
                if (scenario == "uncertain") throw new TimeoutException();
                if (scenario == "rejected") throw new SshCommandFailure("""{"error":"mirror_limit"}""");
                if (reserveId == Guid.Empty) { reserveId = id; throw new TimeoutException(); }
                Assert(id == reserveId);
            }
            if (operation == "commit")
            {
                if (commitId == Guid.Empty) { commitId = id; throw new TimeoutException(); }
                Assert(id == commitId);
            }
            return Task.FromResult(operation switch
            {
                "create" => JsonSerializer.SerializeToElement(new { route_id = routeId, target_ip = "192.0.2.10" }),
                "reserve" => JsonSerializer.SerializeToElement(new { route_id = routeId, entry_ip = host }),
                "commit" => JsonSerializer.SerializeToElement(new { versioned_invitation = pinned }),
                _ => throw new Exception(operation)
            });
        });
        var targetKey = Guid.NewGuid().ToString("N");
        var window = new ServerClientsWindow(request, _ => Task.CompletedTask)
        {
            TargetIdentity = targetKey, Mirrors = [option], MirrorChannel = _ => Task.FromResult(request)
        };
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = window.GetType();
        T Field<T>(string name) => (T)type.GetField(name,flags)!.GetValue(window)!;
        Field<Action>("showNew")();
        Assert(!Field<Expander>("extra").IsExpanded && Field<TextBox>("limit").Text == "1");
        type.GetField("supportsAccess",flags)!.SetValue(window,true);
        Field<TextBox>("name").Text = "Test";
        Field<MirrorPicker>("via").Configure([option],option.Id);
        type.GetMethod("SelectTransitMode", flags)!.Invoke(window, ["tls"]);
        Field<CheckBox>("role").IsChecked = true;
        Field<System.Windows.Controls.Primitives.ToggleButton>("timed").IsChecked = true;
        var issue = type.GetMethod("CreateRouteAsync",flags)!;
        Task<JsonElement> Create() => (Task<JsonElement>)issue.Invoke(window,[new Dictionary<string,object?> { ["name"]="Test", ["expires_at"]=1L }])!;
        Field<CheckBox>("role").IsChecked = false;
        Field<TextBox>("limit").Text = "0";
        try { await Create(); throw new Exception(); } catch (ServerAdminAccessException) { }
        Assert(calls.SequenceEqual(new[] { "status","preflight","status" }));
        calls.Clear();
        scenario = "busy";
        Field<CheckBox>("role").IsChecked = true;
        try { await Create(); throw new Exception(); } catch (ServerAdminAccessException) { }
        Assert(calls.SequenceEqual(new[] { "status","preflight","status","preflight" }));
        calls.Clear();
        scenario = "rejected";
        try { await Create(); throw new Exception(); } catch (ServerAdminAccessException) { }
        Assert(calls.SequenceEqual(new[] { "status","preflight","status","preflight","transport_capabilities","transport_capabilities","create","reserve","inspect","inspect","cancel" }));
        calls.Clear();
        scenario = "paused";
        try { await Create(); throw new Exception(); }
        catch (ServerAdminAccessException ex) { Assert(!ex.Message.Contains("reason=") && !ex.Message.Contains("Код завершения") && ex.Message.Contains("приостановлен") && ex.Message.Contains("отменена")); }
        Assert(calls.SequenceEqual(new[] { "status","preflight","status","preflight","transport_capabilities","transport_capabilities","create","reserve","inspect","inspect","cancel" }));
        calls.Clear();
        scenario = "denied";
        try { await Create(); throw new Exception(); }
        catch (ServerAdminAccessException ex) { Assert(!ex.Message.Contains("reason=") && !ex.Message.Contains("Код завершения") && ex.Message.Contains("отменена на целевом сервере") && ex.Message.Contains("не подтверждена")); }
        Assert(calls.SequenceEqual(new[] { "status","preflight","status","preflight","transport_capabilities","transport_capabilities","create","reserve","inspect","inspect","cancel" }));
        calls.Clear();
        scenario = "recovered";
        var reopened = new ServerClientsWindow(request, _ => Task.CompletedTask)
        {
            TargetIdentity = targetKey, Mirrors = [option], MirrorChannel = _ => Task.FromResult(request)
        };
        await (Task)type.GetMethod("CheckCancelledMirrorsAsync",flags)!.Invoke(reopened,null)!;
        await (Task)type.GetMethod("CheckCancelledMirrorsAsync",flags)!.Invoke(reopened,null)!;
        Assert(calls.SequenceEqual(new[] { "inspect","inspect" }));
        reopened.Close();
        calls.Clear();
        scenario = "uncertain";
        try { await Create(); throw new Exception(); } catch (ServerAdminAccessException) { }
        Assert(!calls.Contains("cancel") && type.GetField("attempt",flags)!.GetValue(window) != null);
        calls.Clear();
        scenario = "already-issued";
        try { await Create(); throw new Exception(); } catch (ServerAdminAccessException) { }
        Assert(calls.SequenceEqual(new[] { "inspect","inspect" }) && type.GetField("attempt",flags)!.GetValue(window) != null);
        calls.Clear();
        scenario = "lost";
        await Create();
        Assert(calls.SequenceEqual(new[] { "inspect","inspect","create","reserve","inspect","inspect","reserve","commit","inspect","inspect","commit" }));
        window.Close();
        calls.Clear();
        var previousId = routeId;
        bool firstProbe = true;
        var resume = new ServerClientsWindow((id,scope,op,data) =>
        {
            if (!firstProbe) return request(id,scope,op,data);
            firstProbe = false;
            Assert(op == "inspect" && data!["id"] is string { Length:32 });
            return Task.FromResult(JsonSerializer.SerializeToElement(new { found=true, revoked=0 }));
        }, _ => Task.CompletedTask)
        {
            TargetIdentity = targetKey, Mirrors = [option], MirrorChannel = _ => Task.FromResult(request)
        };
        type.GetField("supportsAccess",flags)!.SetValue(resume, true);
        await (Task)type.GetMethod("RestoreAttemptAsync",flags)!.Invoke(resume,null)!;
        Assert(((TextBox)type.GetField("name",flags)!.GetValue(resume)!).Text == "Test");
        Assert(((TextBox)type.GetField("days",flags)!.GetValue(resume)!).Text == "7");
        Assert(((MirrorPicker)type.GetField("via",flags)!.GetValue(resume)!).SelectedId == option.Id);
        await (Task<JsonElement>)issue.Invoke(resume,[new Dictionary<string,object?>()])!;
        Assert(routeId == previousId && calls.SequenceEqual(new[] { "inspect","inspect","create","reserve","commit" }));
        type.GetMethod("ForgetAttempt",flags)!.Invoke(resume,null);
        resume.Close();

        // reserve succeeds but its response is lost. Cancellation on the target must survive
        // loss of access to the mirror, a restart and a confirm that leaves pending=1.
        string cancelledId = "", serverKey = Guid.NewGuid().ToString("N");
        bool localCancelled = false, peerCancelled = false, peerPending = false, reachable = false;
        int confirms = 0, inspections = 0;
        string actualBinding = new string('b',64);
        Task<JsonElement> Cleanup(bool peer, Guid id, string scope, string op, IReadOnlyDictionary<string, object?>? fields)
        {
            Task<JsonElement> Reply(object payload) => Task.FromResult(JsonSerializer.SerializeToElement(payload));
            if (scope == "client") return Reply(Array.Empty<object>());
            if (op == "transport_capabilities") throw new SshCommandFailure("""{"error":"unknown_operation"}""");
            if (op == "status") return Reply(new { preflight_v1=true, max_sessions=10 });
            if (op == "preflight") return Reply(new { ok=true, effective_limit=1, max_sessions=10, server_time=serverTime });
            if (op == "create") { cancelledId = id.ToString("N"); return Reply(new { route_id=cancelledId }); }
            if (op == "reserve") throw new TimeoutException();
            if (op == "list")
            {
                object row = new { id=cancelledId, name="Test", protocol="miga", role="user", disabled=0,
                    issued=false, pending=0, revoked=0, mirror_ip=host, revision=3, limit=1, expires_at=0, binding };
                return Reply(new { rows = localCancelled ? Array.Empty<object>() : new[] { row }, next=(string?)null });
            }
            if (peer && !reachable) throw new SshCommandFailure("""{"error":"permission_denied"}""");
            Assert((string?)fields!["id"] == cancelledId);
            if (op == "inspect")
            {
                inspections++;
                return Reply(new { found=true, id=cancelledId, mode=peer ? "mirror" : "target", issued=false,
                    binding=peer ? actualBinding : binding, target_ip="192.0.2.10", mirror_ip=host,
                    revoked=peer ? peerCancelled : localCancelled, pending=peer && peerPending ? 1 : 0,
                    proof=peer ? "mirror-proof" : "target-proof", revision=peer ? 4 : 3 });
            }
            if (op == "cancel")
            {
                Assert((ulong)fields["revision"]! == (peer ? 4UL : 3UL));
                if (peer)
                {
                    peerPending = peerCancelled = true;
                    throw new SshCommandFailure("""{"error":"mirror_cleanup_pending"}""");
                }
                localCancelled = true;
                return Reply(new { ok=true });
            }
            Assert(peer && op == "confirm" && (string?)fields["proof"] == "target-proof");
            if (++confirms == 2) peerPending = false;
            return Reply(new { ok=true });
        }
        ServerAdminRequest mirrorChannel = (id, scope, op, data) => Cleanup(true,id,scope,op,data);
        ServerClientsWindow Open() => new((id,scope,op,data) => Cleanup(false,id,scope,op,data), _ => Task.CompletedTask, managedByCard:true)
        {
            TargetIdentity=serverKey, Mirrors=[option], MirrorChannel=_ => Task.FromResult(mirrorChannel),
            ConfirmRemoval=(_,_) => true
        };
        var interrupted = Open();
        type.GetField("supportsAccess",flags)!.SetValue(interrupted,true);
        ((Action)type.GetField("showNew",flags)!.GetValue(interrupted)!)();
        ((MirrorPicker)type.GetField("via",flags)!.GetValue(interrupted)!).Configure([option],option.Id);
        type.GetMethod("SelectTransitMode", flags)!.Invoke(interrupted, ["tls"]);
        try { await (Task<JsonElement>)issue.Invoke(interrupted,[new Dictionary<string,object?> { ["name"]="Test", ["limit"]=1 }])!; throw new Exception(); }
        catch (ServerAdminAccessException) { Assert(!localCancelled); }
        await (Task)type.GetMethod("RefreshClientsOnlyAsync",flags)!.Invoke(interrupted,null)!;
        var pendingRows = (ListBox)type.GetField("clients",flags)!.GetValue(interrupted)!;
        await (Task)type.GetMethod("RemoveRouteAsync",flags)!.Invoke(interrupted,[pendingRows.Items[0]])!;
        Assert(localCancelled && !peerCancelled);
        interrupted.Close();
        var restored = Open();
        Task Sweep() => (Task)type.GetMethod("CheckCancelledMirrorsAsync",flags)!.Invoke(restored,null)!;
        reachable = true;
        await Sweep();
        Assert(!peerCancelled && confirms == 0);
        actualBinding = binding;
        await Sweep();
        Assert(peerCancelled && peerPending && confirms == 1);
        await Sweep();
        Assert(!peerPending && confirms == 2);
        int before = inspections;
        await Sweep();
        Assert(inspections == before);
        restored.Close();
        Console.WriteLine("MIGA-39: clean invitation messages and deferred mirror proof after restart passed");

        var admin = new ServerClientsWindow((_,scope,op,data) =>
        {
            if (op == "dependencies")
            {
                Assert((string?)data!["client_id"] == B64(client));
                return Task.FromResult(JsonSerializer.SerializeToElement(new { count=3, expires_at=0 }));
            }
            return Task.FromResult((scope, op) switch
            {
                ("client", "list") => JsonSerializer.SerializeToElement(new[] { new { id=B64(client), name="Admin", role="admin", limit=1, sessions=0 } }),
                ("access", "status") => JsonSerializer.SerializeToElement(new { dependencies_v1=true }),
                ("access", "list") => JsonSerializer.SerializeToElement(new { rows=Array.Empty<object>(), next=(string?)null }),
                _ => throw new Exception(op)
            });
        }, _ => Task.CompletedTask);
        type.GetField("supportsAccess",flags)!.SetValue(admin,true);
        await (Task)type.GetMethod("RefreshClientsOnlyAsync",flags)!.Invoke(admin,null)!;
        var firstAdmin = ((ListBox)type.GetField("clients",flags)!.GetValue(admin)!).Items[0];
        var warning = await (Task<string>)type.GetMethod("DependencyWarningAsync",flags)!.Invoke(admin,[firstAdmin])!;
        Assert(warning.Contains("3") && warning.Contains("владельца сервера"));
        admin.Close();

        foreach (var transit in new[] { true, false })
        foreach (var issued in new[] { true, false })
        {
            var removed = new HashSet<bool>();
            var synced = new HashSet<bool>();
            bool confirmed = false;
            Task<JsonElement> Request(bool local, string op, IReadOnlyDictionary<string,object?>? data)
            {
                var isMirror = local == transit;
                object response;
                if (op == "status") throw new IOException();
                if (op == "list")
                {
                    var rows = new List<object>();
                    if (!removed.Contains(local))
                        rows.Add(new { id = "route", name = "Same name", revision = 7, protocol = "awg31",
                            target_ip = isMirror ? host : null, mirror_ip = isMirror ? null : host, issued,
                            pending = 0, revoked = 0, disabled = 0, limit = 5, expires_at = 0, role = "user", binding });
                    response = new { rows, next = (string?)null };
                }
                else
                {
                    Assert((string?)data!["id"] == "route");
                    if (op == "inspect") response = new { found = true, id = "route", revision = 8, binding,
                        mode = isMirror ? "mirror" : "target", revoked = removed.Contains(local), pending = 1,
                        proof = local ? "local" : "peer" };
                    else
                    {
                        if (op == "confirm")
                        {
                            Assert((string?)data["proof"] == (local ? "peer" : "local"));
                            synced.Add(local);
                        }
                        else
                        {
                            Assert(confirmed && op == (issued ? "revoke" : "cancel"));
                            Assert((ulong)data["revision"]! == (local ? 7UL : 8UL));
                            removed.Add(local);
                            throw new SshCommandFailure("""{"error":"mirror_cleanup_pending"}""");
                        }
                        response = new { ok = true };
                    }
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(response));
            }
            ServerAdminRequest peer = (_,_,op,data) => Request(false, op, data);
            var test = new ServerClientsWindow((_,_,op,data) => Request(true, op, data), _ => Task.CompletedTask, managedByCard:true)
            {
                Mirrors = [option], MirrorChannel = _ => Task.FromResult(peer),
                ConfirmRemoval = (text, title) =>
                {
                    Assert(text.Contains("route") && title == (!issued ? "Отменить настройку" : transit ? "Удалить с зеркала" : "Отозвать доступ"));
                    return confirmed = true;
                }
            };
            type.GetField("supportsAccess",flags)!.SetValue(test,true);
            await (Task)type.GetMethod("RefreshClientsOnlyAsync",flags)!.Invoke(test,null)!;
            var list = (ListBox)type.GetField("clients",flags)!.GetValue(test)!;
            Assert(list.Items.Count == 1);
            Assert(((TextBlock)type.GetField("accessSummary", flags)!.GetValue(test)!).Text.Contains("Нет данных"));
            Assert((int)list.Items[0].GetType().GetProperty("Sessions")!.GetValue(list.Items[0])! == -1);
            list.SelectedIndex = 0;
            Assert(list.SelectedItem != null);
            await (Task)type.GetMethod("RemoveRouteAsync",flags)!.Invoke(test,[list.SelectedItem])!;
            Assert(removed.Count == 2 && synced.Count == 2 && list.Items.Count == 0);
            test.Close();
        }

        int checks = 0, writes = 0;
        var ports = new OnlineControlPortsWindow((id,scope,op,fields) =>
        {
            if (scope == "control_ports" && op == "get")
                return Task.FromResult(JsonSerializer.SerializeToElement(new { control_ports = new[] { 10000, 15000 }, revision = 1 }));
            Assert(scope == "access" && id != Guid.Empty && fields != null);
            if (op == "ports") return Task.FromResult(JsonSerializer.SerializeToElement(new { awg2 = 49200, awg31 = 49201, affected = 0 }));
            Assert((int)fields!["awg2"]! == 49300 && (int)fields["awg31"]! == 49201);
            if (op == "check_ports")
            {
                checks++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { awg2 = 49300, awg31 = 49201, affected = 3,
                    invitations = checks, impact_token = new string('a',64) }));
            }
            else
            {
                Assert(op == "set_ports" && (int)fields["expected_awg2"]! == 49200 && (int)fields["expected_awg31"]! == 49201);
                Assert((string)fields["expected_impact"]! == new string('a',64));
                writes++;
                if (writes == 1) throw new SshCommandFailure("""{"error":"revision_conflict"}""");
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { awg2 = 49300, awg31 = 49201, affected = 3 }));
        }, host, null, supportsAwg:true);
        ports.Show();
        await ports.Dispatcher.InvokeAsync(ports.UpdateLayout, System.Windows.Threading.DispatcherPriority.ApplicationIdle).Task;
        var port = (TextBox)ports.GetType().GetField("awg2",flags)!.GetValue(ports)!;
        var apply = (Button)ports.GetType().GetField("applyAwg",flags)!.GetValue(ports)!;
        Assert(!apply.IsEnabled);
        foreach (var invalid in new[] { "0", "-1", "49201", "65536", "x" })
        {
            port.Text = invalid;
            Assert(!apply.IsEnabled);
        }
        port.Text = "49300";
        Assert(apply.IsEnabled);
        ports.ConfirmAwg = text => { Assert(text.Contains("49200 → 49300") && text.Contains("— 3.") && text.Contains(".conf")); return false; };
        await ports.ChangeAwgAsync();
        Assert(checks == 1 && writes == 0);
        ports.ConfirmAwg = text => text.Contains($"Затронуто приглашений — {checks}.");
        await ports.ChangeAwgAsync();
        Assert(checks == 3 && writes == 2 && !apply.IsEnabled);
        ports.Close();
    }
}
