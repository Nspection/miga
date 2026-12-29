using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
        Busy,
        Partial,
        NoUpdateInWindow
    }

    public sealed record UpdateCheckResult(
        UpdateCheckStatus Status,
        InstalledProduct Installed,
        UpdateCandidate? Candidate,
        UpdateFailure? Failure,
        string? SourceSummary = null);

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
        private readonly GitHubUpdates github;
        private readonly IUpdateSourceStore sourceStore;
        private readonly UpdateLastCheckStore lastCheck;
        private readonly object offerLock = new();
        private UpdateOffer? currentOffer;
        private long sourceGeneration;
        private CancellationTokenSource sourceChanged = new();
        private int installOperationBusy;

        public UpdateCoordinator(UpdateOptions options, IUpdateStateStore? store = null, HttpMessageHandler? handler = null,
            IUpdateSourceStore? sourceStore = null, UpdateLastCheckStore? lastCheck = null,
            HttpMessageHandler? gitHubHandler = null)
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
            github = new GitHubUpdates(options, gitHubHandler);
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

        /// <summary>Raised after releasing the check gate, including on cancellation.</summary>
        internal event Action? CheckReleased;

        /// <summary>Raised when the verified in-memory proposal appears, changes or is withdrawn.</summary>
        public event Action? OfferChanged;

        /// <summary>Effective source after the D3 priority (saved choice &gt; seed &gt; official).</summary>
        public UpdateSource CurrentSource { get; private set; }
        internal string EffectiveOrigin => UpdateSourceResolver.Resolve(sourceStore, Options).Origin;

        public UpdateLastCheck? LastCheck
        {
            get
            {
                var value = lastCheck.Read();
                var source = CurrentSource;
                return value != null && UpdateOrigin.SameOrigin(value.Origin, source.Origin) &&
                    value.Channel == source.Channel && (value.PreferGitHub == null || value.PreferGitHub == source.PreferGitHub)
                    ? value : null;
            }
        }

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
                lock (offerLock)
                {
                    offer = currentOffer;
                    return offer != null && offer.MatchesContext(CurrentSource, Installed, Options.Channel) ? offer : null;
                }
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

        private void SetOffer(UpdateOffer offer)
        {
            var changed = false;
            lock (offerLock)
            {
                changed = currentOffer?.Context.Key != offer.Context.Key;
                if (!changed && currentOffer?.ReplacesContextKey is { } previous)
                    offer = offer with { ReplacesContextKey = previous };
                else if (currentOffer is { } current && current.Context.IsSameSiteOfferOnGitHub(offer.Context))
                    offer = offer with { ReplacesContextKey = current.Context.Key };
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
            lock (offerLock)
            {
                sourceStore.SaveSite(origin);
                RefreshSource("user");
            }
        }

        /// <summary>«Вернуть по умолчанию» writes an explicit `official` choice: the seed stops applying.</summary>
        public void SaveOfficialSource()
        {
            lock (offerLock)
            {
                sourceStore.SaveOfficial();
                RefreshSource("user");
            }
        }

        public void SaveGitHubPreference(bool enabled)
        {
            lock (offerLock)
            {
                sourceStore.SaveGitHubChoice(CurrentSource.Origin, enabled);
                RefreshSource("user policy");
            }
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
            bool changed;
            lock (offerLock)
            {
                var next = UpdateSourceResolver.Resolve(sourceStore, Options);
                changed = !UpdateOrigin.SameOrigin(next.Origin, CurrentSource.Origin) ||
                          next.ManifestUri != CurrentSource.ManifestUri ||
                          next.PreferGitHub != CurrentSource.PreferGitHub;
                CurrentSource = next;
                if (changed)
                {
                    sourceGeneration++;
                    currentOffer = null;
                    var previous = sourceChanged;
                    sourceChanged = new CancellationTokenSource();
                    previous.Cancel();
                    previous.Dispose();
                }
            }
            UpdateLog.Info($"update policy refreshed ({why}) github={CurrentSource.PreferGitHub} " +
                           $"kind={CurrentSource.Kind} priority={CurrentSource.Priority}");
            if (changed) PublishOfferChanged();
        }

        /// <summary>Re-reads the stored choice and installer seed.</summary>
        public UpdateSource ReloadSource()
        {
            lock (offerLock)
            {
                RefreshSource("reload");
                AdoptSeed();
                return CurrentSource;
            }
        }

        public Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken) =>
            CheckAsync(cancellationToken, null);

        internal async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken, Action<string>? progress)
        {
            var installed = Installed;
            if (!CheckGate.TryBegin())
            {
                // Single-flight: the automatic timer and the manual button never overlap.
                return new UpdateCheckResult(UpdateCheckStatus.Busy, installed, null, null);
            }
            try
            {
                return await CheckCoreAsync(installed, cancellationToken, progress).ConfigureAwait(false);
            }
            finally
            {
                CheckGate.End();
                var handlers = CheckReleased;
                if (handlers != null)
                {
                    foreach (Action handler in handlers.GetInvocationList())
                    {
                        try { handler(); }
                        catch (Exception error)
                        {
                            UpdateLog.Warn("check-released subscriber failed: " + Describe(error));
                        }
                    }
                }
            }
        }

        private async Task<UpdateCheckResult> CheckCoreAsync(InstalledProduct installed,
            CancellationToken cancellationToken, Action<string>? progress)
        {
            UpdateSource source;
            long generation;
            CancellationTokenSource operation;
            lock (offerLock)
            {
                try { RefreshSource("check"); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    UpdateLog.Error("check failed", error);
                    return CompleteCheck(installed, CurrentSource, UpdateCheckStatus.Failed, null,
                        new UpdateFailure("UPD_INTERNAL", UpdateTexts.Authenticity, error.Message, error), null);
                }
                source = CurrentSource;
                generation = sourceGeneration;
                operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sourceChanged.Token);
            }

            using (operation)
            {
                var token = operation.Token;
                var summary = "";
                var noUpdateStatus = UpdateCheckStatus.UpToDate;
                AuthenticManifest? siteMinimum = null;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (StateFailure is { } stateFailure) throw stateFailure;
                    if (source.PreferGitHub)
                    {
                        progress?.Invoke("Проверяем GitHub…");
                        try
                        {
                            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                            budget.CancelAfter(Options.FetchTimeout);
                            GitHubCatalog catalog;
                            try { catalog = await github.FetchCatalogAsync(budget.Token).ConfigureAwait(false); }
                            catch (Exception error) when (error is not UpdateFailure && !token.IsCancellationRequested &&
                                (budget.IsCancellationRequested || error is JsonException or IOException or
                                    HttpRequestException or KeyNotFoundException or InvalidOperationException or FormatException))
                            {
                                throw GitHubUpdates.Unavailable(budget.IsCancellationRequested ? "timeout" : "catalog unavailable");
                            }
                            lock (offerLock)
                            {
                                EnsureCurrent(installed, generation, token);
                                var candidate = SelectGitHub(catalog, source, installed, generation, token, out siteMinimum);
                                if (candidate != null)
                                    return CompleteCheck(installed, source, UpdateCheckStatus.UpdateAvailable, candidate, null, null);
                            }
                            if (catalog.ManifestMissing || catalog.PageUnavailable)
                            {
                                summary = catalog.PageUnavailable
                                    ? "GitHub: часть списка выпусков недоступна."
                                    : "GitHub: часть манифестов недоступна.";
                                noUpdateStatus = UpdateCheckStatus.Partial;
                            }
                            else if (catalog.WindowLimited)
                            {
                                summary = UpdateTexts.GitHubWindowNoUpdate;
                                noUpdateStatus = UpdateCheckStatus.NoUpdateInWindow;
                            }
                            else
                            {
                                summary = "GitHub: подходящих обновлений нет.";
                            }
                        }
                        catch (UpdateFailure failure) when (failure.WireCode == "UPD_GITHUB_UNAVAILABLE")
                        {
                            summary = "GitHub: недоступен.";
                            noUpdateStatus = UpdateCheckStatus.Partial;
                            UpdateLog.Warn($"GitHub fallback reason={failure.Message}");
                        }
                        catch (UpdateFailure)
                        {
                            summary = "GitHub: проверка доверия не пройдена.";
                            throw;
                        }
                    }

                    progress?.Invoke("Проверяем выбранный сайт…");
                    token.ThrowIfCancellationRequested();
                    var envelope = await fetcher.FetchAsync(source.ManifestUri, source.Origin, token).ConfigureAwait(false);
                    lock (offerLock)
                    {
                        EnsureCurrent(installed, generation, token);
                        try
                        {
                            var authentic = Verifier.VerifyAuthentic(envelope, source.Origin);
                            Verifier.RecordRevocation(authentic);
                            if (siteMinimum != null)
                                UpdateVerifier.VerifySequence(authentic, siteMinimum.Payload.Sequence, siteMinimum.ManifestSha256);
                            var candidate = Verifier.VerifyPolicy(authentic, installed) with
                            {
                                Envelope = envelope, SourceOrigin = source.Origin, SourceGeneration = generation
                            };
                            return CompleteCheck(installed, source, UpdateCheckStatus.UpdateAvailable, candidate, null, summary);
                        }
                        catch (UpdateFailure failure) when (IsNoUpdate(failure))
                        {
                            return CompleteCheck(installed, source, noUpdateStatus, null, null,
                                SourceLines(summary, "Выбранный сайт: обновлений нет."));
                        }
                    }
                }
                catch (Exception) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.Busy, installed, null, null);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                }
                catch (Exception error)
                {
                    var failure = error as UpdateFailure ??
                        new UpdateFailure("UPD_INTERNAL", UpdateTexts.Authenticity, error.Message, error);
                    lock (offerLock)
                    {
                        if (!IsCurrent(installed, generation) || token.IsCancellationRequested)
                            return new UpdateCheckResult(UpdateCheckStatus.Busy, installed, null, null);
                        var details = summary == "GitHub: проверка доверия не пройдена." ? summary :
                            SourceLines(summary, failure.WireCode switch
                            {
                                "UPD_NO_MANIFEST" => "",
                                "UPD_SOURCE_UNREACHABLE" => "Выбранный сайт: недоступен.",
                                _ => "Выбранный сайт: проверка не пройдена."
                            });
                        UpdateLog.Warn($"check failed {failure.WireCode}: {failure.Message}");
                        return CompleteCheck(installed, source, UpdateCheckStatus.Failed, null, failure, details);
                    }
                }
            }
        }

        private UpdateCandidate? SelectGitHub(GitHubCatalog catalog, UpdateSource source,
            InstalledProduct installed, long generation, CancellationToken token, out AuthenticManifest? siteMinimum)
        {
            siteMinimum = null;
            var manifests = catalog.Manifests.Select(item => (item, signed: Verifier.VerifyAuthentic(item.Envelope,
                source.Origin, validateTime: false))).OrderByDescending(item => item.signed.Payload.Sequence).ToList();
            foreach (var group in manifests.GroupBy(value => value.signed.Payload.Sequence))
            {
                if (group.Select(value => value.signed.ManifestSha256).Distinct(StringComparer.Ordinal).Skip(1).Any())
                    throw new UpdateFailure("UPD_SEQUENCE_CONFLICT", UpdateTexts.SequenceConflict,
                        "GitHub releases reuse the same sequence for different signed manifests");
            }

            var checkedNewer = false;
            foreach (var (item, signed) in manifests)
            {
                token.ThrowIfCancellationRequested();
                // Older expired history cannot supersede a newer valid snapshot.
                try { Verifier.VerifyTime(signed); }
                catch (UpdateFailure failure) when (checkedNewer && failure.WireCode == "UPD_EXPIRED") { continue; }
                // A saved site offer can supersede the GitHub catalog. Only the site can
                // authorize a retry, using the full verifier against the saved state.
                var saved = Verifier.Store.Read(signed.Payload.Channel);
                if (saved != null && signed.Payload.Sequence < saved.Sequence)
                {
                    if (Verifier.CanSkipHistoricalGitHubSnapshot(signed, saved))
                    {
                        checkedNewer = true;
                        UpdateLog.Info($"GitHub historical manifest skipped seq={signed.Payload.Sequence}");
                        continue;
                    }
                }
                else if (saved != null && Verifier.NeedsGitHubSiteReauthorization(signed, saved))
                {
                    // Revocations can advance before a site download verifies the package.
                    // Keep this signed sequence as the floor for a fresh site check.
                    siteMinimum ??= signed;
                    checkedNewer = true;
                    UpdateLog.Info($"GitHub manifest needs site reauthorization seq={signed.Payload.Sequence}");
                    continue;
                }
                else if (siteMinimum == null && checkedNewer && saved?.Sequence != signed.Payload.Sequence &&
                    IsOlderInstalledOffer(signed))
                    continue;
                Verifier.RecordRevocation(signed);
                UpdateCandidate verified;
                try { verified = Verifier.VerifyPolicy(signed, installed); }
                catch (UpdateFailure failure) when (IsNoUpdate(failure))
                {
                    checkedNewer = true;
                    continue;
                }
                if (siteMinimum != null) continue;
                var asset = GitHubUpdates.FindAsset(item.Release, Path.GetFileName(new Uri(verified.Artifact.Url).AbsolutePath));
                return verified with { Envelope = item.Envelope, SourceOrigin = source.Origin,
                    FoundAt = UpdateDeliverySource.GitHub, GitHubPackage = asset, SourceGeneration = generation };
            }
            return null;

            bool IsOlderInstalledOffer(AuthenticManifest signed) =>
                signed.Payload.Windows is { } windows &&
                Version.TryParse(installed.ReleaseVersion, out var installedVersion) &&
                Version.Parse(windows.ProductVersion) <= installedVersion;
        }

        private static bool IsNoUpdate(UpdateFailure failure) =>
            failure.WireCode is "UPD_DOWNGRADE" or "UPD_PLATFORM" or "UPD_APPLICABILITY";

        private static string SourceLines(string first, string second) =>
            string.IsNullOrEmpty(first) ? second : string.IsNullOrEmpty(second) ? first : first + "\n" + second;

        private UpdateCheckResult CompleteCheck(InstalledProduct installed, UpdateSource source,
            UpdateCheckStatus status, UpdateCandidate? candidate, UpdateFailure? failure, string? summary)
        {
            if (candidate != null) SetOffer(UpdateOffer.Create(candidate, installed, source, Options.Channel)!);
            else ClearCurrentOffer();
            var result = new UpdateCheckResult(status, installed, candidate, failure, summary);
            RecordLastCheck(result, source);
            PublishCheckFinished(result);
            UpdateLog.Info($"update check completed outcome={status} found={candidate?.FoundAt}");
            return result;
        }

        private bool IsCurrent(InstalledProduct installed, long generation) =>
            generation == sourceGeneration && string.Equals(Installed.ReleaseVersion, installed.ReleaseVersion,
                StringComparison.Ordinal);

        private void EnsureCurrent(InstalledProduct installed, long generation, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(installed, generation))
                throw new UpdateFailure("UPD_OFFER_CHANGED", UpdateTexts.OfferChanged);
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
            if (last.Outcome == UpdateLastCheck.OutcomeNoUpdateInWindow)
                return new UpdateTextsEntry(UpdateTexts.GitHubWindowNoUpdate, false);
            if (last.Outcome is UpdateLastCheck.OutcomeFailed or UpdateLastCheck.OutcomePartial)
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
                return SourceLines(UpdateTexts.Available(last.Version ?? ""), last.SourceSummary ?? "");
            if (string.Equals(last.Outcome, UpdateLastCheck.OutcomeAvailable, StringComparison.Ordinal))
                return UpdateTexts.UpToDate(Installed.ReleaseVersion);
            if (last.Outcome == UpdateLastCheck.OutcomeUpToDate)
                return last.PreferGitHub == true
                    ? SourceLines("Обновлений нет.", last.SourceSummary ?? "")
                    : UpdateTexts.UpToDate(last.Version);
            if (last.Outcome == UpdateLastCheck.OutcomeNoUpdateInWindow)
                return last.SourceSummary ?? UpdateTexts.GitHubWindowNoUpdate;
            if (last.Outcome == UpdateLastCheck.OutcomePartial)
                return SourceLines("Проверка завершена частично.", last.SourceSummary ?? "");
            if (string.Equals(last.Outcome, UpdateLastCheck.OutcomeCancelled, StringComparison.Ordinal))
                return UpdateTexts.SourceCheckCancelled;
            var text = last.IsSourceBusy(CurrentSource) ? UpdateTexts.SourceBusy : last.UserText ?? UpdateTexts.ForWireCode(last.WireCode);
            if (last.WireCode == "UPD_NO_MANIFEST")
            {
                // Older records appended the same misleading line to every missing-manifest result.
                const string unavailable = "Выбранный сайт: недоступен.";
                var summary = last.SourceSummary ?? "";
                if (summary == unavailable) summary = "";
                else if (summary.EndsWith("\n" + unavailable, StringComparison.Ordinal))
                    summary = summary[..^(unavailable.Length + 1)];
                return SourceLines(text, summary);
            }
            var details = last.SourceSummary ?? UpdateTexts.SourceNotChanged;
            if (details == "GitHub: недоступен.\nВыбранный сайт: недоступен.")
                return SourceLines("Не удалось проверить обновления.", details);
            return SourceLines(text, details);
        }

        public async Task<DownloadedPackage> DownloadAsync(UpdateCandidate candidate, IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken, bool allowNetworkDownload = true)
        {
            var installed = Installed;
            UpdateSource source;
            CancellationTokenSource operation;
            lock (offerLock)
            {
                source = CurrentSource;
                EnsureCandidateCurrent(candidate, installed, cancellationToken);
                operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sourceChanged.Token);
            }

            using (operation)
            {
                var token = operation.Token;
                var held = IsInstallOperationInProgress;
                using var localLease = held ? null : await PackageMaintenance.AcquireAsync(Options, token).ConfigureAwait(false);
                if (held) packageLease ??= await PackageMaintenance.AcquireAsync(Options, token).ConfigureAwait(false);
                var needsSite = false;
                lock (offerLock)
                {
                    EnsureCandidateCurrent(candidate, installed, token);
                    if (candidate.Envelope is { } envelope)
                    {
                        var signed = Verifier.VerifyAuthentic(envelope, candidate.SourceOrigin);
                        var saved = Verifier.Store.Read(signed.Payload.Channel);
                        needsSite = allowNetworkDownload && candidate.FoundAt == UpdateDeliverySource.GitHub &&
                            saved != null && signed.Payload.Sequence >= saved.Sequence &&
                            Verifier.NeedsGitHubSiteReauthorization(signed, saved);
                        if (!needsSite) Verifier.VerifyRevocationAuthority(signed);
                        if (!SamePackage(candidate, Verifier.VerifyPolicy(signed, installed)))
                            throw new UpdateFailure("UPD_OFFER_CHANGED", UpdateTexts.OfferChanged);
                    }
                }

                DownloadedPackage? package = null;
                var authorization = candidate;
                if (!needsSite)
                {
                    try
                    {
                        Func<CancellationToken, Task<HttpResponseMessage>>? open = candidate.FoundAt == UpdateDeliverySource.GitHub
                            ? downloadToken => candidate.GitHubPackage is { } asset
                                ? github.OpenPackageAsync(asset, candidate.Artifact.Size, token, downloadToken)
                                : throw GitHubUpdates.AssetUnavailable("signed package has no matching release asset")
                            : null;
                        var from = open == null ? "с выбранного сайта" : "с GitHub";
                        progress?.Report(new UpdateDownloadProgress(0, candidate.Artifact.Size, $"Скачиваем обновление {from}…"));
                        package = await downloader.DownloadLockedAsync(candidate, progress, token, allowNetworkDownload, open)
                            .ConfigureAwait(false);
                    }
                    catch (UpdateFailure failure) when (allowNetworkDownload && !token.IsCancellationRequested &&
                        failure.WireCode == "UPD_GITHUB_ASSET_UNAVAILABLE")
                    {
                        UpdateLog.Warn("GitHub package fallback: " + failure.Message);
                    }
                }
                if (package == null)
                {
                    progress?.Report(new UpdateDownloadProgress(0, candidate.Artifact.Size,
                        "Файл недоступен на GitHub. Проверяем тот же пакет на выбранном сайте…"));
                    authorization = await AuthorizeSiteFallbackAsync(candidate, source, installed, token).ConfigureAwait(false);
                    progress?.Report(new UpdateDownloadProgress(0, candidate.Artifact.Size,
                        "Скачиваем тот же пакет с выбранного сайта…"));
                    package = await downloader.DownloadLockedAsync(authorization, progress, token, true).ConfigureAwait(false);
                }
                lock (offerLock)
                    EnsureCandidateCurrent(candidate, installed, token);
                UpdateLog.Info($"update package ready found={candidate.FoundAt} loaded={package.DownloadedFrom}");
                return package with { Authorization = authorization };
            }
        }

        private async Task<UpdateCandidate> AuthorizeSiteFallbackAsync(UpdateCandidate selected, UpdateSource source,
            InstalledProduct installed, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var envelope = await fetcher.FetchAsync(source.ManifestUri, source.Origin, token).ConfigureAwait(false);
            lock (offerLock)
            {
                EnsureCandidateCurrent(selected, installed, token);
                var authentic = Verifier.VerifyAuthentic(envelope, source.Origin);
                Verifier.RecordRevocation(authentic);
                UpdateVerifier.VerifySequence(authentic, selected.Payload.Sequence, selected.ManifestSha256);
                UpdateCandidate fallback;
                try { fallback = Verifier.VerifyPolicy(authentic, installed); }
                catch (UpdateFailure failure) when (IsNoUpdate(failure)) { throw DifferentPackage(); }

                if (!SamePackage(selected, fallback)) throw DifferentPackage();
                return fallback with { Envelope = envelope, SourceOrigin = source.Origin,
                    SourceGeneration = selected.SourceGeneration };
            }
        }

        internal UpdateCandidate PromoteVerifiedFallback(UpdateOfferContext expected, UpdateCandidate selected,
            UpdateCandidate authorization, CancellationToken token)
        {
            UpdateCandidate verified;
            lock (offerLock)
            {
                var installed = Installed;
                EnsureCandidateCurrent(selected, installed, token);
                var source = CurrentSource;
                if (currentOffer?.Context != expected ||
                    UpdateOfferContext.Windows(selected, installed, source, Options.Channel) != expected)
                    throw new UpdateFailure("UPD_OFFER_CHANGED", UpdateTexts.OfferChanged);
                if (selected.FoundAt != UpdateDeliverySource.GitHub ||
                    authorization.FoundAt != UpdateDeliverySource.Site ||
                    authorization.SourceGeneration != selected.SourceGeneration ||
                    authorization.Envelope is not { } envelope || !SamePackage(selected, authorization))
                    throw DifferentPackage();

                verified = Verifier.Verify(envelope, installed, source.Origin);
                if (verified.ManifestSha256 != authorization.ManifestSha256 || !SamePackage(selected, verified))
                    throw DifferentPackage();
                verified = verified with
                {
                    Envelope = envelope, SourceOrigin = source.Origin, SourceGeneration = selected.SourceGeneration
                };
                // The accepted site manifest may supersede the GitHub snapshot in the saved
                // sequence/revocation state. Keep the shared offer usable for the next attempt.
                currentOffer = UpdateOffer.Create(verified, installed, source, Options.Channel)! with
                {
                    ReplacesContextKey = expected.Key
                };
            }
            PublishOfferChanged();
            return verified;
        }

        private static bool SamePackage(UpdateCandidate left, UpdateCandidate right) =>
            left.Payload.Channel == right.Payload.Channel && left.Windows.ProductVersion == right.Windows.ProductVersion &&
            left.Windows.AppSha256 == right.Windows.AppSha256 && left.Windows.ServiceSha256 == right.Windows.ServiceSha256 &&
            left.Windows.WindivertSha256 == right.Windows.WindivertSha256 &&
            left.Artifact.Kind == right.Artifact.Kind && left.Artifact.BaseVersion == right.Artifact.BaseVersion &&
            left.Artifact.Size == right.Artifact.Size && left.Artifact.Sha256 == right.Artifact.Sha256;

        private static UpdateFailure DifferentPackage() =>
            new("UPD_OFFER_CHANGED", "На выбранном сайте другой пакет. Загрузка остановлена.");

        private void EnsureCandidateCurrent(UpdateCandidate candidate, InstalledProduct installed, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.SourceGeneration >= 0) EnsureCurrent(installed, candidate.SourceGeneration, token);
            if (candidate.FoundAt == UpdateDeliverySource.GitHub && !CurrentSource.PreferGitHub)
                throw new UpdateFailure("UPD_OFFER_CHANGED", UpdateTexts.OfferChanged);
        }

        internal bool CanUseCandidate(UpdateCandidate candidate, CancellationToken token)
        {
            lock (offerLock)
                return !token.IsCancellationRequested &&
                    (candidate.SourceGeneration < 0 || candidate.SourceGeneration == sourceGeneration) &&
                    (candidate.FoundAt != UpdateDeliverySource.GitHub || CurrentSource.PreferGitHub);
        }

        internal bool AcceptsInstallRecheck(UpdateOfferContext expected, UpdateCandidate fresh, CancellationToken token)
        {
            lock (offerLock)
            {
                var actual = UpdateOfferContext.Windows(fresh, Installed, CurrentSource, Options.Channel);
                // The cached bytes were already verified. An identical signed site offer
                // can be reauthorized by GitHub without a request to either package URL.
                return CanUseCandidate(fresh, token) && currentOffer?.Context == actual &&
                    (expected == actual || expected.IsSameSiteOfferOnGitHub(actual));
            }
        }

        /// <summary>Final integrity and package identity check immediately before installation.</summary>
        public void VerifyDownloadedPackage(UpdateCandidate candidate, DownloadedPackage package,
            CancellationToken cancellationToken = default)
        {
            var installed = Installed;
            var authorization = package.Authorization ?? candidate;
            if (!SamePackage(candidate, authorization)) throw DifferentPackage();
            Verifier.VerifyDownloadedArtifact(authorization, package.Path);
            if (package.Kind == "msi")
            {
                var identity = MsiIdentity.Read(package.Path);
                MsiIdentity.Validate(identity, authorization, installed, Options);
                UpdateLog.Info($"MSI identity ok ProductVersion={identity.ProductVersion} " +
                               $"ProductCode={identity.ProductCode} UpgradeCode={identity.UpgradeCode}");
            }
            lock (offerLock)
            {
                EnsureCandidateCurrent(candidate, installed, cancellationToken);
                if (authorization.Envelope is { } envelope)
                    Verifier.Verify(envelope, installed, authorization.SourceOrigin);
                // Accept the sequence only after the artifact and its identity are verified.
                Verifier.Record(authorization);
            }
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
            github.Dispose();
            sourceChanged.Cancel();
            sourceChanged.Dispose();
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
