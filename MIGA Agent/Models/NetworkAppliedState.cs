using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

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
            var data = JsonSerializer.Serialize(applied);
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
            return JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(File.Exists(recoveryPath) ? recoveryPath : path));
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
