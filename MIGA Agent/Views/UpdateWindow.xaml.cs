using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views
{
    public partial class UpdateWindow : Window
    {
        private readonly UpdateCoordinator coordinator;
        private readonly MainViewModel model;
        private CancellationTokenSource? downloadCancellation;
        private UpdateCandidate? candidate;
        private DownloadedPackage? package;
        private bool installing;
        private bool closing;

        public UpdateWindow(UpdateCoordinator coordinator, MainViewModel model)
        {
            InitializeComponent();
            this.coordinator = coordinator;
            this.model = model;
            RefreshHeader();
            this.Closed += (_, _) => downloadCancellation?.Cancel();
        }

        private void RefreshHeader()
        {
            var installed = coordinator.Installed;
            InstalledText.Text = UpdateTexts.InstalledVersion(installed.ReleaseVersion);
            BuildText.Text = UpdateTexts.BuildLine(InstalledRelease.ExeVersion(), coordinator.Options.Channel);
            var state = coordinator.Store.Read(coordinator.Options.Channel);
            CheckedText.Text = UpdateTexts.CheckedAt(state?.CheckedAt);
        }

        private async void CheckButton_Click(object sender, RoutedEventArgs e)
        {
            if (installing) return;
            CheckButton.IsEnabled = false;
            CheckButton.Content = UpdateTexts.CheckButton;
            AvailableCard.Visibility = Visibility.Collapsed;
            Progress.Visibility = Visibility.Collapsed;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            StatusText.Text = UpdateTexts.Checking;
            try
            {
                var result = await coordinator.CheckAsync(CancellationToken.None);
                RefreshHeader();
                switch (result.Status)
                {
                    case UpdateCheckStatus.UpdateAvailable:
                        ShowAvailable(result.Candidate ?? throw new InvalidOperationException("candidate missing"));
                        break;
                    case UpdateCheckStatus.UpToDate:
                        candidate = null;
                        StatusText.Text = UpdateTexts.UpToDate(result.Installed.ReleaseVersion);
                        CheckButton.Content = UpdateTexts.CheckAgainButton;
                        break;
                    default:
                        candidate = null;
                        StatusText.Text = result.Failure?.UserText ?? UpdateTexts.Authenticity;
                        CheckButton.Content = UpdateTexts.CheckAgainButton;
                        break;
                }
            }
            catch (Exception error)
            {
                UpdateLog.Error("check failed", error);
                StatusText.Text = UpdateTexts.Authenticity;
            }
            finally
            {
                CheckButton.IsEnabled = true;
            }
        }

        private void ShowAvailable(UpdateCandidate value)
        {
            candidate = value;
            AvailableCard.Visibility = Visibility.Visible;
            AvailableText.Text = UpdateTexts.Available(value.Windows.ProductVersion);
            MetaText.Text = UpdateTexts.Meta(value.Artifact.Size, value.Payload.GeneratedAt);
            var notes = value.Windows.NotesRu ?? "";
            if (value.InstalledReleaseRevoked)
                notes = UpdateTexts.InstalledReleaseRevokedNote + (notes.Length > 0 ? "\n" + notes : "");
            NotesText.Text = notes;
            NotesText.Visibility = string.IsNullOrWhiteSpace(notes) ? Visibility.Collapsed : Visibility.Visible;
            ImportantText.Visibility = Visibility.Collapsed;
            InstallButton.Content = UpdateTexts.UpdateButton(value.Windows.ProductVersion);
            InstallButton.Visibility = Visibility.Visible;
            StatusText.Text = "";
            CheckButton.Content = UpdateTexts.CheckAgainButton;
        }

        private void DetailsButton_Click(object sender, RoutedEventArgs e)
        {
            if (candidate is not { } value) return;
            var kind = value.Artifact.Kind == "msp" ? "небольшое обновление" : "полный установщик";
            var text = $"{UpdateTexts.Available(value.Windows.ProductVersion)}\n" +
                       $"Размер {UpdateTexts.FormatSize(value.Artifact.Size)}\n" +
                       $"Дата {value.Payload.GeneratedAt.ToLocalTime():d MMMM yyyy}\n" +
                       $"Тип: {kind}\n" +
                       UpdateTexts.InstalledVersion(coordinator.Installed.ReleaseVersion);
            if (!string.IsNullOrWhiteSpace(value.Windows.NotesRu)) text += "\n\n" + value.Windows.NotesRu;
            UpdateDialog.Info(this, $"Что нового в {value.Windows.ProductVersion}", text, "Закрыть");
        }

        private async void InstallButton_Click(object sender, RoutedEventArgs e)
        {
            if (installing || candidate is not { } selected) return;
            var tunnel = coordinator.Preflight.ReadTunnelServices();
            var pendingReboot = InstalledRelease.PendingReboot();
            if (!UpdateDialog.Confirm(this, UpdateTexts.ConfirmTitle(selected.Windows.ProductVersion),
                    UpdateTexts.ConfirmMessage(selected.Artifact.Size, tunnel.TunnelActive, pendingReboot),
                    UpdateTexts.ConfirmAccept, UpdateTexts.CancelButton))
                return;

            var space = coordinator.Preflight.CheckFreeSpace(selected);
            if (!space.Ok)
            {
                StatusText.Text = UpdateTexts.NotEnoughSpace(space.Required, space.Available);
                return;
            }

            downloadCancellation = new CancellationTokenSource();
            InstallButton.Visibility = Visibility.Collapsed;
            DetailsButton.IsEnabled = false;
            CheckButton.IsEnabled = false;
            Progress.Visibility = Visibility.Visible;
            Progress.IsIndeterminate = false;
            Progress.Value = 0;
            CancelDownloadButton.Visibility = Visibility.Visible;
            StatusText.Text = UpdateTexts.Downloading(0, selected.Artifact.Size);
            try
            {
                var progress = new Progress<UpdateDownloadProgress>(value =>
                {
                    if (value.Total > 0) Progress.Value = Math.Min(100, value.Received * 100.0 / value.Total);
                    StatusText.Text = UpdateTexts.Downloading(value.Received, value.Total);
                });
                package = await coordinator.DownloadAsync(selected, progress, downloadCancellation.Token);
                CancelDownloadButton.Visibility = Visibility.Collapsed;
                Progress.IsIndeterminate = true;
                StatusText.Text = UpdateTexts.Verifying;
                await Task.Run(() => coordinator.VerifyDownloadedPackage(selected, package));
                Progress.IsIndeterminate = false;
                Progress.Value = 100;
                await InstallAsync(selected, package, tunnel);
            }
            catch (OperationCanceledException)
            {
                package = null;
                StatusText.Text = "Загрузка отменена.";
                ResetDownloadUi(selected);
            }
            catch (UpdateFailure failure)
            {
                package = null;
                UpdateLog.Warn($"update stopped {failure.WireCode}: {failure.Message}");
                StatusText.Text = failure.UserText;
                ResetDownloadUi(selected);
            }
            catch (Exception error)
            {
                package = null;
                UpdateLog.Error("update failed", error);
                StatusText.Text = UpdateTexts.Authenticity;
                ResetDownloadUi(selected);
            }
            finally
            {
                downloadCancellation?.Dispose();
                downloadCancellation = null;
            }
        }

        private void ResetDownloadUi(UpdateCandidate selected)
        {
            Progress.Visibility = Visibility.Collapsed;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            InstallButton.Visibility = Visibility.Visible;
            InstallButton.Content = UpdateTexts.UpdateButton(selected.Windows.ProductVersion);
            InstallButton.IsEnabled = true;
            DetailsButton.IsEnabled = true;
            CheckButton.IsEnabled = true;
        }

        private async Task InstallAsync(UpdateCandidate selected, DownloadedPackage downloaded, TunnelServices tunnel)
        {
            var others = coordinator.Preflight.FindOtherSessionInstances();
            if (others.Count > 0)
            {
                var user = others[0].User is { Length: > 0 } name ? $" ({name})" : "";
                UpdateDialog.Info(this, "MIGA открыта в другом сеансе", UpdateTexts.SecondSession, UpdateTexts.UnderstoodButton);
                StatusText.Text = UpdateTexts.SecondSession + user;
                ResetDownloadUi(selected);
                return;
            }

            if (model.HasUnsavedChanges)
            {
                if (!UpdateDialog.Confirm(this, "Неприменённые изменения", UpdateTexts.UnsavedChanges,
                        UpdateTexts.ApplyChangesButton, UpdateTexts.CancelButton))
                {
                    ResetDownloadUi(selected);
                    return;
                }
                var applied = await model.SaveAndApplyConfigurationAsync();
                if (!applied)
                {
                    StatusText.Text = "Изменения не применены. Обновление отменено.";
                    ResetDownloadUi(selected);
                    return;
                }
            }

            var space = coordinator.Preflight.CheckFreeSpace(selected);
            if (!space.Ok)
            {
                StatusText.Text = UpdateTexts.NotEnoughSpace(space.Required, space.Available);
                ResetDownloadUi(selected);
                return;
            }

            installing = true;
            CheckButton.IsEnabled = false;
            DetailsButton.IsEnabled = false;
            InstallButton.Visibility = Visibility.Collapsed;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            Progress.IsIndeterminate = true;
            Progress.Visibility = Visibility.Visible;
            StatusText.Text = UpdateTexts.Installing;
            InstallNote.Visibility = Visibility.Visible;
            CloseButton.Visibility = Visibility.Collapsed;

            InstallLaunchResult result;
            try
            {
                coordinator.BackupConfiguration(coordinator.Installed.ReleaseVersion, selected.Windows.ProductVersion);
                result = await Task.Run(() =>
                    coordinator.Installer.Install(downloaded, selected, coordinator.Installed));
            }
            catch (UpdateFailure failure)
            {
                UpdateLog.Warn($"pre-install step failed {failure.WireCode}: {failure.Message}");
                StatusText.Text = failure.UserText;
                FinishInstallFailure(selected);
                return;
            }
            catch (Exception error)
            {
                UpdateLog.Error("pre-install step failed", error);
                StatusText.Text = UpdateTexts.InstallFailed();
                FinishInstallFailure(selected);
                return;
            }

            if (result.Outcome == InstallLaunchOutcome.Handshake)
            {
                // Recheck immediately before the GUI exits: another session or unsaved
                // configuration appearing after the first preflight must abort cleanly.
                var lateOthers = coordinator.Preflight.FindOtherSessionInstances();
                if (lateOthers.Count > 0 || model.HasUnsavedChanges)
                {
                    UpdateLog.Warn($"late pre-close guard: sessions={lateOthers.Count} unsaved={model.HasUnsavedChanges}");
                    coordinator.Installer.AbortPendingInstall(result.InstallerProcessId);
                    if (result.PreviousTunnel is { } previous)
                        coordinator.Installer.RestoreTunnel(previous);
                    StatusText.Text = lateOthers.Count > 0 ? UpdateTexts.SecondSession : UpdateTexts.UnsavedChanges;
                    FinishInstallFailure(selected);
                    return;
                }
                UpdateLog.Info("handshake complete; closing the GUI for the installer");
                CloseForUpdate();
                return;
            }

            UpdateLog.Warn($"install launch failed outcome={result.Outcome} exit={result.ExitCode} " +
                           $"code={result.Failure?.WireCode}");
            StatusText.Text = result.Failure?.UserText ?? UpdateTexts.InstallFailed();
            FinishInstallFailure(selected);
        }

        private void FinishInstallFailure(UpdateCandidate selected)
        {
            installing = false;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            InstallNote.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
            InstallButton.Visibility = Visibility.Visible;
            InstallButton.Content = UpdateTexts.UpdateButton(selected.Windows.ProductVersion);
            InstallButton.IsEnabled = true;
            DetailsButton.IsEnabled = true;
            CheckButton.IsEnabled = true;
        }

        /// <summary>The GUI must exit before InstallValidate: the CA is already waiting for this PID.</summary>
        private void CloseForUpdate()
        {
            closing = true;
            try { Close(); } catch (InvalidOperationException) { }
            if (Owner is MainWindow main) main.CloseForUpdate();
            else Application.Current.Shutdown();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private void CancelDownloadButton_Click(object sender, RoutedEventArgs e)
        {
            downloadCancellation?.Cancel();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (installing && !closing)
            {
                e.Cancel = true;
                return;
            }
            downloadCancellation?.Cancel();
            base.OnClosing(e);
        }
    }
}
