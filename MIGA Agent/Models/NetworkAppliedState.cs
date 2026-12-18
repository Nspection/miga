using System.Text.Json;
using System.IO;
using MIGA_Agent.Models;

namespace MIGA_Agent.Models;

/// <summary>
/// Local, schema-compatible AppliedNetwork cache. It stores the network projection (with
/// human names for lag descriptions) confirmed by a successful Apply/start/reload. It lives
/// in the user-writable sidecar directory, not next to the Program Files config. Write
/// failures are NOT swallowed: reporting an applied state that was not persisted would be
/// a lie. Reads tolerate an absent/corrupt file and fall back to the legacy receipt logic.
/// </summary>
public static class NetworkAppliedState
{
    public static string PathFor(string configPath) => UserStateDirectory.AppliedNetworkPath(configPath);

    public static void Save(string configPath, ClientConfig applied)
    {
        var path = PathFor(configPath);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(applied));
        File.Move(temp, path, overwrite: true);
    }

    public static ClientConfig? Load(string configPath)
    {
        var path = PathFor(configPath);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(path));
        }
        catch (JsonException) { return null; }
    }
}
