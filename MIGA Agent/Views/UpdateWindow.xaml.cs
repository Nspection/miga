using System;
using System.ComponentModel;
using System.Diagnostics;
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
        private bool restartRequired;

        private void ClearOffer()
        {
            candidate = null;
            package = null;
            AvailableCard.Visibility = Visibility.Collapsed;
            InstallButton.Visibility = Visibility.Collapsed;
        }

        public UpdateWindow(UpdateCoordinator coordinator, MainViewModel model)
        {
            InitializeComponent();
            this.coordinator = coordinator;
            this.model = model;
            RefreshHeader();
            RestoreRetainedAttempt();
            this.Closed += (_, _) => downloadCancellation?.Cancel();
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
                ShowFailure(UpdateMarkerStore.RetryText(marker), retryAvailable: true);
                return;
            }
            // A completed 3010 install is not retryable, but the pending reboot must stay
            // visible: the tunnel does not work until Windows is restarted.
            if (marker != null && marker.Outcome == UpdateOutcomes.RebootRequired &&
                string.Equals(installed, marker.To, StringComparison.Ordinal))
            {
                UpdateLog.Info($"retained reboot-required attempt: exit={marker.InstallerExitCode}");
                restartRequired = true;
                CheckButton.IsEnabled = false;
                ShowFailure(UpdateTexts.RebootRequired, retryAvailable: false);
            }
            else if (marker is { Outcome: UpdateOutcomes.Failed } &&
                     string.Equals(installed, marker.To, StringComparison.Ordinal))
            {
                var text = marker.ServiceMissing ? UpdateTexts.ServiceMissing :
                    marker.ServiceStartError != null ? UpdateTexts.ServiceNotStarted : UpdateTexts.FilesMismatch;
                ShowFailure(text, retryAvailable: false);
            }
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
            if (installing || restartRequired) return;
            CheckButton.IsEnabled = false;
            CheckButton.Content = UpdateTexts.CheckButton;
            ClearOffer();
            Progress.Visibility = Visibility.Collapsed;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            HideErrorActions();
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
            DetailsButton.IsEnabled = true;
            HideErrorActions();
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
            if (installing || restartRequired || candidate is not { } selected) return;
            // The retained error card stays visible until the user really starts a new
            // attempt: cancelling the confirmation must not erase the 1602/1603 state.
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

            // A fresh attempt supersedes the retained one; the marker is rewritten by Launch.
            HideErrorActions();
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
                await InstallAsync(selected, package, downloadCancellation.Token);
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
                ResetDownloadUi(selected);
                ShowFailure(failure.UserText);
            }
            catch (Exception error)
            {
                package = null;
                UpdateLog.Error("update failed", error);
                ResetDownloadUi(selected);
                ShowFailure(UpdateTexts.Authenticity);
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

        internal static string? CloseBlockReason(MainViewModel model, bool adminBlocked)
        {
            if (adminBlocked)
                return "Завершите операцию управления VPS и сохраните изменения перед обновлением.";
            if (!model.CanInteractWithConfiguration)
                return "Дождитесь завершения изменения конфигурации.";
            if (model.NeedsCloseConfirmation || model.HasUnsavedChanges)
                return "Сохраните изменения в MIGA перед обновлением.";
            return null;
        }

        private async Task InstallAsync(UpdateCandidate selected, DownloadedPackage downloaded, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (UpdateRecovery.ServiceStartBlockReason(coordinator.Options) is { } reason)
            {
                ClearOffer();
                Progress.Visibility = Visibility.Collapsed;
                CheckButton.IsEnabled = true;
                ShowFailure(reason, retryAvailable: false);
                return;
            }
            var others = coordinator.Preflight.FindOtherSessionInstances();
            if (others.Count > 0)
            {
                var user = others[0].User is { Length: > 0 } name ? $" ({name})" : "";
                UpdateDialog.Info(this, "MIGA открыта в другом сеансе", UpdateTexts.SecondSession, UpdateTexts.UnderstoodButton);
                StatusText.Text = UpdateTexts.SecondSession + user;
                ResetDownloadUi(selected);
                return;
            }

            if (model.CanInteractWithConfiguration && model.HasUnsavedChanges)
            {
                if (!UpdateDialog.Confirm(this, "Неприменённые изменения", UpdateTexts.UnsavedChanges,
                        UpdateTexts.ApplyChangesButton, UpdateTexts.CancelButton))
                {
                    ResetDownloadUi(selected);
                    return;
                }
                var applied = await model.SaveAndApplyConfigurationAsync();
                token.ThrowIfCancellationRequested();
                if (!applied)
                {
                    StatusText.Text = "Изменения не применены. Обновление отменено.";
                    ResetDownloadUi(selected);
                    return;
                }
            }

            if (CloseBlockReason(model, Owner is MainWindow { AdminBlocksUpdate: true }) is { } blocked)
            {
                StatusText.Text = blocked;
                ResetDownloadUi(selected);
                return;
            }
            var space = coordinator.Preflight.CheckFreeSpace(selected);
            if (!space.Ok)
            {
                StatusText.Text = UpdateTexts.NotEnoughSpace(space.Required, space.Available);
                ResetDownloadUi(selected);
                return;
            }

            token.ThrowIfCancellationRequested();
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
                FinishInstallFailure(selected, failure.UserText);
                return;
            }
            catch (Exception error)
            {
                UpdateLog.Error("pre-install step failed", error);
                FinishInstallFailure(selected, UpdateTexts.InstallFailed(coordinator.Installed.ReleaseVersion));
                return;
            }

            if (result.Outcome == InstallLaunchOutcome.Handshake)
            {
                // Recheck immediately before the GUI exits: another session or unsaved
                // configuration appearing after the first preflight must abort cleanly.
                var lateOthers = coordinator.Preflight.FindOtherSessionInstances();
                var lateBlock = CloseBlockReason(model, Owner is MainWindow { AdminBlocksUpdate: true });
                if (lateOthers.Count > 0 || lateBlock != null)
                {
                    UpdateLog.Warn($"late pre-close guard: sessions={lateOthers.Count} unsaved={model.HasUnsavedChanges}");
                    coordinator.Installer.AbortPendingInstall(result.InstallerProcessId);
                    if (result.PreviousTunnel is { } previous)
                        coordinator.Installer.RestoreTunnel(previous);
                    FinishInstallFailure(selected,
                        lateOthers.Count > 0 ? UpdateTexts.SecondSession : lateBlock,
                        retryAvailable: false);
                    return;
                }
                UpdateLog.Info("handshake complete; closing the GUI for the installer");
                CloseForUpdate();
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
                retryAvailable: !rebootRequired);
        }

        /// <summary>
        /// Restores the actionable error state: the text plus «Повторить обновление» (same
        /// verified manifest/package, no repeated download) and «Открыть журнал». It is used
        /// for every early installer exit (1602/1618/1603/1625/…) and for pre-install failures.
        /// </summary>
        private void FinishInstallFailure(UpdateCandidate selected, string? message, bool retryAvailable = true)
        {
            installing = false;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            InstallNote.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
            if (restartRequired)
            {
                ClearOffer();
                CheckButton.IsEnabled = false;
                ShowFailure(UpdateTexts.RebootRequired, retryAvailable: false);
                return;
            }
            InstallButton.Visibility = Visibility.Visible;
            InstallButton.Content = UpdateTexts.UpdateButton(selected.Windows.ProductVersion);
            InstallButton.IsEnabled = true;
            DetailsButton.IsEnabled = true;
            CheckButton.IsEnabled = true;
            if (!string.IsNullOrEmpty(message)) ShowFailure(message, retryAvailable);
        }

        private void ShowFailure(string message, bool retryAvailable = true)
        {
            StatusText.Text = "";
            ErrorText.Text = message;
            RetryButton.Visibility = retryAvailable ? Visibility.Visible : Visibility.Collapsed;
            OpenLogButton.Visibility = Visibility.Visible;
            RetryButton.IsEnabled = true;
            OpenLogButton.IsEnabled = true;
            ErrorCard.Visibility = Visibility.Visible;
        }

        private void HideErrorActions()
        {
            ErrorCard.Visibility = Visibility.Collapsed;
            ErrorText.Text = "";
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
            if (installing || restartRequired) return;
            ClearOffer();
            var retained = UpdateMarkerStore.Read(coordinator.Options);
            RetryButton.IsEnabled = false;
            OpenLogButton.IsEnabled = false;
            CheckButton.IsEnabled = false;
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
                var result = await coordinator.CheckAsync(token);
                if (result.Status != UpdateCheckStatus.UpdateAvailable || result.Candidate is not { } selected)
                {
                    FinishRetry(null,
                        result.Failure?.UserText ?? UpdateTexts.UpToDate(result.Installed.ReleaseVersion));
                    return;
                }
                var cached = retained?.PackageSha256 is { Length: 64 } hash &&
                             string.Equals(hash, selected.Artifact.Sha256, StringComparison.OrdinalIgnoreCase) &&
                             retained.To == selected.Windows.ProductVersion;
                if (!cached)
                {
                    // A different offer requires the normal explicit confirmation.
                    Progress.Visibility = Visibility.Collapsed;
                    Progress.IsIndeterminate = false;
                    CheckButton.IsEnabled = InstallButton.IsEnabled = true;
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
                        StatusText.Text = UpdateTexts.Downloading(value.Received, value.Total);
                    }
                });
                package = await coordinator.DownloadAsync(selected, progress, token);
                CancelDownloadButton.Visibility = Visibility.Collapsed;
                Progress.IsIndeterminate = true;
                StatusText.Text = UpdateTexts.Verifying;
                await Task.Run(() => coordinator.VerifyDownloadedPackage(selected, package));
                Progress.IsIndeterminate = false;
                Progress.Value = 100;
                await InstallAsync(selected, package, token);
            }
            catch (OperationCanceledException)
            {
                package = null;
                RetryButton.IsEnabled = true;
                OpenLogButton.IsEnabled = true;
                CheckButton.IsEnabled = true;
                InstallButton.IsEnabled = true;
                Progress.IsIndeterminate = false;
                Progress.Visibility = Visibility.Collapsed;
                StatusText.Text = UpdateTexts.RetryCancelled;
                ClearOffer();
            }
            catch (UpdateFailure failure)
            {
                package = null;
                UpdateLog.Warn($"retry stopped {failure.WireCode}: {failure.Message}");
                FinishRetry(candidate, failure.UserText);
            }
            catch (Exception error)
            {
                package = null;
                UpdateLog.Error("retry failed", error);
                FinishRetry(candidate, UpdateTexts.InstallFailed(coordinator.Installed.ReleaseVersion));
            }
            finally
            {
                CancelDownloadButton.Visibility = Visibility.Collapsed;
                downloadCancellation?.Dispose();
                downloadCancellation = null;
            }
        }

        private void FinishRetry(UpdateCandidate? selected, string message)
        {
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            CheckButton.IsEnabled = true;
            InstallButton.IsEnabled = true;
            ClearOffer();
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
