using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MIGA_Agent.Updater;

/// <summary>
/// One writer per physical cache. A FileStream lease survives await and is released by
/// the OS on process death. Never follow paths supplied by state.json or a receipt.
/// </summary>
internal static class PackageMaintenance
{
    private const string Receipt = ".miga-verified-";

    internal static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing a link in the update cache.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static async Task<FileStream> AcquireAsync(UpdateOptions options, CancellationToken token)
    {
        var root = options.UpdatesRoot;
        var path = Path.Combine(root, ".miga-package.lock");
        try
        {
            FileUpdateStateStore.TrustedDirectory.EnsurePathShape(root);
            Directory.CreateDirectory(root);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                RejectLink(path);
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
                {
                    await Task.Delay(150, token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new UpdateFailure("UPD_FILE", UpdateTexts.FileWriteFailed, error.Message, error);
        }
    }

    internal static void RemovePartial(string path)
    {
        RejectLink(path);
        if (!File.Exists(path)) return;
        // Old releases used the canonical package path + ".partial". Check the
        // compound-file signature (MSI and MSP), including interrupted headers.
        ReadOnlySpan<byte> signature = [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1];
        Span<byte> header = stackalloc byte[8];
        using (var input = File.OpenRead(path))
        {
            int count = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (!header[..count].SequenceEqual(signature[..count])) return;
        }
        File.Delete(path);
    }

    private static bool IsActive(UpdateOptions options, UpdateMarker marker)
    {
        if (marker.RebootRequired || marker.InstallerExitCode is 3010 or 1641)
            return !UpdateRecovery.BootChanged(options, marker);
        if (marker.RecoveryComplete || marker.Outcome != null) return false;
        // A stale marker from a previous boot cannot identify a live installer.
        var boot = options.CurrentBootTimeOverride ?? DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64);
        return marker.StartedAt >= boot.AddSeconds(-5);
    }

    private static void CheckReplacement(UpdateOptions options, string target, UpdateCandidate candidate)
    {
        if (!File.Exists(target)) return;
        var digest = InstalledRelease.HashFile(target) ?? throw new IOException("Busy cached package.");
        var marker = UpdateMarkerStore.Read(options);
        bool referenced = marker?.To == candidate.Windows.ProductVersion && marker.PackageSha256 == digest;
        if (referenced && IsActive(options, marker!)) throw new UpdateFailure("UPD_INSTALL_BUSY", UpdateTexts.Busy);
        var receipt = target + Receipt + digest;
        RejectLink(receipt);
        if (!referenced && !(File.Exists(receipt) && new FileInfo(receipt).Length == 0) &&
            !(candidate.Artifact.Kind == "msi" && IsLegacyMsi(target, candidate.Windows.ProductVersion)))
            throw new IOException("Cannot confirm ownership of the existing file.");
    }

    // A zero-length receipt identifies content, never authorizes installation.
    // Write it BEFORE the rename: after a crash only a matching file counts.
    internal static Task PublishAsync(UpdateOptions options, string target, UpdateCandidate candidate,
        bool replace, CancellationToken token) => Task.Run(() =>
    {
        var receipt = target + Receipt + candidate.Artifact.Sha256;
        RejectLink(receipt);
        if (replace)
        {
            RejectLink(target);
            CheckReplacement(options, target, candidate);
            RejectLink(target + ".partial");
            if (!UpdatePackageCache.IsUsable(target + ".partial", candidate))
                throw new UpdateFailure("UPD_HASH", UpdateTexts.Corrupt, "staged file changed");
        }
        token.ThrowIfCancellationRequested();
        if (!File.Exists(receipt))
        {
            using var stamp = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        if (replace)
        {
            token.ThrowIfCancellationRequested();
            File.Move(target + ".partial", target, overwrite: true);
        }
        if (!File.Exists(target)) throw new UpdateFailure("UPD_HASH", UpdateTexts.DefenderRemoved);
        if (!Sweep(options, target)) _ = RetryAsync(options);
    }, token);

    internal static async Task RecoverAsync(UpdateOptions options, CancellationToken token)
    {
        if (!Directory.Exists(options.UpdatesRoot)) return;
        try
        {
            using var lease = await AcquireAsync(options, token).ConfigureAwait(false);
            if (!await Task.Run(() => Sweep(options, null), token).ConfigureAwait(false))
                _ = RetryAsync(options);
        }
        catch (Exception error) when (error is UpdateFailure or IOException or UnauthorizedAccessException)
        {
            UpdateLog.Warn("package recovery deferred: " + error.Message);
        }
    }

    private static async Task RetryAsync(UpdateOptions options)
    {
        // Recompute the survivor under a fresh lease on every retry. A subsequent
        // successful download may already have superseded the previous winner.
        for (int delay = 1; delay <= 32; delay *= 2)
        {
            await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
            try
            {
                using var lease = await AcquireAsync(options, CancellationToken.None).ConfigureAwait(false);
                if (Sweep(options, null)) return;
            }
            catch (UpdateFailure error) { UpdateLog.Warn(error.Message); }
        }
    }

    private static bool Sweep(UpdateOptions options, string? keep)
    {
        var complete = true;
        void Attempt(Action action)
        {
            try { action(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or UpdateFailure)
            {
                complete = false;
                UpdateLog.Warn("package cleanup deferred: " + error.Message);
            }
        }

        var packages = new List<(FileInfo File, string Hash, bool Active)>();
        Attempt(() =>
        {
            var root = new DirectoryInfo(options.UpdatesRoot);
            FileUpdateStateStore.TrustedDirectory.EnsurePathShape(root.FullName);
            var marker = UpdateMarkerStore.Read(options);
            if (marker == null && File.Exists(UpdateMarkerStore.PathFor(options)))
                throw new IOException("Cannot identify active installer.");
            foreach (var directory in root.EnumerateDirectories())
            {
                var version = directory.Name;
                if (!Version.TryParse(version, out var parsed) || parsed.Build < 0 || parsed.ToString() != version ||
                    (directory.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var kind in new[] { "msi", "msp" })
                {
                    // Legacy downloader reserved exactly this directory, repeated version,
                    // architecture, extension and suffix. Leave all other entries alone.
                    var path = Path.Combine(directory.FullName, $"MIGA-{version}-x64.{kind}");
                    Attempt(() => RemovePartial(path + ".partial"));
                    Attempt(() =>
                    {
                        RejectLink(path);
                        var info = new FileInfo(path);
                        string? digest = null;
                        string Digest() => digest ??= InstalledRelease.HashFile(path) ??
                            throw new IOException("Busy cache entry.");
                        var owned = false;
                        foreach (var stamp in directory.EnumerateFiles(info.Name + Receipt + "*"))
                        {
                            if ((stamp.Attributes & FileAttributes.ReparsePoint) != 0 || stamp.Length != 0) continue;
                            var expected = stamp.Name[(info.Name.Length + Receipt.Length)..];
                            if (!UpdateVerifier.LooksLikeSha256(expected)) continue;
                            if (info.Exists && expected == Digest()) owned = true;
                            else stamp.Delete();
                        }
                        if (!info.Exists || path == keep) return;
                        if (!owned && marker?.To == version && marker.PackageSha256 != null)
                            owned = marker.PackageSha256 == Digest();
                        if (!owned && kind == "msi") owned = IsLegacyMsi(path, version);
                        if (!owned) return;
                        var active = marker?.To == version && marker.PackageSha256 == Digest() && IsActive(options, marker);
                        packages.Add((info, Digest(), active));
                    });
                }
            }

            // Do not elect a new winner if a busy entry could not be inspected.
            if (keep == null && !complete) return;
            foreach (var (package, hash, active) in packages.OrderByDescending(p => p.File.LastWriteTimeUtc)
                         .ThenByDescending(p => p.File.Name).Skip(keep == null ? 1 : 0))
            {
                if (active) { complete = false; continue; }
                Attempt(() =>
                {
                    FileUpdateStateStore.TrustedDirectory.EnsurePathShape(package.DirectoryName!);
                    RejectLink(package.FullName);
                    if (InstalledRelease.HashFile(package.FullName) != hash)
                        throw new IOException("Cached package changed during cleanup.");
                    package.Delete();
                    PackageOrigin.Clear(package.FullName);
                    var stamp = package.FullName + Receipt + hash;
                    RejectLink(stamp);
                    if (File.Exists(stamp) && new FileInfo(stamp).Length == 0) File.Delete(stamp);
                });
            }
        });
        return complete;
    }

    // Called only in the elevated process under the machine lease. Legacy GUID
    // names alone are insufficient evidence; check MSI metadata or the marker hash.
    internal static void CleanMachineStaging(UpdateOptions options)
    {
        if (options.UserCache) throw new InvalidOperationException();
        FileUpdateStateStore.TrustedDirectory.EnsurePathShape(options.UpdatesRoot);
        var marker = UpdateMarkerStore.Read(options);
        if (marker == null && File.Exists(UpdateMarkerStore.PathFor(options)))
            throw new UpdateFailure("UPD_FILE", UpdateTexts.FileWriteFailed);
        if (marker?.RecoveryPath != null && IsActive(options, marker))
            throw new UpdateFailure("UPD_INSTALL_BUSY", UpdateTexts.Busy);
        foreach (var file in new DirectoryInfo(options.UpdatesRoot).EnumerateFiles())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var partial = file.Extension == ".partial";
            var name = partial ? Path.GetFileNameWithoutExtension(file.Name) : file.Name;
            if (Path.GetExtension(name) is not (".msi" or ".msp")) continue;
            var stem = Path.GetFileNameWithoutExtension(name);
            var managed = stem.StartsWith("miga-install-", StringComparison.Ordinal) &&
                          UpdateVerifier.LooksLikeSha256(stem["miga-install-".Length..]);
            if (!managed && !Guid.TryParseExact(stem, "N", out _)) continue;
            try
            {
                if (partial)
                {
                    if (managed) RemovePartial(file.FullName);
                    continue;
                }
                var referenced = string.Equals(marker?.Package, file.FullName, StringComparison.OrdinalIgnoreCase);
                if (referenced && IsActive(options, marker!)) continue;
                var expected = managed ? stem["miga-install-".Length..] : referenced ? marker!.PackageSha256 : null;
                if ((expected != null && expected == InstalledRelease.HashFile(file.FullName)) ||
                    (file.Extension == ".msi" && IsLegacyMsi(file.FullName, null))) file.Delete();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("machine package cleanup deferred: " + error.Message);
            }
        }
    }

    private static bool IsLegacyMsi(string path, string? version)
    {
        try
        {
            var identity = MsiIdentity.Read(path);
            return (version == null || identity.ProductVersion == version) &&
                   identity.ProductName == UpdateOptions.MigaProductName &&
                   Guid.TryParse(identity.UpgradeCode, out var code) && code == Guid.Parse(UpdateOptions.MigaUpgradeCode);
        }
        catch (UpdateFailure) { return false; }
    }
}
