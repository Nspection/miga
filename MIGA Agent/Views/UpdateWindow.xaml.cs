using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views
{
    public partial class UpdateWindow : Window
    {
        private readonly UpdateCoordinator coordinator;
        private readonly MainViewModel model;
        private CancellationTokenSource? checkCancellation;
        private CancellationTokenSource? downloadCancellation;
        private int preferenceRevision;
        private UpdateCandidate? candidate;
        private DownloadedPackage? package;
        private bool installing;
        internal bool IsInstalling => installing && !closing;
        private bool closing;
        private bool restartRequired;
        private bool offersServiceRestart;
        private string? transientRetryMessage;
        private bool operationHeld;
        private bool installFlowActive;
        private bool revalidatingForInstall;
        // L-1: actual closure of THIS window. Set only by OnClosed, so a close that the
        // installing guard cancelled does not end the lifetime. IsLoaded stays true after
        // Close() and must not be used for this.
        private bool windowClosed;
        private Task? installFlowTask;
        private UpdateBlockInfo? activeBlock;

        /// <summary>Test seam: lets isolated UI tests attach an AdminPanel without a MainWindow.</summary>
        internal AdminPanel? AdminPanelOverride { get; set; }

        /// <summary>Test observability: the window was really closed (not a cancelled close).</summary>
        internal bool IsWindowClosed => windowClosed;
        /// <summary>Test observability: an install/retry flow (including its cache probe) is running.</summary>
        internal bool IsInstallFlowActive => installFlowActive;
        /// <summary>Test observability: the task started by the install button / in-app card.</summary>
        internal Task? InstallFlowTask => installFlowTask;
        /// <summary>Test observability: the active inline block callout reason, if any.</summary>
        internal UpdateBlockInfo? ActiveBlock => activeBlock;

        private AdminPanel? ResolveAdminPanel() => AdminPanelOverride ?? (Owner as MainWindow)?.AdminPanelInstance;

        private void ClearOffer()
        {
            candidate = null;
            package = null;
            HideBlockCallout();
            AvailableCard.Visibility = Visibility.Collapsed;
            InstallButton.Visibility = Visibility.Collapsed;
        }

        public UpdateWindow(UpdateCoordinator coordinator, MainViewModel model)
        {
            // D2: the fixed footer keeps Close visible when the height reaches the 320 DIP minimum.
            MaxHeight = UpdateWindowLayout.MaxHeight(SystemParameters.WorkArea.Height);
            InitializeComponent();
            this.coordinator = coordinator;
            this.model = model;
            RepositoryText.Text = "Репозиторий: " + GitHubUpdates.Repository;
            RefreshHeader();
            RestoreRetainedAttempt();
            if (coordinator.CurrentOffer is { } offer && offer.IsFreshAt(DateTimeOffset.UtcNow))
                ShowAvailable(offer.Candidate);
            // The 24 h scheduler runs in the background; the window must show its result and
            // never start a second check (single-flight gate, review P2).
            coordinator.CheckFinished += OnBackgroundCheckFinished;
            coordinator.CheckReleased += OnCheckReleased;
            coordinator.OfferChanged += OnOfferChanged;
            if (coordinator.CheckGate.IsBusy) ShowChecking();
            Activated += (_, _) => RefreshLiveBlocker();
            this.Closed += (_, _) =>
            {
                coordinator.CheckFinished -= OnBackgroundCheckFinished;
                coordinator.CheckReleased -= OnCheckReleased;
                coordinator.OfferChanged -= OnOfferChanged;
                downloadCancellation?.Cancel();
            };
        }

        private void OnOfferChanged() => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (windowClosed || candidate == null || coordinator.CanUseCandidate(candidate, default)) return;
            ClearOffer();
            RefreshHeader();
        }));

        private void OnBackgroundCheckFinished(UpdateCheckResult result)
        {
            var revision = Volatile.Read(ref preferenceRevision);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (revision != preferenceRevision || !CanRefreshAfterBackgroundCheck()) return;
                RefreshHeader();
                switch (result.Status)
                {
                    case UpdateCheckStatus.UpdateAvailable when result.Candidate is { } value:
                        if (coordinator.CurrentOffer?.Candidate == value && !BlockCallout.IsVisible && !ErrorCard.IsVisible)
                            ShowAvailable(value);
                        break;
                    case UpdateCheckStatus.NoUpdateInWindow:
                    case UpdateCheckStatus.UpToDate:
                        candidate = null;
                        HideBlockCallout();
                        AvailableCard.Visibility = Visibility.Collapsed;
                        StatusText.Text = "";
                        break;
                    case UpdateCheckStatus.Partial:
                    case UpdateCheckStatus.Failed:
                        candidate = null;
                        HideBlockCallout();
                        AvailableCard.Visibility = Visibility.Collapsed;
                        StatusText.Text = "";
                        break;
                }
            }));
        }

        private bool CanRefreshAfterBackgroundCheck() =>
            !windowClosed && !closing && !restartRequired && !revalidatingForInstall &&
            !installFlowActive && !installing && !coordinator.IsInstallOperationInProgress &&
            checkCancellation == null && downloadCancellation == null;

        private void OnCheckReleased() => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!CanRefreshAfterBackgroundCheck() || coordinator.CheckGate.IsBusy || CheckButton.IsEnabled) return;
            RefreshHeader();
            SetCheckEnabled(true);
        }));

        /// <summary>
        /// Entry from the in-app update card. It uses the same single window, same verified
        /// candidate and the same confirmation/download/verification/install pipeline as the
        /// settings page; an active operation is never duplicated.
        /// </summary>
        internal void BeginInstallFromNotification(UpdateOffer offer, bool cachedPackage = false)
        {
            if (windowClosed || closing) return;
            if (installFlowActive || installing || downloadCancellation != null)
            {
                UpdateLog.Info("begin install from notification skipped: install flow already active in window");
                return;
            }
            if (restartRequired)
            {
                UpdateLog.Warn("begin install from notification blocked: reboot required");
                ShowRestartRequired(UpdateMarkerStore.Read(coordinator.Options));
                return;
            }
            if (coordinator.IsInstallOperationInProgress)
            {
                UpdateLog.Warn("begin install from notification blocked: another install operation is in progress");
                if (candidate is { } shown)
                    ShowBlockCallout(UpdateBlockInfo.OperationInProgress(shown.Windows.ProductVersion), shown, cachedPackage);
                else
                    StatusText.Text = UpdateTexts.OperationInProgress;
                return;
            }
            var current = coordinator.CurrentOffer;
            if (current == null || current.Context.Key != offer.Context.Key ||
                !current.IsFreshAt(DateTimeOffset.UtcNow))
            {
                UpdateLog.Warn("begin install from notification stopped: offer changed or expired");
                StatusText.Text = UpdateTexts.OfferChanged;
                return;
            }
            ShowAvailable(current.Candidate);
            // The in-app card asked for the standard confirmation itself and only calls this
            // after the user accepted it. Do not ask a second time; all other checks below
            // (current offer/context, free space, single operation gate, revalidation before
            // installer hand-off) still apply unchanged.
            // cachedPackage says the consent covered installing the cached package only.
            installFlowTask = BeginInstallFlowAsync(current.Candidate, alreadyConfirmed: true, cachedConsent: cachedPackage);
        }

        internal void ShowOfferWithBlocker(UpdateCandidate selected, UpdateBlockInfo blocker, bool packageCached)
        {
            ShowAvailable(selected);
            ShowBlockCallout(blocker, selected, packageCached);
        }

        private void ShowChecking()
        {
            LastResultText.Text = UpdateTexts.Checking;
            SetCheckEnabled(false);
        }

        /// <summary>
        /// MIGA-11 §2.10: only a manual check that found an update scrolls the result card and
        /// its install button into view. Background checks, errors and "no update" never move
        /// the user's scroll position.
        /// </summary>
        internal static bool ShouldAutoScroll(bool manual, UpdateCheckStatus status) =>
            manual && status == UpdateCheckStatus.UpdateAvailable;

        private void ScrollOfferIntoView()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!AvailableCard.IsVisible) return;
                try
                {
                    ContentScroll.UpdateLayout();
                    AvailableCard.UpdateLayout();
                    if (ContentScroll.ScrollableHeight <= 0) return;
                    var target = (FrameworkElement)(InstallButton.IsVisible ? InstallButton : AvailableCard);
                    var position = target.TransformToAncestor(ContentScroll).Transform(new Point(0, 0));
                    var wanted = ContentScroll.VerticalOffset + position.Y + target.ActualHeight + 12 -
                                 ContentScroll.ViewportHeight;
                    if (BlockCallout.IsVisible)
                    {
                        var blockPosition = BlockCallout.TransformToAncestor(ContentScroll).Transform(new Point(0, 0));
                        var minVisibleTop = ContentScroll.VerticalOffset + blockPosition.Y - 8;
                        if (wanted > minVisibleTop) wanted = minVisibleTop;
                    }
                    var offset = Math.Clamp(wanted, 0, ContentScroll.ScrollableHeight);
                    if (Math.Abs(offset - ContentScroll.VerticalOffset) > 0.5)
                        ContentScroll.ScrollToVerticalOffset(offset);
                }
                catch (InvalidOperationException)
                {
                    // The card is not in the visual tree (e.g. during teardown); nothing to scroll.
                }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void SetCheckEnabled(bool enabled)
        {
            enabled = enabled && !coordinator.CheckGate.IsBusy;
            CheckButton.IsEnabled = enabled && !installing && !restartRequired;
            ChangeSourceButton.IsEnabled = ResetSourceButton.IsEnabled = enabled && !restartRequired;
        }

        /// <summary>
        /// A cancelled (1602) or failed (1618/1603) install that exited before the CA
        /// handshake leaves the GUI open and keeps its marker. When the window is opened
        /// later, the retained attempt is shown again with «Повторить обновление» and
        /// «Открыть журнал» so the retry does not depend on the window staying open.
        /// </summary>
        private void RestoreRetainedAttempt()
        {
            var marker = UpdateMarkerStore.Read(coordinator.Options);
            var installed = coordinator.Installed.ReleaseVersion;
            if (UpdateMarkerStore.OffersRetry(marker, installed))
            {
                UpdateLog.Info($"retained attempt offered for retry: exit={marker!.InstallerExitCode} " +
                               $"outcome={marker.Outcome} package_sha256={marker.PackageSha256}");
                ShowFailure(UpdateMarkerStore.RetryText(marker), retainedAttempt: true);
                return;
            }
            // A completed 3010 install is not retryable, but the pending reboot must stay
            // visible: the tunnel does not work until Windows is restarted. D5: the same
            // condition feeds the settings entry (UpdateMarkerStore.RebootPending).
            if (UpdateMarkerStore.RebootPending(coordinator.Options, marker, installed))
            {
                UpdateLog.Info($"retained reboot-required attempt: exit={marker!.InstallerExitCode}");
                restartRequired = true;
                SetCheckEnabled(false);
                ShowRestartRequired(marker);
            }
            else if (marker is { Outcome: UpdateOutcomes.Failed } &&
                     string.Equals(installed, marker.To, StringComparison.Ordinal))
            {
                var restart = UpdateRecovery.CheckServiceRestart(coordinator.Options, marker, installed, out _);
                var text = marker.ServiceMissing ? UpdateTexts.ServiceMissing : marker.ServiceStartError != null
                    ? UpdateTexts.TunnelNotRestored : UpdateTexts.FilesMismatch;
                ShowFailure(UpdateRecovery.WithRestartReason(text, restart), retryAvailable: false,
                    serviceRestartAvailable: restart == ServiceRestartDecision.Ready);
            }
            else if (UpdateRecovery.CanRestartService(coordinator.Options, marker, installed))
                ShowFailure(UpdateTexts.TunnelNotRestored, retryAvailable: false, serviceRestartAvailable: true);
        }

        private void ShowRestartRequired(UpdateMarker? marker)
        {
            var installed = coordinator.Installed.ReleaseVersion;
            var text = UpdateRecovery.RebootMessage(coordinator.Options, marker, installed);
            ShowFailure(text, retryAvailable: false, serviceRestartAvailable: text == UpdateTexts.RestartServiceBeforeReboot);
        }

        private void RefreshHeader()
        {
            var installed = coordinator.Installed;
            InstalledText.Text = UpdateTexts.InstalledVersion(installed.ReleaseVersion);
            BuildText.Text = UpdateTexts.BuildLine(InstalledRelease.ExeVersion());
            RefreshSourceBlock();
        }

        /// <summary>D3/D8: shows the effective source, its origin priority and the last result.</summary>
        private void RefreshSourceBlock()
        {
            var source = coordinator.ReloadSource();
            GitHubPreference.IsChecked = source.PreferGitHub;
            SourceNameText.Text = source.DisplayName;
            SourceUrlText.Text = source.ManifestUri.ToString();
            SourceChannelText.Text = string.Format(UpdateTexts.SourceChannelLine,
                coordinator.Options.Channel.ToUpperInvariant());
            SourceOriginKindText.Text = source.KindText;
            ResetSourceButton.Visibility = source.IsOfficial ? Visibility.Collapsed : Visibility.Visible;
            var last = coordinator.LastCheck;
            CheckedText.Text = last == null ? "" : UpdateTexts.CheckedAt(last.CheckedAt);
            var sourceBusy = last?.IsSourceBusy(source) == true;
            LastResultText.Text = coordinator.LastResultText();
            var checkLabel = sourceBusy ? UpdateTexts.SourceRetryButton : UpdateTexts.CheckNowButton;
            CheckButton.Content = checkLabel;
            AutomationProperties.SetName(CheckButton, checkLabel);
            var failed = last?.Outcome is UpdateLastCheck.OutcomeFailed or UpdateLastCheck.OutcomePartial;
            LastResultText.Foreground = failed
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0x2A, 0x35))
                : (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush");
            AutomationProperties.SetName(SourceCard,
                $"Источник обновлений. {source.DisplayName}. Адрес манифеста {source.ManifestUri}. " +
                $"Канал {coordinator.Options.Channel}.");
        }

        private void GitHubPreference_Click(object sender, RoutedEventArgs e)
        {
            if (installing || closing)
            {
                GitHubPreference.IsChecked = coordinator.CurrentSource.PreferGitHub;
                return;
            }
            var wasActive = coordinator.CheckGate.IsBusy || downloadCancellation != null;
            try
            {
                coordinator.SaveGitHubPreference(GitHubPreference.IsChecked == true);
                Interlocked.Increment(ref preferenceRevision);
                checkCancellation?.Cancel();
                downloadCancellation?.Cancel();
                ClearOffer();
                RefreshHeader();
                if (coordinator.CheckGate.IsBusy) SetCheckEnabled(false);
                StatusText.Text = wasActive ? "Проверка или загрузка отменена после смены источника." : "";
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
                or System.Security.SecurityException or InvalidOperationException)
            {
                GitHubPreference.IsChecked = coordinator.CurrentSource.PreferGitHub;
                StatusText.Text = "Не удалось сохранить настройку обновлений.";
            }
        }

        private async void ChangeSourceButton_Click(object sender, RoutedEventArgs e)
        {
            if (installing) return;
            var window = new UpdateSourceWindow(coordinator) { Owner = this };
            if (window.ShowDialog() != true) return;
            RefreshHeader();
            // 04-UX §3.3: after saving a source one check runs without downloading anything.
            await RunCheckAsync(manual: true);
        }

        private async void ResetSourceButton_Click(object sender, RoutedEventArgs e)
        {
            if (installing) return;
            if (!UpdateDialog.Confirm(this, UpdateTexts.SourceResetTitle, UpdateTexts.SourceResetMessage,
                    UpdateTexts.SourceResetAccept, UpdateTexts.CancelButton, defaultAccept: false))
                return;
            try { coordinator.SaveOfficialSource(); }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                StatusText.Text = "Не удалось сохранить источник. Проверьте права на запись в реестр.";
                return;
            }
            RefreshHeader();
            await RunCheckAsync(manual: true);
        }

        private async void CheckButton_Click(object sender, RoutedEventArgs e)
        {
            if (installing || restartRequired) return;
            await RunCheckAsync(manual: true);
        }

        private async Task RunCheckAsync(bool manual)
        {
            if (installing || restartRequired || closing || coordinator.IsInstallOperationInProgress ||
                checkCancellation != null || downloadCancellation != null) return;
            if (coordinator.CheckGate.IsBusy)
            {
                // A background/manual check is already running: stay single-flight and show it.
                ShowChecking();
                return;
            }
            SetCheckEnabled(false);
            ClearOffer();
            Progress.Visibility = Visibility.Collapsed;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            HideErrorActions();
            LastResultText.Text = UpdateTexts.Checking;
            StatusText.Text = "";
            var revision = preferenceRevision;
            try
            {
                checkCancellation = new CancellationTokenSource();
                CancelDownloadButton.Content = "Отменить проверку";
                CancelDownloadButton.Visibility = Visibility.Visible;
                var token = checkCancellation.Token;
                var result = await coordinator.CheckAsync(token, message => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!windowClosed && !token.IsCancellationRequested && coordinator.CheckGate.IsBusy)
                        LastResultText.Text = message;
                })));
                if (windowClosed || revision != preferenceRevision) return;
                RefreshHeader();
                if (result.Status == UpdateCheckStatus.Busy)
                {
                    if (coordinator.CheckGate.IsBusy) ShowChecking();
                    return;
                }
                switch (result.Status)
                {
                    case UpdateCheckStatus.UpdateAvailable:
                        if (coordinator.CurrentOffer?.Candidate != result.Candidate || result.Candidate == null) break;
                        ShowAvailable(result.Candidate);
                        if (ShouldAutoScroll(manual, result.Status)) ScrollOfferIntoView();
                        break;
                    case UpdateCheckStatus.UpToDate:
                        candidate = null;
                        // Non-blocking feedback in the existing status line; the viewport stays put.
                        StatusText.Text = manual ? "Нет доступных обновлений." : "";
                        break;
                    default:
                        candidate = null;
                        // A check error never opens the install/error card and never changes
                        // the source: recovery is available from the source block buttons.
                        StatusText.Text = "";
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                if (!windowClosed && revision == preferenceRevision)
                    LastResultText.Text = UpdateTexts.SourceCheckCancelled;
            }
            catch (Exception error)
            {
                UpdateLog.Error("check failed", error);
                if (!windowClosed && revision == preferenceRevision)
                    LastResultText.Text = UpdateTexts.SourceCheckFailed;
            }
            finally
            {
                checkCancellation?.Dispose();
                checkCancellation = null;
                if (!windowClosed && !closing && !installFlowActive && downloadCancellation == null)
                {
                    CancelDownloadButton.Content = "Отменить загрузку";
                    CancelDownloadButton.Visibility = Visibility.Collapsed;
                    SetCheckEnabled(true);
                }
            }
        }

        private void ShowAvailable(UpdateCandidate value)
        {
            DetailsButton.IsEnabled = true;
            HideErrorActions();
            HideBlockCallout();
            AvailableCard.Visibility = Visibility.Visible;
            DisplayOfferDetails(value);
            DownloadedFromText.Visibility = Visibility.Collapsed;
            ImportantText.Visibility = Visibility.Collapsed;
            InstallButton.Visibility = Visibility.Visible;
            StatusText.Text = "";
        }

        private void DisplayOfferDetails(UpdateCandidate value)
        {
            candidate = value;
            AvailableText.Text = UpdateTexts.Available(value.Windows.ProductVersion);
            MetaText.Text = UpdateTexts.Meta(value.Artifact.Size, value.Payload.GeneratedAt);
            FoundOnText.Text = UpdateTexts.FoundAt(value.FoundAt);
            var notes = value.Windows.NotesRu ?? "";
            if (value.InstalledReleaseRevoked)
                notes = UpdateTexts.InstalledReleaseRevokedNote + (notes.Length > 0 ? "\n" + notes : "");
            NotesText.Text = notes;
            NotesText.Visibility = string.IsNullOrWhiteSpace(notes) ? Visibility.Collapsed : Visibility.Visible;
            InstallButton.Content = UpdateTexts.UpdateButton(value.Windows.ProductVersion);
        }

        private void ShowBlockCallout(UpdateBlockInfo blocker, UpdateCandidate selected, bool packageCached)
        {
            activeBlock = blocker;
            BlockTitleText.Text = blocker.Title;
            BlockReasonText.Text = blocker.Reason;
            BlockStepText.Text = blocker.Step;
            if (packageCached)
            {
                BlockCacheNoteText.Text =
                    $"Скачанный пакет {selected.Windows.ProductVersion} сохранён в кэше — повторная загрузка не потребуется.";
                BlockCacheNoteText.Visibility = Visibility.Visible;
            }
            else
            {
                BlockCacheNoteText.Text = "";
                BlockCacheNoteText.Visibility = Visibility.Collapsed;
            }
            if (!string.IsNullOrWhiteSpace(blocker.NavLabel))
            {
                BlockNavigateButton.Content = blocker.NavLabel;
                BlockNavigateButton.Visibility = Visibility.Visible;
            }
            else
            {
                BlockNavigateButton.Content = "";
                BlockNavigateButton.Visibility = Visibility.Collapsed;
            }
            BlockOpenLogButton.Visibility = blocker.OpenLogAction ? Visibility.Visible : Visibility.Collapsed;
            BlockActionsPanel.Visibility = BlockNavigateButton.Visibility == Visibility.Visible ||
                                           BlockOpenLogButton.Visibility == Visibility.Visible
                ? Visibility.Visible
                : Visibility.Collapsed;
            BlockCallout.Visibility = Visibility.Visible;
            AvailableCard.Visibility = Visibility.Visible;
            InstallButton.Content = UpdateTexts.UpdateButton(selected.Windows.ProductVersion);
            InstallButton.Visibility = Visibility.Visible;
            StatusText.Text = "";
            ScrollOfferIntoView();
        }

        private void HideBlockCallout()
        {
            activeBlock = null;
            BlockCallout.Visibility = Visibility.Collapsed;
            BlockTitleText.Text = "";
            BlockReasonText.Text = "";
            BlockStepText.Text = "";
            BlockCacheNoteText.Text = "";
            BlockCacheNoteText.Visibility = Visibility.Collapsed;
            BlockNavigateButton.Content = "";
            BlockNavigateButton.Visibility = Visibility.Collapsed;
            BlockOpenLogButton.Visibility = Visibility.Collapsed;
            BlockActionsPanel.Visibility = Visibility.Collapsed;
        }

        private void RefreshLiveBlocker()
        {
            if (!BlockCallout.IsVisible || activeBlock == null || installing || installFlowActive || candidate == null)
                return;
            if (activeBlock.Code is UpdateBlockCode.UacCancelled or UpdateBlockCode.ElevatedFailed)
                return;
            var current = DiagnosePreInstallBlocker(
                model, ResolveAdminPanel(), coordinator.Options,
                coordinator.Preflight, candidate, candidate.Windows.ProductVersion);
            if (current == null)
                HideBlockCallout();
            else if (current != activeBlock)
                ShowBlockCallout(current, candidate, BlockCacheNoteText.Visibility == Visibility.Visible);
        }

        private async void BlockNavigateButton_Click(object sender, RoutedEventArgs e)
        {
            if (activeBlock is not { } blocker || installing) return;
            if (Owner is MainWindow main)
            {
                Close();
                await main.NavigateToUpdateBlockerAsync(blocker);
                return;
            }
            if (blocker.NavigateToVps && ResolveAdminPanel() is { } panel)
            {
                panel.FocusBlocker(blocker);
                Close();
            }
        }

        private void DetailsButton_Click(object sender, RoutedEventArgs e)
        {
            if (candidate is not { } value) return;
            var kind = value.Artifact.Kind == "msp" ? "небольшое обновление" : "полный установщик";
            var text = $"{UpdateTexts.Available(value.Windows.ProductVersion)}\n" +
                       $"Размер {UpdateTexts.FormatSize(value.Artifact.Size)}\n" +
                       $"Дата {value.Payload.GeneratedAt.ToLocalTime():d MMMM yyyy}\n" +
                       $"Тип: {kind}\n" +
                       UpdateTexts.InstalledVersion(coordinator.Installed.ReleaseVersion) + "\n" +
                       UpdateTexts.FoundAt(value.FoundAt) + ".";
            if (!string.IsNullOrWhiteSpace(value.Windows.NotesRu)) text += "\n\n" + value.Windows.NotesRu;
            UpdateDialog.Info(this, $"Что нового в {value.Windows.ProductVersion}", text, "Закрыть");
        }

        private void InstallButton_Click(object sender, RoutedEventArgs e)
        {
            if (candidate is not { } selected) return;
            installFlowTask = BeginInstallFlowAsync(selected);
        }

        private bool IsSameCurrentOffer(UpdateOfferContext expected)
        {
            var current = coordinator.CurrentOffer;
            if (current == null) return false;
            var actual = UpdateOfferContext.Windows(current.Candidate, coordinator.Installed,
                coordinator.CurrentSource, coordinator.Options.Channel);
            return string.Equals(actual.Key, expected.Key, StringComparison.Ordinal);
        }

        /// <summary>
        /// The single install flow for the settings page and the in-app card. It takes the
        /// operation gate synchronously after the user's confirmation and before the first
        /// await; all later duplicate entries are refused until completion, failure or safe
        /// cancellation.
        /// </summary>
        private async Task BeginInstallFlowAsync(UpdateCandidate selected, bool alreadyConfirmed = false, bool cachedConsent = false)
        {
            if (windowClosed || closing) return;
            if (installFlowActive || installing || downloadCancellation != null)
            {
                UpdateLog.Info("begin install skipped: install flow already active in window");
                return;
            }
            if (restartRequired)
            {
                UpdateLog.Warn("begin install blocked: reboot required");
                ShowRestartRequired(UpdateMarkerStore.Read(coordinator.Options));
                return;
            }
            if (coordinator.IsInstallOperationInProgress)
            {
                UpdateLog.Warn("begin install blocked: another install operation is in progress");
                ShowBlockCallout(UpdateBlockInfo.OperationInProgress(selected.Windows.ProductVersion), selected,
                    package != null || cachedConsent);
                return;
            }
            var shown = UpdateOfferContext.Windows(selected,
                coordinator.Installed, coordinator.CurrentSource, coordinator.Options.Channel);
            if (!alreadyConfirmed && coordinator.CurrentOffer is { } refreshed &&
                shown.IsSameSiteOfferOnGitHub(refreshed.Context))
            {
                selected = refreshed.Candidate;
                DisplayOfferDetails(selected);
                shown = refreshed.Context;
            }
            if (!IsSameCurrentOffer(shown))
            {
                UpdateLog.Warn("begin install stopped: offer context changed before start");
                StatusText.Text = UpdateTexts.OfferChanged;
                return;
            }
            installFlowActive = true;
            try
            {
                var expected = UpdateOfferContext.Windows(selected, coordinator.Installed,
                    coordinator.CurrentSource, coordinator.Options.Channel);
                var preBlocker = DiagnosePreInstallBlocker(
                    model, ResolveAdminPanel(), coordinator.Options,
                    coordinator.Preflight, selected, selected.Windows.ProductVersion);
                if (preBlocker != null)
                {
                    var cachedOnBlock = package != null || cachedConsent ||
                        (UpdatePackageCache.HasExpectedFileSize(selected, coordinator.Options) &&
                         await UpdatePackageCache.IsUsableAsync(selected, coordinator.Options));
                    if (windowClosed) return;
                    UpdateLog.Warn($"update blocked before start: {preBlocker.LogSummary} cached={cachedOnBlock}");
                    ShowBlockCallout(preBlocker, selected, cachedOnBlock);
                    return;
                }
                HideBlockCallout();

                if (!alreadyConfirmed)
                {
                    // The retained error card stays visible until the user really starts a new
                    // attempt: cancelling the confirmation must not erase the 1602/1603 state.
                    // Cache probe: existence/size are cheap metadata; only a file of the signed
                    // size is hashed, off the UI thread. Without such a file there is no await
                    // and the dialog opens synchronously.
                    var packageCached = false;
                    if (UpdatePackageCache.HasExpectedFileSize(selected, coordinator.Options))
                        packageCached = await UpdatePackageCache.IsUsableAsync(selected, coordinator.Options);
                    // L-1: the window may have been closed while SHA-256 ran off the UI thread.
                    // The offer is unchanged by that, so the window's own lifetime is the
                    // deciding signal: never open a dialog/start an operation for a closed owner.
                    if (windowClosed) return;
                    if (!IsSameCurrentOffer(expected))
                    {
                        UpdateLog.Warn("begin install stopped after cache probe: offer context changed");
                        StatusText.Text = UpdateTexts.OfferChanged;
                        return;
                    }
                    cachedConsent = packageCached;
                    var pendingReboot = InstalledRelease.PendingReboot(coordinator.Options);
                    if (!UpdateDialog.ConfirmInstall(this, UpdateTexts.ConfirmTitle(selected.Windows.ProductVersion),
                            UpdateTexts.ConfirmMessage(selected.Artifact.Size, pendingReboot, packageCached),
                            UpdateTexts.ConfirmAcceptFor(packageCached), UpdateTexts.CancelButton))
                        return;
                    if (windowClosed) return;
                }
                if (windowClosed) return;
                if (!IsSameCurrentOffer(expected))
                {
                    UpdateLog.Warn("begin install stopped after confirmation: offer context changed");
                    StatusText.Text = UpdateTexts.OfferChanged;
                    return;
                }

                var blockerAfterConfirm = DiagnosePreInstallBlocker(
                    model, ResolveAdminPanel(), coordinator.Options,
                    coordinator.Preflight, selected, selected.Windows.ProductVersion);
                if (blockerAfterConfirm != null)
                {
                    UpdateLog.Warn($"update blocked after confirmation: {blockerAfterConfirm.LogSummary} cached={cachedConsent}");
                    ShowBlockCallout(blockerAfterConfirm, selected, cachedConsent || package != null);
                    return;
                }

                if (!coordinator.TryBeginInstallOperation())
                {
                    UpdateLog.Warn("begin install blocked: TryBeginInstallOperation returned false");
                    ShowBlockCallout(UpdateBlockInfo.OperationInProgress(selected.Windows.ProductVersion), selected,
                        cachedConsent || package != null);
                    return;
                }
                operationHeld = true;
                // A fresh attempt supersedes the retained one; the marker is rewritten by Launch.
                HideErrorActions();
                downloadCancellation = new CancellationTokenSource();
                var token = downloadCancellation.Token;
                InstallButton.Visibility = Visibility.Collapsed;
                DetailsButton.IsEnabled = false;
                SetCheckEnabled(false);
                Progress.Visibility = Visibility.Visible;
                Progress.IsIndeterminate = false;
                Progress.Value = 0;
                CancelDownloadButton.Visibility = Visibility.Visible;
                StatusText.Text = UpdateTexts.Downloading(0, selected.Artifact.Size);
                try
                {
                    if (windowClosed) return;
                    if (!IsSameCurrentOffer(expected))
                        throw new UpdateFailure("UPD_OFFER_CHANGED", UpdateTexts.OfferChanged);
                    var progress = new Progress<UpdateDownloadProgress>(value =>
                    {
                        if (value.Total > 0) Progress.Value = Math.Min(100, value.Received * 100.0 / value.Total);
                        if (!windowClosed && !token.IsCancellationRequested)
                            StatusText.Text = value.Message ?? UpdateTexts.Downloading(value.Received, value.Total);
                    });
                    while (true)
                    {
                        try
                        {
                            // cachedConsent ("Установить") covers installing the already verified
                            // package only. The downloader repeats the complete size+SHA256 cache
                            // check at the operation and refuses the network when it is gone.
                            package = await coordinator.DownloadAsync(selected, progress, token,
                                allowNetworkDownload: !cachedConsent);
                            if (windowClosed) { package = null; return; }
                            break;
                        }
                        catch (UpdateFailure cacheLost) when (cachedConsent &&
                            cacheLost.WireCode == UpdatePackageCache.LostWireCode)
                        {
                            package = null;
                            // L-1: the close happened while the downloader re-hashed the
                            // cached file. A closed window must not open the re-confirmation
                            // dialog (its Owner would be a closed window).
                            if (windowClosed) return;
                            // The package disappeared after a consent to install only: never
                            // download it without a new explicit confirmation.
                            Progress.Visibility = Visibility.Collapsed;
                            CancelDownloadButton.Visibility = Visibility.Collapsed;
                            StatusText.Text = "";
                            var pendingReboot = InstalledRelease.PendingReboot(coordinator.Options);
                            var downloadAccepted = UpdateDialog.ConfirmInstall(this,
                                UpdateTexts.ConfirmTitle(selected.Windows.ProductVersion),
                                UpdateTexts.ConfirmMessage(selected.Artifact.Size, pendingReboot,
                                    packageCached: false),
                                UpdateTexts.ConfirmAccept, UpdateTexts.CancelButton);
                            if (!downloadAccepted)
                            {
                                StatusText.Text = UpdateTexts.PackageCacheLost;
                                ResetDownloadUi(selected);
                                return;
                            }
                            if (windowClosed) return;
                            if (!IsSameCurrentOffer(expected))
                                throw new UpdateFailure("UPD_OFFER_CHANGED", UpdateTexts.OfferChanged);
                            cachedConsent = false;
                            Progress.Visibility = Visibility.Visible;
                            Progress.IsIndeterminate = false;
                            Progress.Value = 0;
                            CancelDownloadButton.Visibility = Visibility.Visible;
                            StatusText.Text = UpdateTexts.Downloading(0, selected.Artifact.Size);
                        }
                    }
                    CancelDownloadButton.Visibility = Visibility.Collapsed;
                    Progress.IsIndeterminate = true;
                    StatusText.Text = UpdateTexts.Verifying;
                    var verifiedPackage = package;
                    await Task.Run(() => coordinator.VerifyDownloadedPackage(selected, verifiedPackage, token));
                    token.ThrowIfCancellationRequested();
                    if (windowClosed) { package = null; return; }
                    ShowDownloadedFrom(verifiedPackage);
                    Progress.IsIndeterminate = false;
                    Progress.Value = 100;
                    // B5: the signed manifest / applicability / revocation state is checked
                    // again right before the verified bytes (including a cached package) may
                    // reach the installer. A changed offer, revocation or expiry aborts safely.
                    var authorized = await RevalidateBeforeInstallerAsync(expected, selected, verifiedPackage, token);
                    if (authorized == null)
                    {
                        package = null;
                        if (windowClosed) return;
                        ResetDownloadUi(selected);
                        if (!IsSameCurrentOffer(expected)) ClearOffer();
                        return;
                    }
                    if (windowClosed) { package = null; return; }
                    if (authorized != selected)
                    {
                        selected = authorized;
                        DisplayOfferDetails(selected);
                        verifiedPackage = verifiedPackage with { Authorization = authorized };
                    }
                    await InstallAsync(selected, verifiedPackage, token);
                }
                catch (OperationCanceledException)
                {
                    package = null;
                    if (windowClosed) return;
                    StatusText.Text = "Загрузка отменена.";
                    ResetDownloadUi(selected);
                }
                catch (UpdateFailure failure)
                {
                    package = null;
                    UpdateLog.Warn($"update stopped {failure.WireCode}: {failure.Message}");
                    if (windowClosed) return;
                    ResetDownloadUi(selected);
                    ShowFailure(failure.UserText);
                }
                catch (Exception error)
                {
                    package = null;
                    UpdateLog.Error("update failed", error);
                    if (windowClosed) return;
                    ResetDownloadUi(selected);
                    ShowFailure(UpdateTexts.Authenticity);
                }
                finally
                {
                    downloadCancellation?.Dispose();
                    downloadCancellation = null;
                    if (operationHeld)
                    {
                        operationHeld = false;
                        coordinator.EndInstallOperation();
                    }
                }
            }
            finally
            {
                installFlowActive = false;
            }
        }

        private void ShowDownloadedFrom(DownloadedPackage downloaded)
        {
            DownloadedFromText.Text = UpdateTexts.DownloadedFrom(downloaded.DownloadedFrom);
            DownloadedFromText.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Re-fetches and verifies metadata immediately before installer hand-off. A
        /// same-package site fallback has already fetched its manifest for this attempt.
        /// </summary>
        private async Task<UpdateCandidate?> RevalidateBeforeInstallerAsync(UpdateOfferContext expected, UpdateCandidate selected,
            DownloadedPackage downloaded, CancellationToken token)
        {
            if (selected.FoundAt == UpdateDeliverySource.GitHub &&
                downloaded.Authorization is { FoundAt: UpdateDeliverySource.Site } authorization)
                return coordinator.PromoteVerifiedFallback(expected, selected, authorization, token);

            revalidatingForInstall = true;
            try
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    while (coordinator.CheckGate.IsBusy)
                    {
                        await Task.Delay(100, token);
                        if (windowClosed) return null;
                    }
                    if (windowClosed) return null;
                    var result = await coordinator.CheckAsync(token);
                    if (windowClosed) return null;
                    if (result.Status == UpdateCheckStatus.Busy) continue;
                    if (result.Status != UpdateCheckStatus.UpdateAvailable || result.Candidate is not { } fresh)
                    {
                        UpdateLog.Warn($"pre-install revalidation stopped status={result.Status} " +
                                       $"code={result.Failure?.WireCode ?? "OK"}");
                        StatusText.Text = result.Failure?.UserText ?? UpdateTexts.Stale;
                        return null;
                    }
                    if (!coordinator.AcceptsInstallRecheck(expected, fresh, token))
                    {
                        UpdateLog.Warn("pre-install revalidation: offer context changed; installation refused");
                        StatusText.Text = UpdateTexts.OfferChanged;
                        return null;
                    }
                    return fresh;
                }
                if (windowClosed) return null;
                StatusText.Text = "Не удалось подтвердить актуальность обновления. Повторите попытку.";
                return null;
            }
            finally
            {
                revalidatingForInstall = false;
            }
        }

        private void ResetDownloadUi(UpdateCandidate selected)
        {
            Progress.Visibility = Visibility.Collapsed;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            if (!coordinator.CanUseCandidate(selected, default))
            {
                ClearOffer();
                SetCheckEnabled(true);
                return;
            }
            InstallButton.Visibility = Visibility.Visible;
            InstallButton.Content = UpdateTexts.UpdateButton(selected.Windows.ProductVersion);
            InstallButton.IsEnabled = true;
            DetailsButton.IsEnabled = true;
            SetCheckEnabled(true);
        }

        internal static UpdateBlockInfo? DiagnosePreInstallBlocker(
            MainViewModel model,
            AdminPanel? adminPanel,
            UpdateOptions options,
            UpdatePreflight? preflight = null,
            UpdateCandidate? candidate = null,
            string? targetVersion = null,
            InstallApprovalContext? approval = null)
        {
            var serviceReason = approval == null
                ? UpdateRecovery.ServiceStartBlockReason(options)
                : UpdateRecovery.InstallApprovalBlockReason(options, approval, targetVersion,
                    markerValidatedByHelper: options.UserCache);
            if (serviceReason != null)
                return UpdateBlockInfo.ServiceBlock(serviceReason);

            if (adminPanel?.DiagnoseUpdateBlocker(targetVersion) is { } adminBlocker)
                return adminBlocker;

            if (model.IsBusyForUpdate)
                return UpdateBlockInfo.VpnBusy(targetVersion);

            if (model.NeedsCloseConfirmation || model.HasUnsavedChanges)
                return UpdateBlockInfo.VpnDirty(targetVersion);

            if (preflight != null)
            {
                var others = preflight.FindOtherSessionInstances();
                foreach (var other in others)
                {
                    if (approval != null && other.ProcessId == approval.OwnerPid) continue;
                    return UpdateBlockInfo.SecondSession(other.User, targetVersion);
                }

                if (candidate != null)
                {
                    var space = preflight.CheckFreeSpace(candidate);
                    if (!space.Ok)
                        return UpdateBlockInfo.LowSpace(space.Required, space.Available, targetVersion);
                }
            }

            return null;
        }

        internal static string? CloseBlockReason(MainViewModel model, bool adminBlocked)
        {
            if (adminBlocked)
                return "Завершите операцию управления VPS и сохраните изменения перед обновлением.";
            if (model.IsBusyForUpdate)
                return "Дождитесь завершения изменения конфигурации.";
            if (model.NeedsCloseConfirmation || model.HasUnsavedChanges)
                return "Сохраните изменения в MIGA перед обновлением.";
            return null;
        }

        private async Task InstallAsync(UpdateCandidate selected, DownloadedPackage downloaded, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (windowClosed || !coordinator.CanUseCandidate(selected, token)) return;
            var authorization = downloaded.Authorization ?? selected;
            var targetVersion = selected.Windows.ProductVersion;
            if (UpdateRecovery.ServiceStartBlockReason(coordinator.Options) is { } reason)
            {
                UpdateLog.Warn($"install blocked before launch: service_start_block reason=\"{reason}\"");
                ClearOffer();
                Progress.Visibility = Visibility.Collapsed;
                SetCheckEnabled(true);
                ShowFailure(reason, retryAvailable: false);
                return;
            }
            var others = coordinator.Preflight.FindOtherSessionInstances();
            if (others.Count > 0)
            {
                var blocker = UpdateBlockInfo.SecondSession(others[0].User, targetVersion);
                UpdateLog.Warn($"install blocked after verify: {blocker.LogSummary} cached=true");
                ResetDownloadUi(selected);
                ShowBlockCallout(blocker, selected, packageCached: true);
                return;
            }

            if (ResolveAdminPanel()?.DiagnoseUpdateBlocker(targetVersion) is { } adminPreBlocker)
            {
                UpdateLog.Warn($"install blocked after verify: {adminPreBlocker.LogSummary} cached=true");
                ResetDownloadUi(selected);
                ShowBlockCallout(adminPreBlocker, selected, packageCached: true);
                return;
            }

            if (model.IsBusyForUpdate)
            {
                var busyBlocker = UpdateBlockInfo.VpnBusy(targetVersion);
                UpdateLog.Warn($"install blocked after verify: {busyBlocker.LogSummary} cached=true");
                ResetDownloadUi(selected);
                ShowBlockCallout(busyBlocker, selected, packageCached: true);
                return;
            }

            if (model.CanInteractWithConfiguration && model.HasUnsavedChanges)
            {
                if (!UpdateDialog.Confirm(this, "Неприменённые изменения", UpdateTexts.UnsavedChanges,
                        UpdateTexts.ApplyChangesButton, UpdateTexts.CancelButton))
                {
                    var vpnBlocker = UpdateBlockInfo.VpnDirty(targetVersion);
                    UpdateLog.Warn($"install blocked after verify: user declined applying VPN changes ({vpnBlocker.LogSummary}) cached=true");
                    ResetDownloadUi(selected);
                    ShowBlockCallout(vpnBlocker, selected, packageCached: true);
                    return;
                }
                var applied = await model.SaveAndApplyConfigurationAsync();
                token.ThrowIfCancellationRequested();
                if (windowClosed) return;
                if (!applied)
                {
                    var vpnBlocker = UpdateBlockInfo.VpnDirty(targetVersion);
                    UpdateLog.Warn($"install blocked after verify: applying VPN changes failed ({vpnBlocker.LogSummary}) cached=true");
                    ResetDownloadUi(selected);
                    ShowBlockCallout(vpnBlocker, selected, packageCached: true);
                    return;
                }
            }

            if (DiagnosePreInstallBlocker(model, ResolveAdminPanel(), coordinator.Options,
                    coordinator.Preflight, selected, targetVersion) is { } preInstallBlocker)
            {
                UpdateLog.Warn($"install blocked after verify: {preInstallBlocker.LogSummary} cached=true");
                ResetDownloadUi(selected);
                ShowBlockCallout(preInstallBlocker, selected, packageCached: true);
                return;
            }

            token.ThrowIfCancellationRequested();
            installing = true;
            SetCheckEnabled(false);
            DetailsButton.IsEnabled = false;
            InstallButton.Visibility = Visibility.Collapsed;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            HideBlockCallout();
            Progress.IsIndeterminate = true;
            Progress.Visibility = Visibility.Visible;
            StatusText.Text = UpdateTexts.Installing;
            InstallNote.Visibility = Visibility.Visible;
            CloseButton.Visibility = Visibility.Collapsed;

            if (coordinator.Options.UserCache)
            {
                UpdateBlockInfo? lateBlocker = null;
                try
                {
                    var startResult = await ElevatedUpdate.StartAsync(authorization, downloaded, approval =>
                    {
                        if (!coordinator.CanUseCandidate(selected, token)) return false;
                        lateBlocker = DiagnosePreInstallBlocker(
                            model, ResolveAdminPanel(), coordinator.Options,
                            coordinator.Preflight, candidate: null, targetVersion, approval);
                        if (lateBlocker != null)
                        {
                            UpdateLog.Warn($"elevated pre-close guard blocked: {lateBlocker.LogSummary} helper_pid={approval.OwnerPid} cached=true");
                            return false;
                        }
                        return true;
                    });
                    if (windowClosed)
                    {
                        startResult.ShutdownAcknowledgement?.Dispose();
                        return;
                    }
                    if (startResult.Started)
                    {
                        var elevatedApp = Application.Current as App;
                        if (!coordinator.CanUseCandidate(selected, token) || (startResult.ShutdownAcknowledgement != null && elevatedApp == null))
                        {
                            startResult.ShutdownAcknowledgement?.Dispose();
                            FinishInstallFailure(selected, UpdateTexts.Cancelled(coordinator.Installed.ReleaseVersion));
                            return;
                        }
                        try
                        {
                            elevatedApp?.SetElevatedAcknowledgementOnExit(startResult.ShutdownAcknowledgement);
                            CloseForUpdate();
                        }
                        catch
                        {
                            elevatedApp?.SetElevatedAcknowledgementOnExit(null);
                            startResult.ShutdownAcknowledgement?.Dispose();
                            throw;
                        }
                        return;
                    }
                    if (startResult.Reason == ElevatedFailureReason.RestartRequired)
                    {
                        restartRequired = true;
                        FinishInstallFailure(selected, UpdateTexts.RebootRequired, retryAvailable: false);
                        return;
                    }
                    if (lateBlocker != null)
                    {
                        RestoreBlockedInstallUi(selected, lateBlocker, packageCached: true);
                        return;
                    }
                    var detail = startResult.Detail ?? ElevatedUpdate.DescribeFailure(startResult.Reason);
                    var elevatedBlocker = UpdateBlockInfo.ElevatedFailed(
                        coordinator.Installed.ReleaseVersion, targetVersion, detail);
                    UpdateLog.Warn($"elevated helper refused install: {elevatedBlocker.LogSummary} helper_reason={startResult.Reason} cached=true");
                    RestoreBlockedInstallUi(selected, elevatedBlocker, packageCached: true);
                    return;
                }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
                {
                    var uacBlocker = UpdateBlockInfo.UacCancelled(coordinator.Installed.ReleaseVersion, targetVersion);
                    UpdateLog.Warn($"install cancelled by UAC (win32=1223): {uacBlocker.LogSummary} cached=true");
                    if (!windowClosed) RestoreBlockedInstallUi(selected, uacBlocker, packageCached: true);
                    return;
                }
                catch (Exception error)
                {
                    UpdateLog.Warn($"Installation helper failed: {error.GetType().Name}: {error.Message}");
                    var elevatedBlocker = UpdateBlockInfo.ElevatedFailed(
                        coordinator.Installed.ReleaseVersion, targetVersion);
                    if (!windowClosed) RestoreBlockedInstallUi(selected, elevatedBlocker, packageCached: true);
                    return;
                }
            }

            InstallLaunchResult result;
            try
            {
                coordinator.BackupConfiguration(coordinator.Installed.ReleaseVersion, selected.Windows.ProductVersion);
                result = await Task.Run(() =>
                    coordinator.Installer.Install(downloaded, authorization, coordinator.Installed,
                        () => coordinator.CanUseCandidate(selected, token)));
            }
            catch (UpdateFailure failure)
            {
                UpdateLog.Warn($"pre-install step failed {failure.WireCode}: {failure.Message}");
                FinishInstallFailure(selected, failure.UserText);
                return;
            }
            catch (Exception error)
            {
                UpdateLog.Error("pre-install step failed", error);
                FinishInstallFailure(selected, UpdateTexts.InstallFailed(coordinator.Installed.ReleaseVersion));
                return;
            }

            if (windowClosed)
            {
                if (result.Outcome == InstallLaunchOutcome.Handshake) await AbortWaitingInstallAsync(result);
                return;
            }
            if (result.Outcome == InstallLaunchOutcome.Handshake)
            {
                // Recheck immediately before the GUI exits: another session or unsaved
                // configuration appearing after the first preflight must abort cleanly.
                var lateBlock = result.RecoveryHostIsRunning()
                    ? DiagnosePreInstallBlocker(model, ResolveAdminPanel(), coordinator.Options,
                        coordinator.Preflight, candidate: null, targetVersion, result.ApprovalContext)
                    : UpdateBlockInfo.ServiceBlock(UpdateRecovery.WaitForUpdate);
                if (lateBlock != null)
                {
                    UpdateLog.Warn($"late pre-close guard blocked: {lateBlock.LogSummary} cached=true");
                    await AbortWaitingInstallAsync(result);
                    RestoreBlockedInstallUi(selected, lateBlock, packageCached: true);
                    return;
                }
                if (!coordinator.CanUseCandidate(selected, token) || Application.Current is not App app)
                {
                    await AbortWaitingInstallAsync(result);
                    if (!windowClosed) FinishInstallFailure(selected, UpdateTexts.Cancelled(coordinator.Installed.ReleaseVersion));
                    return;
                }
                UpdateLog.Info("handshake complete; closing the GUI for the installer");
                try
                {
                    app.SetUpdateApprovalOnExit(coordinator.Installer, result, targetVersion);
                    CloseForUpdate();
                }
                catch
                {
                    app.SetUpdateApprovalOnExit(coordinator.Installer, null, targetVersion);
                    await AbortWaitingInstallAsync(result);
                    throw;
                }
                return;
            }

            UpdateLog.Warn($"install launch failed outcome={result.Outcome} exit={result.ExitCode} " +
                           $"code={result.Failure?.WireCode}; marker keeps installer_exit_code={result.ExitCode}");
            // 3010/1641 is not a retryable failure: the files are installed and a reboot is
            // pending, so showing «Повторить обновление» would run the installer again.
            var rebootRequired = result.ExitCode is 3010 or 1641 ||
                                 result.Failure?.WireCode == "UPD_INSTALL_REBOOT_REQUIRED";
            restartRequired = rebootRequired;
            FinishInstallFailure(selected,
                result.Failure?.UserText ?? UpdateTexts.InstallFailed(coordinator.Installed.ReleaseVersion),
                retryAvailable: !rebootRequired,
                retainedAttempt: UpdateMarkerStore.OffersRetry(UpdateMarkerStore.Read(coordinator.Options),
                    coordinator.Installed.ReleaseVersion));
        }

        private Task AbortWaitingInstallAsync(InstallLaunchResult result) =>
            Task.Run(() => coordinator.Installer.CancelWaitingInstall(result));

        private void RestoreBlockedInstallUi(UpdateCandidate selected, UpdateBlockInfo blocker, bool packageCached)
        {
            installing = false;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            InstallNote.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
            ResetDownloadUi(selected);
            ShowBlockCallout(blocker, selected, packageCached);
        }

        /// <summary>
        /// Restores the actionable error state: the text plus «Повторить обновление» (same
        /// verified manifest/package, no repeated download) and «Открыть журнал». It is used
        /// for every early installer exit (1602/1618/1603/1625/…) and for pre-install failures.
        /// </summary>
        private void FinishInstallFailure(UpdateCandidate selected, string? message, bool retryAvailable = true,
            bool retainedAttempt = false)
        {
            installing = false;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            InstallNote.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
            if (restartRequired)
            {
                ClearOffer();
                SetCheckEnabled(false);
                ShowRestartRequired(UpdateMarkerStore.Read(coordinator.Options));
                return;
            }
            if (!coordinator.CanUseCandidate(selected, default))
            {
                ClearOffer();
                SetCheckEnabled(true);
                return;
            }
            InstallButton.Visibility = Visibility.Visible;
            InstallButton.Content = UpdateTexts.UpdateButton(selected.Windows.ProductVersion);
            InstallButton.IsEnabled = true;
            DetailsButton.IsEnabled = true;
            SetCheckEnabled(true);
            if (!string.IsNullOrEmpty(message)) ShowFailure(message, retryAvailable, retainedAttempt: retainedAttempt);
        }

        private void ShowFailure(string message, bool retryAvailable = true, bool serviceRestartAvailable = false,
            bool retainedAttempt = false)
        {
            StatusText.Text = "";
            ErrorText.Text = retryAvailable ? message + "\n" + UpdateTexts.VpnUpdateWarning : message;
            transientRetryMessage = retryAvailable && !retainedAttempt ? message : null;
            offersServiceRestart = serviceRestartAvailable;
            var actionText = serviceRestartAvailable ? UpdateTexts.RestartServiceButton : "Повторить обновление";
            RetryButton.Content = actionText;
            AutomationProperties.SetName(RetryButton, actionText);
            RetryButton.Visibility = retryAvailable || serviceRestartAvailable ? Visibility.Visible : Visibility.Collapsed;
            OpenLogButton.Visibility = Visibility.Visible;
            RetryButton.IsEnabled = true;
            OpenLogButton.IsEnabled = true;
            ErrorCard.Visibility = Visibility.Visible;
        }

        private void HideErrorActions()
        {
            ErrorCard.Visibility = Visibility.Collapsed;
            ErrorText.Text = "";
            transientRetryMessage = null;
            offersServiceRestart = false;
        }

        /// <summary>
        /// R-1: after every await the retry re-checks that the window is alive and that it
        /// still owns the single install operation. A cancelled token (cancel button or
        /// closure) ends the flow through the normal OperationCanceledException handler.
        /// </summary>
        private void EnsureRetryActive(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (windowClosed || closing) throw new OperationCanceledException(token);
            if (!installFlowActive || !operationHeld || !coordinator.IsInstallOperationInProgress)
                throw new InvalidOperationException("retry no longer owns the install operation");
        }

        /// <summary>
        /// «Повторить обновление»: re-verifies the same signed manifest (sequence and
        /// revocation checks stay in force) and installs the already verified package.
        /// An unchanged manifest keeps its sequence and hash, so the retry is accepted
        /// without UPD_SEQUENCE and PackageDownloader returns the cached file without any
        /// HTTP request while its size and SHA-256 still match.
        /// </summary>
        private async void RetryButton_Click(object sender, RoutedEventArgs e)
        {
            if (!RetryButton.IsVisible || !RetryButton.IsEnabled) return;
            if (offersServiceRestart)
            {
                await RestartUpdateServiceAsync();
                return;
            }
            if (installFlowActive || installing || restartRequired || closing || windowClosed ||
                coordinator.IsInstallOperationInProgress || downloadCancellation != null) return;
            if (!coordinator.TryBeginInstallOperation())
            {
                StatusText.Text = UpdateTexts.OperationInProgress;
                return;
            }
            operationHeld = true;
            // R-1: the retry is an install flow too. Without this the install button was
            // still usable during its manifest re-check / download, and the retry was
            // accepted while the install button was hashing the cache before its confirmation.
            installFlowActive = true;
            try
            {
                ClearOffer();
                var retained = UpdateMarkerStore.Read(coordinator.Options);
                var retryMessage = transientRetryMessage;
                RetryButton.IsEnabled = false;
                OpenLogButton.IsEnabled = false;
                SetCheckEnabled(false);
                InstallButton.IsEnabled = false;
                HideErrorActions();
                StatusText.Text = UpdateTexts.Checking;
                Progress.IsIndeterminate = true;
                Progress.Visibility = Visibility.Visible;
                downloadCancellation = new CancellationTokenSource();
                CancelDownloadButton.Visibility = Visibility.Visible;
                try
                {
                    var token = downloadCancellation.Token;
                    while (coordinator.CheckGate.IsBusy) await Task.Delay(100, token);
                    EnsureRetryActive(token);
                    var result = await coordinator.CheckAsync(token);
                    EnsureRetryActive(token);
                    RefreshHeader();
                    if (result.Status == UpdateCheckStatus.Busy)
                    {
                        FinishRetry(null, UpdateTexts.OperationInProgress);
                        return;
                    }
                    if (result.Status != UpdateCheckStatus.UpdateAvailable || result.Candidate is not { } selected)
                    {
                        // The source block already shows the check result and its next action.
                        FinishRetry(null, message: null);
                        return;
                    }
                    var expected = UpdateOfferContext.Windows(selected, coordinator.Installed,
                        coordinator.CurrentSource, coordinator.Options.Channel);
                    if (!IsSameCurrentOffer(expected))
                    {
                        // The source/channel/offer changed while the manifest was re-checked:
                        // consent for the previous offer must not continue to download.
                        UpdateLog.Warn("retry: offer context changed after the manifest re-check; stopped");
                        FinishRetry(null, UpdateTexts.OfferChanged);
                        return;
                    }
                    var latestAttempt = UpdateMarkerStore.Read(coordinator.Options);
                    var cached = UpdateMarkerStore.OffersRetry(retained, coordinator.Installed.ReleaseVersion) &&
                                 UpdateMarkerStore.OffersRetry(latestAttempt, coordinator.Installed.ReleaseVersion) &&
                                 retained!.StartedAt == latestAttempt!.StartedAt &&
                                 retained.PackageSha256 is { Length: 64 } hash &&
                                 string.Equals(hash, latestAttempt.PackageSha256, StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(hash, selected.Artifact.Sha256, StringComparison.OrdinalIgnoreCase) &&
                                 retained.To == selected.Windows.ProductVersion && retained.To == latestAttempt.To;
                    if (!cached)
                    {
                        // A different offer requires the normal explicit confirmation.
                        Progress.Visibility = Visibility.Collapsed;
                        Progress.IsIndeterminate = false;
                        SetCheckEnabled(true);
                        InstallButton.IsEnabled = true;
                        ShowAvailable(selected);
                        return;
                    }
                    ShowAvailable(selected);
                    InstallButton.Visibility = Visibility.Collapsed;
                    DetailsButton.IsEnabled = false;
                    StatusText.Text = UpdateTexts.RetryingCached;
                    UpdateLog.Info($"retry attempt: manifest={selected.Payload.Sequence} cached_package={cached} " +
                                   $"package_sha256={selected.Artifact.Sha256}");
                    var progress = new Progress<UpdateDownloadProgress>(value =>
                    {
                        if (value.Total > 0)
                        {
                            Progress.Value = Math.Min(100, value.Received * 100.0 / value.Total);
                            if (!windowClosed && !token.IsCancellationRequested)
                                StatusText.Text = value.Message ?? UpdateTexts.Downloading(value.Received, value.Total);
                        }
                    });
                    try
                    {
                        package = await coordinator.DownloadAsync(selected, progress, token, allowNetworkDownload: false);
                    }
                    catch (UpdateFailure failure) when (failure.WireCode == UpdatePackageCache.LostWireCode)
                    {
                        EnsureRetryActive(token);
                        ResetDownloadUi(selected);
                        StatusText.Text = UpdateTexts.PackageCacheLost;
                        return;
                    }
                    EnsureRetryActive(token);
                    CancelDownloadButton.Visibility = Visibility.Collapsed;
                    Progress.IsIndeterminate = true;
                    StatusText.Text = UpdateTexts.Verifying;
                    var verifiedPackage = package;
                    await Task.Run(() => coordinator.VerifyDownloadedPackage(selected, verifiedPackage, token));
                    EnsureRetryActive(token);
                    ShowDownloadedFrom(verifiedPackage);
                    if (!IsSameCurrentOffer(expected))
                        throw new UpdateFailure("UPD_OFFER_CHANGED", UpdateTexts.OfferChanged);
                    DisplayOfferDetails(selected);
                    Progress.IsIndeterminate = false;
                    Progress.Value = 100;
                    await InstallAsync(selected, verifiedPackage, token);
                }
                catch (OperationCanceledException)
                {
                    package = null;
                    if (windowClosed || closing) return;
                    InstallButton.IsEnabled = true;
                    Progress.IsIndeterminate = false;
                    Progress.Visibility = Visibility.Collapsed;
                    ClearOffer();
                    if (retryMessage != null)
                        ShowFailure(retryMessage);
                    else
                        RestoreRetainedAttempt();
                    SetCheckEnabled(true);
                    StatusText.Text = UpdateTexts.RetryCancelled;
                }
                catch (UpdateFailure failure)
                {
                    package = null;
                    UpdateLog.Warn($"retry stopped {failure.WireCode}: {failure.Message}");
                    if (windowClosed) return;
                    FinishRetry(candidate, failure.UserText);
                }
                catch (Exception error)
                {
                    package = null;
                    UpdateLog.Error("retry failed", error);
                    if (windowClosed) return;
                    FinishRetry(candidate, UpdateTexts.InstallFailed(coordinator.Installed.ReleaseVersion));
                }
                finally
                {
                    if (!windowClosed && !closing) CancelDownloadButton.Visibility = Visibility.Collapsed;
                    downloadCancellation?.Dispose();
                    downloadCancellation = null;
                    if (operationHeld)
                    {
                        operationHeld = false;
                        coordinator.EndInstallOperation();
                    }
                    installFlowActive = false;
                }
            }
            finally
            {
                installFlowActive = false;
            }
        }

        private async Task RestartUpdateServiceAsync()
        {
            if (installFlowActive || installing || closing || windowClosed ||
                !coordinator.TryBeginInstallOperation()) return;
            installing = true;
            RetryButton.IsEnabled = false;
            try
            {
                await WindowsServiceControl.RequestRestartAsync();
                if (windowClosed) return;
                ShowFailure(restartRequired
                    ? UpdateTexts.ServiceRestartedRebootPending
                    : "Служба перезапущена. Состояние туннеля подтверждено.", retryAvailable: false);
                await model.RefreshServiceStatusCommand.ExecuteAsync(null);
            }
            catch (Exception error)
            {
                if (windowClosed) return;
                var text = error is Win32Exception { NativeErrorCode: 1223 }
                    ? "Запрос прав администратора отменён." : error.Message;
                var restart = error is WindowsServiceControl.RestartRejectedException ? ServiceRestartDecision.StateChanged :
                    UpdateRecovery.CheckServiceRestart(coordinator.Options, UpdateMarkerStore.Read(coordinator.Options),
                        coordinator.Installed.ReleaseVersion, out _);
                ShowFailure(UpdateRecovery.WithRestartReason(text, restart), retryAvailable: false,
                    serviceRestartAvailable: restart == ServiceRestartDecision.Ready);
            }
            finally
            {
                installing = false;
                coordinator.EndInstallOperation();
            }
        }

        private void FinishRetry(UpdateCandidate? selected, string? message)
        {
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            SetCheckEnabled(true);
            InstallButton.IsEnabled = true;
            ClearOffer();
            if (message == null)
                StatusText.Text = "";
            else
                ShowFailure(message, retryAvailable: selected != null);
        }

        private void OpenLogButton_Click(object sender, RoutedEventArgs e)
        {
            var journal = UpdateLog.FindJournal(coordinator.Options.UpdatesRoot);
            if (journal == null)
            {
                UpdateLog.Warn("open log: no updater or installer journal found");
                StatusText.Text = UpdateTexts.LogMissing;
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(journal) { UseShellExecute = true });
                UpdateLog.Info("open log: " + journal);
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException
                or System.IO.FileNotFoundException or System.IO.IOException)
            {
                UpdateLog.Warn("open log failed: " + error.Message);
                StatusText.Text = UpdateTexts.LogMissing;
            }
        }

        /// <summary>The GUI must exit before InstallValidate: the CA is already waiting for this PID.</summary>
        private void CloseForUpdate()
        {
            var owner = Owner;
            closing = true;
            try { Close(); } catch (InvalidOperationException) { }
            if (owner is MainWindow main) main.CloseForUpdate();
            else Application.Current.Shutdown();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private void CancelDownloadButton_Click(object sender, RoutedEventArgs e)
        {
            checkCancellation?.Cancel();
            downloadCancellation?.Cancel();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (installing && !closing)
            {
                e.Cancel = true;
                return;
            }
            checkCancellation?.Cancel();
            downloadCancellation?.Cancel();
            base.OnClosing(e);
        }

        /// <summary>
        /// L-1: OnClosed (not IsLoaded, not OnClosing) is the explicit signal that this
        /// window actually closed. A close cancelled by the installing guard above never
        /// reaches it, so the install flow keeps running in that case and only a stale
        /// continuation of an actually closed window is stopped.
        /// </summary>
        protected override void OnClosed(EventArgs e)
        {
            windowClosed = true;
            base.OnClosed(e);
        }
    }
}
