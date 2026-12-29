using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views
{
    /// <summary>
    /// The single non-modal update card in the content flow under the page heading
    /// (MIGA-22 B1–B3). Only the UI thread shows it or reserves the presentation timestamp;
    /// the reservation is written after a real WPF frame was queued with the card visible.
    /// The presentation decisions live in <see cref="UpdateNoticeController"/> so that
    /// "continue the open card" and "admit a new one" stay separate and testable.
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>Bounded retries for a first-frame mark whose RecordShown failed.</summary>
        private static readonly TimeSpan[] UpdateRecordRetryDelays =
        {
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)
        };

        private UpdateLastShownStore? _updateLastShown;
        private UpdateNoticeController? _updateCardController;
        private DispatcherTimer? _updateCardTimer;
        private bool _updateCardInitialized;
        private bool _updateCardReady;
        private bool _updateCardRefreshQueued;
        private bool _updateCardFramePending;
        private ContentControl? _updateCardSlot;
        private DateTimeOffset? _updateRecordPendingAt;
        private DateTimeOffset _updateRecordRetryAt;
        private int _updateRecordRetryCount;
        private bool _updateInstallPromptActive;
        // L-1: actual closure of the main window (set in Closed). IsLoaded stays true after
        // Close() and a close cancelled by the closing handlers never sets this flag.
        private bool _updateCardClosed;

        /// <summary>Test observability: the in-app install confirmation/cache probe is running.</summary>
        internal bool UpdateNoticePromptActive => _updateInstallPromptActive;
        /// <summary>Test observability: the main window actually closed.</summary>
        internal bool UpdateCardClosed => _updateCardClosed;

        private void InitializeUpdateCard()
        {
            if (_updateCardInitialized || _updateCoordinator == null) return;
            _updateCardInitialized = true;
            _updateLastShown = UpdateLastShownStore.Create(_updateCoordinator.Options);
            // A corrupt/unreadable last-shown.json is not "no mark": the controller starts
            // with an unknown history and blocks new admissions until a read succeeds.
            _updateCardController = new UpdateNoticeController(_updateLastShown.Read());
            _updateCardSlot = UpdateNoticeCard.Parent as ContentControl;
            if (_updateCardSlot != null) _updateCardSlot.Visibility = UpdateNoticeCard.Visibility;
            _updateCardTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _updateCardTimer.Tick += OnUpdateCardTimerTick;
            ContentRendered += OnUpdateCardContentRendered;
            StateChanged += OnUpdateCardPresenceEvent;
            Activated += OnUpdateCardPresenceEvent;
            IsVisibleChanged += OnUpdateCardVisibilityChanged;
            RoutesPanel.UpdateNoticeSlotChanged += QueueUpdateCardRefresh;
        }

        private void DisposeUpdateCard()
        {
            if (!_updateCardInitialized) return;
            _updateCardInitialized = false;
            if (_updateCardTimer != null)
            {
                _updateCardTimer.Stop();
                _updateCardTimer.Tick -= OnUpdateCardTimerTick;
                _updateCardTimer = null;
            }
            ContentRendered -= OnUpdateCardContentRendered;
            StateChanged -= OnUpdateCardPresenceEvent;
            Activated -= OnUpdateCardPresenceEvent;
            IsVisibleChanged -= OnUpdateCardVisibilityChanged;
            RoutesPanel.UpdateNoticeSlotChanged -= QueueUpdateCardRefresh;
            CancelUpdateCardFrame();
        }

        private void OnUpdateCardTimerTick(object? sender, EventArgs e) => RefreshUpdateCard();

        private void OnUpdateCardContentRendered(object? sender, EventArgs e)
        {
            _updateCardReady = true;
            _updateCardTimer?.Start();
            QueueUpdateCardRefresh();
        }

        private void OnUpdateCardVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            QueueUpdateCardRefresh();
            if (IsVisible) NotifyUpdatePresence();
        }

        /// <summary>
        /// StateChanged/Activated are coalesced through Dispatcher with ContentRendered.
        /// Restoring the window from the taskbar activates it: the same automatic scheduler
        /// is woken through OnPresenceWake (it reuses a fresh verified offer, otherwise runs
        /// a check only when the backoff/daily deadline says it is due).
        /// </summary>
        private void OnUpdateCardPresenceEvent(object? sender, EventArgs e)
        {
            QueueUpdateCardRefresh();
            NotifyUpdatePresence();
        }

        private void NotifyUpdatePresence()
        {
            if (_updateScheduler == null || _updateCoordinator == null) return;
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            var offer = _updateCoordinator.CurrentOffer;
            var reusable = offer != null && offer.IsFreshAt(DateTimeOffset.UtcNow) &&
                offer.MatchesContext(_updateCoordinator.CurrentSource, _updateCoordinator.Installed,
                    _updateCoordinator.Options.Channel);
            _updateScheduler.OnPresenceWake(reusable);
        }

        private void QueueUpdateCardRefresh()
        {
            if (!_updateCardInitialized || _updateCardRefreshQueued) return;
            _updateCardRefreshQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _updateCardRefreshQueued = false;
                RefreshUpdateCard();
            }));
        }

        /// <summary>
        /// Window-level blockers only. Whether there is an offer and whether its context is
        /// still current is answered separately so that a temporary blocker does not destroy
        /// an already-open presentation.
        /// </summary>
        private bool IsUpdateCardPresentationAllowed()
        {
            if (!_updateCardInitialized || !_updateCardReady || !IsLoaded || !IsVisible) return false;
            if (WindowState is WindowState.Minimized) return false;
            if (ActualWidth <= 0 || ActualHeight <= 0 || PresentationSource.FromVisual(this) is not HwndSource) return false;
            // Dialogs and the standard update window are separate owned windows; the card
            // stays behind them and is not shown while any of them is open.
            if (OwnedWindows.Cast<Window>().Any(window => window.IsVisible)) return false;
            if (_updateCoordinator == null || _updateCoordinator.IsInstallOperationInProgress) return false;
            return true;
        }

        private UpdateOffer? CurrentValidUpdateOffer(DateTimeOffset now)
        {
            if (_updateCoordinator?.CurrentOffer is not { } candidate) return null;
            if (!candidate.IsFreshAt(now)) return null;
            return candidate.MatchesContext(_updateCoordinator.CurrentSource, _updateCoordinator.Installed,
                _updateCoordinator.Options.Channel) ? candidate : null;
        }

        private void RefreshUpdateCard()
        {
            if (!_updateCardInitialized || _updateCoordinator == null || _updateCardController == null) return;
            EnsureUpdateCardHosted();
            var now = DateTimeOffset.UtcNow;
            // Re-read the persisted mark (startup, ticks, activation). The controller only
            // raises the known mark and never lets an older/null read undo this window's
            // first-frame mark; an unreadable file blocks new admissions without hiding an
            // already open card.
            if (_updateLastShown != null)
                _updateCardController.ObserveStoredMark(_updateLastShown.Read(), now);
            RetryPendingUpdateRecord(now);
            var allowed = IsUpdateCardPresentationAllowed();
            var offer = CurrentValidUpdateOffer(now);
            var offerReplaced = offer?.ReplacesContextKey is { } previousKey &&
                _updateCardController.TryReplaceOpenOffer(previousKey, offer.Context.Key);
            var decision = _updateCardController.Evaluate(offer?.Context.Key, allowed, now);
            if (decision == UpdateNoticeDecision.Show && offer != null)
            {
                ShowUpdateCard(offer);
            }
            else if (decision == UpdateNoticeDecision.Hide)
            {
                SetUpdateCardVisible(false);
            }
            else if (decision == UpdateNoticeDecision.None && _updateCardController.WantsVisible &&
                     offer != null && (offerReplaced || UpdateNoticeCard.Visibility != Visibility.Visible))
            {
                // The controller wants the card visible but the visual was hidden (e.g. a
                // deferred frame or a slot move that raced a refresh): re-show the same offer.
                ShowUpdateCard(offer);
            }
        }

        /// <summary>
        /// A rendered frame whose RecordShown failed is already counted in memory by the
        /// controller. Try a bounded number of delayed writes of that same instant so a
        /// transient failure does not lose the persisted 24 h reminder mark; never write in
        /// a tight loop and never rewrite a newer presentation's timestamp.
        /// </summary>
        private void RetryPendingUpdateRecord(DateTimeOffset now)
        {
            if (_updateRecordPendingAt is not { } pending || _updateLastShown == null) return;
            // Never overwrite a newer mark (e.g. another instance showed the card after our
            // failed write and its timestamp has been observed): that would roll the 24 h
            // interval back. Only the newest known presentation may be persisted.
            if (_updateCardController?.LastShownAtUtc is { } known && known > pending)
            {
                _updateRecordPendingAt = null;
                _updateRecordRetryCount = 0;
                return;
            }
            if (_updateRecordRetryCount >= UpdateRecordRetryDelays.Length) return;
            if (now < _updateRecordRetryAt) return;
            if (_updateLastShown.RecordShown(pending))
            {
                _updateRecordPendingAt = null;
                _updateRecordRetryCount = 0;
                UpdateLog.Info("update notice shown-frame timestamp persisted after retry");
                return;
            }
            _updateRecordRetryCount++;
            _updateRecordRetryAt = now +
                UpdateRecordRetryDelays[Math.Min(_updateRecordRetryCount, UpdateRecordRetryDelays.Length - 1)];
        }

        /// <summary>
        /// Moves the single card instance into the slot of the visible section so it takes
        /// place in the content flow directly below that section's heading instead of being
        /// positioned over the page content with a fixed margin.
        /// </summary>
        private void EnsureUpdateCardHosted()
        {
            if (_updateCardSlot == null) _updateCardSlot = UpdateNoticeCard.Parent as ContentControl;
            var slot = FindActiveUpdateNoticeSlot();
            if (slot == null || ReferenceEquals(slot, _updateCardSlot))
            {
                if (_updateCardSlot != null) _updateCardSlot.Visibility = UpdateNoticeCard.Visibility;
                return;
            }
            if (_updateCardSlot != null)
            {
                _updateCardSlot.Content = null;
                _updateCardSlot.Visibility = Visibility.Collapsed;
            }
            _updateCardSlot = slot;
            slot.Content = UpdateNoticeCard;
            slot.Visibility = UpdateNoticeCard.Visibility;
        }

        private ContentControl? FindActiveUpdateNoticeSlot()
        {
            if (HomePanel.IsVisible) return HomeNoticeSlot;
            if (ServersPanel.IsVisible) return ServersNoticeSlot;
            if (PreferencesPanel.IsVisible) return PreferencesNoticeSlot;
            if (SharePanel.IsVisible) return SharePanel.FindName("UpdateNoticeSlot") as ContentControl;
            if (RoutesPanel.IsVisible) return RoutesPanel.UpdateNoticeSlot;
            return null;
        }

        private void SetUpdateCardVisible(bool visible)
        {
            UpdateNoticeCard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (_updateCardSlot != null)
                _updateCardSlot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ShowUpdateCard(UpdateOffer offer)
        {
            EnsureUpdateCardHosted();
            UpdateNoticeText.Text = $"Доступна MIGA {offer.Candidate.Windows.ProductVersion}";
            UpdateNoticeText.ToolTip = UpdateTexts.FoundAt(offer.Candidate.FoundAt);
            System.Windows.Automation.AutomationProperties.SetHelpText(UpdateNoticeText,
                UpdateTexts.FoundAt(offer.Candidate.FoundAt));
            UpdateNoticeInstallButton.Content = "Установить";
            UpdateNoticeInstallButton.IsEnabled = true;
            UpdateNoticeLaterButton.IsEnabled = true;
            AutomationProperties.SetName(UpdateNoticeCard, "Обновление MIGA. " + UpdateNoticeText.Text);
            SetUpdateCardVisible(true);
            if (_updateCardFramePending) return;
            _updateCardFramePending = true;
            CompositionTarget.Rendering += OnUpdateCardFirstFrame;
        }

        private void OnUpdateCardFirstFrame(object? sender, EventArgs e)
        {
            CancelUpdateCardFrame();
            CommitUpdateCardFrame();
        }

        private void CancelUpdateCardFrame()
        {
            if (!_updateCardFramePending) return;
            _updateCardFramePending = false;
            CompositionTarget.Rendering -= OnUpdateCardFirstFrame;
        }

        /// <summary>
        /// Called for the first rendered frame with the card visible. Re-check the complete
        /// presentation condition so a minimize, dialog, update window, context change or
        /// operation start before the frame cannot consume the reminder.
        /// </summary>
        private void CommitUpdateCardFrame()
        {
            if (_updateCardController == null) return;
            var now = DateTimeOffset.UtcNow;
            var allowed = IsUpdateCardPresentationAllowed();
            var offer = CurrentValidUpdateOffer(now);
            var result = _updateCardController.CommitFirstFrame(offer?.Context.Key, allowed, now);
            switch (result)
            {
                case UpdateNoticeCommitResult.Recorded:
                    // Exactly one record per admitted presentation, written for the frame
                    // that really rendered. An open card is continued afterwards without
                    // re-checking this freshly written mark. The controller already keeps
                    // this instant in memory; a failed write must not lose it or admit the
                    // same offer again on a tick.
                    RecordUpdateNoticeShown(now);
                    break;
                case UpdateNoticeCommitResult.Deferred:
                case UpdateNoticeCommitResult.Hide:
                    SetUpdateCardVisible(false);
                    break;
            }
        }

        private void RecordUpdateNoticeShown(DateTimeOffset shownAt)
        {
            if (_updateLastShown?.RecordShown(shownAt) == true)
            {
                _updateRecordPendingAt = null;
                _updateRecordRetryCount = 0;
                return;
            }
            // R2: RecordShown(false) is a real failure. Schedule a bounded, delayed retry of
            // the same actual show instant; the in-memory mark already prevents a repeat in
            // this process.
            _updateRecordPendingAt = shownAt;
            _updateRecordRetryCount = 0;
            _updateRecordRetryAt = shownAt + UpdateRecordRetryDelays[0];
            UpdateLog.Warn("update notice shown but last-shown timestamp could not be written; bounded retry scheduled");
        }

        private void HideUpdateCard()
        {
            CancelUpdateCardFrame();
            _updateCardController?.Dismiss();
            SetUpdateCardVisible(false);
        }

        private void UpdateNoticeLater_Click(object sender, RoutedEventArgs e)
        {
            // The timestamp was reserved by the first visible frame; "Позже"/× only closes
            // the card. The card comes back after the same 24 h installation-wide limit.
            HideUpdateCard();
        }

        private async void UpdateNoticeInstall_Click(object sender, RoutedEventArgs e)
        {
            if (_updateCoordinator == null || _updateCardController == null) return;
            if (_updateCardClosed) return;
            if (_updateCoordinator.IsInstallOperationInProgress)
            {
                ActivateExistingUpdateWindow();
                return;
            }
            // The modal confirmation runs a nested dispatcher loop. A second click (double
            // click or repeated programmatic raise) must never open a second prompt or a
            // second install flow while the first one is still being decided.
            if (_updateInstallPromptActive) return;
            UpdateOffer? offer = null;
            var cachedPackage = false;
            _updateInstallPromptActive = true;
            try
            {
                offer = CurrentValidUpdateOffer(DateTimeOffset.UtcNow);
                if (offer == null || _updateCardController.OfferKey == null ||
                    !string.Equals(offer.Context.Key, _updateCardController.OfferKey, StringComparison.Ordinal))
                {
                    UpdateLog.Warn("update notice install skipped: offer is missing or stale");
                    return;
                }
                if (DataContext is MainViewModel viewModel)
                {
                    var preBlocker = UpdateWindow.DiagnosePreInstallBlocker(
                        viewModel, _adminPanel, _updateCoordinator.Options,
                        _updateCoordinator.Preflight, offer.Candidate, offer.Candidate.Windows.ProductVersion);
                    if (preBlocker != null)
                    {
                        var noticeCached = UpdatePackageCache.HasExpectedFileSize(offer.Candidate, _updateCoordinator.Options) &&
                            await UpdatePackageCache.IsUsableAsync(offer.Candidate, _updateCoordinator.Options);
                        if (_updateCardClosed) return;
                        UpdateLog.Warn($"update notice install blocked: {preBlocker.LogSummary} cached={noticeCached}");
                        var blockedWindow = OpenOrActivateUpdateWindow();
                        blockedWindow?.ShowOfferWithBlocker(offer.Candidate, preBlocker, noticeCached);
                        return;
                    }
                }
                // A cached package changes the consent text and its action ("Пакет уже скачан."
                // / "Установить"). Existence and size are cheap metadata; hashing runs off the
                // UI thread and only when a file with the signed size actually exists. Without
                // such a file there is no await and the dialog opens synchronously as before.
                if (UpdatePackageCache.HasExpectedFileSize(offer.Candidate, _updateCoordinator.Options))
                {
                    cachedPackage = await UpdatePackageCache.IsUsableAsync(offer.Candidate, _updateCoordinator.Options);
                    // L-1: the main window may have been closed while SHA-256 ran off the UI
                    // thread. The offer is unchanged by that, so the window's own lifetime is
                    // the deciding signal: a closed MainWindow must not become the Owner of a
                    // confirmation dialog or of the standard update window.
                    if (_updateCardClosed) return;
                    // The offer may have changed while the hash was being computed.
                    var refreshed = CurrentValidUpdateOffer(DateTimeOffset.UtcNow);
                    if (refreshed == null || _updateCardController.OfferKey == null ||
                        !string.Equals(_updateCardController.OfferKey, offer.Context.Key, StringComparison.Ordinal) ||
                        !string.Equals(refreshed.Context.Key, offer.Context.Key, StringComparison.Ordinal))
                        return;
                    offer = refreshed;
                }
                if (_updateCardClosed) return;
                var pendingReboot = InstalledRelease.PendingReboot(_updateCoordinator.Options);
                if (!UpdateDialog.ConfirmInstall(this, UpdateTexts.ConfirmTitle(offer.Candidate.Windows.ProductVersion),
                        UpdateTexts.ConfirmMessage(offer.Candidate.Artifact.Size, pendingReboot,
                            cachedPackage),
                        UpdateTexts.ConfirmAcceptFor(cachedPackage), UpdateTexts.CancelButton))
                {
                    // Cancel, Esc or closing the confirmation: stay on the current screen, keep
                    // the same card and its original first-frame mark, download nothing.
                    return;
                }
                if (_updateCardClosed) return;
            }
            finally
            {
                _updateInstallPromptActive = false;
            }

            if (_updateCardClosed) return;
            // Consent is valid only for the exact offer that was confirmed: the source,
            // channel, installed/target version, manifest key/hash or artifact kind/size may
            // have changed while the modal confirmation was open. Check the key again before
            // the card is dismissed and the standard process is opened.
            var accepted = CurrentValidUpdateOffer(DateTimeOffset.UtcNow);
            if (accepted == null || offer == null ||
                !string.Equals(accepted.Context.Key, offer.Context.Key, StringComparison.Ordinal))
            {
                UpdateLog.Warn("update notice install stopped after confirmation: offer changed or expired");
                return;
            }
            if (_updateCoordinator.IsInstallOperationInProgress)
            {
                UpdateLog.Warn("update notice install skipped after confirmation: another install operation is in progress");
                return;
            }
            // Only now, after consent, the card leaves the screen and the standard update
            // window opens. Its BeginInstallFromNotification skips the duplicate prompt but
            // keeps the single-operation gate, free-space check, offer revalidation and the
            // pre-installer revalidation unchanged.
            HideUpdateCard();
            var window = OpenOrActivateUpdateWindow();
            if (window == null) return;
            window.BeginInstallFromNotification(accepted, cachedPackage);
        }

        private void ActivateExistingUpdateWindow()
        {
            var existing = OwnedWindows.OfType<UpdateWindow>().FirstOrDefault();
            if (existing == null) return;
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
        }

        private UpdateWindow? OpenOrActivateUpdateWindow()
        {
            if (DataContext is not MainViewModel model || _updateCoordinator == null) return null;
            var existing = OwnedWindows.OfType<UpdateWindow>().FirstOrDefault();
            if (existing != null)
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                return existing;
            }
            var window = new UpdateWindow(_updateCoordinator, model) { Owner = this };
            window.Closed += (_, _) => QueueUpdateCardRefresh();
            window.Show();
            RefreshUpdateEntry();
            return window;
        }
    }
}
