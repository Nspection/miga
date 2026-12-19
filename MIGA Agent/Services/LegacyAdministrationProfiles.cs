using System.IO;
using System.Security;
using System.Text.Json;
using MIGA_Agent.Models;

namespace MIGA_Agent.Services;

internal static class LegacyAdministrationProfiles
{
    internal static string? Key(string? id, string? credential) =>
        id is { Length: > 0 } && credential is { Length: > 0 } ? $"{id}:{credential}" : null;

    internal static string[] Parse(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 1000) return [];
        var keys = new List<string>();
        foreach (var value in data.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } key) return [];
            var parts = key.Split(':');
            if (parts.Length != 2 || parts.Any(part => part.Length is < 1 or > 128 ||
                    part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))) return [];
            keys.Add(key);
        }
        return keys.ToArray();
    }

    private static string SnapshotPath(string configPath) =>
        Path.Combine(UserStateDirectory.ForConfig(configPath, create: false), "legacy-administration-profiles.json");

    private static string[] EligibleProfiles(ClientConfig config) => config.Servers.Where(row => !row.RequiresInvitation)
        .Select(row => Key(row.ProfileId, row.StoredCredentialId)).OfType<string>().Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal).ToArray();

    private static string[]? ReadSnapshot(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 300_000) return [];
            using var document = JsonDocument.Parse(file);
            return Parse(document.RootElement);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static string[] FreezeForSave(string configPath, ClientConfig original, string[]? saved)
    {
        if (saved is { Length: > 0 }) return saved;
        try
        {
            // Capture the pre-edit document in the same transaction that can add a new profile.
            return ReadSnapshot(SnapshotPath(configPath)) ?? saved ?? EligibleProfiles(original);
        }
        catch (Exception error) when (IsUnavailable(error)) { return []; }
    }

    internal static HashSet<string> Load(string configPath, ClientConfigSnapshot snapshot)
    {
        string[] keys = [];
        try
        {
            var saved = snapshot.LegacyAdministrationProfiles;
            if (saved is { Length: > 0 }) keys = saved;
            else
            {
                var path = SnapshotPath(configPath);
                keys = ReadSnapshot(path) ?? (saved == null ? WriteSnapshot(path, EligibleProfiles(snapshot.Config)) : []);
            }
        }
        catch (Exception error) when (IsUnavailable(error)) { }
        return keys.ToHashSet(StringComparer.Ordinal);
    }

    private static string[] WriteSnapshot(string path, string[] keys)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, keys);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
            return keys;
        }
        catch (IOException)
        {
            return ReadSnapshot(path) ?? [];
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (IsUnavailable(error)) { }
        }
    }

    private static bool IsUnavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException or JsonException;
}
