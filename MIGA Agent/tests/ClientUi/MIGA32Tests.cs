using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Views;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

internal static class MIGA32Tests
{
    internal static async Task RunAsync(string directory)
    {
        CheckProjection();
        await CheckImmediateMetadataAsync(directory);
        await CheckSavedListRenameAsync(directory);
        await CheckLogLevelAndDraftIsolationAsync(directory);
        await CheckNeutralRemovalAsync(directory);
        await CheckNeutralRemovalAsync(directory, unconfirmed: true);
        CheckActivationInvariants();
        await CheckDisableBlockedAsync(directory);
        await CheckAppliedNetworkCacheAsync(directory);
        await CheckDurableInvitationAsync(directory);
        await CheckDurablePortUpdateAsync(directory);
        await CheckActivationFlowAsync(directory);
        await CheckValidatorAndDiscardAsync(directory);
        await CheckRound2FixesAsync(directory);
        Console.WriteLine("MIGA-32: network projection, immediate profile/log metadata, durable access, neutral removal, draft isolation, activation reasons, validator AC-F5, discard/retry/reopen AC-F6 and round2 F1/F2/F7/F9/F10 regressions passed");
    }

    /// <summary>AC-F5: the validator rejects an inconsistent draft fail-closed before any write or service call.</summary>
    private static async Task CheckValidatorAndDiscardAsync(string directory)
    {
        var a = new string('a', 32);
        var b = new string('b', 32);
        async Task<(ClientConfigService Store, Runtime Runtime, MainViewModel Model)> OpenAsync(string name)
        {
            var store = new ClientConfigService(Path.Combine(directory, name + ".json"));
            await store.SaveAsync(new ClientConfig
            {
                RoutingMode = "split", PrimaryProfileId = a,
                Servers =
                [
                    new ServerEntry { ProfileId = a, CredentialId = a, ConnectionName = "Рабочий", ServerIp = "work.example", Enabled = true },
                    new ServerEntry { ProfileId = b, CredentialId = b, ConnectionName = "Лаборатория", ServerIp = "lab.example", Enabled = false }
                ]
            });
            var runtime = new Runtime(store, ServiceControllerStatus.Running);
            var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>(), new FakeAccess());
            await model.Initialization;
            return (store, runtime, model);
        }

