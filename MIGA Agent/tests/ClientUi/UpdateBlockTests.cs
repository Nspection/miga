using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MIGA_Agent;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;
using Miga.UpdateManifest;

/// <summary>
/// MIGA-26 regression suite:
/// 1. Eliminates false/sticky AdminPanel/ManagedServerViewModel blockers (empty IsDraft,
///    background RunAccessAsync cancelled on NavigateBack/hide, IsDirty baseline & revert,
///    IsEditingSshPassword reset on save/back/error, legacy DNS/log baseline reset,
///    BoundVpsSsh PendingSshPassword immediate persistence).
/// 2. Verifies every real blocker shows its concrete reason + safe step + quick-nav
///    inside AvailableCard right above InstallButton, auto-scrolls into ContentScroll,
///    and logs to updater.log without secrets (including UAC cancel, ElevatedUpdate refusal,
///    canClose late guard, second session, low space, VPS/VPN states, UpdateNoticeCard).
/// 3. Verifies resolving the blocker retries in the SAME process using the cached MSI
///    without restarting MIGA, without re-downloading, without double launch, and that
///    MainWindow.CloseForUpdate() (_forceClose) is never blocked by AdminPanel.CloseSection().
/// </summary>
internal static class UpdateBlockTests
{
    public static async Task RunAsync(string workDirectory)
    {
        Directory.CreateDirectory(workDirectory);
        var application = Application.Current;
        var previousTheme = ThemePreference.Selected;
        var previousMainWindow = application.MainWindow;
        var previousRules = RuleCatalog.FileName;
        ThemePreference.Apply(application, "Dark");
        RuleCatalog.FileName = Path.Combine(workDirectory, "rules-source");

        try
        {
            await VerifyAdminPanelStickyLocksFixedAsync(Path.Combine(workDirectory, "admin-locks"));
            await VerifyBoundVpsSshPendingPasswordSavedAsync(Path.Combine(workDirectory, "bound-ssh"));
            await VerifyUpdateWindowBlockersAndCachedRetryAsync(Path.Combine(workDirectory, "update-flow"));
            await VerifyMainWindowForceCloseBypassAsync(Path.Combine(workDirectory, "force-close"));

            Console.WriteLine("MIGA-26 regression: sticky VPS locks, BoundVpsSsh password persistence, inline blockers, updater.log (no secrets), cached MSI retry without restart, and _forceClose passed");
        }
        finally
        {
            RuleCatalog.FileName = previousRules;
            application.MainWindow = previousMainWindow;
            ThemePreference.Apply(application, previousTheme);
        }
    }

    private static async Task VerifyAdminPanelStickyLocksFixedAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        const string host = "203.0.113.42";
        const string user = "root";
        var config = new AdminConfigService(Path.Combine(dir, "admin.json"));
        var fingerprint = new string('A', 64);
        var store = new SshPasswordStore(config.FilePath + ".ssh-passwords",
            (h, p, fp) => h == host && p == 22 && fp == fingerprint);
        var credId = Guid.NewGuid();
        store.Save(credId, new(host, 22, user, fingerprint, "saved-fixture-secret"));
        await config.SaveAsync([new("NewYork", host, user, SshCredentialId: credId)]);

        var ssh = DispatchProxy.Create<ISshManager, ControlledSsh>();
        var fake = (ControlledSsh)(object)ssh;
        fake.Fingerprint = fingerprint;

