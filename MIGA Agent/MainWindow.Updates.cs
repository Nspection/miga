using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views
{
    /// <summary>Settings entry point and the graceful shutdown used after the CA handshake.</summary>
    public partial class MainWindow
    {
        private readonly UpdateCoordinator? _updateCoordinator;
        private UpdateCheckScheduler? _updateScheduler;

        private void StartUpdateScheduler()
        {
            if (_updateCoordinator == null || _updateScheduler != null) return;
            _updateScheduler = new UpdateCheckScheduler(_updateCoordinator);
            // Any completed non-Busy check updates the shared schedule; a manual check is
            // still available at any time and is never blocked by the reminder cooldown.
            _updateCoordinator.CheckFinished += OnCoordinatorCheckFinished;
            _updateCoordinator.OfferChanged += OnCoordinatorOfferChanged;
            InitializeUpdateCard();
            _updateScheduler.Start();
        }

        private void OnCoordinatorCheckFinished(UpdateCheckResult result)
        {
            if (result.Status == UpdateCheckStatus.Busy) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                RefreshUpdateEntry();
                RefreshUpdateCard();
            }));
        }

        private void OnCoordinatorOfferChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(OnCoordinatorOfferChanged));
                return;
            }
            RefreshUpdateCard();
        }

        private void OpenUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (_updateCoordinator == null) return;
            OpenOrActivateUpdateWindow();
        }

        internal bool AdminBlocksUpdate => _adminPanel?.BlocksUpdate == true;

        internal AdminPanel? AdminPanelInstance => _adminPanel;

        internal UpdateBlockInfo? DiagnoseAdminBlocker(string? targetVersion = null) =>
            _adminPanel?.DiagnoseUpdateBlocker(targetVersion);

        internal async Task NavigateToUpdateBlockerAsync(UpdateBlockInfo blocker)
        {
            if (blocker.NavigateToVps)
            {
                SetSection("Servers");
                ManagedServersTab.IsChecked = true;
                var panel = await ShowManagedServersAsync();
                if (ManagedServersPane.IsVisible)
                    panel.FocusBlocker(blocker);
            }
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        private void RefreshUpdateEntry()
        {
            if (_updateCoordinator == null)
            {
                UpdatesEntryDetail.Text = UpdateTexts.CardDetail(null);
                UpdatesEntryDot.Visibility = Visibility.Collapsed;
                return;
            }
            var status = _updateCoordinator.EntryStatus();
            UpdatesEntryDetail.Text = status.Text;
            UpdatesEntryDot.Visibility = status.UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
            System.Windows.Automation.AutomationProperties.SetName(UpdatesEntryButton,
                $"Версия и обновления. {status.Text}");
        }

        /// <summary>
        /// Close only after msiexec confirmed the handshake. The CA is waiting for this
        /// PID (before InstallValidate), so unsaved-change prompts must not block it.
        /// </summary>
        public void CloseForUpdate()
        {
            _forceClose = true;
            Close();
        }

        private void StopUpdateScheduler()
        {
            if (_updateCoordinator != null)
            {
                _updateCoordinator.CheckFinished -= OnCoordinatorCheckFinished;
                _updateCoordinator.OfferChanged -= OnCoordinatorOfferChanged;
            }
            DisposeUpdateCard();
            _updateScheduler?.Dispose();
            _updateScheduler = null;
        }
    }
}
