using MIGA_Agent.Services;
using System.Security.Cryptography;

if (args.FirstOrDefault() == "--live") { await LiveProbe.Run(args); return; }
var root = Directory.CreateTempSubdirectory("miga-ssh-");
try
{
    var port = int.Parse(args[0]);
    string PathFor(string host, int p) => Path.Combine(root.FullName, $"{host}-{p}");
    string Pin(string host, int p, string encoded)
    {
        var key = Convert.FromBase64String(encoded);
        File.WriteAllBytes(PathFor(host, p), key);
        return Convert.ToHexString(SHA256.HashData(key));
    }
    const string jump = "127.0.0.1";
    const string target = "target.invalid";
    string outer = Pin(jump, port, args[1]), inner = Pin(target, 22, args[2]);
    string Password(string name) => Environment.GetEnvironmentVariable(name) ?? throw new ArgumentException(name);
    using var ssh = new SshManager { HostKeyPath = PathFor };
    ssh.ResolveMirror = () => new(jump, port, "root", Password("MIGA33_JUMP"), outer);
    Task Connect() => ssh.ConnectAsync(target, 22, "root", Password("MIGA33_TARGET"), inner);
    await Connect();
    if ((await ssh.ExecuteCheckedAsync("hostname")).Trim() != "miga33-target") throw new Exception("wrong host");
    byte[] data = RandomNumberGenerator.GetBytes(128 * 1024);
    await ssh.UploadFileAsync(new MemoryStream(data), "/tmp/payload");
    using var result = new MemoryStream();
    await ssh.DownloadFileAsync("/tmp/payload", result);
    if (!data.SequenceEqual(result.ToArray())) throw new Exception("SFTP mismatch");
    Console.WriteLine("PASS command and SFTP 128 KiB roundtrip");
    ssh.Disconnect();
    await Connect();
    ssh.Disconnect();
    Console.WriteLine("PASS reconnect");
    // This is a reachable direct endpoint, but sshd PermitOpen only authorizes target.invalid:22.
    try
    {
        await ssh.ConnectAsync(jump, port, "root", Password("MIGA33_JUMP"), outer);
        throw new Exception("direct fallback or unauthorized forwarding");
    }
    catch (SshMirrorException) when (!ssh.IsConnected) { }
    Console.WriteLine("PASS forwarding denied without direct fallback");
    foreach (var path in new[] { PathFor(target, 22), PathFor(jump, port) })
    {
        var pin = File.ReadAllBytes(path);
        File.WriteAllBytes(path, [1, 2, 3]);
        try { await Connect(); throw new Exception("accepted wrong key"); }
        catch (Exception) when (!ssh.IsConnected && File.Exists(path + ".changed")) { }
        File.Delete(path + ".changed");
        File.WriteAllBytes(path, pin);
    }
    Console.WriteLine("PASS reject changed target and mirror keys");
}
finally { root.Delete(true); }

namespace MIGA_Agent.Services
{
    // Only used by the unrelated error formatter linked into this isolated test.
    internal class ServerAdminAccessException : Exception { }
    internal class ServerAdminOutcomeUnknownException : Exception { }
}
