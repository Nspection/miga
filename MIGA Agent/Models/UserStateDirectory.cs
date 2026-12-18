using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MIGA_Agent.Models;

/// <summary>
/// User-writable directory for Windows sidecars (AppliedNetwork cache and access journal).
/// The installed Agent runs asInvoker while its config lives in Program Files (written by
/// the LocalSystem service), so sidecars next to config fail for a regular user. Files are
/// keyed by the full config path so test stores and different installations stay isolated.
/// Tests may redirect <see cref="BaseOverride"/> to a temporary base path.
/// </summary>
public static class UserStateDirectory
{
    private static string? _baseOverride;

    /// <summary>Tests can point the sidecar base to a writable temporary directory.</summary>
    public static string? BaseOverride
    {
        get => _baseOverride;
        set => _baseOverride = value;
    }

    public static string BaseDirectory => _baseOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MIGA Agent", "state");

    public static string ForConfig(string configPath) => ForConfig(configPath, create: true);

    internal static string ForConfig(string configPath, bool create)
    {
        var full = Path.GetFullPath(configPath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full))).ToLowerInvariant()[..24];
        var directory = Path.Combine(BaseDirectory, "config-" + hash);
        if (create) Directory.CreateDirectory(directory);
        return directory;
    }

    public static string AppliedNetworkPath(string configPath) =>
        Path.Combine(ForConfig(configPath), "applied-network.json");

    public static string AccessJournalPath(string configPath) =>
        Path.Combine(ForConfig(configPath), "access-journal.json");
}
