using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MIGA_Agent.Models;

/// <summary>
/// Local cache of the confirmed network projection, including names used in lag descriptions.
/// The service confirmation remains valid even when the user sidecar cannot be written.
/// </summary>
public static class NetworkAppliedState
{
    private static readonly ConcurrentDictionary<string, ClientConfig> Unwritten = new(StringComparer.OrdinalIgnoreCase);

    public static string PathFor(string configPath) => UserStateDirectory.AppliedNetworkPath(configPath);

    public static void Save(string configPath, ClientConfig applied)
    {
        try
        {
            var path = PathFor(configPath);
            var recoveryPath = path + ".recovery";
            var json = JsonSerializer.SerializeToNode(applied)!.AsObject();
            json["working_routes"] = JsonSerializer.SerializeToNode(applied.WorkingRoutes);
            json["working_domain_blocks"] = JsonSerializer.SerializeToNode(applied.WorkingDomainBlocks);
            var data = json.ToJsonString();
            if (!File.Exists(recoveryPath))
            {
                try
                {
                    Write(path, data);
                    Unwritten.TryRemove(configPath, out _);
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning("Could not replace the applied network cache: {0}", error.Message);
                }
            }

            // A reader can deny replacement of the primary file while the directory
            // remains writable. The recovery copy takes precedence over that old file.
            Write(recoveryPath, data);
            Unwritten.TryRemove(configPath, out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Unwritten[configPath] = applied;
            Trace.TraceWarning("Could not persist the confirmed network projection: {0}", error.Message);
        }
    }

    public static ClientConfig? Load(string configPath)
    {
        if (Unwritten.TryGetValue(configPath, out var applied)) return applied;
        try
        {
            var path = PathFor(configPath);
            var recoveryPath = path + ".recovery";
            if (JsonNode.Parse(File.ReadAllText(File.Exists(recoveryPath) ? recoveryPath : path)) is not JsonObject json)
                return null;
            var config = json.Deserialize<ClientConfig>();
            if (config != null)
            {
                config.WorkingRoutes = json["working_routes"]?.Deserialize<WorkingRoute[]>();
                config.WorkingDomainBlocks = json["working_domain_blocks"]?.Deserialize<List<string>>();
            }
            return config;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void Write(string path, string data)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, data);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not remove an applied network cache temporary file: {0}", error.Message);
            }
        }
    }
}
