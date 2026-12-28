using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;

internal static class RoutingEditTests
{
    private static readonly string FirstId = new('a', 32);
    private static readonly string SecondId = new('b', 32);

    internal static async Task CheckOverlapScreenAsync(string directory)
    {
        var settings = new ClientConfigService(Path.Combine(directory, "overlap-ui.json"));
        await settings.SaveAsync(new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            [
                new() { ProfileId = FirstId, ConnectionName = "Хельсинки", ServerIp = "192.0.2.18",
                    RedirectDomains = ["*.example.com"], RedirectProcesses = ["browser.exe"] },
                new() { ProfileId = SecondId, ConnectionName = "Берлин", ServerIp = "192.0.2.41" }
            ]
        });
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        var model = await OpenAsync(new Runtime(ServiceControllerStatus.Stopped, settings), settings, dialogs);
        var berlin = model.RouteClientProfiles.Single(server => server.ProfileId == SecondId);
        Check(model.AssignRoutingRules(RedirectKind.Domain, berlin, [], "accounts.example.com",
            (_, _) => throw new InvalidOperationException("routing choice must not ask about transfer"), out _, allowOverlaps: true),
            "failed to stage overlapping domain");
        Check(model.AssignRoutingRules(RedirectKind.Process, berlin, [], "browser.exe",
            (_, _) => throw new InvalidOperationException("routing choice must not ask about transfer"), out _, allowOverlaps: true),
            "failed to stage overlapping process");

        var shell = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            shell.Show();
            await Layout(shell);
            Click((RadioButton)shell.FindName("NavRoutes"));
            await Layout(shell);
            var editor = (RoutingEditor)shell.FindName("RoutesPanel");
            var overview = (Button)editor.FindName("ManualNewOverlaps");
            var all = (Button)editor.FindName("ManualAllOverlaps");
            Check(overview.IsVisible && all.IsVisible && (string)overview.Content == "Открыть новые (2)",
                "overlap actions are missing from ordinary routes");
            UnifiedServersTests.Capture(shell, "windows-overlaps-entry.png");
            model.DnsResolverEnabled = false;
            Click(overview);
            await Layout(shell);
            var overlaps = (Panel)editor.FindName("OverlapView");
            Check(overlaps.IsVisible && !((Button)shell.FindName("ApplyChangesButton")).IsVisible &&
                Application.Current.Windows.OfType<Window>().Count() == 1,
                "overlaps should be an embedded screen within the same window");

            Check(Program.VisualDescendants(overlaps).OfType<TextBlock>().Any(text => text.IsVisible &&
                text.Text.Contains("приложение, фактический IP, затем домен", StringComparison.Ordinal)),
                "disabled Fake IP should explain the legacy priority for domain rules");
            model.DnsResolverEnabled = true;