        // AC-F5: an inconsistent draft (rule on a server that is disabled and not auto-activated
        // because the user explicitly switched it off) is rejected before any write/service call.
        var invalidCase = await OpenAsync("ac-f5-rule-inactive");
        var before = await invalidCase.Store.ReadSnapshotAsync();
        int applied = invalidCase.Runtime.Applied, starts = invalidCase.Runtime.Starts, stops = invalidCase.Runtime.Stops;
        var reserve = invalidCase.Model.Servers.Single(tab => tab.ProfileId == b);
        Check(invalidCase.Model.AssignRoutingRules(RedirectKind.Domain, reserve, [], "work.example", (_, _) => true, out _) && reserve.Enabled,
            "the AC-F5 fixture rule did not auto-enable the reserve");
        Check(invalidCase.Model.PendingReconnectText == "Потребуется переподключение VPN",
            "the pending block did not announce the reconnect hint: " + invalidCase.Model.PendingReconnectText);
        // Build the conflicting combination the validator is the last line of defence for:
        // manual-off together with an active RULE cause (the public setters refuse it).
        var manual = (Dictionary<string, bool>)typeof(MainViewModel)
            .GetField("_manualOverrides", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(invalidCase.Model)!;
        manual[b] = false;
        typeof(ServerTabViewModel).GetField("_enabled", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(reserve, false);
        Check(!reserve.Enabled && reserve.RedirectDomains.Count == 1 && invalidCase.Model.ManualOverrideOf(b) == false,
            "could not build the inconsistent rule + manual-off state");
        Check(!await invalidCase.Model.SaveAndApplyConfigurationAsync(),
            "an inconsistent draft (rule on a manually disabled server) was applied");
        Check(invalidCase.Model.ApplyPreparedError.StartsWith("Нельзя применить") &&
            invalidCase.Model.ApplyPreparedError.Contains("work.example"),
            "the validator did not explain the inconsistent draft: " + invalidCase.Model.ApplyPreparedError);
        Check((await invalidCase.Store.ReadSnapshotAsync()).Revision == before.Revision &&
            invalidCase.Runtime.Applied == applied && invalidCase.Runtime.Starts == starts &&
            invalidCase.Runtime.Stops == stops && invalidCase.Model.HasUnsavedNetworkDraft &&
            reserve.RedirectDomains.Count == 1,
            "a validator failure still wrote P, called the service or lost the draft for correction");
        manual.Remove(b);
        reserve.Enabled = true;
        Check(await invalidCase.Model.SaveAndApplyConfigurationAsync() && !invalidCase.Model.HasPendingVpnChanges &&
            invalidCase.Model.ApplyPreparedError.Length == 0 &&
            invalidCase.Model.PendingReconnectText.Length == 0 &&
            (await invalidCase.Store.LoadAsync()).Servers.Single(tab => tab.ProfileId == b).Enabled,
            "Apply after fixing the inconsistent draft failed");

        // AC-F6: Discard after RULE auto-activation and a primary selection restores the persisted baseline.
        var discard = await OpenAsync("ac-f6-discard");
        var reserve2 = discard.Model.Servers.Single(tab => tab.ProfileId == b);
        Check(discard.Model.AssignRoutingRules(RedirectKind.Domain, reserve2, [], "work.example", (_, _) => true, out _) && reserve2.Enabled,
            "AC-F6: the rule did not auto-enable the reserve");
        Check(await discard.Model.ChooseHomeProfileAsync(reserve2), "AC-F6: choosing the reserve as primary failed");
        discard.Model.DiscardNetworkDraft();
        var restored = await discard.Store.LoadAsync();
        // ShowClientConfig reloads the tabs, so take the current instance after Discard.
        var restoredReserve = discard.Model.Servers.Single(tab => tab.ProfileId == b);
        Check(!restoredReserve.Enabled && discard.Model.HomePrimary?.ProfileId == a && restoredReserve.RedirectDomains.Count == 0 &&
            !discard.Model.HasPendingVpnChanges && discard.Model.PendingChanges.Count == 0 &&
            !discard.Model.ApplyConfigurationCommand.CanExecute(null) &&
            restored.PrimaryProfileId == a && !restored.Servers.Single(tab => tab.ProfileId == b).Enabled &&
            discard.Model.ManualOverrideOf(b) is null,
            "AC-F6: Discard did not restore the persisted baseline and clear the automatic/manual activation");

        // AC-F6: a failed Apply keeps the draft and P/A; retry succeeds; reopen keeps the new baseline.
        var retry = await OpenAsync("ac-f6-retry");
        var retryReserve = retry.Model.Servers.Single(tab => tab.ProfileId == b);
        Check(retry.Model.AssignRoutingRules(RedirectKind.Domain, retryReserve, [], "work.example", (_, _) => true, out _) &&
            await retry.Model.ChooseHomeProfileAsync(retryReserve), "AC-F6: could not stage a draft for the retry scenario");
        retry.Runtime.FailReloads = 1;
        Check(!await retry.Model.SaveAndApplyConfigurationAsync(), "AC-F6: the injected service failure did not fail Apply");
        var rolledBack = await retry.Store.LoadAsync();
        Check(retry.Model.HasUnsavedNetworkDraft && retry.Model.PendingChanges.Count > 0 &&
            retry.Model.ApplyPreparedError.Length > 0 && rolledBack.PrimaryProfileId == a &&
            !rolledBack.Servers.Single(tab => tab.ProfileId == b).Enabled &&
            retry.Model.HomePrimary?.ProfileId == b && retryReserve.Enabled,
            "AC-F6: a failed Apply did not roll back P while keeping the draft and its activation facts");
        Check(await retry.Model.SaveAndApplyConfigurationAsync() && !retry.Model.HasPendingVpnChanges &&
            retry.Model.ApplyPreparedError.Length == 0, "AC-F6: retry after a failed Apply did not succeed");
        var opened = new MainViewModel(new Runtime(retry.Store, ServiceControllerStatus.Stopped), retry.Store,
            DispatchProxy.Create<IDialogService, Decisions>(), new FakeAccess());
        await opened.Initialization;
        var closed = await retry.Store.LoadAsync();
        Check(closed.PrimaryProfileId == b && closed.Servers.Single(tab => tab.ProfileId == b).Enabled &&
            !opened.HasPendingVpnChanges && opened.PendingChanges.Count == 0 && !opened.NeedsCloseConfirmation,
            "AC-F6: reopen after a successful retry did not keep the new baseline");
    }

    private static async Task CheckActivationFlowAsync(string directory)
    {
        async Task<(ClientConfigService Store, Runtime Runtime, MainViewModel Model, ServerTabViewModel A, ServerTabViewModel B)> OpenAsync(string name)
        {
            var store = new ClientConfigService(Path.Combine(directory, name + ".json"));
            var a = new string('a', 32);
            var b = new string('b', 32);
            await store.SaveAsync(new ClientConfig
            {
                RoutingMode = "split", PrimaryProfileId = a,
                Servers =
                [
                    new ServerEntry { ProfileId = a, CredentialId = a, ConnectionName = "Рабочий", ServerIp = "work.example", Enabled = true },
                    new ServerEntry { ProfileId = b, CredentialId = b, ConnectionName = "Лаборатория", ServerIp = "lab.example", Enabled = false }
                ]
            });
            var runtime = new Runtime(store, ServiceControllerStatus.Stopped);
            var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>(), new FakeAccess());
            await model.Initialization;
            return (store, runtime, model, model.Servers.Single(tab => tab.ProfileId == a), model.Servers.Single(tab => tab.ProfileId == b));
        }

        // AC-F1: RULE auto-enables the reserve; PRIMARY keeps it active after the rule is removed.
        var one = await OpenAsync("activation-f1");
        Check(one.Model.AssignRoutingRules(RedirectKind.Domain, one.B, [], "work.example", (_, _) => true, out _),
            "rule through the inactive reserve was rejected");
        Check(one.B.Enabled && one.Model.HasUnsavedNetworkDraft, "RULE did not auto-enable the reserve in the draft");
        Check(await one.Model.ChooseHomeProfileAsync(one.B) && one.B.Enabled, "choosing the reserve as primary failed");
        Check(one.Model.DeleteServerRoutingRules(RedirectKind.Domain, one.B, one.B.RedirectDomains.ToArray()) == 1,
            "could not remove the rule before Apply");
        Check(one.B.Enabled, "removing the last rule deactivated a PRIMARY server");
        Check(await one.Model.SaveAndApplyConfigurationAsync() && !one.Model.HasPendingVpnChanges, "AC-F1 apply failed");
        var savedOne = await one.Store.LoadAsync();
        Check(savedOne.PrimaryProfileId == one.B.ProfileId &&
            savedOne.Servers.Single(tab => tab.ProfileId == one.B.ProfileId).Enabled &&
            one.Model.HomePrimary?.ProfileId == one.B.ProfileId,
            "AC-F1 did not persist primary+enabled for the reserve");

        // AC-F2: select the reserve primary, then return to the original -> automatic activation and pending disappear.
        var two = await OpenAsync("activation-f2");
        Check(await two.Model.ChooseHomeProfileAsync(two.B) && two.B.Enabled && two.Model.HasUnsavedNetworkDraft,
            "AC-F2 primary did not enable the reserve");
        Check(await two.Model.ChooseHomeProfileAsync(two.A) && !two.B.Enabled && two.A.Enabled,
            "AC-F2 returning to the previous primary left the reserve auto-enabled");
        Check(!two.Model.HasPendingVpnChanges && two.Model.PendingChanges.Count == 0 &&
            !two.Model.ApplyConfigurationCommand.CanExecute(null),
            "AC-F2 revert to the initial state left pending changes");

        // AC-F3: explicit manual activation survives rule removal; manual-off veto is not overridden.
        var three = await OpenAsync("activation-f3");
        three.B.Enabled = true;
        Check(three.B.Enabled && three.Model.ManualOverrideOf(three.B.ProfileId!) == true, "manual activation was not recorded");
        Check(three.Model.AssignRoutingRules(RedirectKind.Domain, three.B, [], "work.example", (_, _) => true, out _),
            "rule on a manually enabled reserve was rejected");
        Check(three.Model.DeleteServerRoutingRules(RedirectKind.Domain, three.B, three.B.RedirectDomains.ToArray()) == 1 &&
            three.B.Enabled, "manual activation did not survive removing the last rule");
        three.B.Enabled = false;
        Check(!three.B.Enabled && three.Model.ManualOverrideOf(three.B.ProfileId!) == false,
            "manual disable of an unused reserve was refused");
        // Manual-off veto is fail-closed: adding a RULE or choosing PRIMARY is rejected with
        // a message to enable the server explicitly, and the draft does not change.
        var vetoRejected = three.Model.AssignRoutingRules(RedirectKind.Domain, three.B, [], "work.example", (_, _) => true, out var vetoReport);
        Check(!vetoRejected && vetoReport.Contains("вручную") && vetoReport.Contains("явно") && !three.B.Enabled &&
            three.B.RedirectDomains.Count == 0,
            "manual-off veto did not reject adding a rule: " + vetoReport);
        var vetoHome = await three.Model.ChooseHomeProfileAsync(three.B);
        Check(!vetoHome && three.Model.HomePrimary?.ProfileId != three.B.ProfileId && !three.B.Enabled,
            "manual-off veto did not reject choosing the server as primary");
        // Explicit enable clears the veto; a rule is allowed again and survives its removal.
        three.B.Enabled = true;
        Check(three.B.Enabled && three.Model.AssignRoutingRules(RedirectKind.Domain, three.B, [], "work.example", (_, _) => true, out _),
            "rule on the explicitly enabled reserve was rejected");
        Check(three.Model.DeleteServerRoutingRules(RedirectKind.Domain, three.B, three.B.RedirectDomains.ToArray()) == 1 && three.B.Enabled,
            "explicit enable did not survive removing the last rule");

        // AC-F4: several rules keep the server active until the last one is removed.
        var four = await OpenAsync("activation-f4");
        Check(four.Model.AssignRoutingRules(RedirectKind.Domain, four.B, [], "one.example", (_, _) => true, out _) &&
            four.Model.AssignRoutingRules(RedirectKind.Domain, four.B, [], "two.example", (_, _) => true, out _) &&
            four.B.Enabled, "two rules did not keep the reserve active");
        var oneRule = four.B.RedirectDomains.First();
        Check(four.Model.DeleteServerRoutingRules(RedirectKind.Domain, four.B, [oneRule]) == 1 && four.B.Enabled,
            "removing one of two rules deactivated the reserve");
        Check(four.Model.DeleteServerRoutingRules(RedirectKind.Domain, four.B, four.B.RedirectDomains.ToArray()) == 1 &&
            !four.B.Enabled && !four.Model.HasPendingVpnChanges,
            "removing the last rule did not collapse the automatic activation back to the baseline");
    }

