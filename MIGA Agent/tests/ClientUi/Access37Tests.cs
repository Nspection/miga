using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using MIGA_Agent.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Views.Dialogs;

internal static class Access37Tests
{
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
        var calls = new List<string>();
        var request = ServerAdministration.ViaVpn((id, command) =>
        {
            Assert(command.GetProperty("scope").GetString() == "access");
            var operation = command.GetProperty("operation").GetString()!;
            calls.Add(operation);
            var data = command.GetProperty("params");
            if (operation == "create")
            {
                Assert(data.GetProperty("mirror_ip").GetString() == host);
                Assert(Math.Abs(data.GetProperty("expires_at").GetInt64() - DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds()) <= 2);
            }
            return Task.FromResult(operation switch
            {
                "create" => JsonSerializer.SerializeToElement(new { route_id = "test", target_ip = "192.0.2.10" }),
                "reserve" => JsonSerializer.SerializeToElement(new { route_id = "test", entry_ip = host }),
                "commit" => JsonSerializer.SerializeToElement(new { versioned_invitation = pinned }),
                _ => throw new Exception(operation)
            });
        });
        var window = new ServerClientsWindow(request, _ => Task.CompletedTask)
        {
            Mirrors = [option], MirrorChannel = _ => Task.FromResult(request)
        };
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = window.GetType();
        T Field<T>(string name) => (T)type.GetField(name,flags)!.GetValue(window)!;
        Field<Action>("showNew")();
        Assert(!Field<Expander>("extra").IsExpanded && Field<TextBox>("limit").Text == "1");
        type.GetField("supportsAccess",flags)!.SetValue(window,true);
        Field<MirrorPicker>("via").Configure([option],option.Id);
        Field<CheckBox>("role").IsChecked = true;
        Field<System.Windows.Controls.Primitives.ToggleButton>("timed").IsChecked = true;
        var issue = type.GetMethod("CreateRouteAsync",flags)!;
        await (Task<JsonElement>)issue.Invoke(window,[new Dictionary<string,object?> { ["name"]="Test", ["expires_at"]=1L }])!;
        Assert(calls.SequenceEqual(new[] { "create","reserve","commit" }));
        window.Close();

        int checks = 0, writes = 0;
        var ports = new OnlineControlPortsWindow((id,scope,op,fields) =>
        {
            Assert(scope == "access" && id != Guid.Empty && fields != null);
            if (op == "ports") return Task.FromResult(JsonSerializer.SerializeToElement(new { awg2 = 49200, awg31 = 49201, affected = 0 }));
            Assert((int)fields!["awg2"]! == 49300 && (int)fields["awg31"]! == 49201);
            if (op == "check_ports") checks++;
            else
            {
                Assert(op == "set_ports" && (int)fields["expected_awg2"]! == 49200 && (int)fields["expected_awg31"]! == 49201);
                writes++;
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { awg2 = 49300, awg31 = 49201, affected = 3 }));
        }, host, null, supportsAwg:true);
        await ports.ReadAwgAsync();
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
        ports.ConfirmAwg = _ => true;
        await ports.ChangeAwgAsync();
        Assert(checks == 2 && writes == 1 && !apply.IsEnabled);
        ports.Close();
    }
}
