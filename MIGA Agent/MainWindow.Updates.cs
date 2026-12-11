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
        private void StartUpdateScheduler()
        {
            if (_updateCoordinator == null || _updateScheduler != null) return;
            var schedule = new UpdateCheckSchedule(UpdateLastCheckStore.Create(_updateCoordinator.Options));
            _updateScheduler = new UpdateCheckScheduler(_updateCoordinator, schedule, _ =>
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshUpdateEntry));
                return Task.CompletedTask;
            });
            _updateScheduler.Start();
        }

        private void OpenUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel model || _updateCoordinator == null) return;
            var window = new UpdateWindow(_updateCoordinator, model) { Owner = this };
            window.Closed += (_, _) => RefreshUpdateEntry();
            window.Show();
            RefreshUpdateEntry();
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
            _updateScheduler?.Dispose();
            _updateScheduler = null;
        }
    }
}