    /// <summary>Real WPF screenshots of the pending Apply block (compact list) and of the full pending list.</summary>
    internal static async Task ScreenshotAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var store = new ClientConfigService(Path.Combine(directory, "shot-config.json"));
        var a = new string('a', 32);
        var b = new string('b', 32);
        await store.SaveAsync(new ClientConfig
        {
            RoutingMode = "split", PrimaryProfileId = a,
            Servers =
            [
                new ServerEntry { ProfileId = a, CredentialId = a, ConnectionName = "Рабочий сервер · Лондон", ServerIp = "work.example", Enabled = true },
                new ServerEntry { ProfileId = b, CredentialId = b, ConnectionName = "Резерв · Лаборатория", ServerIp = "lab.example", Enabled = false }
            ]
        });
        var runtime = new Runtime(store, ServiceControllerStatus.Stopped);
        var dialogs = DispatchProxy.Create<IDialogService, Decisions>();
        var model = new MainViewModel(runtime, store, dialogs, new FakeAccess());
        await model.Initialization;
        model.TunnelMaxMss = "1300";
        model.DnsResolverEnabled = false;
        model.MaxProtocolVersion = "2.1";
        model.AssignRoutingRules(RedirectKind.Domain, model.Servers[0], [], "very-long-work-domain-name.example.org", (_, _) => true, out _);
        model.AssignRoutingRules(RedirectKind.Ip, model.Servers[0], [], "203.0.113.50", (_, _) => true, out _);
        await model.ChooseHomeProfileAsync(model.Servers[1]);
        Check(model.HasPendingVpnChanges && model.PendingChanges.Count >= 4, "screenshot fixture has no pending changes");