            var cached = model.PlanLists();
            var search = Program.VisualDescendants(overlaps).OfType<TextBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "Поиск по правилу или источнику");
            search.Text = "example";
            search.Clear();
            Check(ReferenceEquals(cached, model.PlanLists()), "search should reuse the compiled overlap index");
            var picker = Program.VisualDescendants(overlaps).OfType<ComboBox>()
                .Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Сервер для accounts.example.com");
            picker.SelectedIndex = 2;
            Check(ReferenceEquals(cached, model.PlanLists()), "selection should reuse the compiled overlap index");
            await Layout(shell);
            var apply = Program.VisualDescendants(overlaps).OfType<Button>()
                .Single(button => Equals(button.Content, "Применить (1)"));
            Check(apply.IsEnabled, "one edited selection should be applicable");
            await InBothThemesAsync(shell, theme =>
            {
                UnifiedServersTests.Capture(shell, $"windows-overlaps-{theme}.png");
                return Task.CompletedTask;
            });
            model.TunnelMaxMss = "1380";
            Click(apply);
            Check(Program.VisualDescendants(overlaps).OfType<TextBlock>().Any(text =>
                text.Text.Contains("1380") && text.Text.Contains("другие ожидающие изменения")),
                "an unrelated pending change must be shown before the same Apply can save it");
            Click(apply);
            await WaitForOverlapStatus(overlaps, "Маршруты сохранены.", exact: true);
            Check(((Panel)editor.FindName("ManualPanel")).Visibility == Visibility.Collapsed,
                "applying should keep the underlying editor hidden");
            var saved = (await settings.ReadSnapshotAsync()).Config;
            Check(saved.Choices?.Items.Single().Profile == SecondId && RulePlan.Create(saved).Warnings.Count == 1 &&
                saved.TunnelMaxMss == 1380,
                "single assignment was not saved with one remaining overlap");
            var back = Program.VisualDescendants(overlaps).OfType<Button>()
                .Single(button => System.Windows.Automation.AutomationProperties.GetName(button) == "Назад к правилам");
            Click(back);
            await Layout(shell);
            Check(!overlaps.IsVisible && overview.IsVisible && (string)overview.Content == "Открыть новые (1)",
                "back did not return to routing with the updated counts");
        }
        finally { shell.Close(); }
        Console.WriteLine("MIGA-24 Windows embedded overlap screen passed");
    }

    internal static async Task CheckOverlapDraftAndOutcomesAsync(string directory)
    {
        string thirdId = new('c', 32);
        var settings = new ClientConfigService(Path.Combine(directory, "overlap-draft-ui.json"));
        await settings.SaveAsync(new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            [
                new() { ProfileId = FirstId, ConnectionName = "Хельсинки", ServerIp = "192.0.2.18",
                    RedirectDomains = ["*.example.com"], RedirectProcesses = ["browser.exe"] },
                new() { ProfileId = SecondId, ConnectionName = "Берлин", ServerIp = "192.0.2.41" },
                new() { ProfileId = thirdId, ConnectionName = "Прага", ServerIp = "192.0.2.62" }
            ]
        });
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        var service = new Runtime(ServiceControllerStatus.Running, settings);
        var model = await OpenAsync(service, settings, dialogs);
        Stage(SecondId, RedirectKind.Domain, "accounts.example.com");
        Stage(SecondId, RedirectKind.Process, "browser.exe");
        Stage(FirstId, RedirectKind.Process, "editor.exe");
        Stage(SecondId, RedirectKind.Process, "editor.exe");

        var shell = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            shell.Show();
            await Layout(shell);
            Click((RadioButton)shell.FindName("NavRoutes"));
            await Layout(shell);
            var editor = (RoutingEditor)shell.FindName("RoutesPanel");
            var all = (Button)editor.FindName("ManualAllOverlaps");
            var newOverlaps = (Button)editor.FindName("ManualNewOverlaps");
            var summary = (TextBlock)editor.FindName("ManualOverlapSummary");
            var overlaps = (Panel)editor.FindName("OverlapView");
            Check(summary.Text.Contains("Сохранится прежний маршрут · 2") &&
                summary.Text.Contains("Будет заблокирован · 1") &&
                !summary.Text.Contains("Заблокирован до назначения сервера"), "overview distinguishes retained routes and prospective blocks");
            Click(all);
            await Layout(shell);
            Check(RowHeader("accounts.example.com").Contains("Сохранится прежний маршрут · Хельсинки") &&
                RowHeader("editor.exe").Contains("Будет заблокирован"), "rows distinguish retained routes and prospective blocks");

            Picker("browser.exe").SelectedIndex = 2;
            await Layout(shell);
            Picker("accounts.example.com").SelectedIndex = 2;
            await Layout(shell);
            Back();
            Check((await settings.ReadSnapshotAsync()).Config.Choices == null, "Back must not persist pending choices");
            Click(all);
            await Layout(shell);
            Check(Picker("browser.exe").SelectedIndex == 2 && Picker("accounts.example.com").SelectedIndex == 2,
                "reopening preserves pending assignments");
            Click(Undo());
            await Layout(shell);
            Check(Picker("browser.exe").SelectedIndex == 2 && Picker("accounts.example.com").SelectedIndex == 0,
                "Undo remains available after Back and affects only the last change");

            Picker("accounts.example.com").SelectedIndex = 2;
            await Layout(shell);
            Back();
            Stage(thirdId, RedirectKind.Process, "browser.exe");
            Click(all);
            await Layout(shell);
            Check(Picker("browser.exe").SelectedIndex == 0 && Picker("accounts.example.com").SelectedIndex == 2 && !Undo().IsVisible,
                "changed source invalidates its choice and Undo without discarding an unchanged choice");
            service.FailNext = true;
            Click(Apply());
            await WaitForOverlapStatus(overlaps, "Локальная служба не подтвердила применение");
            Back();
            Check(newOverlaps.IsVisible && Equals(newOverlaps.Content, "Открыть новые (3)") &&
                summary.Text.Contains("Будет заблокирован · 1") &&
                !summary.Text.Contains("Заблокирован до назначения сервера"), "a rejected apply changed the overview counts or current blocks");
            var rejected = (await settings.ReadSnapshotAsync()).Config;
            Check(rejected.Choices == null && !RulePlan.Create(rejected).HasBlocks,
                "rejected choices or blocks reached the active configuration");
            Click(newOverlaps);
            await Layout(shell);
            Check(Picker("accounts.example.com").SelectedIndex == 2 && Apply().IsVisible &&
                RowHeader("editor.exe").Contains("Будет заблокирован"), "reopening after rejection lost the retry draft or showed an active block");
            Click(Apply());
            await WaitForOverlapStatus(overlaps, "Маршруты сохранены.");
            Back();
            Check(summary.Text.Contains("Сохранится прежний маршрут · 1") &&
                summary.Text.Contains("Заблокирован до назначения сервера · 1"), "overview reflects the partial apply");
            var active = RulePlan.Create((await settings.ReadSnapshotAsync()).Config);
            Check(active.Routes[0].RedirectProcesses.SequenceEqual(["browser.exe"]) &&
                active.BlockedRoutes.RedirectProcesses.SequenceEqual(["editor.exe"]), "displayed outcomes match the saved routes");
            var cached = RulePlan.Create(NetworkAppliedState.Load(settings.ConfigFilePath)!);
            Check(cached.Routes[0].RedirectProcesses.SequenceEqual(["browser.exe"]) &&
                cached.BlockedRoutes.RedirectProcesses.SequenceEqual(["editor.exe"]),
                "the confirmed sidecar lost the retained route or the block after reading it back");
            var legacyCacheKey = Path.Combine(directory, "legacy-applied-ui.json");
            var legacyConfig = (await settings.ReadSnapshotAsync()).Config;
            File.WriteAllText(NetworkAppliedState.PathFor(legacyCacheKey), System.Text.Json.JsonSerializer.Serialize(legacyConfig));
            var legacyCache = NetworkAppliedState.Load(legacyCacheKey);
            Check(legacyCache?.Choices?.Items.Single().Profile == SecondId && legacyCache.WorkingRoutes == null,
                "the existing applied sidecar format must remain readable without working route fields");

            Click(all);
            await Layout(shell);
            Picker("accounts.example.com").SelectedIndex = 1;
            await Layout(shell);
            Back();
            Click(all);
            await Layout(shell);
            Check(Picker("accounts.example.com").SelectedIndex == 1 && Undo().IsVisible,
                "Back should preserve a draft replacement of an applied assignment and its Undo");
            Back();
            model.TunnelMaxMss = "1380";
            await Layout(shell);
            var discard = (Button)shell.FindName("DiscardChangesButton");
            Check(discard.IsVisible && discard.IsEnabled, "unrelated draft settings should enable global discard");
            ((IInvokeProvider)new ButtonAutomationPeer(discard).GetPattern(PatternInterface.Invoke)!).Invoke();
            await Wait(() => !model.HasUnsavedNetworkDraft);
            Click(all);
            await Layout(shell);
            Check(Picker("accounts.example.com").SelectedIndex == 2 && !Undo().IsVisible,
                "global discard revived the abandoned replacement or its Undo");

            ComboBox Picker(string area) => Program.VisualDescendants(overlaps).OfType<ComboBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == $"Сервер для {area}");
            string RowHeader(string area) => Program.VisualDescendants(overlaps).OfType<Expander>()
                .Select(row => row.Header).OfType<TextBlock>().Select(text => text.Text)
                .Single(text => text.StartsWith(area + " ·", StringComparison.Ordinal));
            Button Undo() => Program.VisualDescendants(overlaps).OfType<Button>().Single(button => Equals(button.Content, "Отменить выбор"));
            Button Apply() => Program.VisualDescendants(overlaps).OfType<Button>().Single(button => Equals(button.Content, "Применить (1)"));
            void Back() => Click(Program.VisualDescendants(overlaps).OfType<Button>().Single(button =>
                System.Windows.Automation.AutomationProperties.GetName(button) == "Назад к правилам"));
        }
        finally { shell.Close(); }

        await CheckOverlapAppliedModesAndReopenAsync(directory);
        await CheckDeferredOverlapBaselineAsync(directory);
        await CheckFirstDeferredRoutingChangeAsync(directory);

        void Stage(string profile, RedirectKind kind, string rule)
        {
            var server = model.RouteClientProfiles.Single(row => row.ProfileId == profile);
            Check(model.AssignRoutingRules(kind, server, [], rule, (_, _) => false, out _, allowOverlaps: true),
                $"failed to stage {rule}");
        }
    }

    private static async Task CheckOverlapAppliedModesAndReopenAsync(string directory)
    {
        const string area = "shared.exe";
        var ordinary = new RoutingState(1, false, true);
        var firstList = new RuleList(Guid.NewGuid().ToString("D"), "Первый список", [area], [], []);
        var secondList = new RuleList(Guid.NewGuid().ToString("D"), "Второй список", [area], [], []);
        var config = new ClientConfig
        {
            PrimaryProfileId = FirstId,
            RoutingState = ordinary,
            RuleLists = [firstList, secondList],
            Servers =
            [
                new() { ProfileId = FirstId, ConnectionName = "Хельсинки", ServerIp = "192.0.2.18",
                    RedirectProcesses = [area], Binding = new(false, new() { [firstList.Id] = true }) },
                new() { ProfileId = SecondId, ConnectionName = "Берлин", ServerIp = "192.0.2.41",
                    RedirectProcesses = [area], Binding = new(false, new() { [secondList.Id] = true }) }
            ]
        };
        var manualChoice = RulePlan.Create(config).Conflicts.Single().Choose(FirstId);
        config.RoutingState = ordinary with { Enabled = true };
        var listChoice = RulePlan.Create(config).Conflicts.Single().Choose(SecondId);
        config.RoutingState = ordinary;
        config.Choices = new(1, [manualChoice, listChoice]);
        var settings = new ClientConfigService(Path.Combine(directory, "overlap-confirmed-ui.json"));
        await settings.SaveAsync(config);
        var service = new Runtime(ServiceControllerStatus.Running, settings);
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        var model = await OpenAsync(service, settings, dialogs);
        var shell = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            shell.Show();
            await Layout(shell);
            Click((RadioButton)shell.FindName("NavRoutes"));
            await Layout(shell);
            var editor = (RoutingEditor)shell.FindName("RoutesPanel");
            await ChangeModeAsync(lists: true, selected: 2);
            await ChangeModeAsync(lists: false, selected: 1);

            Click((Button)editor.FindName("ManualAllOverlaps"));
            await Layout(shell);
            Picker(editor).SelectedIndex = 2;
            await Layout(shell);
            service.FailNext = true;
            Click(Apply(editor));
            await WaitForOverlapStatus(editor, "Локальная служба не подтвердила применение");
            Check(Header(editor).Contains("Действует: Хельсинки") && Header(editor).Contains("В черновике") &&
                service.Applied.Last().Choices?.Items.Single(item => !item.Lists).Profile == FirstId,
                "a rejected replacement must display the confirmed destination and the pending selection");
            UnifiedServersTests.Capture(shell, "windows-overlaps-rejected.png");
            foreach (var server in model.RouteClientProfiles)
                Check(model.AssignRoutingRules(RedirectKind.Process, server, [], "fresh.exe", (_, _) => false, out _, allowOverlaps: true),
                    "could not stage the overlap to be blocked on the next apply");
            int reloadsBeforeClose = service.Applied.Count;
            ((Dialogs)(object)dialogs).CloseDecision = UnsavedChangesDecision.Save;
            Check(await model.ConfirmClosingAsync() && service.Applied.Count == reloadsBeforeClose &&
                (await settings.LoadAsync()).Choices?.Items.Single(item => !item.Lists).Profile == SecondId,
                "saving a rejected replacement on close must persist the selection without applying it");

            async Task ChangeModeAsync(bool lists, int selected)
            {
                model.SwitchRoutingLibrary(lists);
                await Layout(shell);
                string prefix = lists ? "List" : "Manual";
                var newButton = (Button)editor.FindName(prefix + "NewOverlaps");
                Check(newButton.IsVisible && Equals(newButton.Content, "Открыть новые (1)"),
                    "the overview counted an inactive mode's saved assignment as applied");
                Click(newButton);
                await Layout(shell);
                Check(Picker(editor).SelectedIndex == selected && Header(editor).Contains("В черновике") &&
                    !Header(editor).Contains("Применено") && Apply(editor).IsEnabled,
                    "the inactive assignment must appear selected and pending in the editor");
                UnifiedServersTests.Capture(shell, $"windows-overlaps-switch-{prefix}.png");
                service.FailNext = true;
                Click(Apply(editor));
                await WaitForOverlapStatus(editor, "Локальная служба не подтвердила применение");
                Check(Header(editor).Contains("В черновике") && Apply(editor).IsEnabled &&
                    model.PlanAppliedRoutes()!.Conflicts.Single().Lists != lists,
                    "a rejected switch changed the confirmed routing mode or disabled retry");
                Back(editor);
                await Layout(shell);
                Check(newButton.IsVisible, "the overview lost the pending assignment after a rejected switch");
                Click(newButton);
                await Layout(shell);
                Click(Apply(editor));
                await WaitForOverlapStatus(editor, "Маршруты сохранены.");
                Check(Header(editor).Contains("Применено") && model.PlanAppliedRoutes()!.Conflicts.Single().Lists == lists,
                    "the confirmed switch did not activate the target mode's saved choice");
                Back(editor);
                await Layout(shell);
                Check(!newButton.IsVisible && (await settings.LoadAsync()).Choices?.Items.Length == 2,
                    "applying the switch should update the overview and preserve the inactive choice");
            }
        }
        finally { shell.Close(); }

        model = await OpenAsync(service, settings, dialogs);
        Check(model.HasAppliedLag && !model.HasUnsavedNetworkDraft && model.ApplyConfigurationCommand.CanExecute(null) &&
            model.PlanAppliedRoutes()!.Conflicts.Single().Selected == FirstId,
            "reopening while connected must keep the confirmed destination and enable retry of the saved selection");
        shell = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            shell.Show();
            await Layout(shell);
            Click((RadioButton)shell.FindName("NavRoutes"));
            await Layout(shell);
            var editor = (RoutingEditor)shell.FindName("RoutesPanel");
            var summary = (TextBlock)editor.FindName("ManualOverlapSummary");
            Check(summary.Text.Contains("Будет заблокирован · 1") && !summary.Text.Contains("Заблокирован до назначения сервера"),
                "the overview counted a saved block as active before acknowledgment");
            Click((Button)editor.FindName("ManualAllOverlaps"));
            await Layout(shell);
            Check(Picker(editor).SelectedIndex == 2 && Header(editor).Contains("Сохранено, ждёт применения") &&
                Header(editor).Contains("Действует: Хельсинки") && Header(editor, "fresh.exe").Contains("Будет заблокирован") &&
                Apply(editor).IsEnabled,
                "the editor hid the current destination or the saved retry after reopen");
            UnifiedServersTests.Capture(shell, "windows-overlaps-reopened.png");
            Click(Apply(editor));
            await WaitForOverlapStatus(editor, "Маршруты сохранены.");
            Check(Header(editor).Contains("Применено") && Header(editor, "fresh.exe").Contains("Заблокирован до назначения сервера") &&
                !model.HasAppliedLag && model.PlanAppliedRoutes()!.Conflicts.Single(row => row.Area == area).Selected == SecondId,
                "the acknowledged retry did not update the open editor or clear the applied lag");
            UnifiedServersTests.Capture(shell, "windows-overlaps-confirmed.png");
            Console.WriteLine("MIGA-53 Windows confirmed routing modes, save-only and retry passed");
        }
        finally { shell.Close(); }

        static IEnumerable<DependencyObject> OverlapElements(RoutingEditor editor) =>
            Program.VisualDescendants((Panel)editor.FindName("OverlapView"));
        static ComboBox Picker(RoutingEditor editor) => OverlapElements(editor).OfType<ComboBox>().Single(box =>
            System.Windows.Automation.AutomationProperties.GetName(box) == "Сервер для shared.exe");
        static string Header(RoutingEditor editor, string area = "shared.exe") => OverlapElements(editor).OfType<Expander>()
            .Select(row => row.Header is TextBlock text ? text.Text : (string)row.Header)
            .Single(header => header.StartsWith(area + " ·", StringComparison.Ordinal));
        static Button Apply(RoutingEditor editor) => OverlapElements(editor).OfType<Button>().Single(button => Equals(button.Content, "Применить (1)"));
        static void Back(RoutingEditor editor) => Click(OverlapElements(editor).OfType<Button>().Single(button =>
            System.Windows.Automation.AutomationProperties.GetName(button) == "Назад к правилам"));
    }

    private static async Task CheckFirstDeferredRoutingChangeAsync(string directory)
    {
        string thirdId = new('c', 32);
        string mirrorId = new('d', 32);
        const string app = "bound.exe";
        const string newAddress = "replacement.example.com";
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        ((Dialogs)(object)dialogs).CloseDecision = UnsavedChangesDecision.Save;

        var (model, runtime, store, saved) = await OpenWithoutReceiptAsync("full-profile", full: true);
        Check(await model.ChooseHomeProfileAsync(model.Servers.Single(server => server.ProfileId == SecondId)),
            "could not select full routing profile B");
        await CheckRefusedAsync(model, runtime, store, saved, "full profile switch");
        Check((await store.LoadAsync()).FullRoutingProfileId == FirstId && model.HomePrimary?.ProfileId == SecondId,
            "refusing the first deferred full profile switch must leave A on disk and B in the draft");

        Check(await model.ChooseHomeProfileAsync(model.Servers.Single(server => server.ProfileId == thirdId)),
            "could not select full routing profile C after the refused save");
        runtime.FailNext = true;
        Check(!await model.SaveAndApplyConfigurationAsync() && runtime.ReloadRequests == 2 &&
            runtime.Applied.Single().FullRoutingProfileId == FirstId && (await store.ReadSnapshotAsync()).Revision == saved.Revision &&
            model.HomePrimary?.ProfileId == thirdId && model.HasUnsavedNetworkDraft,
            "a failed Apply of C must restore A and keep C in the draft");

        (model, runtime, store, saved) = await OpenWithoutReceiptAsync("mode");
        Check(await model.SetHomeSplitAsync(false) && model.IsFullRouting, "could not stage the routing mode switch");
        await CheckRefusedAsync(model, runtime, store, saved, "routing mode switch with empty split rules");

        (model, runtime, store, saved) = await OpenWithoutReceiptAsync("split-primary");
        Check(await model.ChooseHomeProfileAsync(model.Servers.Single(server => server.ProfileId == SecondId)),
            "could not replace the split fallback profile");
        await CheckRefusedAsync(model, runtime, store, saved, "split fallback switch");

        (model, runtime, store, saved) = await OpenWithoutReceiptAsync("rule-target", withRule: true);
        var target = model.Servers.Single(server => server.ProfileId == SecondId);
        target.ServerIp = newAddress;
        Check(target.RedirectProcesses.Select(item => item.Value).SequenceEqual([app]), "the rule target fixture changed the rules");
        await CheckRefusedAsync(model, runtime, store, saved, "new target with the same compiled rules");

        (model, runtime, store, saved) = await OpenWithoutReceiptAsync("full-mirror", full: true);
        var fullTarget = model.Servers.Single(server => server.ProfileId == FirstId);
        fullTarget.MirrorProfileId = mirrorId;
        await CheckRefusedAsync(model, runtime, store, saved, "VPN mirror addition");
        Check(fullTarget.MirrorProfileId == mirrorId && (await store.LoadAsync()).Servers
            .Single(server => server.ProfileId == FirstId).MirrorProfileId == null,
            "refusing the VPN mirror change must leave the direct target on disk and the mirror in the draft");

        Check(await model.ChooseHomeProfileAsync(model.Servers.Single(server => server.ProfileId == thirdId)),
            "could not select full routing profile C after the refused mirror save");
        runtime.FailNext = true;
        Check(!await model.SaveAndApplyConfigurationAsync() && runtime.ReloadRequests == 2 &&
            runtime.Applied.Single().Servers.Single(server => server.ProfileId == FirstId).MirrorProfileId == null &&
            (await store.ReadSnapshotAsync()).Revision == saved.Revision && fullTarget.MirrorProfileId == mirrorId &&
            model.HomePrimary?.ProfileId == thirdId && model.HasUnsavedNetworkDraft,
            "a failed Apply of C must restore the direct target A and keep the mirror edit in the draft");

        foreach (string version in new[] { "3.0", "2.1", "2.0" })
        {
            (model, runtime, store, saved) = await OpenWithoutReceiptAsync($"full-protocol-{version}", full: true);
            model.MaxProtocolVersion = version;
            await CheckRefusedAsync(model, runtime, store, saved, $"protocol mode {version}");
            Check(model.MaxProtocolVersion == version && (await store.LoadAsync()).MaxProtocolVersion == "auto",
                "refusing a forced protocol mode must leave auto on disk and the forced mode in the draft");
        }

        (string Name, Action<ServerTabViewModel> Edit)[] transportEdits =
        [
            ("profile-protocol", tab => tab.ObserveNegotiatedProtocol(ServerProtocol.V20)),
            ("control-ports", tab => tab.ControlPortsStart++),
            ("pinned-port", tab => tab.PinnedPort = 12345)
        ];
        foreach (var (name, edit) in transportEdits)
        {
            (model, runtime, store, saved) = await OpenWithoutReceiptAsync(name, withRule: true);
            edit(model.Servers.Single(server => server.ProfileId == SecondId));
            await CheckRefusedAsync(model, runtime, store, saved, name);
        }

        (string Name, Action<ServerTabViewModel> Edit)[] mirrorEdits =
        [
            ("mirror-address", tab => tab.ServerIp = newAddress),
            ("mirror-credential", tab => tab.CredentialId = new string('e', 32))
        ];
        foreach (var (name, edit) in mirrorEdits)
        {
            (model, runtime, store, saved) = await OpenWithoutReceiptAsync(name, full: true, withMirror: true);
            edit(model.Servers.Single(server => server.ProfileId == mirrorId));
            await CheckRefusedAsync(model, runtime, store, saved, name);
        }

        (model, runtime, store, saved) = await OpenWithoutReceiptAsync("unused-profile-metadata");
        var spare = model.Servers.Single(server => server.ProfileId == thirdId);
        spare.HiddenFromRoutes = false;
        spare.Enabled = true;
        Check(model.HasUnsavedNetworkDraft && await model.ConfirmClosingAsync() && runtime.ReloadRequests == 0 &&
            runtime.StopRequests == 0 && runtime.StartedConfig == null &&
            !(await store.LoadAsync()).Servers.Single(server => server.ProfileId == thirdId).HiddenFromRoutes,
            "save-only must still persist ruleless profile visibility changes without restarting the tunnel");
        Console.WriteLine("MIGA-53 Windows first deferred routing plan and VPN transport protection passed");

        async Task<(MainViewModel, Runtime, ClientConfigService, ClientConfigSnapshot)> OpenWithoutReceiptAsync(
            string name, bool full = false, bool withRule = false, bool withMirror = false)
        {
            var settings = new ClientConfigService(Path.Combine(directory, $"first-deferred-{name}.json"));
            await settings.SaveAsync(new ClientConfig
            {
                RoutingMode = full ? "full" : "split",
                FullRoutingProfileId = full ? FirstId : "",
                PrimaryProfileId = FirstId,
                Servers =
                [
                    new() { ProfileId = FirstId, ServerIp = "192.0.2.18", MirrorProfileId = withMirror ? mirrorId : null },
                    new() { ProfileId = SecondId, ServerIp = "192.0.2.41", RedirectProcesses = withRule ? [app] : [] },
                    new() { ProfileId = thirdId, ServerIp = "192.0.2.62", Enabled = full, HiddenFromRoutes = !full },
                    new() { ProfileId = mirrorId, ServerIp = "192.0.2.85", Enabled = false }
                ]
            });
            var initial = await settings.ReadSnapshotAsync();
            var service = new Runtime(ServiceControllerStatus.Running, settings) { ReceiptUnavailable = true };
            return (await OpenAsync(service, settings, dialogs), service, settings, initial);
        }

        static async Task CheckRefusedAsync(MainViewModel model, Runtime service, ClientConfigService settings,
            ClientConfigSnapshot initial, string scenario)
        {
            Check(initial.Config.Choices == null && model.HasUnsavedNetworkDraft &&
                !await model.ConfirmClosingAsync() && model.HasUnsavedNetworkDraft &&
                model.ApplyPreparedError.Contains("Не удалось сохранить сведения о действующих маршрутах") &&
                (await settings.ReadSnapshotAsync()).Revision == initial.Revision && service.ReloadRequests == 0 &&
                service.StopRequests == 0 && service.StartedConfig == null &&
                !File.Exists(NetworkAppliedState.PathFor(settings.ConfigFilePath)),
                $"the first deferred {scenario} must keep the active configuration on disk and preserve the draft");
        }
    }

    private static async Task CheckDeferredOverlapBaselineAsync(string directory)
    {
        const string app = "shared.exe";
        const string domain = "blocked.example.com";
        string thirdId = new('c', 32);
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        ((Dialogs)(object)dialogs).CloseDecision = UnsavedChangesDecision.Save;
        var config = new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            [
                new() { ProfileId = FirstId, ConnectionName = "Хельсинки", ServerIp = "192.0.2.18", RedirectProcesses = [app], RedirectDomains = [domain] },
                new() { ProfileId = SecondId, ConnectionName = "Берлин", ServerIp = "192.0.2.41", RedirectProcesses = [app], RedirectDomains = [domain] },
                new() { ProfileId = thirdId, ServerIp = "192.0.2.62", RedirectProcesses = [app] }
            ]
        };
        var conflicts = RulePlan.Create(config).Conflicts;
        var appConflict = conflicts.Single(row => row.Area == app);
        var domainConflict = conflicts.Single(row => row.Area == domain);
        config.Choices = new(1, [appConflict.Choose(FirstId)], RetainWorkingRoutes: true);
        var deferred = new RoutingChoices(1, [appConflict.Choose(SecondId), domainConflict.Choose(SecondId)], true);
        var replacement = new RoutingChoices(1, [appConflict.Choose(thirdId), domainConflict.Choose(SecondId)], true);

        var (model, service, settings) = await DeferAsync("retain");
        var forecast = model.OverlapFallbackSnapshot();
        forecast.Choices = new(1, [], RetainWorkingRoutes: true);
        var projected = RulePlan.DescribeOverlapFallbacks(forecast, model.PlanAppliedRoutes());
        Check(projected[appConflict.Key].Single().Server == 0 &&
            projected[domainConflict.Key].Single().AlreadyBlocked,
            "the reopened overlap preview lost the confirmed route or domain block");
        Check(await model.ApplyRoutingChoicesAsync(new(1, [], RetainWorkingRoutes: true)),
            "removing the saved choices should apply with confirmed fallbacks");
        AssertRetained(await settings.LoadAsync());
        AssertRetained(service.Applied.Single());

        (model, service, settings) = await DeferAsync("receipt-changed");
        var shell = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            shell.Show();
            await Layout(shell);
            Click((RadioButton)shell.FindName("NavRoutes"));
            await Layout(shell);
            var editor = (RoutingEditor)shell.FindName("RoutesPanel");
            Click((Button)editor.FindName("ManualAllOverlaps"));
            await Layout(shell);
            var overlaps = (Panel)editor.FindName("OverlapView");
            IEnumerable<DependencyObject> Elements() => Program.VisualDescendants(overlaps);
            ComboBox Picker() => Elements().OfType<ComboBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == $"Сервер для {app}");
            Button Apply() => Elements().OfType<Button>().Single(button => Equals(button.Content, "Применить (2)") ||
                Equals(button.Content, "Применить (1)"));
            string Forecast() => Elements().OfType<Expander>().Select(row => ((TextBlock)row.Header).Text)
                .Single(header => header.StartsWith(app + " ·", StringComparison.Ordinal));

            var externallyApplied = await settings.ReadSnapshotAsync();
            await service.ReloadAndWaitForAppliedConfigurationAsync(settings.ConfigFilePath, externallyApplied.Revision!, default);
            int reloads = service.ReloadRequests;
            service.Applied.Clear();
            Picker().SelectedIndex = 0;
            await Layout(shell);
            Check(Forecast().Contains("Сохранится прежний маршрут · Хельсинки"),
                "reset fixture did not show the cached destination A");
            Click(Apply());
            await WaitForOverlapStatus(overlaps, "Прогноз маршрутов изменился.");
            await Layout(shell);
            Check(Forecast().Contains("Сохранится прежний маршрут · Берлин") && Picker().SelectedIndex == 0 && Apply().IsEnabled &&
                (await settings.ReadSnapshotAsync()).Revision == externallyApplied.Revision && service.ReloadRequests == reloads &&
                service.Applied.Count == 0,
                "first Apply must update the forecast, keep the reset selected and leave B on disk and in the tunnel");
            Click(Apply());
            await WaitForOverlapStatus(overlaps, "Маршруты сохранены.");
            Check(service.Applied.Single().WorkingRoutes!.Single(route => route.Apps.Contains(app)).Target == RulePlan.Target(config.Servers[1]),
                "reset used the cached destination A after the service confirmed B");
        }
        finally { shell.Close(); }

        foreach (bool reopen in new[] { false, true })
        foreach (bool restart in new[] { false, true })
        {
            (model, service, settings) = await DeferAsync($"receipt-unavailable-{reopen}-{restart}", reopen: false);
            var saved = await settings.ReadSnapshotAsync();
            var activeRevision = await service.ReadAppliedConfigurationRevisionAsync(settings.ConfigFilePath);
            Check(activeRevision != null && activeRevision != saved.Revision,
                "the missing receipt fixture did not leave A active and B saved");
            service.ReceiptUnavailable = true;
            if (reopen)
            {
                string appliedPath = NetworkAppliedState.PathFor(settings.ConfigFilePath);
                File.Delete(appliedPath);
                File.Delete(appliedPath + ".recovery");
                model = await OpenAsync(service, settings, dialogs);
            }
            else
            {
                File.Delete(Path.Combine(UserStateDirectory.ForConfig(settings.ConfigFilePath), "deferred-routing-baseline.json"));
            }
            if (restart)
                Check(await model.SetHomeSplitAsync(false) && model.ReconnectRequired,
                    "the missing receipt fixture did not stage a restart");
            int reloads = service.ReloadRequests;
            service.FailNext = true;
            service.LoadBeforeFailedReload = true;
            service.KeepReceiptOnFailedReload = true;

            Check(!await model.ApplyRoutingChoicesAsync(replacement) && model.HasUnsavedNetworkDraft &&
                model.StagedRoutingChoices!.Items.Any(choice => choice.Area == app && choice.Profile == thirdId) &&
                (await settings.ReadSnapshotAsync()).Revision == saved.Revision &&
                service.Applied.Count == 0 && service.StartedConfig == null && service.StopRequests == 0 &&
                service.ReloadRequests == reloads && service.GetStatus() == ServiceControllerStatus.Running,
                $"missing receipt did not preserve A live, B on disk and C in the draft (reopen={reopen}, restart={restart})");

            service.ReceiptUnavailable = false;
            Check(await service.ReadAppliedConfigurationRevisionAsync(settings.ConfigFilePath) == activeRevision,
                "A was not confirmed after the receipt became available again");
            service.FailNext = false;
            Check(await model.ApplyRoutingChoicesAsync(model.StagedRoutingChoices!) && !model.HasUnsavedNetworkDraft,
                $"retry after the receipt returned failed (reopen={reopen}, restart={restart})");
            var persisted = await settings.ReadSnapshotAsync();
            var activated = restart ? service.StartedConfig : service.Applied.Single();
            Check(persisted.Config.Choices?.Items.Single(choice => choice.Area == app).Profile == thirdId &&
                activated?.Choices?.Items.Single(choice => choice.Area == app).Profile == thirdId &&
                await service.ReadAppliedConfigurationRevisionAsync(settings.ConfigFilePath) == persisted.Revision,
                "retry did not save and activate C");
        }

        settings = new ClientConfigService(Path.Combine(directory, "overlap-legacy-no-receipt.json"));
        await settings.SaveAsync(config);
        var legacyCurrent = await settings.ReadSnapshotAsync();
        service = new Runtime(ServiceControllerStatus.Running, settings) { ReceiptUnavailable = true, FailNext = true };
        model = await OpenAsync(service, settings, dialogs);
        Check(!await model.ApplyRoutingChoicesAsync(replacement) && service.ReloadRequests == 2 &&
            service.Applied.Single().Choices?.Items.Single().Profile == FirstId &&
            (await settings.ReadSnapshotAsync()).Revision == legacyCurrent.Revision,
            "a service without receipts and no deferred configuration must still reload A after failed Apply");

        foreach (string scenario in new[] { "reload", "reload-unconfirmed", "stale-receipt", "recovery-failed", "restart",
            "concurrent-write", "concurrent-stale-receipt", "concurrent-stale-baseline", "concurrent-confirmed", "untrusted" })
        {
            (model, service, settings) = await DeferAsync(scenario);
            var saved = await settings.ReadSnapshotAsync();
            bool restart = scenario is "restart" or "untrusted";
            if (restart)
                Check(await model.SetHomeSplitAsync(false) && model.ReconnectRequired,
                    "the rollback fixture did not enter the restart branch");
            if (scenario == "untrusted")
            {
                string path = Path.Combine(UserStateDirectory.ForConfig(settings.ConfigFilePath), "deferred-routing-baseline.json");
                await File.WriteAllBytesAsync(path, saved.OriginalBytes!);
                model = await OpenAsync(service, settings, dialogs);
                Check(await model.SetHomeSplitAsync(false), "the rejected baseline fixture did not stage a restart");
            }
            bool concurrentWrite = scenario.StartsWith("concurrent-", StringComparison.Ordinal);
            service.FailNext = true;
            service.LoadBeforeFailedReload = concurrentWrite || scenario is "reload-unconfirmed" or "stale-receipt" or "recovery-failed";
            service.KeepReceiptOnFailedReload = scenario is "stale-receipt" or "recovery-failed" or
                "concurrent-stale-receipt" or "concurrent-stale-baseline";
            if (scenario == "recovery-failed")
                service.OnFailedReload = () =>
                {
                    service.FailRecovery = true;
                    return Task.CompletedTask;
                };
            ClientConfigSnapshot? concurrent = null;
            if (concurrentWrite)
                service.OnFailedReload = async () =>
                {
                    var current = await settings.ReadSnapshotAsync();
                    if (scenario == "concurrent-stale-baseline")
                    {
                        string path = Path.Combine(UserStateDirectory.ForConfig(settings.ConfigFilePath), "deferred-routing-baseline.json");
                        var baseline = await ClientConfigService.ReadSnapshotAsync(path);
                        Check(await settings.TryRestoreAsync(baseline, current) == baseline.Revision,
                            "the concurrent writer could not restore A's bytes while its stale receipt was visible");
                    }
                    else
                    {
                        var other = scenario == "concurrent-confirmed" ? current.Config : saved.Config;
                        if (scenario == "concurrent-confirmed")
                            other.Choices = new(1, [appConflict.Choose(thirdId), domainConflict.Choose(FirstId)], true);
                        other.LogLevel = "debug";
                        await settings.SaveAsync(other);
                    }
                    concurrent = await settings.ReadSnapshotAsync();
                    if (scenario == "concurrent-confirmed")
                        await service.ReloadAndWaitForAppliedConfigurationAsync(settings.ConfigFilePath, concurrent.Revision!, default);
                };

            int reloads = service.ReloadRequests;
            Check(!await model.ApplyRoutingChoicesAsync(replacement) && model.HasUnsavedNetworkDraft &&
                model.StagedRoutingChoices!.Items.Any(choice => choice.Area == app && choice.Profile == thirdId),
                "a failed replacement should keep C in the draft");
            Check((await settings.ReadSnapshotAsync()).Revision == (concurrent ?? saved).Revision,
                "rollback failed to preserve B or overwrote a concurrent write");
            Check(model.PlanAppliedRoutes()!.Conflicts.Single(row => row.Area == app).Selected ==
                (scenario == "concurrent-confirmed" ? thirdId : FirstId),
                "the confirmed route changed to the saved-but-deferred choice");
            Check(!service.Applied.Any(config => config.Choices?.Items.Any(choice =>
                choice.Area == app && choice.Profile == SecondId) == true), "rollback activated deferred B");
            if (scenario == "restart")
                AssertRetained(service.StartedConfig!);
            else if (scenario is "reload" or "reload-unconfirmed" or "stale-receipt")
                AssertRetained(service.Applied.Last());
            else if (scenario == "recovery-failed")
                Check(service.GetStatus() == ServiceControllerStatus.Stopped && service.StartedConfig == null &&
                    model.ApplyPreparedError.Contains("не подтвердила восстановление"),
                    "unconfirmed rollback kept a new live route or reported a successful recovery");
            else if (scenario == "concurrent-confirmed")
                Check(service.ReloadRequests == reloads + 2 && service.StopRequests == 0 && service.StartedConfig == null &&
                    await service.ReadAppliedConfigurationRevisionAsync(settings.ConfigFilePath) == concurrent!.Revision &&
                    service.Applied[0].Choices?.Items.Single(choice => choice.Area == domain).Profile == SecondId &&
                    service.Applied[1].Choices?.Items.Single(choice => choice.Area == domain).Profile == FirstId,
                    "rollback interfered with the concurrently acknowledged D after loading C");
            else if (concurrentWrite)
                Check(service.ReloadRequests == reloads + 1 && service.StopRequests == 1 && service.StartedConfig == null &&
                    service.GetStatus() == ServiceControllerStatus.Stopped && model.ApplyPreparedError.Contains("Туннель остановлен") &&
                    service.Applied.Single().Choices?.Items.Single(choice => choice.Area == app).Profile == thirdId,
                    $"{scenario} left the unacknowledged C running or tried to replace D");
            else
                Check(service.Applied.Count == 0 && service.StartedConfig == null &&
                    service.GetStatus() == ServiceControllerStatus.Running,
                    "rollback loaded a configuration without an authenticated baseline");
            if (scenario is "concurrent-write" or "concurrent-stale-receipt")
            {
                var reopenedDraft = await OpenAsync(service, settings, dialogs);
                Check(reopenedDraft.HasUnsavedNetworkDraft && reopenedDraft.StagedRoutingChoices!.Items.Any(choice =>
                    choice.Area == app && choice.Profile == thirdId), "the concurrent metadata write hid draft C after reopening");
            }
        }

        settings = new ClientConfigService(Path.Combine(directory, "overlap-deferred-first.json"));
        await settings.SaveAsync(new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            [
                new() { ProfileId = FirstId, ServerIp = "192.0.2.18", RedirectProcesses = [app] },
                new() { ProfileId = SecondId, ServerIp = "192.0.2.41" }
            ]
        });
        service = new Runtime(ServiceControllerStatus.Running, settings) { ReceiptUnavailable = true };
        model = await OpenAsync(service, settings, dialogs);
        var first = model.RouteClientProfiles.Single(server => server.ProfileId == FirstId);
        var second = model.RouteClientProfiles.Single(server => server.ProfileId == SecondId);
        AddRule(model, second);
        Check(model.DeleteServerRoutingRules(RedirectKind.Process, first,
            model.GetServerRoutingRules(RedirectKind.Process, first), _ => true) == 1,
            "could not remove the first profile's rule");
        var firstSaved = await settings.ReadSnapshotAsync();
        Check(!await model.ConfirmClosingAsync() && model.HasUnsavedNetworkDraft &&
            model.ApplyPreparedError.Contains("Не удалось сохранить сведения о действующих маршрутах") &&
            (await settings.ReadSnapshotAsync()).Revision == firstSaved.Revision && service.ReloadRequests == 0 &&
            service.StopRequests == 0 && service.StartedConfig == null &&
            !File.Exists(NetworkAppliedState.PathFor(settings.ConfigFilePath)),
            "without an applied receipt the first save-only change replaced the active routes or lost the draft");
        var firstReopened = await OpenAsync(service, settings, dialogs);
        Check(!firstReopened.HasAppliedLag && !firstReopened.HasUnsavedNetworkDraft &&
            (await settings.LoadAsync()).Servers[0].RedirectProcesses.Contains(app),
            "reopening without an applied receipt loaded an untracked deferred route");
        service.ReceiptUnavailable = false;
        string firstBaselinePath = Path.Combine(UserStateDirectory.ForConfig(settings.ConfigFilePath), "deferred-routing-baseline.json");
        Directory.CreateDirectory(firstBaselinePath);
        Check(!await model.ConfirmClosingAsync() && model.HasUnsavedNetworkDraft && service.Applied.Count == 0 &&
            (await settings.LoadAsync()).Servers[0].RedirectProcesses.Contains(app),
            "failed baseline storage still deferred the first route or lost the draft");
        Directory.Delete(firstBaselinePath);
        Check(await model.ConfirmClosingAsync() && service.Applied.Count == 0 &&
            (await settings.LoadAsync()).Servers[1].RedirectProcesses.Contains(app) &&
            NetworkAppliedState.Load(settings.ConfigFilePath) == null,
            "saving the first deferred rule applied it or changed the pending-edits cache");
        model = await OpenAsync(service, settings, dialogs);
        first = model.RouteClientProfiles.Single(server => server.ProfileId == FirstId);
        AddRule(model, first);
        var firstOverlap = RulePlan.DescribeOverlapFallbacks(model.OverlapFallbackSnapshot(), model.PlanAppliedRoutes());
        Check(firstOverlap[appConflict.Key].Single().Server == 0 &&
            await model.ApplyRoutingChoicesAsync(new(1, [], RetainWorkingRoutes: true)) &&
            service.Applied.Single().WorkingRoutes!.Single(route => route.Apps.Contains(app)).Target ==
                RulePlan.Target(config.Servers[0]),
            "the first overlap after reopening did not keep the running destination");

        settings = new ClientConfigService(Path.Combine(directory, "overlap-deferred-before-upgrade.json"));
        var legacy = new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            [
                new() { ProfileId = FirstId, ServerIp = "192.0.2.18", RedirectProcesses = [app] },
                new() { ProfileId = SecondId, ServerIp = "192.0.2.41" }
            ]
        };
        await settings.SaveAsync(legacy);
        service = new Runtime(ServiceControllerStatus.Running, settings);
        legacy.Servers[0].RedirectProcesses.Clear();
        legacy.Servers[1].RedirectProcesses.Add(app);
        await settings.SaveAsync(legacy);
        var legacySaved = await settings.ReadSnapshotAsync();
        model = await OpenAsync(service, settings, dialogs);
        AddRule(model, model.RouteClientProfiles.Single(server => server.ProfileId == FirstId));
        var legacyConflict = RulePlan.Create(model.OverlapFallbackSnapshot()).Conflicts.Single();
        service.FailNext = true;
        Check(!await model.ApplyRoutingChoicesAsync(new(1, [legacyConflict.Choose(FirstId)], true)) &&
            (await settings.ReadSnapshotAsync()).Revision == legacySaved.Revision && service.Applied.Count == 0 &&
            service.GetStatus() == ServiceControllerStatus.Running && model.HasUnsavedNetworkDraft,
            "rollback loaded a route deferred before upgrade without a confirmed baseline");
        Console.WriteLine("MIGA-53 Windows deferred overlap fallback, rollback and first-overlap baseline passed");

        async Task<(MainViewModel, Runtime, ClientConfigService)> DeferAsync(string scenario, bool reopen = true)
        {
            var store = new ClientConfigService(Path.Combine(directory, $"overlap-deferred-{scenario}.json"));
            await store.SaveAsync(config);
            var runtime = new Runtime(ServiceControllerStatus.Running, store);
            var opened = await OpenAsync(runtime, store, dialogs);
            runtime.FailNext = true;
            Check(!await opened.ApplyRoutingChoicesAsync(deferred), "the save-only fixture applied B before closing");
            Check(await opened.ConfirmClosingAsync() && (await store.LoadAsync()).Choices?.Items.Any(choice =>
                choice.Area == app && choice.Profile == SecondId) == true, "the save-only fixture did not persist B");
            runtime.Applied.Clear();
            return (reopen ? await OpenAsync(runtime, store, dialogs) : opened, runtime, store);
        }

        void AssertRetained(ClientConfig current)
        {
            Check(current.WorkingRoutes!.Single(route => route.Apps.Contains(app)).Target ==
                RulePlan.Target(config.Servers[0]) && current.WorkingDomainBlocks!.Contains(domain),
                "the encoded plan did not retain A and the confirmed domain block");
        }

        void AddRule(MainViewModel opened, ServerTabViewModel server) =>
            Check(opened.AssignRoutingRules(RedirectKind.Process, server, [], app, (_, _) => false, out _, allowOverlaps: true),
                "could not stage the process rule");
    }

    internal static async Task CheckDisjointOverlapSelectionAsync(string directory)
    {
        string thirdId = new('c', 32);
        string fourthId = new('d', 32);
        var settings = new ClientConfigService(Path.Combine(directory, "overlap-disjoint-ui.json"));
        await settings.SaveAsync(new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            [
                new() { ProfileId = FirstId, ConnectionName = "Хельсинки", ServerIp = "192.0.2.18", RedirectProcesses = ["browser.exe"] },
                new() { ProfileId = SecondId, ConnectionName = "Берлин", ServerIp = "192.0.2.41" },
                new() { ProfileId = thirdId, ConnectionName = "Прага", ServerIp = "192.0.2.62", RedirectProcesses = ["editor.exe"] },
                new() { ProfileId = fourthId, ConnectionName = "Варшава", ServerIp = "192.0.2.83" }
            ]
        });
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        var model = await OpenAsync(new Runtime(ServiceControllerStatus.Stopped, settings), settings, dialogs);
        Stage(SecondId, "browser.exe");
        Stage(fourthId, "editor.exe");

        var shell = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            shell.Show();
            await Layout(shell);
            Click((RadioButton)shell.FindName("NavRoutes"));
            var editor = (RoutingEditor)shell.FindName("RoutesPanel");
            Click((Button)editor.FindName("ManualNewOverlaps"));
            await Layout(shell);
            var overlaps = (Panel)editor.FindName("OverlapView");
            var destinations = Program.VisualDescendants(overlaps).OfType<ComboBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "Сервер для отмеченных участков");
            var fill = Program.VisualDescendants(overlaps).OfType<Button>().Single(button => Equals(button.Content, "Заполнить"));
            var first = Marker("browser.exe");
            var second = Marker("editor.exe");
            Check(!ShowHelp(), "empty selection must not show the disjoint warning");
            first.IsChecked = true;
            Check(destinations.IsEnabled && destinations.Items.Count == 3, "first row should offer its two servers");
            destinations.SelectedIndex = 1;
            Check(fill.IsEnabled, "selected server should enable mass assignment");
            second.IsChecked = true;
            await Layout(shell);
            Check(ShowHelp() && !destinations.IsEnabled && destinations.Items.Count == 1 && !fill.IsEnabled &&
                first.IsChecked == true && second.IsChecked == true,
                "disjoint selection should explain why mass assignment is unavailable and preserve the marked rows");
            await InBothThemesAsync(shell, theme =>
            {
                UnifiedServersTests.Capture(shell, $"windows-overlaps-no-common-server-{theme}.png");
                return Task.CompletedTask;
            });

            first.IsChecked = false;
            Check(!ShowHelp() && destinations.IsEnabled && destinations.Items.Count == 3 && !fill.IsEnabled,
                "narrowing the selection should restore the available servers without choosing one");
            destinations.SelectedIndex = 1;
            Click(fill);
            await Layout(shell);
            var filter = Program.VisualDescendants(overlaps).OfType<ComboBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "Статус");
            filter.SelectedIndex = 0;
            var editorPicker = Program.VisualDescendants(overlaps).OfType<ComboBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "Сервер для editor.exe");
            var browserPicker = Program.VisualDescendants(overlaps).OfType<ComboBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "Сервер для browser.exe");
            Check(editorPicker.SelectedIndex > 0 && browserPicker.SelectedIndex == 0,
                "filling the narrowed selection must change only its marked area");

            CheckBox Marker(string area) => Program.VisualDescendants(overlaps).OfType<CheckBox>().Single(box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == $"Отметить {area}");
            bool ShowHelp() => Program.VisualDescendants(overlaps).OfType<TextBlock>().Any(text => text.IsVisible &&
                text.Text.StartsWith("Нет общего сервера для выбранных участков", StringComparison.Ordinal));
        }
        finally { shell.Close(); }
        Console.WriteLine("MIGA-24 Windows disjoint bulk selection passed");

        void Stage(string profileId, string process)
        {
            var profile = model.RouteClientProfiles.Single(server => server.ProfileId == profileId);
            Check(model.AssignRoutingRules(RedirectKind.Process, profile, [], process,
                (_, _) => throw new InvalidOperationException("staging a conflict must not ask to transfer a rule"),
                out _, allowOverlaps: true), $"failed to stage {process}");
        }
    }

    internal static async Task CheckRoutingLibraryAsync(string directory)
    {
        var settings = new ClientConfigService(Path.Combine(directory, "routing-library.json"));
        await settings.SaveAsync(new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers = [new() { ProfileId = FirstId, ServerIp = "8.8.8.8", RedirectDomains = ["active.example"] }],
            RoutingLists = new()
            {
                Enabled = true, Seeded = true,
                Lists = [new() { Id = Guid.NewGuid().ToString("D"), Name = "Работа", Server = "vpn:" + FirstId,
                    Enabled = true, Domains = ["active.example"] }],
                Ordinary = [new() { Server = "vpn:" + FirstId, Domains = ["manual.example"] }]
            }
        });
        var model = await OpenAsync(new Runtime(ServiceControllerStatus.Stopped, settings), settings,
            DispatchProxy.Create<IDialogService, Dialogs>());
        Check(model.UsingRoutingLibrary && !model.CanEditOrdinaryRules, "legacy library was not loaded");
        var shell = new MainWindow(model, new NotificationCenter(), DispatchProxy.Create<IDialogService, Dialogs>());
        try
        {
            shell.Show();
            await Layout(shell);
            Click((RadioButton)shell.FindName("NavRoutes"));
            var editor = (RoutingEditor)shell.FindName("RoutesPanel");
            Click((RadioButton)editor.FindName("DomainTab"));
            await Layout(shell);
            var rules = (ListBox)editor.FindName("RuleList");
            var rows = (StackPanel)editor.FindName("ListRows");
            Check(Program.VisualDescendants(rows).OfType<TextBlock>().Any(text => text.Text == "Работа") &&
                model.PlanLists().Routes.Single().RedirectDomains.SequenceEqual(["active.example"]), "missing list origin");
            Capture(shell, "windows-routing-library.png");
            Check(shell.FindName("LibrarySwitch") is CheckBox, "settings switch missing");
            var input = (TextBox)editor.FindName("AddRuleBox");
            var add = (Button)editor.FindName("AddButton");
            model.SwitchRoutingLibrary(false);
            input.Text = "draft.example";
            await InBothThemesAsync(shell, async theme =>
            {
                Click((RadioButton)shell.FindName("NavServers"));
                await Layout(shell);
                var vpn = (Grid)shell.FindName("VpnServersPane");
                var profile = model.RouteClientProfiles.Single();
                Check(profile.AddressPrefix == "" && Program.VisualDescendants(vpn).OfType<CheckBox>().Single().IsVisible &&
                    Program.VisualDescendants(vpn).OfType<TextBlock>().Any(text => text.Text == profile.DisplayedConnectionStatus),
                    "VPN status missing or address duplicated");
                UnifiedServersTests.Capture(shell, $"windows-my-servers-{theme}.png");
                Click((RadioButton)shell.FindName("NavRoutes"));
                model.SwitchRoutingLibrary(true);
                await Layout(shell);
                Check(model.UsingRoutingLibrary && !input.IsVisible && rows.IsVisible, "library navigation lost");
                UnifiedServersTests.Capture(shell, $"windows-routing-library-{theme}.png");
                model.SwitchRoutingLibrary(false);
                await Layout(shell);
                Check(input.IsVisible && input.Text == "draft.example" &&
                    Program.VisualDescendants(rules).OfType<CheckBox>().Single().IsEnabled,
                    "ordinary draft or rule editing lost after library round trip");
                CheckPrimaryAction(add, add.Background);
                UnifiedServersTests.Capture(shell, $"windows-routing-restored-{theme}.png");
            });
            model.SwitchRoutingLibrary(true);
            Click((RadioButton)shell.FindName("NavShare"));
            var page = (ConfigurationExchangePage)shell.FindName("SharePanel");
            ((TabControl)page.FindName("ExchangeTabs")).SelectedIndex = 1;
            await page.RefreshAsync();
            await Layout(shell);
            var summary = (TextBlock)page.FindName("ExportSummary");
            Check(summary.IsVisible && summary.Text.StartsWith("miga-user v2") && summary.Text.Contains("Для v1") &&
                summary.Text.Contains("Библиотека списков и обычные правила"), "missing export compatibility warning");
            Capture(shell, "windows-export-library-v2.png");
            ((CheckBox)page.FindName("ExportSettings")).IsChecked = false;
            await Layout(shell);
            Check(summary.Text.StartsWith("miga-user v1"), "portable export did not switch to v1");
            Capture(shell, "windows-export-library-v1.png");
        }
        finally { shell.Close(); }
        model.SwitchRoutingLibrary(false);
        Check(model.HasUnsavedChanges && model.CanEditOrdinaryRules &&
            (await settings.ReadSnapshotAsync()).Config.RoutingState!.Enabled, "library draft leaked to disk");
        Check(await model.SaveAndApplyConfigurationAsync() &&
            (await settings.ReadSnapshotAsync()).Config.Servers.Single().RedirectDomains.SequenceEqual(["manual.example"]),
            "ordinary routes not restored");
        model.SwitchRoutingLibrary(true);
        Check(await model.SaveAndApplyConfigurationAsync() &&
            RulePlan.Create((await settings.ReadSnapshotAsync()).Config).Routes.Single().RedirectDomains.SequenceEqual(["active.example"]),
            "library routes not restored");
        foreach (int count in new[] { 0, 3, 16 })
            await CheckCompactListsAsync(directory, count);
    }

    private static async Task CheckCompactListsAsync(string directory, int count)
    {
        var settings = new ClientConfigService(Path.Combine(directory, $"compact-{count}.json"));
        var config = new ClientConfig { RoutingLists = new() { Enabled = true, Seeded = true } };
        string[] names = ["Север", "Восток", "192.0.2.18"];
        string[] lists = ["Telegram", "OpenAI", "GoogleAI", "Видеосвязь", "Музыка"];
        int[] sizes = [36, 12, 15, 6, 36];
        for (int i = 0; i < count; i++)
        {
            config.Servers.Add(new ServerEntry
            {
                ProfileId = Guid.NewGuid().ToString("N"), ServerIp = $"192.0.2.{i + 16}", Enabled = i % 3 != 2,
                ConnectionName = count == 3 ? names[i] : i == 0
                    ? "Рабочий сервер центрального офиса с длинным названием" : $"Сервер {i + 1}"
            });
        }
        for (int i = 0; i < (count == 3 ? lists.Length : count); i++)
        {
            var owner = count == 3 ? (i == 2 ? null : config.Servers[i % 2]) : config.Servers[i];
            var domains = Enumerable.Range(1, count == 3 ? sizes[i] : 1).Select(n => $"office{i}-{n}.example").ToList();
            bool active = i != 3;
            if (active) owner?.RedirectDomains.AddRange(domains);
            config.RoutingLists.Lists.Add(new RouteList
            {
                Id = Guid.NewGuid().ToString("D"), Server = owner == null ? null : "vpn:" + owner.ProfileId,
                Enabled = active, Domains = domains,
                Name = count == 3 ? lists[i] : i == 0
                    ? "Рабочие приложения и внутренние сервисы центрального офиса" : $"Список {i + 1}"
            });
        }
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        await settings.SaveAsync(config);
        var model = await OpenAsync(new Runtime(ServiceControllerStatus.Stopped, settings), settings, dialogs);
        var window = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            window.Width = count == 3 ? 1120 : window.MinWidth;
            if (count == 3)
            {
                window.Height = 706;
                model.Servers[0].ConnectionStatus = "Подключён";
                model.Servers[1].ConnectionStatus = "Подключение…";
            }
            window.Show();
            await InBothThemesAsync(window, async theme =>
            {
                Click((RadioButton)window.FindName("NavServers"));
                await Layout(window);
                var rows = (ItemsControl)window.FindName("VpnRows");
                Check(rows.Items.Count == count, "wrong VPN row count");
                Check(Program.VisualDescendants(rows).OfType<Button>().Count(b => Equals(b.Content, "⋯")) == count,
                    "VPN actions missing");
                UnifiedServersTests.Capture(window, $"windows-my-servers-{count}-{theme}.png");
                Click((RadioButton)window.FindName("NavRoutes"));
                await Layout(window);
                var editor = (RoutingEditor)window.FindName("RoutesPanel");
                var lists = (StackPanel)editor.FindName("ListRows");
                Check(lists.IsVisible && lists.Children.OfType<Grid>().Any() == (count > 0), "wrong routing list state");
                UnifiedServersTests.Capture(window, $"windows-routing-{count}-{theme}.png");
                if (count == 3)
                {
                    var hide = (CheckBox)editor.FindName("HideDisabled");
                    hide.IsChecked = true;
                    Click(hide);
                    await Layout(window);
                    Check(lists.Children.OfType<Grid>().Count() == 4, "disabled route filtering changed");
                    UnifiedServersTests.Capture(window, $"windows-routing-active-{theme}.png");
                    hide.IsChecked = false;
                    Click(hide);
                }
            });
        }
        finally { window.Close(); }
    }

    private static async Task CheckCommonServerAsync(Window window, RoutingEditor editor, MainViewModel model)
    {
        ServerTabViewModel AddProfile(string name)
        {
            model.AddServerCommand.Execute(null);
            var server = model.SelectedServer!;
            server.ProfileId = Guid.NewGuid().ToString("N");
            server.ServerIp = name + ".example.net";
            server.ConnectionName = name;
            return server;
        }
        var first = model.Servers[0];
        var second = model.Servers[1];
        var third = AddProfile("Third");
        var fourth = AddProfile("Fourth");
        RuleList Make(ServerTabViewModel server, string name)
        {
            var list = new RuleList(Guid.NewGuid().ToString(), name, [name + ".exe"], [], []);
            model.RuleLists.Add(list);
            server.RuleBinding.Lists[list.Id] = true;
            return list;
        }
        var current = Make(first, "edited");
        var left = Make(second, "left");
        var right = Make(third, "right");
        var unrelated = Make(second, "untouched");
        var filter = (TextBox)editor.FindName("ListFilter");
        filter.Text = current.Name;
        const string draft = "edited.exe\r\nleft.exe\r\nright.exe";
        var edit = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = window.OwnedWindows.OfType<Window>().Single(w => w.Title == "Изменить список");
            try
            {
                var composition = (RuleCompositionWindow)dialog;
                Click(composition.Input);
                composition.Raw.Text = draft;
                Click(composition.Apply);
                var save = composition.Save;
                foreach (bool apply in new[] { false, true })
                {
                    var response = dialog.Dispatcher.InvokeAsync(() =>
                    {
                        var prompt = dialog.OwnedWindows.OfType<Window>().Single(w => w.Title == "Конфликт маршрутов");
                        try
                        {
                            var move = Program.VisualDescendants(prompt).OfType<Button>().Single(b => Equals(b.Content, "На один сервер…"));
                            var picker = Program.VisualDescendants(prompt).OfType<ComboBox>().Single();
                            Check(!move.IsEnabled && picker.Items.Count == 5, "Must explicitly choose any of four servers");
                            if (!apply) return;
                            picker.IsDropDownOpen = true;
                            picker.SelectedIndex = 4;
                            picker.IsDropDownOpen = false;
                            var preview = Program.VisualDescendants(prompt).OfType<TextBox>().Single(t => t.IsReadOnly).Text;
                            Check(move.IsEnabled && preview.Contains("left") && preview.Contains("right") &&
                                preview.Contains("Fourth") && !preview.Contains("untouched"), "Incomplete common-server preview");
                            _ = prompt.Dispatcher.InvokeAsync(() => prompt.OwnedWindows.OfType<MessageDialog>().Single().DialogResult = true,
                                DispatcherPriority.ApplicationIdle);
                            Click(move);
                        }
                        finally { if (prompt.IsVisible) prompt.Close(); }
                    }, DispatcherPriority.ApplicationIdle);
                    Click(save);
                    Check(response.Task.IsCompleted, "Missing preflight dialog");
                    response.Task.GetAwaiter().GetResult();
                    if (!apply) Check(dialog.IsVisible && composition.Rows.Items.Count == 3 && model.RuleLists.Contains(current) &&
                        first.RuleBinding.Lists[current.Id] && second.RuleBinding.Lists[left.Id] && third.RuleBinding.Lists[right.Id],
                        "Cancel lost the draft or changed assignments");
                }
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        Click(Program.VisualDescendants((StackPanel)editor.FindName("ListRows")).OfType<Button>().Single(b => Equals(b.Content, "Изменить")));
        await edit;
        Check(!first.RuleBinding.Lists[current.Id] && !second.RuleBinding.Lists[left.Id] && !third.RuleBinding.Lists[right.Id] &&
            fourth.RuleBinding.Lists.Count == 3 && fourth.RuleBinding.Lists.Values.All(active => active) &&
            second.RuleBinding.Lists[unrelated.Id] && model.RuleLists.Single(l => l.Id == current.Id).Apps.Length == 3 &&
            model.PlanLists().Warnings.Count == 0, "Multiple lists did not move atomically to the fourth server");
        foreach (var server in model.Servers)
            foreach (var list in new[] { current, left, right, unrelated }) server.RuleBinding.Lists.Remove(list.Id);
        model.RuleLists.RemoveAll(l => new[] { current.Id, left.Id, right.Id, unrelated.Id }.Contains(l.Id));
        model.Servers.Remove(fourth);
        model.Servers.Remove(third);
        model.ListsChanged();
        filter.Clear();
    }

    private static async Task CheckActivationAsync(Window window, RoutingEditor editor, MainViewModel model)
    {
        var first = model.Servers[0];
        var second = model.Servers[1];
        var filter = (TextBox)editor.FindName("ListFilter");
        var rows = (StackPanel)editor.FindName("ListRows");
        var current = new RuleList(Guid.NewGuid().ToString(), "Пересечения", ["backup.exe", "keep.exe"],
            ["*.backup.example.org", "keep.example.net"], ["192.0.2.1-192.0.2.4", "2001:db8::1-2001:db8::4"]);
        var peer = new RuleList(Guid.NewGuid().ToString(), "IPv6", [], [], ["2001:db8::2"]);
        model.RuleLists.AddRange([current, peer]);
        first.RuleBinding.Lists[current.Id] = false;
        second.RuleBinding.Lists[peer.Id] = true;
        filter.Text = current.Name;
        CheckBox Toggle() => Program.VisualDescendants(rows).OfType<CheckBox>().First();
        async Task Resolve(string? button, bool movable)
        {
            var answer = window.Dispatcher.InvokeAsync(() =>
            {
                var prompt = window.OwnedWindows.OfType<Window>().Single(w => w.Title == "Конфликт маршрутов");
                try
                {
                    Button Command(string content) => Program.VisualDescendants(prompt).OfType<Button>()
                        .Single(b => Equals(b.Content, content));
                    var picker = Program.VisualDescendants(prompt).OfType<ComboBox>().SingleOrDefault();
                    Check(!Command("На один сервер…").IsEnabled && (picker != null) == movable, "Invalid move option");
                    if (picker != null)
                    {
                        Check(picker.Items.Count == 2, "Pinned manual rule must constrain the destination");
                        picker.IsDropDownOpen = true;
                        picker.SelectedIndex = 1;
                        picker.IsDropDownOpen = false;
                        Check(Command("На один сервер…").IsEnabled, "Choosing destination did not enable move");
                    }
                    if (button == null) return;
                    _ = prompt.Dispatcher.InvokeAsync(() => prompt.OwnedWindows.OfType<MessageDialog>().Single().DialogResult = true,
                        DispatcherPriority.ApplicationIdle);
                    Click(Command(button));
                }
                finally { if (prompt.IsVisible) prompt.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            ClickToggle(Toggle(), true);
            await answer;
            await Layout(window);
        }
        await Resolve(null, true);
        Check(!first.RuleBinding.Lists[current.Id] && model.RuleLists.Contains(current), "Cancel changed assignments or rules");
        await Resolve("На один сервер…", true);
        Check(!first.RuleBinding.Lists[current.Id] && !second.RuleBinding.Lists.ContainsKey(current.Id),
            "Move into a new conflict with the original server succeeded");
        first.RuleBinding = first.RuleBinding with { Manual = false };
        await Resolve("На один сервер…", true);
        Check(!first.RuleBinding.Lists[current.Id] && second.RuleBinding.Lists[current.Id] &&
            model.RuleLists.Contains(current) && model.PlanLists().Warnings.Count == 0,
            "Moving did not preserve bindings or allowed a new collision");

        second.RuleBinding.Lists.Remove(current.Id);
        first.RuleBinding = first.RuleBinding with { Manual = true };
        // R2 now rejects disabling a server that is used by rules. Build the legacy
        // conflicting state directly to verify that re-enabling is still refused.
        typeof(MIGA_Agent.ViewModels.ServerTabViewModel)
            .GetField("_enabled", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(first, false);
        first.RuleBinding.Lists[current.Id] = true;
        first.Enabled = true;
        Check(!first.Enabled, "Enabling a server with conflicting lists was allowed");
        first.RuleBinding.Lists[current.Id] = false;
        first.Enabled = true;
        await Resolve("Удалить пересечения…", true);
        var kept = model.RuleLists.Single(l => l.Id == current.Id);
        Check(kept.Apps.SequenceEqual(["keep.exe"]) && kept.Domains.SequenceEqual(["keep.example.net"]) &&
            kept.Ips.SequenceEqual(["192.0.2.1", "192.0.2.3-192.0.2.4", "2001:db8::1", "2001:db8::3-2001:db8::4"]) &&
            first.RuleBinding.Lists[current.Id] && model.RuleLists.Contains(peer) && model.PlanLists().Warnings.Count == 0,
            "A partial IPv4/IPv6 range, mask or application was resolved incorrectly");
        first.RuleBinding.Lists.Remove(current.Id);
        first.RuleBinding = first.RuleBinding with { Manual = false };
        model.RuleLists[model.RuleLists.IndexOf(kept)] = current;
        second.RuleBinding.Lists[current.Id] = true;
        filter.Text = "Ручной список · " + first.DisplayName;
        await Resolve(null, true);
        Check(!first.RuleBinding.Manual && first.RedirectDomains.Any(rule => rule.Value == "live.example.org"),
            "Cancel changed a fixed manual list");
        second.RuleBinding.Lists.Remove(current.Id);
        second.RuleBinding.Lists.Remove(peer.Id);
        model.RuleLists.Remove(current);
        model.RuleLists.Remove(peer);
        first.RuleBinding = first.RuleBinding with { Manual = true };
        model.ListsChanged();
        filter.Clear();
    }

    private static async Task CheckCatalogAsync(Window window, RoutingEditor editor, MainViewModel model, RuleList installed)
    {
        var update = new RuleCatalog.Result(1, "Музыка", 2, "windows", "Автор", [], ["new.example.org"], []);
        var fresh = new RuleCatalog.Result(2, "Почта", 4, "windows", "Автор", ["mail.exe"], [], []);
        var original = model.RuleLists.ToArray();
        var source = installed.Source!;
        var single = RoutingEditor.PrepareCatalog(original, source, [fresh]);
        Check(single.Lists.Count == original.Length + 1 && single.Lists.Last().Source == source,
            "Single import must preserve the original site");
        foreach (var bad in new[] { fresh with { Name = original[0].Name }, fresh with { Apps = null },
                     update with { Version = 1 }, update with { Id = 2 } })
        {
            try
            {
                RoutingEditor.PrepareCatalog(original, source + "/", [update, bad]);
                throw new Exception("Duplicate, invalid or conflicting list accepted");
            }
            catch (InvalidDataException) { }
            Check(model.RuleLists.SequenceEqual(original), "Failed preparation mutated lists");
        }
        var oldLoader = editor.LoadCatalog;
        bool fail = true;
        editor.LoadCatalog = (site, text, id, page) =>
        {
            Check(site == source, "Wrong catalog site");
            if (id == 2 && fail) throw new IOException("test failure");
            return Task.FromResult(new[] { id == 1 || id == 0 && page == 1 && text == "" ? update : fresh });
        };
        try
        {
            model.Servers[0].RuleBinding.Lists[installed.Id] = false;
            model.Servers[1].RuleBinding.Lists[installed.Id] = true;
            var action = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = window.OwnedWindows.OfType<Window>().Single(w => w.Title == "Каталог правил");
                try
                {
                    Button Command(string title) => Program.VisualDescendants(dialog).OfType<Button>()
                        .Single(b => Equals(b.Content, title));
                    CheckBox Option()
                    {
                        dialog.UpdateLayout();
                        return Program.VisualDescendants(dialog).OfType<CheckBox>().Single(c => c.Content == null);
                    }
                    var page = Program.VisualDescendants(dialog).OfType<CheckBox>().Single(c => Equals(c.Content, "Вся страница"));
                    ClickToggle(page, true);
                    Check(Option().IsChecked == true, "Page selection did not check available lists");
                    Check(Command("Обновить (1)").IsEnabled, "Update selection must show the update count");
                    Click(Command("→"));
                    Check(page.IsChecked == false, "Page check leaked between pages");
                    ClickToggle(Option(), true);
                    Program.VisualDescendants(dialog).OfType<TextBox>().Single().Text = "Почта";
                    Click(Command("Найти"));
                    Check(Option().IsChecked == true, "Selection lost on search");
                    Click(Command("Добавить (1) и обновить (1)"));
                    Check(model.RuleLists.SequenceEqual(original) && Program.VisualDescendants(dialog)
                        .OfType<TextBlock>().Any(t => t.Text.Contains("test failure")), "Failed batch was partially applied");
                    fail = false;
                    Click(Command("Добавить (1) и обновить (1)"));
                    var diff = Program.VisualDescendants(dialog).OfType<TextBox>().Single(t => t.IsReadOnly).Text;
                    Check(diff.Contains("music.example.org") && diff.Contains("new.example.org") && diff.Contains("mail.exe"),
                        "Preview did not show all changes");
                    Click(Command("К выбору"));
                    Check(Option().IsChecked == true && model.RuleLists.SequenceEqual(original), "Cancelled comparison changed lists");
                    Click(Command("Добавить (1) и обновить (1)"));
                    Click(Command("Добавить (1) и обновить (1)"));
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            Click(Program.VisualDescendants(editor).OfType<Button>().Single(b => Equals(b.Content, "Из каталога…")));
            await action;
            var added = model.RuleLists.Single(l => l.RemoteId == 2);
            Check(model.RuleLists.Count == original.Length + 1 && model.RuleLists.Single(l => l.Id == installed.Id).Version == 2 &&
                model.Servers.All(s => !s.RuleBinding.Lists.ContainsKey(added.Id)) && !model.Servers[0].RuleBinding.Lists[installed.Id] &&
                model.Servers[1].RuleBinding.Lists[installed.Id], "Mixed batch changed assignments or IDs");
            try
            {
                RoutingEditor.PrepareCatalog(model.RuleLists, source + "/", [fresh]);
                throw new Exception("Repeat import created a duplicate");
            }
            catch (InvalidDataException) { }
        }
        finally
        {
            editor.LoadCatalog = oldLoader;
            foreach (var server in model.Servers) server.RuleBinding.Lists.Remove(installed.Id);
            model.RuleLists.Clear();
            model.RuleLists.AddRange(original);
            model.ListsChanged();
        }
    }

    internal static async Task RunAsync(string directory)
    {
        var empty = new ClientConfigService(Path.Combine(directory, "saved-empty-split.json"));
        await empty.SaveAsync(new ClientConfig { RoutingMode = "split", PrimaryProfileId = FirstId,
            Servers = [new() { ProfileId = FirstId, ServerIp = "first.example.net" }] });
        var existing = await OpenAsync(new Runtime(ServiceControllerStatus.Stopped, empty), empty,
            DispatchProxy.Create<IDialogService, Dialogs>());
        Check(existing.HomeSplitEnabled && existing.CanToggleHomeSplit && !existing.HasUnsavedChanges &&
            await existing.SetHomeSplitAsync(false) && existing.HasUnsavedChanges,
            "empty split was silently promoted or could not be explicitly changed");
        var settings = new ClientConfigService(Path.Combine(directory, "routing-draft.json"));
        await settings.SaveAsync(new ClientConfig { RoutingState = new(1, true, true), PrimaryProfileId = FirstId, Servers =
        [
            new ServerEntry { ProfileId = FirstId, ServerIp = "first.example.net", ConnectionName = "Стокгольм",
                RedirectProcesses = ["original.exe"], RedirectDomains = ["live.example.org"], RedirectIps = ["192.0.2.1"] },
            new ServerEntry { ProfileId = SecondId, ServerIp = "second.example.net", ConnectionName = "Хельсинки",
                RedirectProcesses = ["backup.exe"], RedirectDomains = ["backup.example.org"], RedirectIps = ["192.0.2.2"] }
        ] });
        var service = new Runtime(ServiceControllerStatus.Running, settings);
        var dialogs = DispatchProxy.Create<IDialogService, Dialogs>();
        var model = await OpenAsync(service, settings, dialogs);
        var resources = Application.Current.Resources.MergedDictionaries;
        var fluent = new ResourceDictionary { Source = new("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.xaml") };
        var pages = new ResourceDictionary { Source = new("/MIGA;component/Views/TabPages.xaml", UriKind.Relative) };
        resources.Add(fluent);
        resources.Add(pages);
        var listStyle = new Style(typeof(ListBox), Application.Current.TryFindResource(typeof(ListBox)) as Style);
        listStyle.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, 200d));
        var compactLists = new ResourceDictionary { [typeof(ListBox)] = listStyle };
        resources.Add(compactLists);
        RoutingEditor.HideDisabledPath = Path.Combine(directory, "hide-disabled-lists");
        await CheckRoutingLibraryAsync(directory);
        var window = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            window.Show();
            window.Activate();
            await Layout(window);
            var apply = (Button)window.FindName("ApplyChangesButton");
            var switcher = (ToggleButton)window.FindName("HomeSplitSwitch");
            Check(!apply.IsVisible, "Apply must be hidden without pending network changes");
            Check(window.Title == "MIGA", "the title marked an unchanged configuration as edited");
            CheckToggle(switcher, true);
            await InBothThemesAsync(window, theme =>
            {
                var disconnect = Program.VisualDescendants(window).OfType<Button>()
                    .Single(button => button.IsVisible && Equals(button.Content, "Отключиться"));
                var circle = (Border)disconnect.Template.FindName("Circle", disconnect);
                CheckPrimaryAction(disconnect, circle.Background);
                UnifiedServersTests.Capture(window, $"windows-disconnect-{theme}.png");
                return Task.CompletedTask;
            });
            Click((RadioButton)window.FindName("NavRoutes"));
            await Layout(window);
            var editor = (RoutingEditor)window.FindName("RoutesPanel");
            var rows = (StackPanel)editor.FindName("ListRows");
            Check(editor.FindName("RoutesTab") == null && rows.Children.OfType<Grid>().Count() == 2,
                "Both manual lists must be in the shared view");
            await CheckActivationAsync(window, editor, model);
            await CheckCommonServerAsync(window, editor, model);
            var sample = new RuleList(Guid.NewGuid().ToString(), "Видеосвязь", ["video.exe"], [], []);
            model.RuleLists.Add(sample);
            var imported = new RuleList(Guid.NewGuid().ToString(), "Музыка", [], ["music.example.org"], [], RuleCatalog.Source, 1, 1);
            model.RuleLists.Add(imported);
            var filter = (TextBox)editor.FindName("ListFilter");
            filter.Text = "video.exe";
            Check(rows.Children.OfType<Grid>().Count() == 1, "Search by rule failed");
            filter.Clear();
            await Layout(window);
            Check(rows.Children.OfType<Grid>().Count() == 4, "Missing manual, local or catalog list");
            Capture(window, "windows-shared-lists.png");
            filter.Text = "Ручной список";
            Check(rows.Children.OfType<Grid>().Count() == 2, "Manual lists not searchable");
            foreach (var expected in new[] { sample, imported })
            {
                filter.Text = expected.Name;
                Check(rows.Children.OfType<Grid>().Count() == 1 &&
                    Program.VisualDescendants(rows).OfType<TextBlock>().Any(t => t.Text == expected.Name), "Library search lost a list");
            }
            async Task DeleteFromLibrary(RuleList item)
            {
                await Layout(window);
                var delete = Program.VisualDescendants(rows).OfType<Button>().Single(b =>
                    Equals(b.ToolTip, "Удалить список с устройства") &&
                    System.Windows.Automation.AutomationProperties.GetName(b).Contains(item.Name));
                var assigned = model.Servers.Where(s => s.RuleBinding.Lists.ContainsKey(item.Id)).ToArray();
                foreach (var confirmed in new[] { false, true })
                {
                    var answer = window.Dispatcher.InvokeAsync(() =>
                    {
                        var prompt = window.OwnedWindows.OfType<MessageDialog>().Single();
                        prompt.DialogResult = confirmed;
                    }, DispatcherPriority.ApplicationIdle);
                    Click(delete);
                    await answer;
                    Check(model.RuleLists.Contains(item) == !confirmed &&
                        assigned.All(s => s.RuleBinding.Lists.ContainsKey(item.Id) == !confirmed),
                        "Library deletion must respect confirmation and clear all assignments");
                }
            }
            await CheckCatalogAsync(window, editor, model, imported);
            filter.Clear();
            filter.Text = imported.Name;
            await DeleteFromLibrary(imported);
            Check(model.RuleLists.Single() == sample && !rows.Children.OfType<Grid>().Any(), "Filtered deletion changed another list");
            filter.Text = sample.Name;
            var selectedServer = model.Servers[0];
            var otherServer = model.Servers[1];
            async Task Choose(ComboBox picker, int index, bool? answer = null)
            {
                await Layout(window);
                if (answer != null)
                    _ = window.Dispatcher.InvokeAsync(() => window.OwnedWindows.OfType<MessageDialog>().Single().DialogResult = answer,
                        DispatcherPriority.ApplicationIdle);
                picker.IsDropDownOpen = true;
                picker.SelectedIndex = index;
                picker.IsDropDownOpen = false;
                await Layout(window);
            }
            ComboBox Picker() => Program.VisualDescendants(rows).OfType<ComboBox>().Single();
            var serverPicker = (ComboBox)((ContentControl)editor.FindName("FilterHost")).Content;
            Check(Picker().IsEditable && serverPicker.IsEditable && serverPicker.MaxDropDownHeight <= 160,
                "Missing server search or bounded dropdown");
            foreach (var picker in new[] { serverPicker, Picker() })
            {
                await Layout(window);
                string initial = picker.Text;
                var field = (TextBox)picker.Template.FindName("PART_EditableTextBox", picker);
                field.Focus();
                field.Text = "ЛЬСИН";
                await Layout(window);
                Check(picker.Items.Count == 1 && picker.Items[0].ToString()!.Contains("Хельсинки") &&
                    picker.IsDropDownOpen, "Case-insensitive partial search failed: " + picker.Text);
                picker.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                await Layout(window);
                Check(!picker.IsDropDownOpen && picker.Text == initial, "Escape did not restore the committed server");
            }
            await Choose(serverPicker, 1);
            Check(!rows.Children.OfType<Grid>().Any() && model.Servers.All(s => !s.RuleBinding.Lists.ContainsKey(sample.Id)),
                "Filtering changed assignments or included unassigned list");
            await Choose(serverPicker, 4);
            Capture(window, "windows-add-list.png");
            await Choose(Picker(), 0, false);
            Check(!selectedServer.RuleBinding.Lists.ContainsKey(sample.Id), "Cancelled assignment changed rules");
            await Choose(Picker(), 0, true);
            await Choose((ComboBox)((ContentControl)editor.FindName("FilterHost")).Content, 0);
            Check(selectedServer.RuleBinding.Lists[sample.Id] && selectedServer.Enabled &&
                model.PlanLists().Routes.Any(r => r.RedirectProcesses.Contains("video.exe")), "New lists must be active by default");
            Capture(window, "windows-remove-list.png");
            foreach (bool allow in new[] { false, true })
            {
                await Choose(Picker(), 2, allow);
                Check(selectedServer.RuleBinding.Lists.ContainsKey(sample.Id) != allow && model.RuleLists.Contains(sample),
                    "Removing an assignment must respect confirmation and keep the list in the library");
            }
            // R2: a server that is used by rules cannot be disabled, and assigning a list
            // keeps it active (the old "assign to a disabled server" state is invalid).
            otherServer.Enabled = false;
            Check(otherServer.Enabled, "a server used by rules could be disabled");
            await Choose(Picker(), 1, true);
            Check(otherServer.Enabled && otherServer.RuleBinding.Lists[sample.Id],
                "assigning a list to a rule-used server lost its activation");
            otherServer.Enabled = true;
            foreach (bool allow in new[] { false, true })
            {
                await Choose(Picker(), 0, allow);
                Check(selectedServer.RuleBinding.Lists.GetValueOrDefault(sample.Id) == allow &&
                    otherServer.RuleBinding.Lists[sample.Id] != allow, "Transfer must require confirmation");
            }
            Check(rows.Children.OfType<Grid>().Count() == 2, "Transfer lost an assignment");
            var hide = (CheckBox)editor.FindName("HideDisabled");
            ClickToggle(hide, true);
            Check(rows.Children.OfType<Grid>().Count() == 1 && !otherServer.RuleBinding.Lists[sample.Id] &&
                ((CheckBox)new RoutingEditor().FindName("HideDisabled")).IsChecked == true,
                "Filter not persisted or inactive assignment lost");
            ClickToggle(hide, false);
            await Choose((ComboBox)((ContentControl)editor.FindName("FilterHost")).Content, 1);
            await DeleteFromLibrary(sample);
            await Choose((ComboBox)((ContentControl)editor.FindName("FilterHost")).Content, 0);
            filter.Clear();
            Check(rows.Children.OfType<Grid>().Count() == 2 && !apply.IsEnabled, "Deleting the last new list did not restore the original state");
            await Layout(window);
            Click(Program.VisualDescendants(rows).OfType<Button>().First(b => Equals(b.Content, "Открыть")));
            await Layout(window);
            var source = (ComboBox)editor.FindName("ServerBox");
            Check(editor.IsVisible && source.Items.Count == 2 && source.SelectedIndex == 0, "routing did not immediately show the primary server editor");
            var add = (Button)editor.FindName("AddButton");
            var input = (TextBox)editor.FindName("AddRuleBox");
            var list = (ListBox)editor.FindName("RuleList");
            var select = (CheckBox)editor.FindName("SelectAllBox");
            var search = (TextBox)editor.FindName("FindRuleBox");
            var menuButton = (Button)editor.FindName("ListMenuButton");
            var header = (Border)editor.FindName("RuleListHeader");
            input.Text = "backup.exe";
            var cancelManual = window.Dispatcher.InvokeAsync(() =>
            {
                var prompt = window.OwnedWindows.OfType<Window>().Single();
                try
                {
                    Check(prompt.Title == "Конфликт маршрутов" &&
                        !Program.VisualDescendants(prompt).OfType<Button>().Single(b => Equals(b.Content, "На один сервер…")).IsEnabled,
                        "Two pinned manual lists cannot move to a common server");
                }
                finally { prompt.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            Click(add);
            await cancelManual;
            Check(input.Text == "backup.exe" && selectedServer.RedirectProcesses.Single().Value == "original.exe" &&
                otherServer.RedirectProcesses.Single().Value == "backup.exe", "Typed rule removed a peer or lost a draft");
            input.Text = "first.exe";
            source.SelectedIndex = 1;
            Check(input.Text == "", "a draft crossed profile boundaries");
            input.Text = "second.exe";
            Click((RadioButton)editor.FindName("DomainTab"));
            Check(input.Text == "", "a draft crossed category boundaries");
            Click((RadioButton)editor.FindName("ApplicationTab"));
            Check(input.Text == "second.exe", "category round trip lost a draft");
            source.SelectedIndex = 0;
            Check(input.Text == "first.exe", "profile round trip lost a draft");
            input.Clear();
            foreach (string name in new[] { "DomainTab", "AddressTab", "ApplicationTab" })
            {
                Click((RadioButton)editor.FindName(name));
                await Layout(window);
                var firstRule = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
                double gap = firstRule.TranslatePoint(new Point(), header).Y - header.ActualHeight;
                Check(list.ActualHeight > 200 && gap is >= 0 and <= 8, $"the first rule on {name} is {gap} DIPs below the header");
                var ruleCheck = Program.VisualDescendants(firstRule).OfType<CheckBox>().Single();
                double checkOffset = ruleCheck.TranslatePoint(new Point(), select).X;
                double labelOffset = ((FrameworkElement)ruleCheck.Content).TranslatePoint(new Point(), (TextBlock)select.Content).X;
                Check(Math.Abs(checkOffset) <= 1 && Math.Abs(labelOffset) <= 1,
                    $"rule and header columns on {name} are offset by {checkOffset} and {labelOffset} DIPs");
            }
            Check(list.Items.Count == 1 && Keyboard.Focus(input) == input, "initial rule is hidden or input not focusable");
            Click(menuButton);
            Check(menuButton.ContextMenu.IsOpen && menuButton.ContextMenu.PlacementTarget == menuButton, "the list menu did not open next to the ellipsis");
            menuButton.ContextMenu.IsOpen = false;
            var editItem = (MenuItem)menuButton.ContextMenu.Items[0];
            editItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(input.Text == "original.exe" && Equals(add.Content, "Готово"), "editing did not load the current list into the adjacent editor");
            input.Text = "invalid/path.exe";
            Click(add);
            Check(((TextBlock)editor.FindName("EditorStatus")).Text.Contains("Исправьте строки") && input.Text == "invalid/path.exe", "invalid replacement was not kept in the editor");
            input.Text = "original.exe\ndraft.exe";
            var confirmation = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Application.Current.Windows.OfType<IssuesDialog>().Single();
                Click((Button)dialog.FindName("CancelButton"));
            }, DispatcherPriority.ApplicationIdle);
            Click(add);
            await confirmation;
            Check(input.Text == "original.exe\ndraft.exe" && list.Items.Count == 1, "declined change updated the list or cleared the editor");
            Click((Button)editor.FindName("CloseEditButton"));
            Check(Equals(add.Content, "Добавить правила") && input.Text.Length == 0 && !apply.IsEnabled, "closing the editor changed the configuration");
            input.Text = "draft.exe\nDRAFT.EXE";
            Click(add);
            Check(apply.IsVisible && apply.IsEnabled, "routing changes did not enable Apply in the sidebar");
            Check(window.Title == "MIGA (изменено)", "the title did not show the unsaved changes marker");
            Check(list.Items.Count == 2 && ((RadioButton)editor.FindName("ApplicationTab")).Content.ToString()!.Contains("(2)"), "batch dedup or count failed");
            Click(select);
            search.Text = "draft";
            Check(list.Items.Count == 1 && select.IsChecked == true &&
                ((TextBlock)editor.FindName("RuleCount")).Text == "Найдено 1 из 2", "filter didn't restrict selected items");
            Click(select);
            Check(select.IsChecked == false && !((Button)editor.FindName("DeleteButton")).IsEnabled &&
                ((WrapPanel)editor.FindName("SelectionActions")).Visibility == Visibility.Collapsed, "hidden selection can delete rules");
            search.Clear();
            Click((RadioButton)editor.FindName("AddressTab"));
            input.Text = "garbage";
            Click(add);
            Check(list.Items.Count == 1 && ((TextBlock)editor.FindName("EditorStatus")).Text.Contains("Неверный ввод"), "invalid IP was not reported");
            await Layout(window);
            Capture(window, "windows-routing-invalid-ip.png");
            input.Text = "198.51.100.0/30;198.51.100.0–198.51.100.3";
            Click(add);
            Check(list.Items.Count == 2 && ((TextBlock)editor.FindName("RuleCount")).Text == "Правил 2" &&
                Equals(((MenuItem)menuButton.ContextMenu.Items[1]).Header, "Удалить все…"), "CIDR and range dedup failed or delete all is missing");
            await Layout(window);
            Check(!editor.Notifications.Items.Any() && ((TextBlock)editor.FindName("EditorStatus")).Text.Length > 0,
                "routing feedback leaked into global notifications or disappeared");
            Capture(window, "windows-routing-ip.png");
            window.Width = 855;
            window.Height = 530;
            await Layout(window);
            Check(input.IsVisible && list.ActualHeight > 40 && add.ActualHeight > 0, "routing UI clipped at the minimum size");
            Capture(window, "windows-routing-minimum.png");
            Click((RadioButton)editor.FindName("ApplicationTab"));
            await Layout(window);
            var pick = (Button)editor.FindName("PickButton");
            var browse = (Button)editor.FindName("BrowseExeButton");
            var pickPosition = pick.TranslatePoint(new Point(), editor);
            var browsePosition = browse.TranslatePoint(new Point(), editor);
            Check(Equals(pick.Content, "Процессы…") && pick.IsVisible && browse.IsVisible && Math.Abs(pickPosition.Y - browsePosition.Y) <= 1 &&
                pickPosition.X + pick.ActualWidth <= browsePosition.X && Math.Abs(pick.ActualWidth - browse.ActualWidth) <= 1 &&
                add.TranslatePoint(new Point(0, add.ActualHeight), editor).Y < pickPosition.Y,
                "application sources must sit side by side below Add at the minimum window size");
            var fields = (Grid)editor.FindName("EditorFields");
            var transfer = (Button)editor.FindName("TransferButton");
            foreach (string name in new[] { "ApplicationTab", "DomainTab", "AddressTab" })
            {
                window.Height = 530;
                Click((RadioButton)editor.FindName(name));
                await Layout(window);
                double inputHeight = input.ActualHeight;
                window.Height = 650;
                await Layout(window);
                var lastAction = transfer.IsVisible ? transfer : pick;
                double bottomGap = fields.ActualHeight - lastAction.TranslatePoint(new Point(0, lastAction.ActualHeight), fields).Y;
                Check(input.ActualHeight >= inputHeight + 100 && bottomGap is >= 11 and <= 13,
                    $"the routing input on {name} did not fill the available height");
            }
            window.Width = 1000;
            window.Height = 570;

            var first = model.Servers[0];
            var second = model.Servers[1];
            Check(model.AssignRoutingRules(RedirectKind.Domain, first, [], "draft.example.org, DRAFT.example.org", (_, _) => false, out _), "domain batch was not added");
            Check(model.DeleteServerRoutingRules(RedirectKind.Domain, first, model.GetServerRoutingRules(RedirectKind.Domain, first), n => n != 2) == 0,
                "delete-all ignored its count or cancellation");
            Check(model.GetServerRoutingRules(RedirectKind.Domain, second).Count == 1, "rules changed on a different server");
            Check(service.Applied.Count == 0 && (await settings.LoadAsync()).Servers[0].RedirectProcesses.SequenceEqual(["original.exe"]),
                "routing editor mutated live configuration");
            Check(!File.Exists(settings.ConfigFilePath + ".draft.json") && model.NeedsCloseConfirmation, "routing changes did not stay in the open window");
            Click((RadioButton)window.FindName("NavTunnel"));
            await Layout(window);
            Check(apply.IsVisible, "running VPN with draft does not show Apply");
            CheckToggle(switcher, true);
            Capture(window, "windows-tunnel-split-draft.png");
            ClickToggle(switcher, false);
            await Wait(() => !model.HomeSplitEnabled && model.CanInteractWithConfiguration);
            CheckToggle(switcher, false);
            Check(apply.IsVisible && model.ReconnectRequired && service.Applied.Count == 0 && service.StartedConfig == null &&
                (await settings.LoadAsync()).RoutingMode == "split", "toggling the mode applied the open edits");
            Capture(window, "windows-tunnel-full-draft.png");
            service.FailNext = true;
            Check(!await model.SaveAndApplyConfigurationAsync(), "simulated error reported success");
            await Layout(window);
            Check(apply.IsVisible && !model.HomeSplitEnabled && !string.IsNullOrEmpty(model.ApplyPreparedError) &&
                (await settings.LoadAsync()).Servers[0].RedirectProcesses.Count == 1 && !File.Exists(settings.ConfigFilePath + ".draft.json") &&
                model.Servers[0].RedirectProcesses.Any(item => item.Value == "draft.exe"),
                "failed Apply dropped changes, changed active mode or didn't show its error");
            var applyError = (TextBlock)window.FindName("ApplyPreparedErrorText");
            var errorBottom = applyError.TranslatePoint(new Point(0, applyError.ActualHeight), window);
            Check(applyError.IsVisible && applyError.ActualHeight > 0 && errorBottom.Y < window.ActualHeight,
                "Apply error text is clipped at the standard window size");
            Capture(window, "windows-tunnel-apply-error.png");
        }
        finally { window.Close(); resources.Remove(compactLists); resources.Remove(pages); resources.Remove(fluent); }

        var restored = await OpenAsync(service, settings, dialogs);
        Check(!restored.ApplyConfigurationCommand.CanExecute(null) && restored.HomeSplitEnabled && restored.Servers[0].RedirectProcesses.All(item => item.Value != "draft.exe"),
            "discarded routing changes reappeared after reopening");
        Check(restored.AssignRoutingRules(RedirectKind.Process, restored.Servers[0], ["draft.exe"], "", (_, _) => false, out _),
            "routing changes could not be entered again");
        var changedElsewhere = await settings.LoadAsync();
        changedElsewhere.Servers[0].RedirectProcesses.Add("external.exe");
        await settings.SaveAsync(changedElsewhere);
        Check(!await restored.SaveAndApplyConfigurationAsync() &&
            (await settings.LoadAsync()).Servers[0].RedirectProcesses.Contains("external.exe") &&
            restored.Servers[0].RedirectProcesses.Any(item => item.Value == "draft.exe"), "apply overwrote concurrent rules or lost pending edits");
        changedElsewhere.Servers[0].RedirectProcesses.Remove("external.exe");
        await settings.SaveAsync(changedElsewhere);
        Check(await restored.SaveAndApplyConfigurationAsync() && !restored.ApplyConfigurationCommand.CanExecute(null) && !File.Exists(settings.ConfigFilePath + ".draft.json"),
            "confirmed Apply did not save the pending rules");

        var activeServer = restored.Servers[0];
        Check(restored.AssignRoutingRules(RedirectKind.Process, activeServer, ["temporary.exe"], "", (_, _) => false, out _) && restored.ApplyConfigurationCommand.CanExecute(null),
            "new routing changes didn't enable Apply");
        var temporary = activeServer.RedirectProcesses.Single(item => item.Value == "temporary.exe");
        Check(restored.DeleteServerRoutingRules(RedirectKind.Process, activeServer, [temporary]) == 1 && !restored.ApplyConfigurationCommand.CanExecute(null),
            "restoring original rules didn't disable Apply");

        await service.StopAsyncForTest();
        await restored.RefreshHomeAsync();
        Check(restored.AssignRoutingRules(RedirectKind.Process, activeServer, ["after-start.exe"], "", (_, _) => false, out _) && restored.ApplyConfigurationCommand.CanExecute(null),
            "stopped VPN didn't allow saving routing changes");
        var priorStart = service.StartedConfig;
        await restored.HomeToggleCommand.ExecuteAsync(null);
        Check(service.StartedConfig == priorStart && restored.ApplyConfigurationCommand.CanExecute(null), "Connect implicitly applied edits");
        Check(await restored.SaveAndApplyConfigurationAsync(), "could not apply while stopped");
        await restored.HomeToggleCommand.ExecuteAsync(null);
        Check(service.StartedConfig?.Servers[0].RedirectProcesses.Contains("after-start.exe") == true && !restored.ApplyConfigurationCommand.CanExecute(null),
            "VPN did not start with the applied rule");
        var library = new RuleList(Guid.NewGuid().ToString(), "Calls", ["calls.exe"], [], []);
        restored.RuleLists.Add(library);
        activeServer.RuleBinding.Lists.Add(library.Id, true);
        restored.ListsChanged();
        Check(restored.ApplyConfigurationCommand.CanExecute(null), "list changes did not enable Apply");
        Check(await restored.SaveAndApplyConfigurationAsync(), "failed to apply a new list");
        var reopened = await OpenAsync(service, settings, dialogs);
        Check(!reopened.ApplyConfigurationCommand.CanExecute(null) && reopened.RuleLists.Single().Id == library.Id &&
            reopened.PlanLists().Routes.Any(r => r.RedirectProcesses.Contains("calls.exe")), "list lost after reopen");
        Console.WriteLine("Routing edits: embedded editor, mode isolation, rollback, discard on close, concurrent edits and start passed");
    }

    private static void CheckToggle(ToggleButton toggle, bool active)
    {
        toggle.ApplyTemplate();
        var track = (Border)toggle.Template.FindName("Track", toggle);
        var thumb = (FrameworkElement)toggle.Template.FindName("Thumb", toggle);
        Check(toggle.IsChecked == active && track.IsVisible && thumb.HorizontalAlignment == (active ? HorizontalAlignment.Right : HorizontalAlignment.Left),
            "split tunnel switch should have a round thumb on different sides");
    }

    private static async Task<MainViewModel> OpenAsync(Runtime runtime, ClientConfigService config, IDialogService dialogs)
    {
        var model = new MainViewModel(runtime, config, dialogs, new Profiles());
        await model.Initialization;
        return model;
    }

    private static async Task InBothThemesAsync(Window window, Func<string, Task> verify)
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var initialResources = resources.ToArray();
        var initialTheme = ThemePreference.Selected;
        try
        {
            foreach (var theme in new[] { "Light", "Dark" })
            {
                ThemePreference.Apply(Application.Current, theme);
                await Layout(window);
                await verify(theme);
            }
        }
        finally
        {
            ThemePreference.Apply(Application.Current, initialTheme);
            resources.Clear();
            foreach (var resource in initialResources) resources.Add(resource);
            await Layout(window);
        }
    }

    private static void CheckPrimaryAction(Button button, Brush background)
    {
        // White on #075EA8 has a contrast ratio above 6:1.
        Check(button.IsVisible && button.IsEnabled &&
            background is SolidColorBrush fill && fill.Color == Color.FromRgb(7, 94, 168) &&
            button.Foreground is SolidColorBrush label && label.Color == Colors.White,
            $"Unexpected primary action colors for {button.Content}");
    }

    private static void ClickToggle(ToggleButton toggle, bool value)
    {
        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, value);
        Click(toggle);
    }

    private static void Click(ButtonBase button)
    {
        if (button is RadioButton radio) radio.IsChecked = true;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static Task Layout(Window window) => window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle).Task;
    private static Task WaitForOverlapStatus(DependencyObject screen, string expected, bool exact = false)
    {
        if (screen is RoutingEditor editor) screen = (Panel)editor.FindName("OverlapView");
        IEnumerable<string> Texts() => Program.VisualDescendants(screen).OfType<TextBlock>().Select(text => text.Text);
        return Wait(() => Texts().Any(text => exact ? text == expected : text.StartsWith(expected, StringComparison.Ordinal)),
            () => $"Expected '{expected}'. Visible overlap text: {string.Join(" | ", Texts().Where(text => text.Length > 0).Take(40))}");
    }

    private static async Task Wait(Func<bool> done, Func<string>? details = null)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < timeout) await Task.Delay(15);
        if (!done()) throw new InvalidOperationException("WPF action timed out. " + details?.Invoke());
    }

    private static void Capture(Window window, string file)
    {
        string? destination = Environment.GetEnvironmentVariable("MIGA_134_SNAPSHOTS");
        if (destination is null) return;
        window.UpdateLayout();
        var frame = (FrameworkElement)window.FindName("ShellFrame");
        var dpi = VisualTreeHelper.GetDpi(frame);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(frame.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(frame.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(destination, file));
        encoder.Save(stream);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public class Dialogs : DispatchProxy
    {
        public UnsavedChangesDecision CloseDecision { get; set; } = UnsavedChangesDecision.Discard;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IDialogService.ShowUnsavedChangesDialog)) return CloseDecision;
            return method?.ReturnType == typeof(bool) ? true : null;
        }
    }

    private sealed class Runtime(ServiceControllerStatus status, ClientConfigService config) : ILocalServiceManager
    {
        private string? _appliedRevision = status == ServiceControllerStatus.Running
            ? Task.Run(config.ReadSnapshotAsync).GetAwaiter().GetResult().Revision : null;
        public bool FailNext { get; set; }
        public bool ReceiptUnavailable { get; set; }
        public bool LoadBeforeFailedReload { get; set; }
        public bool KeepReceiptOnFailedReload { get; set; }
        public bool FailRecovery { get; set; }
        public Func<Task>? OnFailedReload { get; set; }
        public List<ClientConfig> Applied { get; } = [];
        public int ReloadRequests { get; private set; }
        public int StopRequests { get; private set; }
        public ClientConfig? StartedConfig { get; private set; }
        public ServiceControllerStatus? GetStatus() => status;
        public Task<bool> HasAppliedConfigurationAsync(string path, string revision) =>
            Task.FromResult(!ReceiptUnavailable && status == ServiceControllerStatus.Running && _appliedRevision == revision);
        public Task<string?> ReadAppliedConfigurationRevisionAsync(string path) =>
            Task.FromResult(!ReceiptUnavailable && status == ServiceControllerStatus.Running ? _appliedRevision : null);
        public void Start()
        {
            if (FailNext || FailRecovery) { FailNext = false; throw new IOException("simulated reconnect failure"); }
            var snapshot = config.ReadSnapshotAsync().GetAwaiter().GetResult();
            StartedConfig = snapshot.Config;
            _appliedRevision = snapshot.Revision;
            status = ServiceControllerStatus.Running;
        }
        public void Stop()
        {
            StopRequests++;
            status = ServiceControllerStatus.Stopped;
        }
        public Task StopAsyncForTest() { Stop(); return Task.CompletedTask; }
        public void ReloadConfig() => throw new InvalidOperationException("reload didn't check for acknowledgement");
        public async Task ReloadAndWaitForAppliedConfigurationAsync(string configPath, string revision, CancellationToken token)
        {
            ReloadRequests++;
            var snapshot = await config.ReadSnapshotAsync();
            Check(snapshot.Revision == revision, "sent wrong revision");
            if (FailNext || FailRecovery)
            {
                FailNext = false;
                if (LoadBeforeFailedReload && !FailRecovery)
                {
                    if (!KeepReceiptOnFailedReload) _appliedRevision = snapshot.Revision;
                    Applied.Add(snapshot.Config);
                }
                if (OnFailedReload != null) await OnFailedReload();
                throw new OperationCanceledException();
            }
            _appliedRevision = snapshot.Revision;
            Applied.Add(snapshot.Config);
        }
    }

    private sealed class Profiles : IClientProfileAccess
    {
        public Task<string> GetStatusAsync(string id) => Task.FromResult("ready");
        public Task<string> ImportNewAsync(string value, IReadOnlyList<string> known) => throw new InvalidOperationException();
    }
}
