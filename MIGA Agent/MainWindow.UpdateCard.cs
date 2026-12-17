using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views
{
    /// <summary>
    /// The single non-modal update card above the current section (MIGA-22 B1–B3).
    /// Only the UI thread shows it or reserves the presentation timestamp; the reservation
    /// is written after a real WPF frame was queued with the card visible.
    /// </summary>
    public partial class MainWindow
    {
        private UpdateLastShownStore? _updateLastShown;
        private DispatcherTimer? _updateCardTimer;
        private bool _updateCardInitialized;
        private bool _updateCardReady;
        private bool _updateCardRefreshQueued;
        private bool _updateCardFramePending;
        private bool _updateCardHasLastShown;
        private bool _updateCardShownForCurrentOffer;
        private DateTimeOffset _updateCardLastShown;
        private string? _updateCardOfferKey;

        private void InitializeUpdateCard()
        {
            if (_updateCardInitialized || _updateCoordinator == null) return;
            _updateCardInitialized = true;
            _updateLastShown = UpdateLastShownStore.Create(_updateCoordinator.Options);
            if (_updateLastShown.Read() is { } shown)
            {
                _updateCardHasLastShown = true;
                _updateCardLastShown = shown;
            }
            _updateCardTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _updateCardTimer.Tick += OnUpdateCardTimerTick;
            ContentRendered += OnUpdateCardContentRendered;
            StateChanged += OnUpdateCardPresenceEvent;
            Activated += OnUpdateCardPresenceEvent;
            IsVisibleChanged += OnUpdateCardVisibilityChanged;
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

        private bool CanPresentUpdateCard(out UpdateOffer? offer)
        {
            offer = null;
            if (!_updateCardInitialized || !_updateCardReady || !IsLoaded || !IsVisible) return false;
            if (WindowState is WindowState.Minimized) return false;
            if (ActualWidth <= 0 || ActualHeight <= 0 || PresentationSource.FromVisual(this) is not HwndSource) return false;
            // Dialogs and the standard update window are separate owned windows; the card
            // stays behind them and is not shown while any of them is open.
            if (OwnedWindows.Cast<Window>().Any(window => window.IsVisible)) return false;
            if (_updateCoordinator == null || _updateCoordinator.IsInstallOperationInProgress) return false;
            if (_updateCoordinator.CurrentOffer is { } candidate &&
                candidate.IsFreshAt(DateTimeOffset.UtcNow) && candidate.MatchesContext(
                    _updateCoordinator.CurrentSource, _updateCoordinator.Installed, _updateCoordinator.Options.Channel))
            {
                offer = candidate;
                return true;
            }
            return false;
        }

        private void RefreshUpdateCard()
        {
            if (!_updateCardInitialized || _updateCoordinator == null) return;
            if (!CanPresentUpdateCard(out var offer) || offer == null)
            {
                HideUpdateCard();
                return;
            }
            var now = DateTimeOffset.UtcNow;
            if (!UpdateNotificationRules.IsReminderDue(now, _updateCardHasLastShown ? _updateCardLastShown : null))
            {
                HideUpdateCard();
                return;
            }
            if (string.Equals(_updateCardOfferKey, offer.Context.Key, StringComparison.Ordinal) &&
                UpdateNoticeCard.Visibility == Visibility.Visible && _updateCardShownForCurrentOffer)
                return;
            ShowUpdateCard(offer);
        }

        private void ShowUpdateCard(UpdateOffer offer)
        {
            _updateCardOfferKey = offer.Context.Key;
            _updateCardShownForCurrentOffer = false;
            UpdateNoticeText.Text = $"Доступна MIGA {offer.Candidate.Windows.ProductVersion}";
            UpdateNoticeInstallButton.Content = "Установить";
            UpdateNoticeInstallButton.IsEnabled = true;
            UpdateNoticeLaterButton.IsEnabled = true;
            AutomationProperties.SetName(UpdateNoticeCard, "Обновление MIGA. " + UpdateNoticeText.Text);
            UpdateNoticeCard.Visibility = Visibility.Visible;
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
            if (_updateCardFramePending) return;
            if (!CanPresentUpdateCard(out var offer) || offer == null || _updateCardOfferKey == null ||
                !string.Equals(offer.Context.Key, _updateCardOfferKey, StringComparison.Ordinal) ||
                UpdateNoticeCard.Visibility != Visibility.Visible || _updateCardShownForCurrentOffer) return;
            if (_updateLastShown == null) return;
            var now = DateTimeOffset.UtcNow;
            if (!UpdateNotificationRules.IsReminderDue(now, _updateCardHasLastShown ? _updateCardLastShown : null))
            {
                HideUpdateCard();
                return;
            }
            // Single UI-thread reservation for this rendered presentation.
            _updateCardShownForCurrentOffer = true;
            if (_updateLastShown.RecordShown(now))
            {
                _updateCardHasLastShown = true;
                _updateCardLastShown = now;
            }
        }

        private void HideUpdateCard()
        {
            CancelUpdateCardFrame();
            UpdateNoticeCard.Visibility = Visibility.Collapsed;
            _updateCardShownForCurrentOffer = false;
            _updateCardOfferKey = null;
        }

        private void UpdateNoticeLater_Click(object sender, RoutedEventArgs e)
        {
            // The timestamp was reserved by the first visible frame; "Позже" only closes
            // the card. The card comes back after the same 24 h installation-wide limit.
            HideUpdateCard();
        }

        private void UpdateNoticeInstall_Click(object sender, RoutedEventArgs e)
        {
            if (_updateCoordinator == null) return;
            if (_updateCoordinator.IsInstallOperationInProgress)
            {
                ActivateExistingUpdateWindow();
                return;
            }
            var offer = _updateCoordinator.CurrentOffer;
            if (offer == null || _updateCardOfferKey == null ||
                !string.Equals(offer.Context.Key, _updateCardOfferKey, StringComparison.Ordinal) ||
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
