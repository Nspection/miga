using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Miga.UpdateManifest;

namespace MIGA_Agent.Updater
{
    public enum UpdateCheckStatus
    {
        UpdateAvailable,
        UpToDate,
        Failed
    }

    public sealed record UpdateCheckResult(
        UpdateCheckStatus Status,
        InstalledProduct Installed,
        UpdateCandidate? Candidate,
        UpdateFailure? Failure);

    public sealed record BackupResult(string Directory, IReadOnlyList<string> Files);

    /// <summary>
    /// Coordinates verification, download, backup and the installer handshake.
    /// </summary>
    public sealed class UpdateCoordinator : IDisposable
    {
        private readonly ManifestFetcher fetcher;
        private readonly PackageDownloader downloader;

        public UpdateCoordinator(UpdateOptions options, IUpdateStateStore? store = null, HttpMessageHandler? handler = null)
        {
            Options = options;
            try
            {
                Store = store ?? new FileUpdateStateStore(options);
            }
            catch (UpdateFailure failure)
            {
                // F-08: an unavailable %ProgramData% must not prevent MIGA from starting.
                StateFailure = failure;
                Store = new DisabledUpdateStateStore();
            }
            Verifier = new UpdateVerifier(options, Store);
            Preflight = new UpdatePreflight(options);
            Installer = new UpdateInstaller(options, Preflight);
            fetcher = new ManifestFetcher(options, UpdateHttp.CreateClient(options, handler));
            downloader = new PackageDownloader(options, UpdateHttp.CreateClient(options, handler));
            UpdateLog.Configure(options.LogPath);
            UpdateLog.Info($"updater started channel={options.Channel} install_dir={options.InstallDirectory}");
        }

        public UpdateOptions Options { get; }

        public UpdateFailure? StateFailure { get; }

        public IUpdateStateStore Store { get; }

        public UpdateVerifier Verifier { get; }

        public UpdatePreflight Preflight { get; }

        public UpdateInstaller Installer { get; }

        public InstalledProduct Installed => InstalledRelease.Read(Options);

        public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
        {
            var installed = Installed;
            if (StateFailure is { } stateFailure)
                return new UpdateCheckResult(UpdateCheckStatus.Failed, installed, null, stateFailure);
            try
            {
                var manifest = await fetcher.FetchAsync(cancellationToken).ConfigureAwait(false);
                var candidate = Verifier.Verify(manifest, installed);
                UpdateLog.Info($"manifest verified sequence={candidate.Payload.Sequence} key={candidate.SigningKeyId} " +
                               $"target={candidate.Windows.ProductVersion} kind={candidate.Artifact.Kind} " +
                               $"installed_revoked={candidate.InstalledReleaseRevoked}");
                return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, installed, candidate, null);
            }
            catch (UpdateFailure failure) when (failure.WireCode is "UPD_DOWNGRADE" or "UPD_PLATFORM")
            {
                // F-05: "manifest is not newer" and "no package for this platform" are
                // normal no-update outcomes, not errors. The UI must show UpToDate.
                UpdateLog.Info($"no update {failure.WireCode}: {failure.Message}");
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, installed, null, null);
            }
            catch (UpdateFailure failure)
            {
                UpdateLog.Warn($"check failed {failure.WireCode}: {failure.Message}");
                return new UpdateCheckResult(UpdateCheckStatus.Failed, installed, null, failure);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                UpdateLog.Error("check failed", error);
                return new UpdateCheckResult(UpdateCheckStatus.Failed, installed, null,
                    new UpdateFailure("UPD_INTERNAL", UpdateTexts.Authenticity, error.Message, error));
            }
        }

        public Task<DownloadedPackage> DownloadAsync(UpdateCandidate candidate, IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken) =>
            downloader.DownloadAsync(candidate, progress, cancellationToken);

        /// <summary>Final integrity and package identity check immediately before installation.</summary>
        public void VerifyDownloadedPackage(UpdateCandidate candidate, DownloadedPackage package)
        {
            Verifier.VerifyDownloadedArtifact(candidate, package.Path);
            if (package.Kind == "msi")
            {
                var identity = MsiIdentity.Read(package.Path);
                MsiIdentity.Validate(identity, candidate, Installed, Options);
                UpdateLog.Info($"MSI identity ok ProductVersion={identity.ProductVersion} " +
                               $"ProductCode={identity.ProductCode} UpgradeCode={identity.UpgradeCode}");
            }
            // F-04: accept the sequence only after the artifact and its identity are verified.
            // A failed download/hash must remain retryable with the same manifest.
            Verifier.Record(candidate);
        }

        public BackupResult BackupConfiguration(string? fromVersion, string? toVersion)
        {
            var name = $"{Safe(fromVersion ?? "unknown")}-{Safe(toVersion ?? "unknown")}-{DateTime.UtcNow:yyyyMMddTHHmmssZ}";
            var directory = Path.Combine(Options.BackupRoot, name);
            Directory.CreateDirectory(directory);
            HardenDirectory(directory);
            var copied = new List<string>();
            foreach (var file in new[] { "config.json", "config.applied.sha256" })
            {
                var source = Path.Combine(Options.InstallDirectory, file);
                if (!File.Exists(source)) continue;
                var target = Path.Combine(directory, file);
                File.Copy(source, target, overwrite: true);
                copied.Add(target);
                UpdateLog.Info($"backup {source} -> {target}");
            }
            File.WriteAllText(Path.Combine(directory, ".miga-backup"), "1");
            PruneBackups();
            return new BackupResult(directory, copied);
        }

        private void PruneBackups()
        {
            try
            {
                if (!Directory.Exists(Options.BackupRoot)) return;
                foreach (var directory in Directory.GetDirectories(Options.BackupRoot))
                {
                    var info = new DirectoryInfo(directory);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        DateTime.UtcNow - info.LastWriteTimeUtc <= TimeSpan.FromDays(7)) continue;
                    var entries = info.GetFileSystemInfos();
                    var marker = Path.Combine(directory, ".miga-backup");
                    if (Array.Exists(entries, entry =>
                            (entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                            entry.Name is not (".miga-backup" or "config.json" or "config.applied.sha256")) ||
                        !File.Exists(marker) || File.ReadAllText(marker) != "1") continue;
                    foreach (var entry in entries) entry.Delete();
                    info.Delete();
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("backup prune failed: " + error.Message);
            }
        }

        internal static void HardenDirectory(string path)
        {
            try
            {
                var info = new DirectoryInfo(path);
                var security = info.GetAccessControl();
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
                security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
            {
                UpdateLog.Warn("backup ACL hardening failed: " + error.Message);
            }
        }

        private static string Safe(string value)
        {
            foreach (var character in Path.GetInvalidFileNameChars()) value = value.Replace(character, '_');
            return value;
        }

        public void Dispose()
        {
            fetcher.Dispose();
            downloader.Dispose();
        }
    }

    internal sealed class DisabledUpdateStateStore : IUpdateStateStore
    {
        public UpdateSequenceState? Read(string channel) => null;

        public void Record(string channel, UpdateSequenceState state) =>
            throw new UpdateFailure("UPD_STATE", UpdateTexts.StateDivergence,
                "update state is unavailable");

        public void RecordRevocation(string channel, long revocationSequence,
            IReadOnlyList<string> revokedKeys, IReadOnlyList<string> revokedReleases) =>
            throw new UpdateFailure("UPD_STATE", UpdateTexts.StateDivergence,
                "update state is unavailable");
    }
}
