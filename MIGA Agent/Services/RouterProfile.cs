using System.IO;
using System.Net;
using System.Text;

namespace MIGA_Agent.Services;

internal static class RouterProfile
{
    // miga_awg.Engine.config emits a canonical, LF-terminated profile.
    internal static void Validate(string text, string protocol, string host, int port, string address)
    {
        static bool IPv4(string value) => IPAddress.TryParse(value, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.ToString() == value &&
            !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any);
        if (text.Length > 8192 || protocol is not ("awg2" or "awg31") || !IPv4(host) ||
            !IPv4(address) || port is < 1024 or > 65535) throw new InvalidDataException();
        var lines = text.Split('\n');
        int index = 0;
        string Next() => index < lines.Length ? lines[index++] : throw new InvalidDataException();
        void Expect(string value)
        {
            if (Next() != value) throw new InvalidDataException();
        }
        void Key(string prefix)
        {
            var line = Next();
            Span<byte> key = stackalloc byte[32];
            if (!line.StartsWith(prefix, StringComparison.Ordinal) ||
                !Convert.TryFromBase64String(line[prefix.Length..], key, out var size) || size != 32 ||
                !key.ContainsAnyExcept((byte)0) || line != prefix + Convert.ToBase64String(key))
                throw new InvalidDataException();
        }
        Expect("[Interface]");
        Key("PrivateKey = ");
        Expect("Address = " + address + "/32");
        Expect("DNS = 1.1.1.1");
        Expect("MTU = 1280");
        foreach (var line in new[] { "Jc = 4", "Jmin = 40", "Jmax = 80", "S1 = 32", "S2 = 24", "S3 = 16", "S4 = 12" })
            Expect(line);
        for (int i = 1; i <= 4; i++) Expect($"H{i} = {i * (protocol == "awg31" ? 1 : 101101)}");
        if (protocol == "awg31") Key("HeaderProtectionKey = ");
        Expect("");
        Expect("[Peer]");
        Key("PublicKey = ");
        Expect("AllowedIPs = 0.0.0.0/0");
        Expect($"Endpoint = {host}:{port}");
        Expect("PersistentKeepalive = 25");
        Expect("");
        if (index != lines.Length) throw new InvalidDataException();
    }

    internal static void Save(string path, string profile)
    {
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(Encoding.UTF8.GetBytes(profile));
                stream.Flush(true);
            }
            if (File.Exists(destination)) File.Replace(temporary, destination, null);
            else File.Move(temporary, destination);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }
}
