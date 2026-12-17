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
        private UpdateLastShownStore? _updateLastShown;
        private UpdateNoticeController? _updateCardController;
        private DispatcherTimer? _updateCardTimer;
        private bool _updateCardInitialized;
        private bool _updateCardReady;
        private bool _updateCardRefreshQueued;
        private bool _updateCardFramePending;
        private ContentControl? _updateCardSlot;

        private void InitializeUpdateCard()
        {
            if (_updateCardInitialized || _updateCoordinator == null) return;
            _updateCardInitialized = true;
            _updateLastShown = UpdateLastShownStore.Create(_updateCoordinator.Options);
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

        private void OnUpdateCardVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) =>
            QueueUpdateCardRefresh();

        /// <summary>StateChanged/Activated are coalesced through Dispatcher with ContentRendered.</summary>
        private void OnUpdateCardPresenceEvent(object? sender, EventArgs e) => QueueUpdateCardRefresh();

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
            var allowed = IsUpdateCardPresentationAllowed();
            var offer = CurrentValidUpdateOffer(now);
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
                     offer != null && UpdateNoticeCard.Visibility != Visibility.Visible)
            {
                // The controller wants the card visible but the visual was hidden (e.g. a
                // deferred frame or a slot move that raced a refresh): re-show the same offer.
                ShowUpdateCard(offer);
            }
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
                    // re-checking this freshly written mark.
                    _updateLastShown?.RecordShown(now);
                    break;
                case UpdateNoticeCommitResult.Deferred:
                case UpdateNoticeCommitResult.Hide:
                    SetUpdateCardVisible(false);
                    break;
            }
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

        private void UpdateNoticeInstall_Click(object sender, RoutedEventArgs e)
        {
            if (_updateCoordinator == null || _updateCardController == null) return;
            if (_updateCoordinator.IsInstallOperationInProgress)
            {
                ActivateExistingUpdateWindow();
                return;
            }
            var offer = _updateCoordinator.CurrentOffer;
            if (offer == null || _updateCardController.OfferKey == null ||
                !string.Equals(offer.Context.Key, _updateCardController.OfferKey, StringComparison.Ordinal) ||
                !offer.IsFreshAt(DateTimeOffset.UtcNow)) return;
            HideUpdateCard();
            var window = OpenOrActivateUpdateWindow();
            if (window == null) return;
            window.BeginInstallFromNotification(offer);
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