        var dialogs = DispatchProxy.Create<IDialogService, UnifiedServersTests.TestDialogs>();
        using var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), config)
        {
            CreateSshManager = () => ssh,
            CardPinCheck = (h, p, fp) => h == host && p == 22 && fp == fingerprint
        };
        var window = new Window
        {
            Content = panel, Width = 840, Height = 640,
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000
        };
        window.Show();
        try
        {
            await panel.ActivateAsync();
            var list = (ListView)panel.FindName("VpsTable");
            var details = (ContentControl)panel.FindName("VpsDetails");
            var card = (ServerAdministrationCard)list.Items[0];
            var server = card.Ssh!;
            server.ConfigureSshPasswords(store, credId);
            server.MarkClean();

            Require(!panel.BlocksUpdate && panel.DiagnoseUpdateBlocker("1.4.16") == null,
                "clean saved VPS card must not block update");

            // 1) Empty IsDraft must NOT block update; typing makes it block; clearing or NavigateBack unblocks.
            panel.AddVpsServer();
            await Drain(window.Dispatcher);
            var draftCard = (ServerAdministrationCard)details.Content;
            var draft = draftCard.Ssh!;
            Require(draft.IsDraft && !draft.HasUnsavedDraftChanges, "fresh draft must not report edits");
            Require(!panel.BlocksUpdate && panel.DiagnoseUpdateBlocker("1.4.16") == null,
                "empty IsDraft must NOT block update after switching tabs");
            draft.ServerIp = "198.51.100.10";
            Require(draft.HasUnsavedDraftChanges && panel.DiagnoseUpdateBlocker("1.4.16")?.Code == UpdateBlockCode.VpsDirty,
                "non-empty draft must block update");
            draft.ServerIp = "";
            Require(!draft.HasUnsavedDraftChanges && !panel.BlocksUpdate,
                "clearing draft input back to empty must clear block");
            draft.ServerSshPassword = "draft-secret-password";
            Require(panel.DiagnoseUpdateBlocker("1.4.16")?.Code == UpdateBlockCode.VpsDirty,
                "draft with typed password must block update");
            Require(panel.NavigateBack(), "NavigateBack on draft");
            await Drain(window.Dispatcher);
            Require(!panel.BlocksUpdate && panel.DiagnoseUpdateBlocker("1.4.16") == null,
                "leaving draft via Back must clear block");

            // 2) Background auto-read (ShowDetails -> RunAccessAsync) must cancel immediately on NavigateBack.
            var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.OnConnect = async () =>
            {
                connectEntered.TrySetResult();
                await releaseConnect.Task;
            };
            var rowBtn = FindButton(list, "NewYork");
            rowBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Drain(window.Dispatcher);
            Require(panel.DiagnoseUpdateBlocker("1.4.16")?.Code == UpdateBlockCode.VpsBusy,
                "in-progress auto-connect must report VpsBusy while still on card");
            Require(panel.NavigateBack(), "NavigateBack during hanging RunAccessAsync");
            await WaitUntilAsync(window.Dispatcher, () => !panel.BlocksUpdate && server.IsNotBusy, 5,
                "background RunAccessAsync was not cancelled on ShowVpsList");
            releaseConnect.TrySetResult();
            fake.OnConnect = null;

            // 2b) Leaving AdminPanel visibility must cancel background RunAccessAsync, clear VpsLoading,
            //     mark sleeping for reconnect on return, and stale cancelled ConnectAsync must NOT break the fresh session.
            var connectEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseConnect2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int connectAttempt2 = 0;
            fake.OnConnect = async () =>
            {
                if (Interlocked.Increment(ref connectAttempt2) == 1)
                {
                    connectEntered2.TrySetResult();
                    await releaseConnect2.Task;
                }
            };
            rowBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await connectEntered2.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Drain(window.Dispatcher);
            panel.Visibility = Visibility.Collapsed;
            await WaitUntilAsync(window.Dispatcher, () => !panel.BlocksUpdate && server.IsNotBusy, 5,
                "background RunAccessAsync was not cancelled when AdminPanel became hidden");
            Require(!panel.BlocksUpdate && details.Tag == null &&
                    ReferenceEquals(details.ContentTemplate, panel.Resources["VpsContent"]),
                "hiding AdminPanel during auto-access must clear VpsLoading spinner and not block updates");

            // Return to visible tab BEFORE NavigateBack: TouchManagement triggers fresh reconnect;
            // releasing the stale first ConnectAsync task afterward must not disconnect the active session.
            panel.Visibility = Visibility.Visible;
            await WaitUntilAsync(window.Dispatcher,
                () => connectAttempt2 >= 2 && server.IsSshConnected && details.Tag == null && !panel.BlocksUpdate, 5,
                "returning to AdminPanel did not complete fresh reconnect and clear VpsLoading");
            releaseConnect2.TrySetResult();
            await Drain(window.Dispatcher);
            await Task.Delay(50);
            await Drain(window.Dispatcher);
            Require(server.IsSshConnected && fake.Connected && details.Tag == null &&
                    ReferenceEquals(details.ContentTemplate, panel.Resources["VpsContent"]) && !panel.BlocksUpdate,
                "stale cancelled ConnectAsync disconnected the fresh SSH session or stuck VpsLoading");
            fake.OnConnect = null;
            if (server.IsSshConnected) server.DisconnectSsh();
            panel.NavigateBack();
            await Drain(window.Dispatcher);

            // 3) IsDirty baseline comparison + revert on Back + save clears dirty.
            typeof(AdminPanel).GetMethod("ShowDetails", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(panel, [card, false]);
            await Drain(window.Dispatcher);
            server.ConnectionName = "NewYork-Edited";
            Require(server.IsDirty && panel.DiagnoseUpdateBlocker("1.4.16")?.Code == UpdateBlockCode.VpsDirty,
                "renamed card must report VpsDirty");
            server.ConnectionName = "NewYork";
            Require(!server.IsDirty && !panel.BlocksUpdate,
                "reverting ConnectionName back to saved value must clear IsDirty");
            server.ConnectionName = "NewYork-Unsaved";
            Require(server.IsDirty, "ConnectionName edit must mark dirty");
            panel.NavigateBack();
            await Drain(window.Dispatcher);
            Require(server.ConnectionName == "NewYork" && !server.IsDirty && !panel.BlocksUpdate,
                "NavigateBack without saving must revert ConnectionName and clear IsDirty");

            // 4) IsEditingSshPassword: Back without Cancel, network error + Back, SaveLocalRecordAsync.
            typeof(AdminPanel).GetMethod("ShowDetails", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(panel, [card, false]);
            await Drain(window.Dispatcher);
            card.EditingOwner = true;
            card.Notify();
            server.EditSshPasswordCommand.Execute(null);
            server.ServerSshPassword = "secret-replacement-pw";
            var sshBlk = panel.DiagnoseUpdateBlocker("1.4.16");
            Require(sshBlk?.Code == UpdateBlockCode.VpsSshPassword && sshBlk.Reason.Contains("NewYork") && sshBlk.Reason.Contains(host),
                "SSH password edit must report VpsSshPassword with server name and host");
            // Simulate leaving EditingOwner via Back without clicking "Отменить замену"
            panel.NavigateBack();
            await Drain(window.Dispatcher);
            Require(!server.IsEditingSshPassword && server.ServerSshPassword == "" && !panel.BlocksUpdate,
                "closing EditingOwner via Back must cancel IsEditingSshPassword");

            // Network error while IsEditingSshPassword == true: blocks while open, clears on Back.
            card.EditingOwner = true;
            card.Notify();
            server.EditSshPasswordCommand.Execute(null);
            server.ServerSshPassword = "secret-network-retry-pw";
            fake.OnConnect = () => throw new SocketException((int)SocketError.TimedOut);
            await server.ToggleSshCommand.ExecuteAsync(null);
            fake.OnConnect = null;
            Require(server.IsEditingSshPassword && panel.DiagnoseUpdateBlocker("1.4.16")?.Code == UpdateBlockCode.VpsSshPassword,
                "transport failure in password edit preserves draft on open card and diagnoses VpsSshPassword");
            panel.NavigateBack();
            await Drain(window.Dispatcher);
            Require(!server.IsEditingSshPassword && server.ServerSshPassword == "" && !panel.BlocksUpdate,
                "NavigateBack after network failure must clear IsEditingSshPassword");

            // SaveLocalRecordAsync when User and SshCredentialId are unchanged must still clear IsEditingSshPassword.
            card.EditingOwner = true;
            card.Notify();
            server.EditSshPasswordCommand.Execute(null);
            Require(server.IsEditingSshPassword, "expected IsEditingSshPassword=true");
            var saveLocal = typeof(AdminPanel).GetMethod("SaveLocalRecordAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var savedLocal = await (Task<bool>)saveLocal.Invoke(panel, [server, new ManagedServerEntry("NewYork", host, user, SshCredentialId: credId), null])!;
            Require(savedLocal && !server.IsEditingSshPassword && !panel.BlocksUpdate,
                "SaveLocalRecordAsync must clear IsEditingSshPassword even when User and SshCredentialId did not change");

            // 5) Legacy DNS/Log baseline reset on NavigateBack.
            card.EditingOwner = false;
            var legacyBinding = new VerifiedVpsManagement(host, fake.VpnFingerprint, host, 22, user, fingerprint);
            server.LoadManagementBinding(new ManagedServerEntry("NewYork", host, user, legacyBinding, credId, AcceptedManagement: legacyBinding));
            await server.ToggleSshCommand.ExecuteAsync(null);
            await WaitUntilAsync(window.Dispatcher, () => !panel.IsBusy, 5, "admin panel save did not settle after SSH connect");
            Require(server.IsSshConnected && server.CanManageInstalled && server.DnsServer == "8.8.8.8" && server.ServerLogLevel == "info",
                "connected SSH did not observe legacy settings");
            server.DnsServer = "1.1.1.1";
            server.ServerLogLevel = "debug";
            Require(server.HasUnsavedLegacySettings && panel.DiagnoseUpdateBlocker("1.4.16")?.Code == UpdateBlockCode.VpsDirty,
                "edited legacy DNS/log must report VpsDirty");
            panel.NavigateBack();
            await Drain(window.Dispatcher);
            Require(server.DnsServer == "8.8.8.8" && server.ServerLogLevel == "info" &&
                !server.HasUnsavedLegacySettings && !panel.BlocksUpdate,
                "NavigateBack must reset legacy DNS/log edits and baselines");
            server.DisconnectSsh();
        }
        finally
        {
            window.Close();
            await Drain(window.Dispatcher);
        }
    }

    private static async Task VerifyBoundVpsSshPendingPasswordSavedAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        const string host = "203.0.113.55";
        const string user = "root";
        var ssh = DispatchProxy.Create<ISshManager, ControlledSsh>();
        var fake = (ControlledSsh)(object)ssh;
        var sshFp = new string('B', 64);
        var vpnFp = new string('C', 64);
        fake.Fingerprint = sshFp;
        fake.VpnFingerprint = vpnFp;

        var config = new AdminConfigService(Path.Combine(dir, "bound-admin.json"));
        var binding = new VerifiedVpsManagement(host, vpnFp, host, 22, user, sshFp);
        await config.SaveAsync([new("BoundServer", host, user, binding, AcceptedManagement: binding)]);

        var dialogs = DispatchProxy.Create<IDialogService, UnifiedServersTests.TestDialogs>();
        using var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), config)
        {
            CreateSshManager = () => ssh,
            CardPinCheck = (h, p, fp) => h == host && p == 22 && fp == sshFp
        };
        await panel.ActivateAsync();
        var list = (ListView)panel.FindName("VpsTable");
        var card = (ServerAdministrationCard)list.Items[0];
        var server = card.Ssh!;
        server.VerifyCardPin = (h, p, fp) => h == host && p == 22 && fp == sshFp;

        var result = await server.RunAcceptedManagementAsync(
            "status",
            () => true,
            () => Task.FromResult<ManagedServerViewModel.VpsPasswordInput?>(new("bound-secret-password", save: true)),
            _ => Task.CompletedTask,
            (h, p, fp) => h == host && p == 22 && fp == sshFp);

        Require(result == BoundVpsSsh.Result.Completed, "BoundVpsSsh did not complete");
        await WaitUntilAsync(panel.Dispatcher, () => !panel.IsBusy && server.PendingSshPassword == null, 5,
            "PendingSshPassword staged by BoundVpsSsh was not saved automatically via ServerChanged");
        var entries = await config.LoadAsync();
        Require(entries.Single().SshCredentialId != null && !panel.BlocksUpdate && panel.DiagnoseUpdateBlocker("1.4.16") == null,
            "BoundVpsSsh saved credential did not persist or left sticky block");
        server.DisconnectSsh();
    }

    private static async Task VerifyUpdateWindowBlockersAndCachedRetryAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var msiPath = Path.Combine(dir, "fixture-1.4.16.msi");
        CreateMinimalMsi(msiPath, "1.4.16");
        var msiIdentity = MsiIdentity.Read(msiPath);
        Require(msiIdentity.ProductVersion == "1.4.16" && msiIdentity.ProductName == UpdateOptions.MigaProductName,
            $"CreateMinimalMsi identity mismatch: {msiIdentity}");
        var msiBytes = File.ReadAllBytes(msiPath);

        using var authority = new Miga26Authority("1.4.16", msiBytes);
        var updatesRoot = Path.Combine(dir, "updates");
        var installDir = Path.Combine(dir, "install");
        Directory.CreateDirectory(installDir);
        var options = new UpdateOptions
        {
            Channel = "qa",
            UserCache = true,
            TrustKeyringJson = authority.Keyring,
            UpdatesRoot = updatesRoot,
            BackupRoot = Path.Combine(dir, "backup"),
            RecoveryRoot = Path.Combine(dir, "recovery"),
            InstallDirectory = installDir,
            InstalledVersionOverride = "1.4.15",
            HardenDownloadStaging = false,
            PendingRebootOverride = false,
            AllowNonStandardHttpsPort = false,
            LastShownPath = Path.Combine(dir, "user", "update-notification", "last-shown.json")
        };

        var handler = new CountingHandler(authority.Manifest, msiBytes);
        var stateStore = new FileUpdateStateStore(options, hardenAcl: false, useDpapi: false, useRegistry: false);
        using var coordinator = new UpdateCoordinator(options, stateStore, handler, new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
            new UpdateLastCheckStore(Path.Combine(updatesRoot, "last-check.json")));

        var adminConfig = new AdminConfigService(Path.Combine(dir, "admin.json"));
        const string host = "203.0.113.42";
        const string secretPassword = "SUPER_SECRET_SSH_PASSWORD_DO_NOT_LOG";
        var sshFp = new string('D', 64);
        var pwStore = new SshPasswordStore(adminConfig.FilePath + ".ssh-passwords", (_, _, _) => true);
        var credId = Guid.NewGuid();
        pwStore.Save(credId, new(host, 22, "root", sshFp, secretPassword));
        await adminConfig.SaveAsync([new("NewYork", host, "root", SshCredentialId: credId)]);

        var configService = new ClientConfigService(Path.Combine(dir, "client-config.json"));
        var localService = (ILocalServiceManager)Activator.CreateInstance(
            typeof(Program).Assembly.GetType("Program+DelayedService")!, true)!;
        var dialogs = DispatchProxy.Create<IDialogService, UnifiedServersTests.TestDialogs>();
        var model = new MainViewModel(localService, configService, dialogs);
        await model.Initialization;

        var check = await coordinator.CheckAsync(CancellationToken.None);
        Require(check.Status == UpdateCheckStatus.UpdateAvailable && coordinator.CurrentOffer != null,
            "MIGA-26 fixture did not produce verified offer 1.4.16");

        var mainWindow = new MainWindow(model, new NotificationCenter(), dialogs, adminConfig, coordinator)
        {
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000,
            Width = 1000, Height = 570
        };
        mainWindow.Show();
        await Drain(mainWindow.Dispatcher);

        try
        {
            // Activate AdminPanel inside MainWindow
            var showManaged = typeof(MainWindow).GetMethod("ShowManagedServersAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var adminPanel = await (Task<AdminPanel>)showManaged.Invoke(mainWindow, null)!;
            await adminPanel.ActivateAsync();
            var table = (ListView)adminPanel.FindName("VpsTable");
            var nyCard = (ServerAdministrationCard)table.Items[0];
            var nyServer = nyCard.Ssh!;
            nyServer.ConfigureSshPasswords(pwStore, credId);
            nyServer.MarkClean();

            // Clean state: opening UpdateWindow from Settings has NO blocker.
            var openWin = typeof(MainWindow).GetMethod("OpenOrActivateUpdateWindow", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var uw = (UpdateWindow)openWin.Invoke(mainWindow, null)!;
            // Force a short window height so ContentScroll must scroll to show BlockCallout + InstallButton.
            uw.MaxHeight = 320;
            uw.Left = -12000;
            uw.Top = -12000;
            await Drain(uw.Dispatcher);

            Border BlockCallout() => (Border)uw.FindName("BlockCallout");
            TextBlock BlockReason() => (TextBlock)uw.FindName("BlockReasonText");
            TextBlock BlockStep() => (TextBlock)uw.FindName("BlockStepText");
            TextBlock BlockCacheNote() => (TextBlock)uw.FindName("BlockCacheNoteText");
            Button BlockNav() => (Button)uw.FindName("BlockNavigateButton");
            Button BlockOpenLog() => (Button)uw.FindName("BlockOpenLogButton");

            async Task TriggerInstallAndAssertBlockedAsync(UpdateBlockCode expectedCode, string expectedReasonSubstring)
            {
                uw.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(uw.Dispatcher, () => !uw.IsInstallFlowActive, 10,
                    $"install flow did not finish for {expectedCode}");
                await Drain(uw.Dispatcher);
                await Drain(uw.Dispatcher);
                Require(BlockCallout().IsVisible && uw.AvailableCard.IsVisible && uw.InstallButton.IsVisible,
                    $"{expectedCode}: BlockCallout and InstallButton must be visible inside AvailableCard");
                Require(uw.ActiveBlock?.Code == expectedCode,
                    $"{expectedCode}: expected code {expectedCode}, got {uw.ActiveBlock?.Code}");
                Require(BlockReason().Text.Contains(expectedReasonSubstring, StringComparison.Ordinal),
                    $"{expectedCode}: reason \"{BlockReason().Text}\" did not mention \"{expectedReasonSubstring}\"");
                Require(!string.IsNullOrWhiteSpace(BlockStep().Text), $"{expectedCode}: step must be non-empty");
                Require(!BlockReason().Text.Contains(secretPassword, StringComparison.Ordinal) &&
                        !BlockStep().Text.Contains(secretPassword, StringComparison.Ordinal),
                    $"{expectedCode}: secret password leaked to UI");
                if (uw.ContentScroll.ScrollableHeight > 0)
                    Require(uw.ContentScroll.VerticalOffset > 0, $"{expectedCode}: ContentScroll did not auto-scroll BlockCallout into view");
            }

            // (A) VpsBusy
            nyCard.Busy = true;
            await TriggerInstallAndAssertBlockedAsync(UpdateBlockCode.VpsBusy, "NewYork");
            Require(BlockReason().Text.Contains(host, StringComparison.Ordinal), "VpsBusy missing IP");
            Require(BlockNav().IsVisible, "VpsBusy missing quick navigation button");
            nyCard.Busy = false;

            // (B) VpsSshPassword (with secret password typed - must NOT appear in updater.log!)
            nyServer.EditSshPasswordCommand.Execute(null);
            nyServer.ServerSshPassword = secretPassword;
            await TriggerInstallAndAssertBlockedAsync(UpdateBlockCode.VpsSshPassword, "NewYork");
            nyServer.CancelSshPasswordEdit();

            // (C) VpsDirty + quick navigation button preserves edits and jumps to card without restart
            nyServer.ConnectionName = "NewYork-DraftEdit";
            await TriggerInstallAndAssertBlockedAsync(UpdateBlockCode.VpsDirty, "NewYork-DraftEdit");
            BlockNav().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Drain(mainWindow.Dispatcher);
            Require(uw.IsWindowClosed, "quick nav button did not close UpdateWindow");
            Require(nyServer.ConnectionName == "NewYork-DraftEdit" && nyServer.IsDirty,
                "quick nav lost unsaved VPS edits");
            Require(((FrameworkElement)mainWindow.FindName("ManagedServersPane")).IsVisible &&
                    ReferenceEquals(((ContentControl)adminPanel.FindName("VpsDetails")).Content, nyCard),
                "quick nav did not open the blocking VPS card");
            // Revert dirty name back cleanly
            nyServer.ConnectionName = "NewYork";
            Require(!nyServer.IsDirty, "reverting name did not clean state");

            // Reopen UpdateWindow for remaining blocker checks
            uw = (UpdateWindow)openWin.Invoke(mainWindow, null)!;
            uw.MaxHeight = 320;
            uw.Left = -12000;
            uw.Top = -12000;
            await Drain(uw.Dispatcher);

            // (D) VpsPending (HasPending)
            var pendingCh = new ServerAdminChannel("SSH", "ssh", host,
                JsonSerializer.SerializeToElement(new { management = 1 }),
                (_, _, _, _) => throw new IOException("lost reply"));
            try { await nyCard.Operations.ExecuteAsync(pendingCh, Guid.NewGuid(), "settings", "set", new Dictionary<string, object?> { ["revision"] = 1 }); }
            catch (ServerAdminOutcomeUnknownException) { }
            Require(nyCard.HasPending, "fixture did not produce HasPending");
            await TriggerInstallAndAssertBlockedAsync(UpdateBlockCode.VpsPending, "NewYork");
            // Resolve pending op via check
            var confirmCh = new ServerAdminChannel("SSH", "ssh", host,
                JsonSerializer.SerializeToElement(new { management = 1 }),
                (_, _, _, _) => Task.FromResult(JsonSerializer.SerializeToElement(new { revision = 2 })));
            await nyCard.Operations.CheckAsync(confirmCh, false);
            Require(!nyCard.HasPending, "pending op did not clear");

            // (E) VpnDirty
            model.TunnelMaxMss = "1380";
            Require(model.HasUnsavedChanges, "VPN edit did not set HasUnsavedChanges");
            await TriggerInstallAndAssertBlockedAsync(UpdateBlockCode.VpnDirty, "VPN");
            Require(BlockNav().IsVisible, "VpnDirty missing nav button");
            model.DiscardNetworkDraft();
            Require(!model.HasUnsavedChanges, "DiscardNetworkDraft did not clear HasUnsavedChanges");

            // (F) VpnBusy
            var busyField = typeof(MainViewModel).GetField("_serviceTransitionInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
            busyField.SetValue(model, true);
            await TriggerInstallAndAssertBlockedAsync(UpdateBlockCode.VpnBusy, "конфигурации");
            busyField.SetValue(model, false);

            // (G) SecondSession
            coordinator.Preflight.FindOtherSessionInstancesOverride = () =>
                [new OtherMigaInstance(2, 99999, null, @"WORKSTATION\Admin")];
            await TriggerInstallAndAssertBlockedAsync(UpdateBlockCode.SecondSession, @"WORKSTATION\Admin");
            coordinator.Preflight.FindOtherSessionInstancesOverride = null;

            // (H) LowSpace
            coordinator.Preflight.CheckFreeSpaceOverride = c => new FreeSpaceCheck(false, 180 * 1024 * 1024, 50 * 1024 * 1024, "low");
            await TriggerInstallAndAssertBlockedAsync(UpdateBlockCode.LowSpace, "недостаточно свободного места");
            coordinator.Preflight.CheckFreeSpaceOverride = null;

            // (I) UpdateNoticeCard entry when blocked opens UpdateWindow with BlockCallout
            uw.Close();
            await Drain(uw.Dispatcher);
            nyServer.ConnectionName = "NewYork-NoticeBlock";
            var noticeBtn = (Button)mainWindow.FindName("UpdateNoticeInstallButton");
            var noticeCtrl = typeof(MainWindow).GetField("_updateCardController", BindingFlags.Instance | BindingFlags.NonPublic)!;
            // Ensure notice card offer key matches current offer
            await WaitUntilAsync(mainWindow.Dispatcher, () => ((Border)mainWindow.FindName("UpdateNoticeCard")).IsVisible, 10,
                "UpdateNoticeCard did not become visible");
            noticeBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(mainWindow.Dispatcher, () => mainWindow.OwnedWindows.OfType<UpdateWindow>().Any(), 10,
                "UpdateNoticeCard click did not open UpdateWindow when blocked");
            uw = mainWindow.OwnedWindows.OfType<UpdateWindow>().Single();
            await Drain(uw.Dispatcher);
            Require(BlockCallout().IsVisible && uw.ActiveBlock?.Code == UpdateBlockCode.VpsDirty &&
                    BlockReason().Text.Contains("NewYork-NoticeBlock", StringComparison.Ordinal),
                "UpdateNoticeCard did not surface BlockCallout inside UpdateWindow");
            nyServer.ConnectionName = "NewYork";

            // (J) Late blocker during ElevatedUpdate canClose -> downloads once, preserves MSI in cache, shows specific blocker!
            var calls = 0;
            ElevatedUpdate.StartAsyncOverride = (_, _, canClose) =>
            {
                calls++;
                if (calls == 1)
                {
                    // Simulate VPS edit appearing right before GUI exits
                    nyServer.ConnectionName = "NewYork-LateEdit";
                    var allowed = canClose(new InstallApprovalContext(77777, 1, "test-operator", "test-event-1", 77787));
                    Require(!allowed, "canClose allowed exit while VPS had unsaved edit");
                    return Task.FromResult(new ElevatedStartResult(false, ElevatedFailureReason.None, 77777));
                }
                if (calls == 2)
                {
                    throw new Win32Exception(1223);
                }
                if (calls == 3)
                {
                    return Task.FromResult(new ElevatedStartResult(false, ElevatedFailureReason.InstallerFailed, 77778,
                        ElevatedUpdate.DescribeFailure(ElevatedFailureReason.InstallerFailed)));
                }
                var ok = canClose(new InstallApprovalContext(77779, 1, "test-operator", "test-event-4", 77789));
                return Task.FromResult(new ElevatedStartResult(ok, ElevatedFailureReason.None, 77779));
            };

            try
            {
                // Attempt 1: download MSI (ArtifactCalls becomes 1), late canClose triggers VpsDirty!
                _ = uw.Dispatcher.BeginInvoke(new Action(() => uw.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
                var confirm1 = await WaitForConfirmDialogAsync(uw, UpdateTexts.ConfirmTitle("1.4.16"));
                ClickDialogButton(confirm1, UpdateTexts.ConfirmAccept);
                await WaitUntilAsync(uw.Dispatcher, () => !uw.IsInstallFlowActive, 15,
                    "late canClose install flow did not finish");
                Require(BlockCallout().IsVisible,
                    $"late canClose blocker did not show BlockCallout (calls={calls}, errorVisible={uw.ErrorCard.IsVisible}, error=\"{((TextBlock)uw.FindName("ErrorText")).Text}\", status=\"{((TextBlock)uw.FindName("StatusText")).Text}\")");
                Require(handler.ArtifactCalls == 1, $"expected 1 artifact download, got {handler.ArtifactCalls}");
                Require(uw.ActiveBlock?.Code == UpdateBlockCode.VpsDirty &&
                        BlockReason().Text.Contains("NewYork-LateEdit", StringComparison.Ordinal) &&
                        BlockCacheNote().IsVisible,
                    "late canClose lost concrete VpsDirty reason or cache note");
                Require(UpdatePackageCache.IsUsable(coordinator.CurrentOffer!.Candidate, options),
                    "cached MSI was deleted after late canClose block");
                Require(!mainWindow.UpdateCardClosed && uw.IsVisible,
                    "late canClose closed MainWindow or UpdateWindow");
                nyServer.ConnectionName = "NewYork";

                // Attempt 2: UAC cancelled (Win32 1223) -> reuses cache (ArtifactCalls stays 1), shows uac-cancel + cache note
                _ = uw.Dispatcher.BeginInvoke(new Action(() => uw.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
                var confirm2 = await WaitForConfirmDialogAsync(uw, UpdateTexts.ConfirmTitle("1.4.16"));
                ClickDialogButton(confirm2, UpdateTexts.ConfirmAcceptCached);
                await WaitUntilAsync(uw.Dispatcher, () => !uw.IsInstallFlowActive && uw.ActiveBlock?.Code == UpdateBlockCode.UacCancelled, 15,
                    "UAC cancel did not show uac-cancel BlockCallout");
                Require(handler.ArtifactCalls == 1 && BlockCacheNote().IsVisible,
                    "UAC cancel re-downloaded or hid cache note");

                // Attempt 3: ElevatedUpdate failure -> reuses cache, shows elevated-failed + OpenLog button
                _ = uw.Dispatcher.BeginInvoke(new Action(() => uw.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
                var confirm3 = await WaitForConfirmDialogAsync(uw, UpdateTexts.ConfirmTitle("1.4.16"));
                ClickDialogButton(confirm3, UpdateTexts.ConfirmAcceptCached);
                await WaitUntilAsync(uw.Dispatcher, () => !uw.IsInstallFlowActive && uw.ActiveBlock?.Code == UpdateBlockCode.ElevatedFailed, 15,
                    "ElevatedUpdate refusal did not show elevated-failed BlockCallout");
                Require(handler.ArtifactCalls == 1 && BlockOpenLog().IsVisible && BlockCacheNote().IsVisible,
                    "ElevatedUpdate refusal re-downloaded or hid journal action");

                // Attempt 4: Clean state -> double-click guard prevents double launch, reuses cached MSI, closes for update!
                _ = uw.Dispatcher.BeginInvoke(new Action(() =>
                {
                    uw.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    // Double-click while confirmation/probe runs must not launch a second flow
                    uw.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }));
                var confirm4 = await WaitForConfirmDialogAsync(uw, UpdateTexts.ConfirmTitle("1.4.16"));
                ClickDialogButton(confirm4, UpdateTexts.ConfirmAcceptCached);
                await WaitUntilAsync(mainWindow.Dispatcher, () => mainWindow.UpdateCardClosed && uw.IsWindowClosed, 15,
                    "final clean cached retry did not close windows for update");
                Require(handler.ArtifactCalls == 1, $"cached retry re-downloaded MSI (calls={handler.ArtifactCalls})");
                Require(calls == 4, $"expected exactly 4 ElevatedUpdate calls (no double launch), got {calls}");
            }
            finally
            {
                ElevatedUpdate.StartAsyncOverride = null;
            }

            // Verify updater.log recorded all blocker reasons and NEVER recorded secrets
            var logText = File.ReadAllText(options.LogPath);
            foreach (var expectedLog in new[]
            {
                "code=vps-busy",
                "code=vps-ssh-password",
                "code=vps-dirty",
                "code=vps-pending",
                "code=vpn-dirty",
                "code=vpn-busy",
                "code=second-session",
                "code=low-space",
                "elevated pre-close guard blocked",
                "code=uac-cancel",
                "code=elevated-failed"
            })
            {
                Require(logText.Contains(expectedLog, StringComparison.Ordinal),
                    $"updater.log is missing expected entry: {expectedLog}");
            }
            Require(!logText.Contains(secretPassword, StringComparison.Ordinal) &&
                    !logText.Contains("draft-secret-password", StringComparison.Ordinal),
                "updater.log leaked an SSH password!");
        }
        finally
        {
            if (!mainWindow.UpdateCardClosed) mainWindow.Close();
            await Drain(mainWindow.Dispatcher);
        }
    }

    private static async Task VerifyMainWindowForceCloseBypassAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var configService = new ClientConfigService(Path.Combine(dir, "force-close-client.json"));
        var adminConfig = new AdminConfigService(Path.Combine(dir, "force-close-admin.json"));
        var localService = (ILocalServiceManager)Activator.CreateInstance(
            typeof(Program).Assembly.GetType("Program+DelayedService")!, true)!;
        var dialogs = DispatchProxy.Create<IDialogService, UnifiedServersTests.TestDialogs>();
        var model = new MainViewModel(localService, configService, dialogs);
        await model.Initialization;

        var main = new MainWindow(model, new NotificationCenter(), dialogs, adminConfig)
        {
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000
        };
        main.Show();
        await Drain(main.Dispatcher);

        // Open AdminPanel and set an embedded sectionEditor whose Closing cancels normal Close().
        var showManaged = typeof(MainWindow).GetMethod("ShowManagedServersAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var adminPanel = await (Task<AdminPanel>)showManaged.Invoke(main, null)!;
        await adminPanel.ActivateAsync();
        var blockerWindow = new Window { Content = new TextBlock { Text = "blocking editor" } };
        void OnBlockerClosing(object? _, System.ComponentModel.CancelEventArgs args) => args.Cancel = true;
        blockerWindow.Closing += OnBlockerClosing;
        var sectionEditorField = typeof(AdminPanel).GetField("sectionEditor", BindingFlags.Instance | BindingFlags.NonPublic)!;
        sectionEditorField.SetValue(adminPanel, blockerWindow);

        try
        {
            // Normal Close() is blocked by AdminPanel.CloseSection() == false
            main.Close();
            await Drain(main.Dispatcher);
            Require(!main.UpdateCardClosed && main.IsVisible,
                "normal Close() should be cancelled when AdminPanel.CloseSection() returns false");

            // CloseForUpdate() sets _forceClose = true and MUST close MainWindow even if CloseSection() would cancel
            main.CloseForUpdate();
            await Drain(main.Dispatcher);
            Require(main.UpdateCardClosed,
                "CloseForUpdate() (_forceClose) was blocked by MainWindow.Closing handler!");
        }
        finally
        {
            sectionEditorField.SetValue(adminPanel, null);
            blockerWindow.Closing -= OnBlockerClosing;
            blockerWindow.Close();
            if (!main.UpdateCardClosed) main.Close();
            await Drain(main.Dispatcher);
        }
    }

    // ------------------------------------------------------------------------------------
    // Helpers & MSI fixture generator
    // ------------------------------------------------------------------------------------

    private static void CreateMinimalMsi(string path, string productVersion)
    {
        if (File.Exists(path)) File.Delete(path);
        CheckMsi(MsiOpenDatabaseW(path, (IntPtr)3 /* MSIDBOPEN_CREATE */, out var db), "MsiOpenDatabaseW");
        try
        {
            ExecSql(db, "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) NOT NULL PRIMARY KEY `Property`)");
            InsertProp(db, "ProductName", UpdateOptions.MigaProductName);
            InsertProp(db, "ProductVersion", productVersion);
            InsertProp(db, "ProductCode", "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}");
            InsertProp(db, "ProductLanguage", UpdateOptions.MigaProductLanguage.ToString());
            InsertProp(db, "Manufacturer", "MIGA");
            InsertProp(db, "UpgradeCode", UpdateOptions.MigaUpgradeCode);
            CheckMsi(MsiDatabaseCommit(db), "MsiDatabaseCommit");
        }
        finally
        {
            MsiCloseHandle(db);
        }
    }

    private static void InsertProp(IntPtr db, string name, string value)
    {
        var escaped = value.Replace("'", "''");
        ExecSql(db, $"INSERT INTO `Property` (`Property`, `Value`) VALUES ('{name}', '{escaped}')");
    }

    private static void ExecSql(IntPtr db, string query)
    {
        CheckMsi(MsiDatabaseOpenViewW(db, query, out var view), "MsiDatabaseOpenViewW: " + query);
        try { CheckMsi(MsiViewExecute(view, IntPtr.Zero), "MsiViewExecute: " + query); }
        finally { MsiCloseHandle(view); }
    }

    private static void CheckMsi(uint status, string action)
    {
        if (status != 0) throw new InvalidOperationException($"{action} failed with {status}");
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiOpenDatabaseW(string path, IntPtr persist, out IntPtr database);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiDatabaseOpenViewW(IntPtr database, string query, out IntPtr view);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewExecute(IntPtr view, IntPtr record);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiDatabaseCommit(IntPtr database);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCloseHandle(IntPtr handle);

    private static async Task<Window> WaitForConfirmDialogAsync(Window owner, string title)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var found = owner.OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.Title == title);
            if (found != null) return found;
            await Task.Delay(20);
            await Drain(owner.Dispatcher);
        }
        throw new Exception("confirmation dialog did not appear: " + title);
    }

    private static void ClickDialogButton(Window dialog, string content)
    {
        var button = Walk(dialog).OfType<Button>().Single(b => Equals(b.Content, content));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static Button FindButton(DependencyObject root, string content) =>
        Walk(root).OfType<Button>().Single(b => Equals(b.Content, content));

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Walk(child)) yield return nested;
        }
    }

    private static async Task WaitUntilAsync(Dispatcher dispatcher, Func<bool> condition, double seconds, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            await Drain(dispatcher);
            if (condition()) return;
            await Task.Delay(25);
        }
        await Drain(dispatcher);
        if (!condition()) throw new Exception("timeout: " + failure);
    }

    private static async Task Drain(Dispatcher dispatcher) =>
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public class ControlledSsh : DispatchProxy
    {
        public bool Connected { get; private set; }
        public string Fingerprint { get; set; } = new string('A', 64);
        public string VpnFingerprint { get; set; } = new string('C', 64);
        public Func<Task>? OnConnect { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "get_IsConnected": return Connected;
                case "get_ConnectedHostFingerprint": return Connected ? Fingerprint : null;
                case "ConnectAsync":
                    return ConnectCoreAsync();
                case "Disconnect":
                    Connected = false;
                    return null;
                case "Dispose":
                    Connected = false;
                    return null;
                case "ExecuteCheckedAsync":
                    var cmd = (string?)args?[0] ?? "";
                    if (cmd.Contains("python3 - inspect", StringComparison.Ordinal))
                    {
                        return Task.FromResult(JsonSerializer.Serialize(new
                        {
                            status = "installed",
                            active = true,
                            version = "1.4.4",
                            host = "203.0.113.42",
                            dns = "8.8.8.8",
                            log = "info",
                            server_fingerprint = VpnFingerprint
                        }));
                    }
                    return Task.FromResult("");
                default:
                    throw new NotSupportedException(method?.Name);
            }
        }

        private async Task ConnectCoreAsync()
        {
            if (OnConnect != null) await OnConnect();
            Connected = true;
        }
    }

    private sealed class CountingHandler(byte[] manifest, byte[] artifactBytes) : HttpMessageHandler
    {
        private int artifactCalls;
        public int ArtifactCalls => Volatile.Read(ref artifactCalls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var isArtifact = uri.AbsolutePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
            if (isArtifact) Interlocked.Increment(ref artifactCalls);
            var body = isArtifact ? artifactBytes : manifest;
            var content = new ByteArrayContent(body);
            content.Headers.ContentLength = body.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class Miga26Authority : IDisposable
    {
        private const string KeyId = "stage1-client-test-2026a";
        private readonly ECDsa key = KeyMaterial.GeneratePrivate();
        public string Keyring { get; }
        public byte[] Manifest { get; }

        public Miga26Authority(string targetVersion, byte[] artifactBytes)
        {
            var now = DateTimeOffset.UtcNow;
            Keyring = KeyMaterial.WriteKeyring(new (string, ECDsa, DateTimeOffset?, DateTimeOffset?)[]
            {
                (KeyId, key, now.AddYears(-1), now.AddYears(5))
            });
            var windows = new WindowsReleaseV2(
                ProductVersion: targetVersion,
                Path: $"/update/releases/{targetVersion}/MIGA-{targetVersion}-x64.msi",
                Size: artifactBytes.Length,
                Sha256: Convert.ToHexString(SHA256.HashData(artifactBytes)).ToLowerInvariant(),
                AppSha256: new string('b', 64),
                ServiceSha256: new string('c', 64),
                WindivertSha256: new string('d', 64),
                MinOsBuild: 19041,
                MinSupported: "1.4.0",
                NotesRu: "Исправлены блокировки обновления после управления VPS.",
                Msp: null);
            var payload = new UpdatePayloadV2(
                Schema: 2,
                Purpose: PayloadV2Codec.Purpose,
                Product: PayloadV2Codec.Product,
                Channel: "qa",
                KeyId: KeyId,
                Sequence: 124,
                GeneratedAt: now.AddMinutes(-5),
                NotBefore: now.AddDays(-1),
                NotAfter: now.AddDays(30),
                Revoked: false,
                RevokedReleases: Array.Empty<string>(),
                RevokedKeys: Array.Empty<string>(),
                RevocationSequence: 0,
                Windows: windows,
                Android: null);
            var bytes = PayloadV2Codec.Write(payload);
            Manifest = EnvelopeCodec.Create(bytes, new[] { ManifestSigner.Sign(bytes, KeyId, key) });
        }

        public void Dispose() => key.Dispose();
    }
}
