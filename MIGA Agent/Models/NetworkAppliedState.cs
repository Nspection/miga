using System.Text.Json;
using System.IO;
using MIGA_Agent.Models;

namespace MIGA_Agent.Models;

/// <summary>
/// Local, schema-compatible AppliedNetwork cache. It stores only the normalized network
/// projection confirmed by a successful Apply/start, next to the existing config. It is
/// not a draft and is ignored (legacy fallback) when the file is absent or unreadable.
/// </summary>
public static class NetworkAppliedState
{
    public static string PathFor(string configPath) => configPath + ".applied-network.json";

    public static void Save(string configPath, ClientConfig applied)
    {
        try
        {
            var view = NetworkEditorPlan.NetworkView(applied);
            File.WriteAllText(PathFor(configPath), JsonSerializer.Serialize(view));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static ClientConfig? Load(string configPath)
    {
        try
        {
            if (!File.Exists(PathFor(configPath))) return null;
            return JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(PathFor(configPath)));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }
}