        var window = new MainWindow(model, new NotificationCenter(), dialogs) { Width = 1120, Height = 640 };
        window.Show();
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, System.Windows.Threading.DispatcherPriority.Loaded);
        await Task.Delay(250);
        window.UpdateLayout();
        Capture(window, Path.Combine(directory, "apply-summary.png"));

        var detailsButton = (System.Windows.Controls.Button)window.FindName("PendingInfoButton");
        var captureDetails = window.Dispatcher.InvokeAsync(() =>
        {
            var full = window.OwnedWindows.Cast<System.Windows.Window>().Single();
            try
            {
                Check(full.IsVisible && full.Title == "Что ожидает применения",
                    "the pending details button did not open its window");
                var text = (System.Windows.Controls.TextBlock)full.FindName("MessageTextBlock");
                Check(text.Text.Contains(model.PendingSummaryText) && text.Text.Contains(model.PendingReconnectText),
                    "the pending details window omitted pending changes or the reconnect hint");
                full.UpdateLayout();
                Capture(full, Path.Combine(directory, "apply-summary-full.png"));
            }
            finally
            {
                full.Close();
            }
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        detailsButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await captureDetails.Task;
        window.Close();
    }

    private static void Capture(System.Windows.Window window, string path)
    {
        var frame = window.FindName("ShellFrame") as System.Windows.FrameworkElement ??
            (System.Windows.FrameworkElement)System.Windows.Media.VisualTreeHelper.GetChild(window, 0);
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(frame);
        var width = (int)Math.Ceiling(Math.Max(1, frame.ActualWidth * dpi.DpiScaleX));
        var height = (int)Math.Ceiling(Math.Max(1, frame.ActualHeight * dpi.DpiScaleY));
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height,
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
        var drawing = new System.Windows.Media.DrawingVisual();
        var bounds = new System.Windows.Rect(frame.RenderSize);
        using (var render = drawing.RenderOpen())
        {
            render.DrawRectangle(System.Windows.Media.Brushes.White, null, bounds);
            render.DrawRectangle(new System.Windows.Media.VisualBrush(frame)
            {
                ViewboxUnits = System.Windows.Media.BrushMappingMode.Absolute,
                Viewbox = bounds
            }, null, bounds);
        }
        bitmap.Render(drawing);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static async Task CheckDurableInvitationAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "access-d1");
        var runtime = new Runtime(store, ServiceControllerStatus.Running);
        var access = new FakeAccess();
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>(), access);
        await model.Initialization;
        int starts = runtime.Starts, stops = runtime.Stops, applied = runtime.Applied;

        var invitation = Invitation("new.example", client: 7);
        await model.AddInvitationAsync(invitation);
        var saved = await store.ReadSnapshotAsync();
        var added = saved.Config.Servers.SingleOrDefault(server => server.ServerIp == "new.example");
        Check(access.ImportCount == 1 && added is not null && added.ProfileId == FakeAccess.IdFor(invitation) &&
            !added.RequiresInvitation && !added.Enabled,
            "confirmed invitation was not persisted immediately in its neutral form");
        Check(!model.HasUnsavedNetworkDraft && !model.HasPendingVpnChanges && !model.NeedsCloseConfirmation &&
            model.WindowTitle == "MIGA" && model.PendingChanges.Count == 0 && !model.ApplyConfigurationCommand.CanExecute(null),
            "a neutral durable import still created Apply/title/close prompt");
        Check(runtime.Starts == starts && runtime.Stops == stops && runtime.Applied == applied,
            "a durable access import touched the tunnel");
        // F1: the journal is a user-writable sidecar (LocalApplicationData), not a file next
        // to the Program Files config; tests redirect UserStateDirectory.BaseOverride.
        var journalPath = UserStateDirectory.AccessJournalPath(store.ConfigFilePath);
        Check(!journalPath.StartsWith(Path.GetDirectoryName(store.ConfigFilePath)!, StringComparison.OrdinalIgnoreCase),
            "the access journal must not live next to the (possibly read-only) config: " + journalPath);
        Check(File.Exists(journalPath) && File.ReadAllText(journalPath).Contains("Completed", StringComparison.Ordinal) &&
            !File.ReadAllText(journalPath).Contains("client_secret", StringComparison.Ordinal) &&
            !File.ReadAllText(journalPath).Contains("miga2:", StringComparison.Ordinal),
            $"the access journal is missing a completed operation or leaked the invitation secret; path={journalPath} exists={File.Exists(journalPath)} files={string.Join("|", Directory.GetFiles(Path.GetDirectoryName(journalPath)!))}");

        // Reopen: the access survives without re-import, and no repeat issue/claim happens.
        var reopened = new MainViewModel(new Runtime(store, ServiceControllerStatus.Stopped), store,
            DispatchProxy.Create<IDialogService, Decisions>(), access);
        await reopened.Initialization;
        Check(reopened.Servers.Any(tab => tab.ServerIp == "new.example" && !tab.RequiresInvitation && !tab.Enabled) &&
            !reopened.HasPendingVpnChanges && !reopened.NeedsCloseConfirmation && access.ImportCount == 1,
            "durable access was lost on reopen or repeated the import");
        await reopened.AddInvitationAsync(invitation);
        Check(access.ImportCount == 1 && (await store.LoadAsync()).Servers.Count == 2,
            "repeated import of the same invitation issued a second credential");

        // A pending network draft: only that draft stays after the access is saved.
        reopened.TunnelMaxMss = "1300";
        await reopened.AddInvitationAsync(Invitation("second.example", client: 8));
        Check((await store.LoadAsync()).Servers.Count == 3 && (await store.LoadAsync()).TunnelMaxMss == 1400 &&
            reopened.PendingChanges.Count == 1 && reopened.PendingChanges[0].Text.StartsWith("TCP MSS") &&
            reopened.HasUnsavedNetworkDraft && reopened.NeedsCloseConfirmation,
            "import with an existing network draft did not keep only the network pending");
        reopened.DiscardNetworkDraft();
        Check(reopened.PendingChanges.Count == 0 && !reopened.HasPendingVpnChanges &&
            reopened.Servers.Count == 3 && (await store.LoadAsync()).Servers.Count == 3,
            "discarding the network draft rolled back the durable access");

        // A failed import leaves nothing behind and can be repeated.
        access.FailedImports = 1;
        var third = Invitation("third.example", client: 9);
        bool failed = false;
        try { await reopened.AddInvitationAsync(third); }
        catch (IOException) { failed = true; }
        Check(failed && (await store.LoadAsync()).Servers.All(server => server.ServerIp != "third.example") &&
            !reopened.HasPendingVpnChanges && reopened.Servers.Count == 3,
            "a failed access import left a profile, a draft or a pending state behind");
        await reopened.AddInvitationAsync(third);
        Check((await store.LoadAsync()).Servers.Any(server => server.ServerIp == "third.example" && !server.Enabled),
            "retry after an import failure did not persist the access");
    }

    private static async Task CheckDurablePortUpdateAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "access-d6");
        var main = new string('a', 32);
        var runtime = new Runtime(store, ServiceControllerStatus.Stopped);
        var access = new FakeAccess();
        access.AccessById[main] = Invitation("test.example", client: 1, key: 2, first: 12000, last: 12005);
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>(), access);
        await model.Initialization;
        var tab = model.Servers.Single();
        int applied = runtime.Applied;
        await tab.StageControlPortUpdateAsync(
            """{"version":2,"host":"test.example","server_key":"k","old_ports":[12000,12005],"new_ports":[13000,13005],"proof":"p"}""");
        Check(access.UpdatedPorts.SequenceEqual([main]), "the signed port update was not stored durably in the credential");
        var staged = await store.ReadSnapshotAsync();
        Check(staged.Config.Servers.Single().ControlPorts.Start == 12000 &&
            tab.ControlPortsStart == 13000 && model.HasUnsavedNetworkDraft &&
            model.PendingChanges.Any(item => item.Text.Contains("Порты VPN: 12000–12005 → 13000–13005", StringComparison.Ordinal)) &&
            runtime.Applied == applied,
            "the durable port access update did not leave only the connection ports in the network draft: " +
            $"updated={string.Join(',', access.UpdatedPorts)} persistedStart={staged.Config.Servers.Single().ControlPorts.Start} " +
            $"tabStart={tab.ControlPortsStart} draft={model.HasUnsavedNetworkDraft} " +
            $"pending={string.Join(" | ", model.PendingChanges.Select(item => item.Key + "=" + item.Text))} applied={runtime.Applied == applied}");
        Check(await model.SaveAndApplyConfigurationAsync() && !model.HasPendingVpnChanges &&
            (await store.LoadAsync()).Servers.Single().ControlPorts.Start == 13000 &&
            access.UpdatedPorts.Count == 1,
            "Apply did not commit the port draft or repeated the credential update");

        var reopened = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>(), access);
        await reopened.Initialization;
        Check(reopened.Servers.Single().ControlPortsStart == 13000 &&
            reopened.PendingChanges.Count == 0 && !reopened.HasPendingVpnChanges,
            "the applied port range did not survive reopen");
        await reopened.Servers.Single().StageControlPortUpdateAsync(
            """{"version":2,"host":"test.example","server_key":"k","old_ports":[13000,13005],"new_ports":[14000,14005],"proof":"p"}""");
        reopened.DiscardNetworkDraft();
        Check(reopened.Servers.Single().ControlPortsStart == 13000 && reopened.PendingChanges.Count == 0 &&
            (await store.LoadAsync()).Servers.Single().ControlPorts.Start == 13000 &&
            access.UpdatedPorts.Count == 2,
            "discarding the port draft changed the persisted range or lost the durable credential update");
    }

    private static string Invitation(string host = "8.8.8.8", byte client = 0, byte key = 0, int first = 12000, int last = 12005)
    {
        const string secret = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        string clientId = Convert.ToBase64String(Enumerable.Repeat(client, 16).ToArray()).TrimEnd('=');
        string serverKey = Convert.ToBase64String(Enumerable.Repeat(key, 32).ToArray()).TrimEnd('=');
        var json = $$"""{"v":2,"host":"{{host}}","ports":[{{first}},{{last}}],"server_key":"{{serverKey}}","server_secret":"{{secret}}","client_id":"{{clientId}}","client_secret":"{{secret}}"}""";
        return "miga2:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class FakeAccess : IClientProfileAccess
    {
        public readonly Dictionary<string, string> AccessById = new(StringComparer.Ordinal);
        public int ImportCount { get; private set; }
        public int FailedImports { get; set; }
        public List<string> UpdatedPorts { get; } = [];
        public List<string> Removed { get; } = [];
        public List<string> ExistingSeen { get; } = [];
        public static string IdFor(string invitation) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(invitation.Trim()))).ToLowerInvariant()[..32];
        public Task<string> ImportNewAsync(string invitation, IReadOnlyList<string> existingProfiles)
        {
            ImportCount++;
            if (FailedImports > 0) { FailedImports--; throw new IOException("Имитация сбоя локальной службы."); }
            ExistingSeen.AddRange(existingProfiles);
            string id = IdFor(invitation);
            AccessById[id] = invitation.Trim();
            return Task.FromResult(id);
        }
        public Task<string> ExportAccessAsync(string profileId) => AccessById.TryGetValue(profileId, out var value)
            ? Task.FromResult(value) : throw new IOException("Сохранённого доступа нет.");
        public Task<string> GetStatusAsync(string profileId) => Task.FromResult("unavailable");
        public Task RemoveUnreferencedAccessAsync(string profileId) { Removed.Add(profileId); return Task.CompletedTask; }
        public Task UpdateControlPortsAsync(string profileId, JsonElement update)
        {
            UpdatedPorts.Add(profileId);
            // The service rewrites the stored credential's port range.
            if (AccessById.TryGetValue(profileId, out var invitation))
            {
                var ports = update.GetProperty("new_ports");
                AccessById[profileId] = WithPorts(invitation, ports[0].GetInt32(), ports[1].GetInt32());
            }
            return Task.CompletedTask;
        }
        private static string WithPorts(string invitation, int first, int last)
        {
            const string prefix = "miga2:";
            if (!invitation.StartsWith(prefix, StringComparison.Ordinal)) return invitation;
            var payload = invitation[prefix.Length..].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var node = System.Text.Json.Nodes.JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)))!;
            var ports = node["ports"]!.AsArray();
            ports[0] = first;
            ports[1] = last;
            return prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(node.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        public Task UpdateOnlineControlPortsAsync(string profileId, string credentialId, string host, JsonElement update)
        { UpdatedPorts.Add(profileId); return Task.CompletedTask; }
        public Task CheckOnlineControlPortsTargetAsync(string profileId, string credentialId, string host) => Task.CompletedTask;
    }

    private static void CheckProjection()
    {
        var id = new string('a', 32);
        var baseline = new ClientConfig
        {
            RoutingMode = "split", PrimaryProfileId = id,
            RuleLists = [new("l1", "Рабочие", ["app.example"], [], [])],
            Servers = [new ServerEntry { ProfileId = id, ConnectionName = "Старое имя", ServerIp = "old.example",
                RedirectDomains = ["work.example"], ControlPorts = new PortRange { Start = 41000, End = 41010 } }]
        };
        var renamed = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        renamed.LogLevel = "debug";
        renamed.Servers[0].ConnectionName = "Новое имя";
        renamed.Servers[0].PackageImportSources = ["source"];
        renamed.Servers[0].LocalAdminOnly = true;
        renamed.RuleLists = [renamed.RuleLists[0] with { Name = "Другое имя списка" }];
        Check(NetworkEditorPlan.NetworkEquals(baseline, renamed), "metadata changed the network projection");
        Check(NetworkEditorPlan.Describe(baseline, renamed).Count == 0, "metadata produced pending changes");

        var mss = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        mss.TunnelMaxMss = 1320;
        Check(!NetworkEditorPlan.NetworkEquals(baseline, mss), "MSS was not included in the network projection");
        Check(NetworkEditorPlan.Describe(baseline, mss).Any(item => item.Text.StartsWith("TCP MSS")) &&
            NetworkEditorPlan.Describe(baseline, mss).All(item => !item.Text.Contains("секрет", StringComparison.OrdinalIgnoreCase)),
            "MSS did not produce a human readable pending change");

        var rules = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        rules.RuleLists = [rules.RuleLists[0] with { Domains = ["changed.example"] }];
        Check(!NetworkEditorPlan.NetworkEquals(baseline, rules), "rule-list content was not included in the network projection");

        var active = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        active.Servers[0].Enabled = false;
        Check(NetworkEditorPlan.Describe(baseline, active).Any(item => item.Key.StartsWith("enabled:")),
            "profile activity did not produce a pending change");
        Check(NetworkEditorPlan.Describe(baseline, baseline).Count == 0, "equal documents produced pending changes");
    }

    private static async Task CheckSavedListRenameAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "rename-with-composition");
        var saved = await store.LoadAsync();
        saved.RoutingState = new(1, true, true);
        string id = Guid.NewGuid().ToString();
        saved.RuleLists.Add(new(id, "Список", [], ["original.example"], []));
        await store.SaveAsync(saved);
        var runtime = new Runtime(store, ServiceControllerStatus.Running);
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        model.RuleLists[0] = model.RuleLists[0] with { Domains = ["draft.example"] };
        model.ListsChanged();
        await model.RenameRuleListImmediatelyAsync(id, "Список", "Новое имя");
        var persisted = (await store.LoadAsync()).RuleLists.Single();
        Check(persisted.Name == "Новое имя" && persisted.Domains.Single() == "original.example" &&
              model.RuleLists.Single().Domains.Single() == "draft.example",
            "renaming a saved list persisted or discarded draft membership");
        model.DiscardNetworkDraft();
        Check(model.RuleLists.Single().Name == "Новое имя" &&
              model.RuleLists.Single().Domains.Single() == "original.example" && !model.HasUnsavedNetworkDraft,
            "discard reverted a saved list name or retained draft membership");
    }

    private static async Task CheckImmediateMetadataAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "immediate-rename");
        var runtime = new Runtime(store, ServiceControllerStatus.Running);
        var dialogs = DispatchProxy.Create<IDialogService, Decisions>();
        var model = new MainViewModel(runtime, store, dialogs);
        await model.Initialization;
        var tab = model.Servers.Single();
        var before = await store.ReadSnapshotAsync();
        int starts = runtime.Starts, stops = runtime.Stops, applied = runtime.Applied;

        var listId = Guid.NewGuid().ToString();
        model.RuleLists.Add(new(listId, "Черновик", [], ["draft.example"], []));
        model.ListsChanged();
        await model.RenameRuleListImmediatelyAsync(listId, "Черновик", "Новое имя");
        Check(model.RuleLists.Single(list => list.Id == listId).Name == "Новое имя" &&
              (await store.ReadSnapshotAsync()).Revision == before.Revision,
            "renaming a draft-only list persisted its membership or lost its name");
        model.RuleLists.RemoveAll(list => list.Id == listId);
        model.ListsChanged();

        model.TunnelMaxMss = "1320";
        Check(model.HasUnsavedNetworkDraft && model.HasPendingVpnChanges && model.NeedsCloseConfirmation &&
            model.WindowTitle == "MIGA (изменено)", "network draft was not visible in state/title");
        await model.RenameProfileImmediatelyAsync(tab, "Рабочий профиль");
        var after = await store.ReadSnapshotAsync();
        Check(after.Revision != before.Revision && after.Config.Servers.Single().ConnectionName == "Рабочий профиль" &&
            after.Config.TunnelMaxMss == before.Config.TunnelMaxMss && tab.ConnectionName == "Рабочий профиль",
            "rename was not persisted immediately or captured the network draft");
        Check(model.NeedsCloseConfirmation && model.PendingChanges.Any(item => item.Text.StartsWith("TCP MSS")) &&
            model.PendingChanges.All(item => !item.Text.Contains("Рабочий профиль", StringComparison.Ordinal)) &&
            runtime.Starts == starts && runtime.Stops == stops && runtime.Applied == applied,
            "rename polluted the network pending list or touched the tunnel");

        model.TunnelMaxMss = before.Config.TunnelMaxMss.ToString();
        Check(!model.HasUnsavedNetworkDraft && !model.HasPendingVpnChanges && !model.NeedsCloseConfirmation &&
            model.WindowTitle == "MIGA" && model.PendingChanges.Count == 0 && !model.ApplyConfigurationCommand.CanExecute(null),
            "reverting the last network draft did not clear Apply/title/close prompt");

        var reopened = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await reopened.Initialization;
        Check(reopened.Servers.Single().ConnectionName == "Рабочий профиль" && !reopened.HasPendingVpnChanges &&
            !reopened.NeedsCloseConfirmation && !reopened.ApplyConfigurationCommand.CanExecute(null),
            "persisted rename was lost or reappeared as pending after reopen");

        // A rename without a draft must not prompt on close.
        ((Decisions)(object)dialogs).CloseCalls = 0;
        var confirmModel = new MainViewModel(runtime, store, dialogs);
        await confirmModel.Initialization;
        await confirmModel.RenameProfileImmediatelyAsync(confirmModel.Servers.Single(), "Второе имя");
        Check(!confirmModel.NeedsCloseConfirmation && ((Decisions)(object)dialogs).CloseCalls == 0 &&
            (await store.LoadAsync()).Servers.Single().ConnectionName == "Второе имя",
            "a metadata-only rename still required a close decision");
    }

    private static async Task CheckLogLevelAndDraftIsolationAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "immediate-log");
        var runtime = new Runtime(store, ServiceControllerStatus.Running);
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        model.TunnelMaxMss = "1300";
        model.LogLevel = "warning";
        Check(model.LogLevelSaveTask is not null, "log-level immediate save was not scheduled");
        await model.LogLevelSaveTask!;
        Check((await store.LoadAsync()).LogLevel == "warning" && model.LogLevel == "warning" &&
            model.TunnelMaxMss == "1300" && model.PendingChanges.Any(item => item.Text.StartsWith("TCP MSS")) &&
            model.PendingChanges.All(item => !item.Text.Contains("журнал", StringComparison.OrdinalIgnoreCase)) &&
            runtime.Starts == 0 && runtime.Stops == 0 && runtime.Applied == 0,
            "immediate logging save lost the independent draft, required Apply or reloaded the service");
        model.TunnelMaxMss = "1400";
        Check(!model.HasPendingVpnChanges && !model.NeedsCloseConfirmation && !model.ApplyConfigurationCommand.CanExecute(null),
            "logging-only save left a pending network change");

        // Theme is an independent preference store and never enters network pending.
        model.SaveThemePreference = _ => { };
        model.SaveThemeImmediately(ThemePreference.Selected == "Dark" ? "Light" : "Dark");
        Check(!model.HasPendingVpnChanges && !model.NeedsCloseConfirmation && !model.ApplyConfigurationCommand.CanExecute(null),
            "theme save created network pending changes");
    }

    private static async Task<ClientConfigService> CreateStoreAsync(string directory, string name)
    {
        var store = new ClientConfigService(Path.Combine(directory, name + ".json"));
        var id = new string('a', 32);
        await store.SaveAsync(new ClientConfig
        {
            RoutingMode = "full", FullRoutingProfileId = id, PrimaryProfileId = id,
            Servers = [new ServerEntry { ProfileId = id, CredentialId = id, ConnectionName = "Исходное имя", ServerIp = "test.example" }]
        });
        return store;
    }

    private static async Task CheckNeutralRemovalAsync(string directory, bool unconfirmed = false)
    {
        var store = new ClientConfigService(Path.Combine(directory, unconfirmed ? "neutral-unconfirmed.json" : "neutral-remove.json"));
        var main = new string('a', 32);
        var unused = new string('b', 32);
        string listId = Guid.NewGuid().ToString();
        await store.SaveAsync(new ClientConfig
        {
            RoutingState = unconfirmed ? null : new(1, true, true),
            RuleLists = unconfirmed ? [] : [new(listId, "Другой список", [], ["other.example"], [])],
            RoutingMode = "full", FullRoutingProfileId = main, PrimaryProfileId = main,
            Servers =
            [
                new ServerEntry { ProfileId = main, CredentialId = main, ConnectionName = "Рабочий", ServerIp = "work.example" },
                new ServerEntry { ProfileId = unused, CredentialId = unused, ConnectionName = "Резерв", ServerIp = "idle.example", Enabled = false }
            ]
        });
        var runtime = new Runtime(store, ServiceControllerStatus.Running);
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        if (unconfirmed)
        {
            typeof(MainViewModel).GetField("_exchangeNeedsReload", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(model, true);
            Check(model.HasAppliedLag && NetworkAppliedState.Load(store.ConfigFilePath) == null,
                "test requires an unconfirmed running service without an applied snapshot");
            var reserve = model.Servers.Single(item => item.ProfileId == unused);
            Check(await model.RemoveLocalProfileAsync(reserve, false) && (await store.LoadAsync()).Servers.Count == 1 &&
                  model.HasAppliedLag && model.HasPendingVpnChanges && NetworkAppliedState.Load(store.ConfigFilePath) == null,
                "neutral deletion incorrectly confirmed a pending service reload");
            return;
        }
        var tab = model.Servers.Single(item => item.ProfileId == unused);
        int starts = runtime.Starts, stops = runtime.Stops, applied = runtime.Applied;
        model.TunnelMaxMss = "1300";
        Check(await model.RemoveLocalProfileAsync(tab, hasManagement: false), "neutral removal was refused");
        var saved = await store.ReadSnapshotAsync();
        Check(saved.Config.Servers.Count == 1 && saved.Config.Servers.Single().ProfileId == main &&
            saved.Config.RuleLists.Single().Id == listId &&
            model.Servers.Count == 1 && model.PendingChanges.Any(item => item.Text.StartsWith("TCP MSS")) &&
            runtime.Starts == starts && runtime.Stops == stops && runtime.Applied == applied,
            "neutral removal was not immediate, was not durable, disturbed another draft or touched the tunnel");
        model.DiscardNetworkDraft();
        Check((await store.LoadAsync()).Servers.Count == 1 && (await store.LoadAsync()).TunnelMaxMss == 1400 &&
            !model.HasPendingVpnChanges && model.Servers.Count == 1,
            "discarding the unrelated draft restored the immediately removed profile");

        // Enabled profiles are loaded by the Windows service and never qualify as neutral.
        var activeStore = await CreateStoreAsync(directory, "active-not-neutral");
        var activeModel = new MainViewModel(new Runtime(activeStore, ServiceControllerStatus.Stopped),
            activeStore, DispatchProxy.Create<IDialogService, Decisions>());
        await activeModel.Initialization;
        Check(await activeModel.RemoveLocalProfileAsync(activeModel.Servers.Single(), false), "affected removal did not enter the draft path");
        Check((await activeStore.LoadAsync()).Servers.Count == 1 && activeModel.HasUnsavedNetworkDraft && activeModel.NeedsCloseConfirmation,
            "an enabled profile was deleted immediately instead of entering the network draft");
    }

    private static void CheckActivationInvariants()
    {
        var a = new string('a', 32);
        var b = new string('b', 32);
        var baseline = new ClientConfig
        {
            RoutingMode = "split", PrimaryProfileId = a,
            Servers =
            [
                new ServerEntry { ProfileId = a, Enabled = true, ServerIp = "a.example" },
                new ServerEntry { ProfileId = b, Enabled = false, ServerIp = "b.example" }
            ]
        };
        var draft = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        draft.Servers[1].Enabled = true;
        draft.Servers[1].RedirectDomains = ["work.example"];
        draft.PrimaryProfileId = b;
        var reasons = NetworkInvariants.Reasons(baseline, draft, b);
        Check(reasons.Primary && reasons.RuleRefs.Count == 1 && !reasons.Base && reasons.DesiredEnabled,
            "PRIMARY+RULE did not activate the reserve");
        draft.Servers[1].RedirectDomains.Clear();
        Check(NetworkInvariants.Reasons(baseline, draft, b).DesiredEnabled, "PRIMARY was lost after removing RULE");
        draft.PrimaryProfileId = a;
        Check(!NetworkInvariants.Reasons(baseline, draft, b).DesiredEnabled, "stale autoactivation survived after reasons disappeared");
        Check(NetworkInvariants.Reasons(baseline, draft, b, manualOverride: true).DesiredEnabled,
            "manual activation was lost after auto reasons disappeared");
        // F12: Reasons are target-scoped: another server's enabled list binding is not a
        // reason of profile b (same facts as production HasRuleReasons / Android ruleUsers).
        var bound = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        bound.Servers[0].Binding = new RuleBinding(false, new() { ["list-a"] = true });
        Check(NetworkInvariants.Reasons(baseline, bound, a).RuleRefs.Any(refs => refs.Contains("list-a")) &&
            NetworkInvariants.Reasons(baseline, bound, b).RuleRefs.Count == 0,
            "F12: Reasons is not target-scoped for list bindings");
        var invalid = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        invalid.Servers[1].RedirectDomains = ["work.example"];
        Check(NetworkInvariants.Validate(invalid).Any(line => line.Contains("ссыл")), "rule on inactive server passed validator");
        invalid = System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(System.Text.Json.JsonSerializer.Serialize(baseline))!;
        invalid.PrimaryProfileId = b;
        Check(NetworkInvariants.Validate(invalid).Any(line => line.Contains("Основной сервер")), "inactive primary passed validator");
        invalid.Servers.RemoveAt(1);
        Check(NetworkInvariants.Validate(invalid).Any(line => line.Contains("отсутствующий")), "deleted primary passed validator");
    }

    private static async Task CheckDisableBlockedAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "disable-invariants");
        var config = await store.LoadAsync();
        var a = new string('a', 32);
        var b = new string('b', 32);
        config.Servers.Add(new ServerEntry { ProfileId = b, CredentialId = b, ConnectionName = "Резерв", ServerIp = "b.example", Enabled = false });
        await store.SaveAsync(config);
        var model = new MainViewModel(new Runtime(store, ServiceControllerStatus.Stopped), store,
            DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        var primary = model.Servers.Single(tab => tab.ProfileId == a);
        primary.Enabled = false;
        Check(primary.Enabled, "primary server was disabled");
        var reserve = model.Servers.Single(tab => tab.ProfileId == b);
        reserve.Enabled = true;
        Check(model.AssignRoutingRules(RedirectKind.Domain, reserve, [], "work.example", (_, _) => true, out _),
            "rule through reserve was rejected");
        reserve.Enabled = false;
        Check(reserve.Enabled, "rule-used server was disabled");
        reserve.RedirectDomains.Clear();
        reserve.Enabled = false;
        Check(!reserve.Enabled, "unused reserve could not be disabled after removing its rules");
    }

    /// <summary>Round-2 review blockers: F1/F2 applied sidecars/neutral removal, F7 save-on-close, F9/F10 pending.</summary>
    private static async Task CheckRound2FixesAsync(string directory)
    {
        var a = new string('a', 32);
        var b = new string('b', 32);
        async Task<(ClientConfigService Store, Runtime Runtime, MainViewModel Model)> OpenAsync(string name)
        {
            var store = new ClientConfigService(Path.Combine(directory, name + ".json"));
            await store.SaveAsync(new ClientConfig
            {
                RoutingMode = "split", PrimaryProfileId = a,
                Servers =
                [
                    new ServerEntry { ProfileId = a, CredentialId = a, ConnectionName = "Рабочий", ServerIp = "work.example", Enabled = true },
                    new ServerEntry { ProfileId = b, CredentialId = b, ConnectionName = "Лаборатория", ServerIp = "lab.example", Enabled = false }
                ]
            });
            var runtime = new Runtime(store, ServiceControllerStatus.Stopped);
            var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>(), new FakeAccess());
            await model.Initialization;
            return (store, runtime, model);
        }

        // F1/F2: the applied-network cache lives in the user-writable state directory, keeps
        // human names, and a neutral removal after Apply leaves no phantom applied-lag.
        var first = await OpenAsync("round2-applied");
        first.Model.TunnelMaxMss = "1300";
        Check(await first.Model.SaveAndApplyConfigurationAsync() && !first.Model.HasAppliedLag, "round2 F1/F2: initial apply failed");
        var appliedPath = NetworkAppliedState.PathFor(first.Store.ConfigFilePath);
        Check(File.Exists(appliedPath) &&
            !appliedPath.StartsWith(Path.GetDirectoryName(first.Store.ConfigFilePath)!, StringComparison.OrdinalIgnoreCase) &&
            JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(appliedPath))?.Servers.Any(server => server.ConnectionName == "Рабочий") == true,
            "round2 F1/F2: applied-network cache missing, not in the user state dir or lost human names: " + appliedPath);
        var reserve = first.Model.Servers.Single(tab => tab.ProfileId == b);
        Check(await first.Model.RemoveLocalProfileAsync(reserve, hasManagement: false), "round2 F2: neutral removal after Apply failed");
        Check(!first.Model.HasPendingVpnChanges && !first.Model.HasAppliedLag && first.Model.PendingChanges.Count == 0,
            "round2 F2: neutral removal after Apply left a phantom applied-lag/pending: " +
            string.Join(" | ", first.Model.PendingChanges.Select(item => item.Source + ":" + item.Text)));

        // F2: a successful Start confirms the persisted config as applied and clears the lag;
        // the saved-not-applied lag itself keeps human profile names (from the full cache).
        var start = await OpenAsync("round2-start");
        start.Model.TunnelMaxMss = "1300";
        Check(await start.Model.SaveAndApplyConfigurationAsync() && !start.Model.HasAppliedLag, "round2 F2 start: initial apply failed");
        var closeDecisions = DispatchProxy.Create<IDialogService, Decisions>();
        ((Decisions)(object)closeDecisions).CloseDecision = UnsavedChangesDecision.Save;
        var closing = new MainViewModel(start.Runtime, start.Store, closeDecisions, new FakeAccess());
        await closing.Initialization;
        closing.Servers.Single(tab => tab.ProfileId == b).Enabled = true;
        closing.TunnelMaxMss = "1320";
        Check(await closing.ConfirmClosingAsync(), "round2 F2 start: save-on-close failed");
        var lagged = new MainViewModel(start.Runtime, start.Store, DispatchProxy.Create<IDialogService, Decisions>(), new FakeAccess());
        await lagged.Initialization;
        Check(lagged.HasAppliedLag && !lagged.HasUnsavedNetworkDraft, "round2 F2 start: expected applied lag after save-on-close");
        Check(lagged.PendingChanges.Any(item => item.Source == PendingChangeSource.PersistedNotApplied && item.Text.Contains("Лаборатория")),
            "round2 F2: applied-lag lost the human profile name: " + string.Join(" | ", lagged.PendingChanges.Select(item => item.Text)));
        await lagged.StartLocalServiceCommand.ExecuteAsync(null);
        Check(!lagged.HasAppliedLag && !lagged.HasPendingVpnChanges && lagged.PendingChanges.Count == 0,
            "round2 F2: a successful Start did not clear the applied lag: " +
            string.Join(" | ", lagged.PendingChanges.Select(item => item.Source + ":" + item.Text)));

        // F9: draft rows and saved-not-applied rows are shown together, each with its Source.
        var both = await OpenAsync("round2-both");
        both.Model.TunnelMaxMss = "1300";
        Check(await both.Model.SaveAndApplyConfigurationAsync(), "round2 F9: initial apply failed");
        var bothClose = DispatchProxy.Create<IDialogService, Decisions>();
        ((Decisions)(object)bothClose).CloseDecision = UnsavedChangesDecision.Save;
        var bothClosing = new MainViewModel(both.Runtime, both.Store, bothClose, new FakeAccess());
        await bothClosing.Initialization;
        bothClosing.TunnelMaxMss = "1320";
        Check(await bothClosing.ConfirmClosingAsync(), "round2 F9: save-on-close failed");
        var bothReopen = new MainViewModel(both.Runtime, both.Store, DispatchProxy.Create<IDialogService, Decisions>(), new FakeAccess());
        await bothReopen.Initialization;
        bothReopen.TunnelMaxMss = "1340";
        var bothPending = bothReopen.PendingChanges;
        Check(bothPending.Any(item => item.Source == PendingChangeSource.Draft && item.Text.Contains("1320 → 1340")) &&
            bothPending.Any(item => item.Source == PendingChangeSource.PersistedNotApplied && item.Text.Contains("1300 → 1320")),
            "round2 F9: draft and saved-not-applied rows are not shown together: " +
            string.Join(" | ", bothPending.Select(item => item.Source + ":" + item.Text)));
        // F10: after Initialization (applied cache loaded) the lag is immediately visible.
        Check(bothReopen.HasAppliedLag && bothReopen.PendingChangeCount > 0, "round2 F10: applied lag not visible after load");

        // F7/W41: save-on-close with a HiddenFromRoutes change stays a metadata save; the
        // running service must not be reloaded/restarted by the closing path.
        var hidden = new string('c', 32);
        var saveOnlyStore = new ClientConfigService(Path.Combine(directory, "round2-saveonly.json"));
        await saveOnlyStore.SaveAsync(new ClientConfig
        {
            RoutingMode = "split", PrimaryProfileId = a,
            Servers =
            [
                new ServerEntry { ProfileId = a, CredentialId = a, ConnectionName = "Рабочий", ServerIp = "work.example", Enabled = true },
                new ServerEntry { ProfileId = hidden, CredentialId = hidden, ConnectionName = "Скрытый", ServerIp = "hidden.example",
                    Enabled = false, HiddenFromRoutes = true, LocalAdminOnly = true }
            ]
        });
        var saveOnlyRuntime = new Runtime(saveOnlyStore, ServiceControllerStatus.Running);
        var saveOnlyDecisions = DispatchProxy.Create<IDialogService, Decisions>();
        ((Decisions)(object)saveOnlyDecisions).CloseDecision = UnsavedChangesDecision.Save;
        var saveOnlyModel = new MainViewModel(saveOnlyRuntime, saveOnlyStore, saveOnlyDecisions, new FakeAccess());
        await saveOnlyModel.Initialization;
        int appliedBefore = saveOnlyRuntime.Applied, startsBefore = saveOnlyRuntime.Starts, stopsBefore = saveOnlyRuntime.Stops;
        var hiddenTab = saveOnlyModel.Servers.Single(tab => tab.ProfileId == hidden);
        hiddenTab.HiddenFromRoutes = false;
        hiddenTab.Enabled = true;
        Check(saveOnlyModel.HasUnsavedNetworkDraft, "round2 F7: the visibility change did not create a draft");
        Check(await saveOnlyModel.ConfirmClosingAsync(), "round2 F7: save-on-close failed");
        Check(saveOnlyRuntime.Applied == appliedBefore && saveOnlyRuntime.Starts == startsBefore && saveOnlyRuntime.Stops == stopsBefore,
            $"round2 F7: save-on-close reloaded the service (applied {appliedBefore}->{saveOnlyRuntime.Applied}, starts {startsBefore}->{saveOnlyRuntime.Starts})");
        Check(!(await saveOnlyStore.LoadAsync()).Servers.Single(tab => tab.ProfileId == hidden).HiddenFromRoutes,
            "round2 F7: save-on-close did not persist the visibility change for the next start");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public class Decisions : DispatchProxy
    {
        public int CloseCalls { get; set; }
        public UnsavedChangesDecision CloseDecision { get; set; } = UnsavedChangesDecision.Cancel;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IDialogService.ShowUnsavedChangesDialog)) { CloseCalls++; return CloseDecision; }
            if (method?.Name == nameof(IDialogService.ShowIssuesConfirmation)) return true;
            return method?.ReturnType == typeof(bool) ? true : null;
        }
    }

    private static async Task CheckAppliedNetworkCacheAsync(string directory)
    {
        var store = await CreateStoreAsync(directory, "applied-network");
        var runtime = new Runtime(store, ServiceControllerStatus.Stopped);
        var model = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await model.Initialization;
        model.TunnelMaxMss = "1300";
        Check(await model.SaveAndApplyConfigurationAsync() && !model.HasAppliedLag, "initial Apply did not record applied network");
        var reopenDecisions = DispatchProxy.Create<IDialogService, Decisions>();
        ((Decisions)(object)reopenDecisions).CloseDecision = UnsavedChangesDecision.Save;
        var closing2 = new MainViewModel(runtime, store, reopenDecisions);
        await closing2.Initialization;
        closing2.TunnelMaxMss = "1320";
        Check(await closing2.ConfirmClosingAsync() && (await store.LoadAsync()).TunnelMaxMss == 1320,
            "save-on-close did not persist only the network");
        var reopened = new MainViewModel(runtime, store, DispatchProxy.Create<IDialogService, Decisions>());
        await reopened.Initialization;
        Check(reopened.HasAppliedLag && reopened.HasPendingVpnChanges && !reopened.HasUnsavedNetworkDraft &&
            !reopened.NeedsCloseConfirmation && reopened.PendingChanges.Any(item => item.Text.StartsWith("TCP MSS") && item.Source == PendingChangeSource.PersistedNotApplied) &&
            reopened.PendingSummaryText.Contains("Сохранено, ждёт применения:", StringComparison.Ordinal) &&
            reopened.PendingReconnectText.Length > 0 &&
            reopened.ApplyConfigurationCommand.CanExecute(null),
            "MSS saved on close disappeared from applied-lag after reopen");
        Check(await reopened.SaveAndApplyConfigurationAsync() && !reopened.HasAppliedLag && !reopened.HasPendingVpnChanges,
            "Apply saved did not converge applied network");
    }

    private sealed class Runtime(ClientConfigService config, ServiceControllerStatus status) : ILocalServiceManager
    {
        private ServiceControllerStatus _status = status;
        public int Applied { get; private set; }
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public int FailReloads { get; set; }
        public string? AppliedMode { get; private set; }
        public ServiceControllerStatus? GetStatus() => _status;
        public void Start() { Starts++; _status = ServiceControllerStatus.Running; AppliedMode = config.LoadAsync().GetAwaiter().GetResult().RoutingMode; }
        public void Stop() { Stops++; _status = ServiceControllerStatus.Stopped; }
        public void ReloadConfig() => throw new InvalidOperationException();
        public async Task<bool> HasAppliedConfigurationAsync(string path, string revision) =>
            _status == ServiceControllerStatus.Running && (await config.ReadSnapshotAsync()).Revision == revision;
        public Task<string?> ReadAppliedRoutingModeAsync(string path) => Task.FromResult(AppliedMode);
        public async Task ReloadAndWaitForAppliedConfigurationAsync(string path, string revision, CancellationToken token)
        {
            if (FailReloads > 0)
            {
                FailReloads--;
                throw new IOException("Имитация сбоя применения службы.");
            }
            Check((await config.ReadSnapshotAsync()).Revision == revision, "service received the wrong revision");
            Applied++;
            AppliedMode = (await config.LoadAsync()).RoutingMode;
        }
    }
}
