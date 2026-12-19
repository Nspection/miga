using System.IO;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

internal static class MirrorProfileTests
{
    internal static void Run()
    {
        var source = new ServerEntry { ProfileId = "first", ServerIp = "192.0.2.12" };
        var target = new ServerEntry { ProfileId = "last", ServerIp = "203.0.113.10",
            RedirectProcesses = ["example.exe"] };
        var config = new ClientConfig { Servers = [source, target] };
        string Encode() => JsonSerializer.Serialize(config);
        static void Reject(string data)
        {
            try { ClientConfigCodec.Decode(data, out _); }
            catch (InvalidDataException) { return; }
            throw new Exception("Accepted invalid mirror");
        }
        string direct = Encode();
        if (direct.Contains("mirror")) throw new Exception("Direct config changed");
        target.MirrorProfileId = "first";
        var vpn = ClientConfigCodec.Decode(Encode(), out _).Servers.Last();
        if (vpn.AdminMirrorProfileId != null || vpn.MirrorProfileId != "first")
            throw new Exception("VPN mirror changed administration");
        target.MirrorProfileId = null;
        target.AdminMirrorProfileId = "first";
        var admin = ClientConfigCodec.Decode(Encode(), out _).Servers.Last();
        if (admin.AdminMirrorProfileId != "first" || admin.MirrorProfileId != null)
            throw new Exception("Administration mirror changed VPN");
        target.AdminMirrorProfileId = null;
        target.MirrorProfileId = "first";
        string via = Encode();
        Reject(via.Replace("\"transport\":\"mirror\",", ""));
        Reject(via.Replace("\"mirror_profile_id\":\"first\",", ""));
        source.ConnectionName = "Renamed";
        config.Servers.Reverse();
        var copy = ClientConfigCodec.Decode(Encode(), out _);
        if (copy.Servers[0].MirrorProfileId != "first" ||
            !copy.Servers[0].RedirectProcesses.SequenceEqual(["example.exe"]))
            throw new Exception("Mirror or rules lost");
        source.MirrorProfileId = "last";
        Reject(Encode());
        source.MirrorProfileId = "other";
        Reject(Encode());
        source.MirrorProfileId = null;
        target.MirrorProfileId = "last";
        Reject(Encode());
        target.MirrorProfileId = "first";
        config.Servers.Remove(source);
        if (ClientConfigCodec.Decode(Encode(), out _).Servers.Single().MirrorProfileId != "first")
            throw new Exception("Missing mirror silently reverted to direct");
        target.MirrorProfileId = null;
        config.Servers.Insert(0, source);
        source.ConnectionName = "";
        if (Encode() != direct) throw new Exception("Direct config not restored");
    }
}
