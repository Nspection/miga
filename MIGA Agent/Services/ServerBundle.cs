using System.IO;
using System.Security.Cryptography;

namespace MIGA_Agent.Services;

internal static class ServerBundle
{
    internal static IReadOnlyList<string> InstallFiles { get; } = ["install.sh", "install-v2.sh", "prepare-dependencies.sh"];
    internal static IReadOnlyList<string> UpdateFiles { get; } = [.. InstallFiles, "update-v2.py", "ServerVersion.inc"];

    private const string Archive = "miga-server-linux-x86_64.tar.gz";
    private static string ArchivePath => Path.Combine(AppContext.BaseDirectory, Archive);
    internal static bool HasArchive => File.Exists(ArchivePath);

    internal static Version? SiteRevision()
    {
        try
        {
            using var file = File.OpenRead(ArchivePath);
            using var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress);
            using var tar = new System.Formats.Tar.TarReader(gzip);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.Name is not ("miga-mirror.py" or "./miga-mirror.py") || entry.DataStream == null) continue;
                using var reader = new StreamReader(entry.DataStream);
                while (reader.ReadLine() is { } line)
                    if (line.StartsWith("MODULE_REVISION = ", StringComparison.Ordinal))
                        return Version.TryParse(line[18..].Trim('"'), out var version) ? version : null;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException) { }
        return null;
    }

    // Only directories created by this process are ever passed to the cleanup command.
    internal static string NewStaging() => "/usr/local/.miga-package-" + Guid.NewGuid().ToString("N");

    internal static string CleanupPackage(string staging)
    {
        const string prefix = "/usr/local/.miga-package-";
        if (!staging.StartsWith(prefix, StringComparison.Ordinal) || staging.Length != prefix.Length + 32 ||
            !staging[prefix.Length..].All(char.IsAsciiHexDigitLower)) throw new ArgumentException(nameof(staging));
        return $"rm -rf -- {staging}";
    }

    internal static async Task UploadPackageAsync(ISshManager ssh, string staging)
    {
        if (!HasArchive) throw new InvalidOperationException("В установке MIGA нет комплекта Linux. Установите полный MSI.");
        using var archive = File.OpenRead(ArchivePath);
        using var binary = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "miga_server"));
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(archive));
        var binaryHash = Convert.ToHexString(await SHA256.HashDataAsync(binary));
        archive.Position = 0;
        await ssh.UploadFileAsync(archive, staging + "/" + Archive);
        await ssh.ExecuteCheckedAsync($"cd {staging} && echo '{hash}  {Archive}' | sha256sum -c - && " +
            $"tar -xzf {Archive} && sha256sum -c SHA256SUMS && echo '{binaryHash}  miga_server' | sha256sum -c - && " +
            "chmod 755 miga_server || { echo server_binary_checksum_failed >&2; exit 1; }; " +
            "version=$(timeout 15 ./miga_server --version 2>/dev/null) || { echo server_binary_execution_failed >&2; exit 1; }; " +
            "[ \"\\\"$version\\\"\" = \"$(cat ServerVersion.inc)\" ] || { echo unexpected_candidate_version >&2; exit 1; }",
            TimeSpan.FromMinutes(3));
    }

    internal static async Task InstallAdminAsync(ISshManager ssh, int port)
    {
        if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var staging = NewStaging();
        await ssh.ExecuteCheckedAsync($"mkdir -m 700 {staging}");
        try
        {
            await UploadPackageAsync(ssh, staging);
            var result = await ssh.ExecuteCheckedAsync($"cd {staging} && bash install-admin.sh {port}", TimeSpan.FromMinutes(3));
            if (!result.TrimEnd().Split('\n').Last().Contains($" port={port} tls_sha256=", StringComparison.Ordinal))
                throw new InvalidDataException("Установка административной службы не подтверждена. Проверьте состояние сервера.");
        }
        finally { await ssh.ExecuteCheckedAsync(CleanupPackage(staging)); }
    }

    internal static string Cleanup(string staging, IReadOnlyList<string> files) =>
        $"rm -f {staging}/miga_server {string.Join(" ", files.Select(name => staging + "/" + name))} && rmdir {staging}";
}
