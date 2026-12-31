using System.Text;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
string B(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+','-').Replace('/','_');
string Wrap(string json) => "miga2:" + B(Encoding.UTF8.GetBytes(json));
string key = B(new byte[32]), id = B(new byte[16]);
string json = "{\"v\":2,\"host\":\"vpn.example.com\",\"ports\":[10000,15000],\"server_key\":\"" + key + "\",\"server_secret\":\"" + key + "\",\"client_id\":\"" + id + "\",\"client_secret\":\"" + key + "\"}";
if (args.Length == 2 && args[0] == "--admin-editor-lock")
{
    try { using var editor = new AdminConfigService(args[1]).AcquireEditorLock(); }
    catch (IOException error) when ((error.HResult & 0xffff) == 32) { Environment.ExitCode = 32; }
    return;
}
if (args is ["--admin-directory"])
{
    await AdminConfigTests.RunAsync();
    return;
}
if (args is [] or ["--profile-import"])
{
    using var valid = System.Text.Json.JsonDocument.Parse("""{"ok":true,"profile_id":"0123456789abcdef0123456789abcdef"}""");
    if (ClientProfileAccess.ReadImportReply(valid.RootElement) != "0123456789abcdef0123456789abcdef")
        throw new Exception("profile import id");
    foreach (var (payload, expected) in new[]
    {
        ("""{"ok":false,"error":"storage_write"}""", "свободное место"),
        ("""{"ok":false,"error":"storage_owner"}""", "владелец"),
        ("""{"ok":false,"error":"invalid_invitation"}""", "не распознала"),
        ("""{"ok":false,"error":"storage_encrypt"}""", "зашифровать"),
        ("""{"ok":false,"error":"profile_import_failed"}""", "обновлены"),
        ("""{"ok":false,"error":"secret"}""", "обновлены"),
        ("""{"ok":true,"profile_id":"secret"}""", "неверный ответ"),
        ("""{"ok":true}""", "неверный ответ"),
        ("null", "неверный ответ")
    })
    {
        using var document = System.Text.Json.JsonDocument.Parse(payload);
        try { ClientProfileAccess.ReadImportReply(document.RootElement); throw new Exception("accepted invalid import response"); }
        catch (ProfileImportException error) when (error.Message.Contains(expected) && !error.Message.Contains("secret")) { }
    }
    Console.WriteLine("Profile import responses passed");
    if (args.Length != 0) return;
}
if (args is ["--github-update-registry-only"])
{
    MIGA_Agent.Tests.UpdaterTests.RunGitHubRegistryTest();
    return;
}
if (args is ["--github-updates-only"])
{
    await MIGA_Agent.Tests.UpdaterTests.RunGitHubTestsAsync();
    return;
}
if (args is ["--package-cache-only"])
{
    await MIGA_Agent.Tests.UpdaterTests.RunCacheTestsAsync();
    return;
}
if (args is ["--installer-handshake-only"])
{
    MIGA_Agent.Tests.UpdaterTests.RunInstallerHandshakeTests();
    return;
}
if (args is ["--installer-guard-only"])
{
    await MIGA_Agent.Tests.UpdaterTests.RunInstallerGuardTestsAsync();
    return;
}
if (args is ["--installer-guard-pipe-peer", var pipeName, var updatesRoot, var scenario])
{
    await MIGA_Agent.Tests.UpdaterTests.RunInstallerGuardPipePeerAsync(pipeName, updatesRoot, scenario);
    return;
}
if (args is ["--elevated-watcher-only"])
{
    MIGA_Agent.Tests.UpdaterTests.RunElevatedWatcherTests();
    return;
}
if (args is [] or ["--updater-only"])
{
    await MIGA_Agent.Tests.UpdaterTests.RunAsync();
    if (args.Length != 0) return;
}
if (args is ["--notification-only"])
{
    await MIGA_Agent.Tests.UpdaterTests.RunNotificationTestsAsync();
    return;
}
var testVersion = new ServerProtocol("test");
var alternate = new ProtocolCatalog(new ProtocolDescriptor("test:", [testVersion],
    value => new(value[5..], 1234, 1234) { Protocol = testVersion }, _ => true, _ => false));
if (alternate.Parse("test:example.org").Host != "example.org" || !alternate.SupportsAdministration("test") ||
    alternate.Recognizes("miga2:") || ProtocolCatalog.Current.Supports(testVersion) ||
    ProtocolCatalog.Current.SupportsAdministration("2.0") || !ProtocolCatalog.Current.SupportsAdministration("2.1"))
    throw new Exception("protocol selection");
var parsed = ProtocolInvitation.Parse(Wrap(json));
if (parsed.Host != "vpn.example.com" || parsed.FirstPort != 10000 || parsed.LastPort != 15000) throw new Exception("valid");
int cases = 0;
void Reject(string invitation) { try { ProtocolInvitation.Parse(invitation); } catch (InvalidDataException) { cases++; return; } throw new Exception("accepted invalid"); }
Reject(Wrap(json.Replace("\"v\":2", "\"v\":2,\"v\":2")));
Reject(Wrap(json.Replace("\"v\":2", "\"v\":1")));
Reject(Wrap(json.Replace("[10000,15000]", "[15000,10000]")));
Reject(Wrap(json.Replace("[10000,15000]", "[0,65536]")));
Reject(Wrap(json.Replace("vpn.example.com", "::1")));
Reject(Wrap(json.Replace(id, "AA")));
Reject(Wrap(json.Replace("\"host\":", "\"unknown\":")));
Reject(Wrap(json) + "=");
Reject("miga2:" + new string('a',4096));
Console.WriteLine($"Agent invitation: valid hostname + {cases} rejection cases passed");

await ConfigMigrationTests.RunAsync();
if (args is ["--config-only"]) return;

var certificateBytes = Encoding.UTF8.GetBytes("test certificate");
var fingerprint = B(System.Security.Cryptography.SHA256.HashData(certificateBytes));
if (!MIGA_Agent.Services.DiagnosticAuthorization.MatchesCertificate(certificateBytes, fingerprint) ||
    MIGA_Agent.Services.DiagnosticAuthorization.MatchesCertificate(Encoding.UTF8.GetBytes("another certificate"), fingerprint) ||
    MIGA_Agent.Services.DiagnosticAuthorization.MatchesCertificate(certificateBytes, "invalid!") ||
    MIGA_Agent.Services.DiagnosticAuthorization.MatchesCertificate(certificateBytes, "AA"))
    throw new Exception("diagnostic certificate pin verification");
Console.WriteLine("Diagnostic certificate pin: matching, substitution, malformed and short fingerprint cases passed");

using (var generator = new QRCoder.QRCodeGenerator())
using (var data = generator.CreateQrCode(Wrap(json), QRCoder.QRCodeGenerator.ECCLevel.M))
using (var qr = new QRCoder.PngByteQRCode(data))
{
    var png = qr.GetGraphic(6);
    if (png.Length < 100 || !png.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        throw new Exception("invitation QR PNG generation");
}
Console.WriteLine("Invitation QR: synthetic miga2 payload generates PNG successfully");

await AdminConfigTests.RunAsync();

await AdminMigrationAndQrTests.RunAsync(Wrap(json));
