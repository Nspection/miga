using System.IO;
using System.Text.Json;
using MIGA_Agent.Models;

namespace MIGA_Agent.Services;

internal static class LegacyAdministrationProfiles
{
    internal static string? Key(string? id, string? credential) =>
        id is { Length: > 0 } && credential is { Length: > 0 } ? $"{id}:{credential}" : null;

    internal static HashSet<string> Load(string configPath, IEnumerable<ServerEntry> profiles)
    {
        var path = Path.Combine(UserStateDirectory.ForConfig(configPath), "legacy-administration-profiles.json");
        if (File.Exists(path))
            return (JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(path)) ?? []).ToHashSet(StringComparer.Ordinal);
        var existing = profiles.Where(row => !row.RequiresInvitation)
            .Select(row => Key(row.ProfileId, row.StoredCredentialId)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(existing.Order(StringComparer.Ordinal)));
            File.Move(temporary, path);
        }
        catch (IOException) when (File.Exists(path))
        {
            return (JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(path)) ?? []).ToHashSet(StringComparer.Ordinal);
        }
        finally { File.Delete(temporary); }
        return existing;
    }
}
