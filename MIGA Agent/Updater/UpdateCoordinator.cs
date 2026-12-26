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
        Failed,
        /// <summary>MIGA-1: another check (manual or automatic) is already running.</summary>
        Busy
    }

    public sealed record UpdateCheckResult(
        UpdateCheckStatus Status,
        InstalledProduct Installed,
        UpdateCandidate? Candidate,
        UpdateFailure? Failure);

    public sealed record BackupResult(string Directory, IReadOnlyList<string> Files);

    /// <summary>
    /// Single-flight gate for update checks: the 24 h scheduler and the manual «Проверить
    /// сейчас» share it, so the two paths can never download/verify the same manifest twice
    /// (review P2). A manual check resets the automatic interval through the same attempt.
    /// </summary>
    public sealed class UpdateCheckGate
    {
        private int busy;

        public bool IsBusy => Volatile.Read(ref busy) == 1;

        public bool TryBegin() => Interlocked.CompareExchange(ref busy, 1, 0) == 0;

        public void End() => Interlocked.Exchange(ref busy, 0);
    }

    /// <summary>Settings-entry status: text plus the "update available" dot state (DESIGNER §5.1).</summary>
    public sealed record UpdateTextsEntry(string Text, bool UpdateAvailable);

    /// <summary>
    /// Coordinates verification, download, backup and the installer handshake.
    /// </summary>
    public sealed class UpdateCoordinator : IDisposable
    {
        private readonly ManifestFetcher fetcher;
        private readonly PackageDownloader downloader;
        private readonly IUpdateSourceStore sourceStore;
        private readonly UpdateLastCheckStore lastCheck;
        private readonly object offerLock = new();
        private UpdateOffer? currentOffer;
        private long sourceGeneration;
        private int installOperationBusy;

        public UpdateCoordinator(UpdateOptions options, IUpdateStateStore? store = null, HttpMessageHandler? handler = null,
            IUpdateSourceStore? sourceStore = null, UpdateLastCheckStore? lastCheck = null)
        {
            Options = options;
            this.sourceStore = sourceStore ?? (options.UserCache ? new UserUpdateSourceStore() : new RegistryUpdateSourceStore());
            this.lastCheck = lastCheck ?? UpdateLastCheckStore.Create(options);
            CurrentSource = UpdateSourceResolver.Resolve(this.sourceStore, options);
            AdoptSeed();
            try
            {
                Store = store ?? new FileUpdateStateStore(options, hardenAcl: !options.UserCache, useRegistry: !options.UserCache);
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
            UpdateLog.Info($"updater started channel={options.Channel} install_dir={options.InstallDirectory} " +
                           $"source={CurrentSource.Origin} priority={CurrentSource.Priority}");
        }

        public UpdateOptions Options { get; }

        public UpdateFailure? StateFailure { get; }

        public IUpdateStateStore Store { get; }

        public UpdateVerifier Verifier { get; }

        public UpdatePreflight Preflight { get; }

        public UpdateInstaller Installer { get; }

        public InstalledProduct Installed => InstalledRelease.Read(Options);

        /// <summary>Shared single-flight gate (manual window + automatic scheduler).</summary>
        public UpdateCheckGate CheckGate { get; } = new();

        /// <summary>Raised after every completed check (including Busy-free results).</summary>
        public event Action<UpdateCheckResult>? CheckFinished;

        /// <summary>Raised when the verified in-memory proposal appears, changes or is withdrawn.</summary>
        public event Action? OfferChanged;

        /// <summary>Effective source after the D3 priority (saved choice &gt; seed &gt; official).</summary>
        public UpdateSource CurrentSource { get; private set; }
        internal string EffectiveOrigin => UpdateSourceResolver.Resolve(sourceStore, Options).Origin;

        public UpdateLastCheck? LastCheck => lastCheck.Read();

        /// <summary>
        /// The verified proposal available in this process. It is re-checked against the
        /// current source, channel and installed version on every read; no on-disk status
        /// can recreate it after a restart.
        /// </summary>
        public UpdateOffer? CurrentOffer
        {
            get
            {
                UpdateOffer? offer;
                lock (offerLock) offer = currentOffer;
                return offer != null && offer.MatchesContext(CurrentSource, Installed, Options.Channel) ? offer : null;
            }
        }

        /// <summary>
        /// One update operation from the user's consent through download, verification,
        /// installer hand-off, failure or safe cancellation. The first caller wins before
        /// its first await; every later entry from the card or settings is refused.
        /// </summary>
        public bool IsInstallOperationInProgress => Volatile.Read(ref installOperationBusy) == 1;

        public bool TryBeginInstallOperation() => Interlocked.CompareExchange(ref installOperationBusy, 1, 0) == 0;

        private FileStream? packageLease;

        public void EndInstallOperation()
        {
            Interlocked.Exchange(ref packageLease, null)?.Dispose();
            Interlocked.Exchange(ref installOperationBusy, 0);
        }

        private long SourceGeneration
        {
            get { lock (offerLock) return sourceGeneration; }
        }

        private void SetOffer(UpdateOffer offer)
        {
            var changed = false;
            lock (offerLock)
            {
                changed = currentOffer?.Context.Key != offer.Context.Key;
                currentOffer = offer;
            }
            if (changed) PublishOfferChanged();
        }

        public void ClearCurrentOffer()
        {
            var had = false;
            lock (offerLock)
            {
                had = currentOffer != null;
                currentOffer = null;
            }
            if (had) PublishOfferChanged();
        }

        /// <summary>
        /// B-WIN-FAIL-ACCOUNTING: a failing subscriber is not a check outcome. Every
        /// subscriber is called once; an exception from one is logged and neither prevents
        /// the other subscribers from seeing the same result nor turns it into another one.
        /// </summary>
        private void PublishCheckFinished(UpdateCheckResult result)
        {
            var handlers = CheckFinished;
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((Action<UpdateCheckResult>)handler)(result); }
                catch (Exception error)
                {
                    UpdateLog.Warn("check-finished subscriber failed: " + Describe(error));
                }
            }
        }

        /// <summary>
        /// The in-memory offer change notification is isolated the same way: a failure while
        /// offering or withdrawing the proposal must not change the verified outcome of the
        /// check that produced it.
        /// </summary>
        private void PublishOfferChanged()
        {
            var handlers = OfferChanged;
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((Action)handler)(); }
                catch (Exception error)
                {
                    UpdateLog.Warn("offer-changed subscriber failed: " + Describe(error));
                }
            }
        }

        private static string Describe(Exception error)
        {
            try { return error.GetType().Name + ": " + error.Message; }
            catch { return error.GetType().Name; }
        }

        /// <summary>
        /// D8: last-check is display-only and must never break a completed check. The store
        /// already handles its own I/O errors; this also contains an unexpected failure in
        /// its injected clock or path, which used to abort the whole check before the
        /// outcome could be published.
        /// </summary>
        private void RecordLastCheck(UpdateCheckResult result, UpdateSource source)
        {
            try { lastCheck.RecordResult(result, source); }
            catch (Exception error)
            {
                UpdateLog.Warn("last-check write failed: " + Describe(error));
            }
        }

        /// <summary>Explicit user change (only after a successful preflight by the caller).</summary>
        public void SaveSiteSource(string origin)
        {
            sourceStore.SaveSite(origin);
            RefreshSource("user");
        }

        /// <summary>«Вернуть по умолчанию» writes an explicit `official` choice: the seed stops applying.</summary>
        public void SaveOfficialSource()
        {
            sourceStore.SaveOfficial();
            RefreshSource("user");
        }

        /// <summary>
        /// B7: a personalized first-install package seeds the owner site, but a later shared
        /// MSI update does not carry the seed component. Persisting the seed as an explicit
        /// choice on first use keeps the owner site after the MSI upgrade; it is never done
        /// when the user already made a choice.
        /// </summary>
        private void AdoptSeed()
        {
            if (CurrentSource.Kind != UpdateSourceKind.Site ||
                CurrentSource.Priority != UpdateSourcePriority.Seed) return;
            try
            {
                // Adopted choices retain Seed priority. Do not rewrite their original timestamp
                // on every startup or overwrite a choice saved since resolution.
                if (sourceStore.ReadSelection() != null)
                {
                    CurrentSource = UpdateSourceResolver.Resolve(sourceStore, Options);
                    return;
                }
                sourceStore.SaveAdoptedSeed(CurrentSource.Origin);
                UpdateLog.Info($"installer seed adopted as saved update source: {CurrentSource.Origin}");
                CurrentSource = UpdateSourceResolver.Resolve(sourceStore, Options);
            }
            catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException
                                          or IOException or System.Security.SecurityException)
            {
                // Adoption is a durability improvement; a failed write must not block checks.
                UpdateLog.Warn("installer seed adoption failed: " + error.Message);
            }
        }

        private void RefreshSource(string why)
        {
            var next = UpdateSourceResolver.Resolve(sourceStore, Options);
            var changed = !UpdateOrigin.SameOrigin(next.Origin, CurrentSource.Origin) ||
                          next.ManifestUri != CurrentSource.ManifestUri;
            lock (offerLock)
            {
                if (changed)
                {
                    sourceGeneration++;
                    currentOffer = null;
                }
                CurrentSource = next;
            }
            UpdateLog.Info($"update source changed ({why}): {CurrentSource.Origin} " +
                           $"kind={CurrentSource.Kind} priority={CurrentSource.Priority}");
            if (changed) PublishOfferChanged();
        }

        /// <summary>Re-reads the stored choice/seed, e.g. after the installer seed appeared.</summary>
        public UpdateSource ReloadSource()
        {
            RefreshSource("reload");
            AdoptSeed();
            return CurrentSource;
        }

        public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
        {
            var installed = Installed;
            if (!CheckGate.TryBegin())
            {
                // Single-flight: the automatic timer and the manual button never overlap.
                return new UpdateCheckResult(UpdateCheckStatus.Busy, installed, null, null);
            }
            try
            {
                return await CheckCoreAsync(installed, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                CheckGate.End();
            }
        }

        private async Task<UpdateCheckResult> CheckCoreAsync(InstalledProduct installed,
            CancellationToken cancellationToken)
        {
            UpdateSource source = CurrentSource;
            var generation = SourceGeneration;
            try
            {
                RefreshSource("check");
                source = CurrentSource;
                generation = SourceGeneration;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                // B-WIN-FAIL-ACCOUNTING: this refresh used to live outside the guarded
                // region, so an unexpected store failure escaped CheckAsync and the
                // scheduler never learned a non-Busy outcome. It is an UPD_INTERNAL
                // failure like any other and is completed/published exactly once below.
                UpdateLog.Error("check failed", error);
                return CompleteCheck(installed, source, UpdateCheckStatus.Failed, null,
                    new UpdateFailure("UPD_INTERNAL", UpdateTexts.Authenticity, error.Message, error), null);
            }
            if (StateFailure is { } stateFailure)
                return CompleteCheck(installed, source, UpdateCheckStatus.Failed, null, stateFailure, null);

            var status = UpdateCheckStatus.Busy;
            UpdateCandidate? candidate = null;
            UpdateFailure? failure = null;
            UpdateOffer? offer = null;
            try
            {
                var manifest = await fetcher.FetchAsync(source.ManifestUri, source.Origin, cancellationToken)
                    .ConfigureAwait(false);
                var verified = Verifier.Verify(manifest, installed, source.Origin) with
                {
                    Envelope = manifest, SourceOrigin = source.Origin
                };
                if (!StillCurrent(source, installed, generation))
                {
                    UpdateLog.Info("superseded check result discarded");
                    return new UpdateCheckResult(UpdateCheckStatus.Busy, installed, null, null);
                }
                UpdateLog.Info($"manifest verified sequence={verified.Payload.Sequence} key={verified.SigningKeyId} " +
                               $"target={verified.Windows.ProductVersion} kind={verified.Artifact.Kind} " +
                               $"installed_revoked={verified.InstalledReleaseRevoked} source={source.Origin}");
                offer = UpdateOffer.Create(verified, installed, source, Options.Channel)
                        ?? throw new InvalidOperationException("offer context missing");
                candidate = verified;
                status = UpdateCheckStatus.UpdateAvailable;
            }
            catch (UpdateFailure updateFailure) when (updateFailure.WireCode is "UPD_DOWNGRADE" or "UPD_PLATFORM")
            {
                if (!StillCurrent(source, installed, generation))
                    return new UpdateCheckResult(UpdateCheckStatus.Busy, installed, null, null);
                // F-05: "manifest is not newer" and "no package for this platform" are
                // normal no-update outcomes, not errors. The UI must show UpToDate.
                UpdateLog.Info($"no update {updateFailure.WireCode}: {updateFailure.Message}");
                status = UpdateCheckStatus.UpToDate;
            }
            catch (UpdateFailure updateFailure)
            {
                if (!StillCurrent(source, installed, generation) &&
                    updateFailure.WireCode is not ("UPD_SEQUENCE" or "UPD_SEQUENCE_CONFLICT" or "UPD_REVOKED_INSTALLED"))
                    return new UpdateCheckResult(UpdateCheckStatus.Busy, installed, null, null);
                UpdateLog.Warn($"check failed {updateFailure.WireCode}: {updateFailure.Message}");
                failure = updateFailure;
                status = UpdateCheckStatus.Failed;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                UpdateLog.Error("check failed", error);
                // B-WIN-FAIL-ACCOUNTING: UPD_INTERNAL is a real Failed outcome like any
                // other. The outcome is final here and is completed/published exactly once
                // after this block (it used to return without any CheckFinished).
                failure = new UpdateFailure("UPD_INTERNAL", UpdateTexts.Authenticity, error.Message, error);
                status = UpdateCheckStatus.Failed;
            }

            // Outcome is final here. Offer, last-check and the event are applied exactly once
            // outside the guarded region: a failure while notifying subscribers can neither
            // be mistaken for a second check outcome nor prevent the published result.
            return CompleteCheck(installed, source, status, candidate, failure, offer);
        }

        /// <summary>
        /// B-WIN-FAIL-ACCOUNTING: single completion point for one started check. It updates or
        /// withdraws the in-memory offer, records the display-only last-check and notifies
        /// every CheckFinished subscriber once. Each step is isolated, so none of them can
        /// throw away the result or cause a second completion.
        /// </summary>
        private UpdateCheckResult CompleteCheck(InstalledProduct installed, UpdateSource source,
            UpdateCheckStatus status, UpdateCandidate? candidate, UpdateFailure? failure, UpdateOffer? offer)
        {
            if (status == UpdateCheckStatus.UpdateAvailable && offer != null) SetOffer(offer);
            else ClearCurrentOffer();
            var result = new UpdateCheckResult(status, installed, candidate, failure);
            RecordLastCheck(result, source);
            PublishCheckFinished(result);
            return result;
        }

        private bool StillCurrent(UpdateSource source, InstalledProduct installed, long generation)
        {
            lock (offerLock)
            {
                if (generation != sourceGeneration) return false;
            }
            if (!UpdateOrigin.SameOrigin(CurrentSource.Origin, source.Origin)) return false;
            return string.Equals(Installed.ReleaseVersion ?? "", installed.ReleaseVersion ?? "",
                StringComparison.Ordinal);
        }

        /// <summary>
        /// Display-only status for the settings entry and the update window block. D5 priority:
        /// available version → reboot required → check failed → up-to-date / never checked.
        /// </summary>
        public UpdateTextsEntry EntryStatus()
        {
            var last = LastCheck;
            var installed = Installed;
            // W-UI-11: after a successful install the same last-check row must stop offering
            // the update; compare the offered version with the installed one.
            if (last != null &&
                string.Equals(last.Outcome, UpdateLastCheck.OutcomeAvailable, StringComparison.Ordinal) &&
                UpdateLog.IsOfferNewer(last.Version, installed.ReleaseVersion))
                return new UpdateTextsEntry(UpdateTexts.EntryAvailable(last.Version ?? ""), true);
            // D5: a completed install that still needs a restart is a real, reachable state; it
            // outranks the previous check result but never hides an available update.
            if (UpdateMarkerStore.RebootPending(Options, UpdateMarkerStore.Read(Options), installed.ReleaseVersion))
                return new UpdateTextsEntry(UpdateTexts.EntryRebootRequired, false);
            if (last == null) return new UpdateTextsEntry(UpdateTexts.EntryNever, false);
            if (string.Equals(last.Outcome, UpdateLastCheck.OutcomeAvailable, StringComparison.Ordinal))
                return new UpdateTextsEntry(UpdateTexts.EntryUpToDate(last.CheckedAt), false);
            if (string.Equals(last.Outcome, UpdateLastCheck.OutcomeFailed, StringComparison.Ordinal))
                return new UpdateTextsEntry(UpdateTexts.EntryFailed, false);
            return new UpdateTextsEntry(
                UpdateTexts.EntryUpToDate(last.CheckedAt), false);
        }

        /// <summary>Last-result text for the update window (DESIGNER §3.4).</summary>
        public string LastResultText()
        {
            var last = LastCheck;
            if (last == null) return UpdateTexts.SourceCheckNotRun;
            if (string.Equals(last.Outcome, UpdateLastCheck.OutcomeAvailable, StringComparison.Ordinal) &&
                UpdateLog.IsOfferNewer(last.Version, Installed.ReleaseVersion))
                return UpdateTexts.Available(last.Version ?? "");
            if (string.Equals(last.Outcome, UpdateLastCheck.OutcomeAvailable, StringComparison.Ordinal))
                return UpdateTexts.UpToDate(Installed.ReleaseVersion);
            if (string.Equals(last.Outcome, UpdateLastCheck.OutcomeUpToDate, StringComparison.Ordinal))
                return UpdateTexts.UpToDate(last.Version);
            if (string.Equals(last.Outcome, UpdateLastCheck.OutcomeCancelled, StringComparison.Ordinal))
                return UpdateTexts.SourceCheckCancelled;
            var text = last.IsSourceBusy(CurrentSource) ? UpdateTexts.SourceBusy : UpdateTexts.ForWireCode(last.WireCode);
            return text + "\n" + UpdateTexts.SourceNotChanged;
        }

        public async Task<DownloadedPackage> DownloadAsync(UpdateCandidate candidate, IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken, bool allowNetworkDownload = true)
        {
            if (!IsInstallOperationInProgress)
                return await downloader.DownloadAsync(candidate, progress, cancellationToken, allowNetworkDownload);

            // Keep the cross-process lease through revalidation, UAC and the installer handshake.
            packageLease ??= await PackageMaintenance.AcquireAsync(Options, cancellationToken);
            return await downloader.DownloadLockedAsync(candidate, progress, cancellationToken, allowNetworkDownload);
        }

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
