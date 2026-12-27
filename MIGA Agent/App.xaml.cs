using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.IO;
using System.Security.Principal;
using System.Windows;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent
{
    public partial class App : Application
    {
        private static IHost? _host;
        private Mutex? instance;
        private bool ownsInstance;
        private (UpdateInstaller Installer, InstallLaunchResult Result, string TargetVersion)? updateApprovalOnExit;
        private ElevatedShutdownAcknowledgement? elevatedAcknowledgementOnExit;

        public static IServiceProvider Services => _host?.Services ?? throw new InvalidOperationException("Host is not built.");

        private readonly CancellationTokenSource activationStopping = new();

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            if (e.Args is [CaptureControl.ResetSwitch, var revision])
            {
                Shutdown(CaptureControl.ResetOffline(revision));
                return;
            }
            if (e.Args is [WindowsServiceControl.Switch, var action])
            {
                Shutdown(WindowsServiceControl.Run(action));
                return;
            }
            if (e.Args is [ElevatedUpdate.Switch, var pipeName])
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                int code = 1;
                try { code = await ElevatedUpdate.RunAsync(pipeName); }
                catch (Exception error) { UpdateLog.Warn("Installer stopped: " + error.GetType().Name); }
                Shutdown(code);
                return;
            }
            RuleCatalog.UseWebView(WebViewCatalog.LoadAsync);
            ThemePreference.Initialize(this);
            using var identity = WindowsIdentity.GetCurrent();
            instance = new Mutex(false, @"Local\MIGA.Client.Gui.v2-" + identity.User?.Value);
            try { ownsInstance = instance.WaitOne(0); } catch (AbandonedMutexException) { ownsInstance = true; }

            if (!ownsInstance)
            {
                try
                {
                    string? invitation = await ReadActivationAsync(e.Args);
                    if (invitation != null) await ClientFileActivation.ForwardAsync(invitation);
                    else MessageDialog.ShowMessage(null, "MIGA уже открыт.", "MIGA");
                }
                catch
                {
                    MessageDialog.ShowMessage(null,
                        "Не удалось передать приглашение в открытое окно MIGA. Откройте файл из этого окна.", "MIGA");
                }
                Shutdown();
                return;
            }

            _host = CreateHostBuilder().Build();
            await _host.StartAsync();

            var window = Services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Show();
            if (e.Args is [ElevatedUpdate.CancelledSwitch])
            {
                var installed = Services.GetRequiredService<UpdateCoordinator>().Installed.ReleaseVersion;
                Services.GetRequiredService<NotificationCenter>().Show("Установка отменена",
                    UpdateTexts.Cancelled(installed), NotificationKind.Warning);
            }
            else _ = ReportUpdateRecoveryAsync();
            var model = Services.GetRequiredService<MainViewModel>();
            await model.Initialization;
            if (activationStopping.IsCancellationRequested) return;

            async Task OpenInvitationAsync(string invitation)
            {
                try
                {
                    if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                    window.Activate();
                    await window.OpenUserPackageAsync(invitation, InvitationImportSource.External);
                }
                catch (Exception error)
                {
                    Services.GetRequiredService<IDialogService>().ShowError(
                        error is InvalidDataException or IOException ? error.Message : "Не удалось импортировать приглашение MIGA.");
                }
            }

            try
            {
                string? invitation = await ReadActivationAsync(e.Args);
                if (invitation != null) await OpenInvitationAsync(invitation);
            }
            catch (Exception error)
            {
                Services.GetRequiredService<IDialogService>().ShowError(
                    error is InvalidDataException ? error.Message : "Не удалось открыть приглашение MIGA.");
            }
            if (!activationStopping.IsCancellationRequested)
                _ = ClientFileActivation.ListenAsync(OpenInvitationAsync, activationStopping.Token);
            window.RefreshInvitationRecovery();
        }

        private async Task ReportUpdateRecoveryAsync()
        {
            try
            {
                var options = Services.GetRequiredService<UpdateCoordinator>().Options;
                PostLaunchReport? report = null;
                var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
                while (!activationStopping.IsCancellationRequested)
                {
                    report = await Task.Run(() => UpdateRecovery.EvaluateAndApply(options), activationStopping.Token)
                        .ConfigureAwait(false);
                    if (report != null) break;
                    if (!UpdateRecovery.IsRecoveryPending(options) || DateTimeOffset.UtcNow >= deadline) break;
                    await Task.Delay(2000).ConfigureAwait(false);
                }
                if (report == null && UpdateRecovery.IsRecoveryPending(options))
                    report = await Task.Run(() => UpdateRecovery.EvaluateAndApply(options), activationStopping.Token)
                        .ConfigureAwait(false);
                await PackageMaintenance.RecoverAsync(options, activationStopping.Token).ConfigureAwait(false);
                if (report == null) return;
                var kind = report.Outcome switch
                {
                    PostLaunchOutcome.Failed => NotificationKind.Error,
                    PostLaunchOutcome.RebootRequired => NotificationKind.Warning,
                    PostLaunchOutcome.Cancelled => NotificationKind.Warning,
                    PostLaunchOutcome.Busy => NotificationKind.Warning,
                    _ => NotificationKind.Success
                };
                await Dispatcher.InvokeAsync(() =>
                    Services.GetRequiredService<NotificationCenter>().Show(report.Title, report.Message, kind));
            }
            catch (Exception error)
            {
                UpdateLog.Error("post-launch update check failed", error);
            }
        }

        private static async Task<string?> ReadActivationAsync(string[] args) => args switch
        {
            [ElevatedUpdate.CancelledSwitch] => null,
            [var path] => await ClientFileActivation.ReadFileAsync(path),
            _ => null
        };


        private static IHostBuilder CreateHostBuilder()
        {
            return Host.CreateDefaultBuilder()
                .ConfigureServices((context, services) =>
                {
                    // Регистрация сервисов
                    services.AddSingleton<ILocalServiceManager, LocalServiceManager>();
                    services.AddSingleton<IClientConfigService, ClientConfigService>();

                    services.AddSingleton<NotificationCenter>();
                    services.AddSingleton<IDialogService, DialogService>();

                    // Регистрация ViewModel и окон
                    services.AddSingleton<MainViewModel>();
                    services.AddSingleton(_ => new UpdateCoordinator(UpdateOptions.CreateDefault()));
                    services.AddSingleton<MainWindow>();
                });
        }

        internal void SetUpdateApprovalOnExit(UpdateInstaller installer, InstallLaunchResult? approval, string targetVersion) =>
            updateApprovalOnExit = approval == null ? null : (installer, approval, targetVersion);

        internal void SetElevatedAcknowledgementOnExit(ElevatedShutdownAcknowledgement? acknowledgement) =>
            elevatedAcknowledgementOnExit = acknowledgement;

        protected override async void OnExit(ExitEventArgs e)
        {
            // The direct administrator path approves only a deliberate update exit.
            // The MSI still holds our process handle and waits for it to terminate.
            var approval = updateApprovalOnExit;
            updateApprovalOnExit = null;
            if (approval is { } waiting)
            {
                try
                {
                    if (!waiting.Installer.FinishGuiShutdown(waiting.Result, e.ApplicationExitCode == 0,
                            waiting.TargetVersion))
                        UpdateLog.Warn("MSI cancelled during GUI shutdown: update approval conditions were not met");
                }
                catch (Exception error) { UpdateLog.Error("could not approve MSI during GUI shutdown", error); }
            }
            var acknowledgement = elevatedAcknowledgementOnExit;
            elevatedAcknowledgementOnExit = null;
            if (acknowledgement != null)
            {
                try { if (e.ApplicationExitCode == 0) acknowledgement.Acknowledge(); }
                catch (Exception error) { UpdateLog.Error("could not acknowledge GUI shutdown to the installer helper", error); }
                finally { acknowledgement.Dispose(); }
            }
            activationStopping.Cancel();
            if (_host != null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
            if (ownsInstance) instance?.ReleaseMutex();
            instance?.Dispose();
            base.OnExit(e);
        }
    }
}
