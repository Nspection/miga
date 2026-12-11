using System.Windows;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views
{
    /// <summary>Settings entry point and the graceful shutdown used after the CA handshake.</summary>
    public partial class MainWindow
    {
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
            UpdatesEntryDetail.Text = UpdateTexts.CardDetail(_updateCoordinator?.Installed.ReleaseVersion);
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
    }
}
