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
        private UpdateCheckScheduler? _updateScheduler;

        /// <summary>
        /// D8: the daily check runs at startup and every 24 h while MIGA is open. It never
        /// downloads, never opens a window and never changes the source on failure.
        /// </summary>
        private UpdateCheckSchedule? _updateSchedule;

        private void StartUpdateScheduler()
        {
            if (_updateCoordinator == null || _updateScheduler != null) return;
            _updateSchedule = new UpdateCheckSchedule(UpdateLastCheckStore.Create(_updateCoordinator.Options));
            _updateScheduler = new UpdateCheckScheduler(_updateCoordinator, _updateSchedule, _ =>
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshUpdateEntry));
                return Task.CompletedTask;
            });
            // Any completed check (manual or automatic) restarts the 24 h interval.
            _updateCoordinator.CheckFinished += OnCoordinatorCheckFinished;
            _updateScheduler.Start();
        }

        private void OnCoordinatorCheckFinished(UpdateCheckResult result)
        {
            if (result.Status == UpdateCheckStatus.Busy) return;
            _updateSchedule?.NoteManualCheck();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshUpdateEntry));
        }

        private void OpenUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel model || _updateCoordinator == null) return;
            foreach (Window owned in OwnedWindows)
            {
                if (owned is not UpdateWindow) continue;
                if (owned.WindowState == WindowState.Minimized) owned.WindowState = WindowState.Normal;
                owned.Activate();
                return;
            }
            var window = new UpdateWindow(_updateCoordinator, model) { Owner = this };
            window.Closed += (_, _) => RefreshUpdateEntry();
            window.Show();
            RefreshUpdateEntry();
        }

        internal bool AdminBlocksUpdate => _savingAdminOnClose || _adminPanel?.IsBusy == true ||
            _adminPanel?.HasPendingChanges == true;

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
                _updateCoordinator.CheckFinished -= OnCoordinatorCheckFinished;
            _updateScheduler?.Dispose();
            _updateScheduler = null;
            _updateSchedule = null;
        }
    }
}
