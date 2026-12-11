using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;

/// <summary>
/// Review fixes for 1.3.34: the lists panel reports the whole library document in its apply
/// state, turning lists off shows the ordinary rules immediately and keeps the user's edits
/// through Apply, and the v1 settings export warns before dropping the named lists.
/// </summary>
internal static class ReviewFixesTests
{
    private const string FirstId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SecondId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    internal static async Task RunAsync(string directory)
    {
        await CheckApplyStateAsync(directory);
        await CheckOrdinaryRestoreAsync(directory);
        await CheckV1ExportWarningAsync(directory);
        Console.WriteLine("Review fixes: lists apply state, ordinary-mode switch and v1 export warning passed");
    }

    // ===== 1. Панель списков и «Применить» по всему документу =====

    private static async Task CheckApplyStateAsync(string directory)
    {
        // 1. First enabling: the mode flag is itself an unapplied change, although the compiled
        // contribution of every list is still empty.
        var first = new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            {
                new() { ProfileId = FirstId, ServerIp = "8.8.8.8", ConnectionName = "Amsterdam",
                    RedirectProcesses = ["ordinary.exe"] },
                new() { ProfileId = SecondId, ServerIp = "9.9.9.9", ConnectionName = "Berlin" }
            }
        };
        var (window, model, _) = await OpenListsAsync(directory, "apply-first.json", first);
        try
        {
            var panel = (ListsPanel)window.FindName("ListsPanel");
            if (panel.IsVisible) throw new InvalidOperationException("lists panel was visible before enabling the mode");
            if (!model.SetRoutingListsEnabled(true)) throw new InvalidOperationException("enabling the lists mode failed");
            Pump(window);
            if (!panel.IsVisible) throw new InvalidOperationException("lists panel did not open after enabling the mode");
            ExpectApplyState(panel, pending: true);
            await ApplyAsync(window, model);
            ExpectApplyState(panel, pending: false);
        }
        finally { window.Close(); }

        // 2. Re-enabling after an applied disable: applied.Enabled == false, so the contribution
        // comparison saw no change at all.
        var disabledLibrary = new RoutingListsDocument
        {
            Enabled = false, Seeded = true,
            Lists = { List("openai-work", "vpn:" + FirstId, enabled: true, "list.exe") },
            Ordinary = { Ordinary("vpn:" + FirstId, ["ordinary.exe"]) }
        };
        var second = new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            {
                new() { ProfileId = FirstId, ServerIp = "8.8.8.8", ConnectionName = "Amsterdam",
                    RedirectProcesses = ["ordinary.exe"] },
                new() { ProfileId = SecondId, ServerIp = "9.9.9.9", ConnectionName = "Berlin" }
            },
            RoutingLists = disabledLibrary
        };
        var (reopenWindow, reopenModel, reopenConfig) = await OpenListsAsync(directory, "apply-reenable.json", second);
        try
        {
            var panel = (ListsPanel)reopenWindow.FindName("ListsPanel");
            if (!reopenModel.SetRoutingListsEnabled(true)) throw new InvalidOperationException("re-enabling the lists mode failed");
            Pump(reopenWindow);
            ExpectApplyState(panel, pending: true);
            await ApplyAsync(reopenWindow, reopenModel);
            ExpectApplyState(panel, pending: false);
            var saved = await reopenConfig.LoadAsync();
            if (saved.RoutingLists is not { Enabled: true })
                throw new InvalidOperationException("apply did not enable the stored library");
        }
        finally { reopenWindow.Close(); }

        // 3. Renaming a list and 4. editing a disabled list are record changes, not contributions.
        var work = List("openai-work", "vpn:" + FirstId, enabled: true, "list.exe");
        var draft = List("openai-draft", "vpn:" + SecondId, enabled: false, "draft.exe");
        var library = new RoutingListsDocument
        {
            Enabled = true, Seeded = true, Lists = { work, draft },
            Ordinary = { Ordinary("vpn:" + FirstId, ["ordinary.exe"]) }
        };
        var client = Compiled(library);
        var (renameWindow, renameModel, renameConfig) = await OpenListsAsync(directory, "apply-rename.json", client);
        try
        {
            var panel = (ListsPanel)renameWindow.FindName("ListsPanel");
            ExpectApplyState(panel, pending: false);
            renameModel.Lists.Rename(work.Id, "renamed-list");
            Pump(renameWindow);
            ExpectApplyState(panel, pending: true);
            await ApplyAsync(renameWindow, renameModel);
            ExpectApplyState(panel, pending: false);
            var saved = await renameConfig.LoadAsync();
            if (saved.RoutingLists?.Lists.Single(list => list.Id == work.Id).Name != "renamed-list")
                throw new InvalidOperationException("apply lost the renamed list");
        }
        finally { renameWindow.Close(); }

        var editedLibrary = new RoutingListsDocument
        {
            Enabled = true, Seeded = true,
            Lists = { List("openai-work", "vpn:" + FirstId, enabled: true, "list.exe"),
                List("openai-draft", "vpn:" + SecondId, enabled: false, "draft.exe") },
            Ordinary = { Ordinary("vpn:" + FirstId, ["ordinary.exe"]) }
        };
        var (editWindow, editModel, editConfig) = await OpenListsAsync(directory, "apply-disabled-edit.json", Compiled(editedLibrary));
        try
        {
            var panel = (ListsPanel)editWindow.FindName("ListsPanel");
            var disabled = editModel.Lists.Lists.Single(list => !list.Enabled);
            ExpectApplyState(panel, pending: false);
            var conflicts = editModel.Lists.SaveEntries(disabled.Id, RedirectKind.Domain,
                ["edited.example"], Rows(editModel));
            if (conflicts.Count > 0) throw new InvalidOperationException("editing a disabled list unexpectedly conflicted");
            Pump(editWindow);
            ExpectApplyState(panel, pending: true);
            await ApplyAsync(editWindow, editModel);
            ExpectApplyState(panel, pending: false);
            var saved = await editConfig.LoadAsync();
            if (!saved.RoutingLists!.Lists.Single(list => list.Id == disabled.Id).Domains.Contains("edited.example"))
                throw new InvalidOperationException("apply lost the edit of a disabled list");
        }
        finally { editWindow.Close(); }

        // 5. Deleting the last list leaves HasChanges == true with zero rows: the strip and the Apply
        // button must stay visible, otherwise the pending change can never be applied from the panel.
        var lastList = List("only-one", "vpn:" + FirstId, enabled: true, "only.exe");
        var singleLibrary = new RoutingListsDocument
        {
            Enabled = true, Seeded = true,
            Lists = { lastList },
            Ordinary = { Ordinary("vpn:" + FirstId, ["ordinary.exe"]) }
        };
        var (emptyWindow, emptyModel, _) = await OpenListsAsync(directory, "apply-empty.json", Compiled(singleLibrary));
        try
        {
            var panel = (ListsPanel)emptyWindow.FindName("ListsPanel");
            ExpectApplyState(panel, pending: false);
            emptyModel.Lists.Delete(lastList.Id);
            Pump(emptyWindow);
            if (emptyModel.Lists.Lists.Count != 0)
                throw new InvalidOperationException("the last list was not deleted");
            var strip = (FrameworkElement)panel.FindName("PendingStrip");
            if (strip.Visibility != Visibility.Visible)
                throw new InvalidOperationException("the pending strip disappeared together with the last list");
            ExpectApplyState(panel, pending: true);
        }
        finally { emptyWindow.Close(); }
    }

    // ===== 2. Выключение режима списков и обычные правила =====

    private static async Task CheckOrdinaryRestoreAsync(string directory)
    {
        // Turning the mode off shows the stored ordinary rules, not the compiled union.
        var library = EnabledSwitchLibrary(ordinary: true);
        var client = Compiled(library);
        var (window, model, config) = await OpenListsAsync(directory, "ordinary-restore.json", client);
        try
        {
            if (!model.Servers[0].RedirectProcesses.Select(item => item.Value).SequenceEqual(["list.exe"]))
                throw new InvalidOperationException("fixture did not start with the compiled union");
            ConfirmMode(window, "Выключить", () => ToggleMode(window, false));
            Pump(window);
            if (model.Lists.IsEnabled) throw new InvalidOperationException("turning the mode off did not change the draft");
            var tab = model.Servers[0];
            if (!tab.RedirectProcesses.Select(item => item.Value).SequenceEqual(["ordinary.exe"]) ||
                !tab.RedirectDomains.Select(item => item.Value).SequenceEqual(["ordinary.example"]))
                throw new InvalidOperationException(
                    "the ordinary editor kept the compiled union instead of the stored ordinary rules");

            tab.RedirectProcesses.Add(new RedirectItemViewModel("edited.exe"));
            Pump(window);
            var ordinary = model.Lists.Draft!.Ordinary.Single(rules => rules.Server == "vpn:" + FirstId);
            if (!ordinary.Apps.Contains("edited.exe"))
                throw new InvalidOperationException("the ordinary edit did not reach the inactive set before Apply");

            // A restart before Apply must also show the ordinary rules with the user's edit, not the
            // compiled union from config.json.
            var restarted = new MainViewModel(new ActiveService(config), config, SilentDialog());
            await restarted.Initialization;
            if (restarted.Lists.IsEnabled ||
                !restarted.Servers[0].RedirectProcesses.Select(item => item.Value).SequenceEqual(["ordinary.exe", "edited.exe"]) ||
                restarted.Servers[0].RedirectProcesses.Any(item => item.Value == "list.exe"))
                throw new InvalidOperationException("a restart with a pending lists-off draft lost the ordinary rules or the edit");

            if (!await model.SaveAndApplyConfigurationAsync())
                throw new InvalidOperationException("applying the edited ordinary rules failed: " + model.ApplyPreparedError);
            var saved = await config.LoadAsync();
            var savedFirst = saved.Servers.Single(server => server.ProfileId == FirstId);
            if (!savedFirst.RedirectProcesses.Contains("ordinary.exe") || !savedFirst.RedirectProcesses.Contains("edited.exe") ||
                savedFirst.RedirectProcesses.Contains("list.exe"))
                throw new InvalidOperationException("apply replaced the edited ordinary rules with the pre-lists snapshot");
            if (saved.RoutingLists is not { Enabled: false } kept || kept.Lists.Count != 1 ||
                saved.RoutingLists.Ordinary.Single(rules => rules.Server == "vpn:" + FirstId).Apps.Count != 2)
                throw new InvalidOperationException("apply lost the library or its inactive set");
            if (model.Lists.HasChanges)
                throw new InvalidOperationException("the applied ordinary draft is still pending");
        }
        finally { window.Close(); }

        // Reopening the written configuration keeps the edit; re-enabling the mode keeps the library.
        var reopened = new MainViewModel(new ActiveService(config), config, SilentDialog());
        await reopened.Initialization;
        if (!reopened.Servers.Single(server => server.ProfileId == FirstId).RedirectProcesses
                .Select(item => item.Value).SequenceEqual(["ordinary.exe", "edited.exe"]))
            throw new InvalidOperationException("reopening lost the edited ordinary rule");
        if (reopened.Lists.IsEnabled || reopened.Lists.Draft is not { Lists.Count: 1 })
            throw new InvalidOperationException("reopening lost the disabled lists library");
        if (!reopened.SetRoutingListsEnabled(true) || reopened.Lists.Lists.Count != 1 ||
            reopened.Lists.Lists[0].Name != "openai-work")
            throw new InvalidOperationException("the library was not available after re-enabling the lists mode");
        if (!reopened.Lists.Draft!.Ordinary.Any(rules => rules.Apps.Contains("edited.exe")))
            throw new InvalidOperationException("re-enabling the mode did not snapshot the edited ordinary rules");

        // Empty Ordinary: disabling clears every ordinary tab and Apply writes no rules.
        var emptyLibrary = EnabledSwitchLibrary(ordinary: false);
        var (emptyWindow, emptyModel, emptyConfig) = await OpenListsAsync(directory, "ordinary-empty.json", Compiled(emptyLibrary));
        try
        {
            ConfirmMode(emptyWindow, "Выключить", () => ToggleMode(emptyWindow, false));
            Pump(emptyWindow);
            if (emptyModel.Servers.Any(tab => tab.RedirectProcesses.Count + tab.RedirectIps.Count + tab.RedirectDomains.Count > 0))
                throw new InvalidOperationException("an empty Ordinary did not clear the ordinary editor");
            if (!await emptyModel.SaveAndApplyConfigurationAsync())
                throw new InvalidOperationException("applying an empty ordinary set failed");
            var saved = await emptyConfig.LoadAsync();
            if (saved.Servers.Any(server => server.RedirectProcesses.Count + server.RedirectIps.Count + server.RedirectDomains.Count > 0))
                throw new InvalidOperationException("apply wrote rules although Ordinary was empty");
        }
        finally { emptyWindow.Close(); }

        // Cancelling the switch keeps the mode, the draft and the configuration untouched.
        var (cancelWindow, cancelModel, cancelConfig) = await OpenListsAsync(directory, "ordinary-cancel.json",
            Compiled(EnabledSwitchLibrary(ordinary: true)));
        try
        {
            var list = cancelModel.Lists.Lists.Single();
            cancelModel.Lists.Rename(list.Id, "pending-name");
            Pump(cancelWindow);
            string draftBefore = JsonSerializer.Serialize(cancelModel.Lists.Draft);
            string configBefore = await File.ReadAllTextAsync(cancelConfig.ConfigFilePath);
            var (cancelled, warning) = RunWithDialog(cancelWindow, "Выключить маршруты по спискам?", "Отмена",
                () => ToggleMode(cancelWindow, false));
            if (!cancelled) throw new InvalidOperationException("the disable confirmation did not open");
            if (!warning.Contains("Неприменённые изменения списков", StringComparison.Ordinal))
                throw new InvalidOperationException($"the disable warning was missing: {warning}");
            Pump(cancelWindow);
            if (!cancelModel.Lists.IsEnabled || JsonSerializer.Serialize(cancelModel.Lists.Draft) != draftBefore)
                throw new InvalidOperationException("cancelling the switch changed the mode or the draft");
            if (((ToggleButton)cancelWindow.FindName("ListsModeToggle")).IsChecked != true)
                throw new InvalidOperationException("cancelling the switch left the mode toggle off");
            if (await File.ReadAllTextAsync(cancelConfig.ConfigFilePath) != configBefore)
                throw new InvalidOperationException("cancelling the switch wrote the configuration");
        }
        finally { cancelWindow.Close(); }

        // The other direction warns too when enabling would discard pending ordinary rules.
        var plain = new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers = { new() { ProfileId = FirstId, ServerIp = "8.8.8.8", ConnectionName = "Amsterdam" } }
        };
        var (enableWindow, enableModel, _) = await OpenListsAsync(directory, "ordinary-enable-warning.json", plain);
        try
        {
            enableModel.Servers[0].RedirectProcesses.Add(new RedirectItemViewModel("pending.exe"));
            Pump(enableWindow);
            var (cancelled, warning) = RunWithDialog(enableWindow, "Включить маршруты по спискам?", "Отмена",
                () => ToggleMode(enableWindow, true));
            if (!cancelled) throw new InvalidOperationException("the enable confirmation did not open");
            if (!warning.Contains("Неприменённые изменения обычных правил", StringComparison.Ordinal))
                throw new InvalidOperationException($"the enable warning was missing: {warning}");
            Pump(enableWindow);
            if (enableModel.Lists.IsEnabled || enableModel.Lists.Draft != null ||
                !enableModel.Servers[0].RedirectProcesses.Select(item => item.Value).SequenceEqual(["pending.exe"]))
                throw new InvalidOperationException("cancelling the enable changed the mode, the draft or the pending rule");
        }
        finally { enableWindow.Close(); }
    }

    // ===== 4. Предупреждение F-47 при экспорте v1 =====

    private static async Task CheckV1ExportWarningAsync(string directory)
    {
        if (UserPackageExchange.V1ExportHidesNamedLists(new ClientConfig()))
            throw new InvalidOperationException("an absent library requested the v1 export warning");
        if (UserPackageExchange.V1ExportHidesNamedLists(new ClientConfig
            {
                RoutingLists = new RoutingListsDocument { Enabled = false, Seeded = true }
            }))
            throw new InvalidOperationException("an empty disabled library requested the v1 export warning");
        if (!UserPackageExchange.V1ExportHidesNamedLists(new ClientConfig
            {
                RoutingLists = new RoutingListsDocument
                {
                    Enabled = false, Seeded = true, Lists = { List("openai-work", null, false, "list.exe") }
                }
            }))
            throw new InvalidOperationException("a disabled non-empty library did not request the v1 export warning");

        var config = new ClientConfigService(Path.Combine(directory, "v1-export.json"));
        var library = new RoutingListsDocument
        {
            Enabled = false, Seeded = true,
            Lists =
            {
                List("openai-work", "vpn:" + FirstId, enabled: true, "list.exe"),
                List("openai-draft", "vpn:" + SecondId, enabled: false, "draft.exe")
            },
            Ordinary = { Ordinary("vpn:" + FirstId, ["ordinary.exe"]) }
        };
        var client = new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            {
                new() { ProfileId = FirstId, ServerIp = "8.8.8.8", ConnectionName = "Amsterdam",
                    RedirectProcesses = ["ordinary.exe"] },
                new() { ProfileId = SecondId, ServerIp = "9.9.9.9", ConnectionName = "Berlin",
                    RedirectProcesses = ["berlin.exe"] }
            },
            RoutingLists = library
        };
        await config.SaveAsync(client);
        var model = new MainViewModel(new ActiveService(config), config, SilentDialog());
        await model.Initialization;
        EnsureResources();
        var owner = new Window { Width = 900, Height = 600 };
        owner.Show();
        try
        {
            string path = Path.Combine(directory, "v1-export.miga");
            string? chosen = null;
            bool saved = false;
            var dialog = PackageExchangeWindow.CreateExport(owner, model, client, false, () => saved = true,
                name => { chosen = name; return path; });
            await RunModalAsync(dialog, async () =>
            {
                Pump(dialog);
                var save = Elements(dialog).OfType<Button>().Single(button => Equals(button.Content, "Сохранить файл…"));
                Fire(Elements(dialog).OfType<Button>().Single(button => Equals(button.Content, "Выбрать все")));
                Fire(Elements(dialog).OfType<Button>().Single(button => Equals(button.Content, "Предпросмотр")));
                await WaitAsync(() => save.IsEnabled, "the settings export preview");

                // Cancel in the warning must not pick a path or create a file.
                var (warned, text) = RunWithDialog(dialog, "Экспорт без именованных списков", "Отмена", () => Fire(save));
                if (!warned) throw new InvalidOperationException("the v1 settings export warning did not open");
                if (!text.Contains("Именованные списки", StringComparison.Ordinal) ||
                    !text.Contains("останутся на этом устройстве", StringComparison.Ordinal))
                    throw new InvalidOperationException($"unexpected v1 export warning: {text}");
                Pump(dialog);
                if (chosen != null || File.Exists(path) || saved)
                    throw new InvalidOperationException("cancelling the v1 export warning still exported the file");

                // Continue writes the same v1 file the service export produces for the same selection.
                if (!RunWithDialog(dialog, "Экспорт без именованных списков", "Продолжить", () => Fire(save)).Opened)
                    throw new InvalidOperationException("the v1 settings export warning did not open on the second attempt");
                await WaitAsync(() => File.Exists(path) && saved, "the v1 settings export file");
                if (chosen != "miga-profiles.miga")
                    throw new InvalidOperationException($"the export window did not offer the v1 file name: {chosen}");
                byte[] written = await File.ReadAllBytesAsync(path);
                byte[] expected = await UserPackageExchange.ExportAsync(client, client.Servers, [], true,
                    _ => Task.FromResult(""));
                if (!written.SequenceEqual(expected))
                    throw new InvalidOperationException("the v1 settings export changed its format");
                var package = UserPackageCodec.Decode(written);
                if (package.Platform != "windows" || package.Servers.Count != 2 ||
                    !package.Servers[0].Apps.Contains("ordinary.exe"))
                    throw new InvalidOperationException("the v1 settings export lost the ordinary rules");
            });

            // An empty library keeps the previous scenario without any warning.
            string emptyPath = Path.Combine(directory, "v1-export-empty.miga");
            string? emptyChosen = null;
            var empty = PackageExchangeWindow.CreateExport(owner, model, new ClientConfig
            {
                PrimaryProfileId = FirstId,
                Servers = { new() { ProfileId = FirstId, ServerIp = "8.8.8.8", ConnectionName = "Amsterdam",
                    RedirectProcesses = ["ordinary.exe"] } }
            }, false, () => { }, _ => { emptyChosen = emptyPath; return emptyPath; });
            await RunModalAsync(empty, async () =>
            {
                Pump(empty);
                var save = Elements(empty).OfType<Button>().Single(button => Equals(button.Content, "Сохранить файл…"));
                Fire(Elements(empty).OfType<Button>().Single(button => Equals(button.Content, "Выбрать все")));
                Fire(Elements(empty).OfType<Button>().Single(button => Equals(button.Content, "Предпросмотр")));
                await WaitAsync(() => save.IsEnabled, "the empty settings export preview");
                if (Application.Current.Windows.OfType<Window>().Any(candidate =>
                        candidate.Title == "Экспорт без именованных списков"))
                    throw new InvalidOperationException("an empty library opened the v1 export warning");
                Fire(save);
                await WaitAsync(() => File.Exists(emptyPath), "the empty settings export file");
                if (emptyChosen != emptyPath)
                    throw new InvalidOperationException("the empty-library export did not create the file");
            });
        }
        finally { owner.Close(); }
    }

    // ===== Общие помощники =====

    private static async Task<(MainWindow Window, MainViewModel Model, ClientConfigService Config)> OpenListsAsync(
        string directory, string file, ClientConfig client)
    {
        var config = new ClientConfigService(Path.Combine(directory, file));
        await config.SaveAsync(client);
        var model = new MainViewModel(new ActiveService(config), config, SilentDialog());
        await model.Initialization;
        EnsureResources();
        var window = new MainWindow(model, new NotificationCenter(), SilentDialog());
        window.Show();
        Pump(window);
        var nav = (RadioButton)window.FindName("NavRoutes");
        nav.IsChecked = true;
        nav.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(window);
        window.UpdateLayout();
        return (window, model, config);
    }

    private static void ExpectApplyState(ListsPanel panel, bool pending)
    {
        string text = ((TextBlock)panel.FindName("PendingText")).Text;
        var button = (Button)panel.FindName("ApplyButton");
        string expected = pending ? "Есть неприменённые изменения" : "Применено";
        if (text != expected)
            throw new InvalidOperationException($"lists panel said '{text}', expected '{expected}' (pending={pending})");
        var visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        if (button.Visibility != visibility)
            throw new InvalidOperationException($"Apply button visibility {button.Visibility} for pending={pending}");
    }

    private static async Task ApplyAsync(MainWindow window, MainViewModel model)
    {
        var panel = (ListsPanel)window.FindName("ListsPanel");
        var button = (Button)panel.FindName("ApplyButton");
        if (button.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Apply button was hidden although the panel reported pending changes");
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await WaitAsync(() => !model.ApplyConfigurationCommand.IsRunning && !model.Lists.HasChanges,
            "lists apply: " + model.ApplyPreparedError);
    }

    private static void ToggleMode(MainWindow window, bool enabled)
    {
        var toggle = (ToggleButton)window.FindName("ListsModeToggle");
        toggle.IsChecked = enabled;
        toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static void ConfirmMode(MainWindow window, string button, Action action)
    {
        string title = button == "Выключить" ? "Выключить маршруты по спискам?" : "Включить маршруты по спискам?";
        if (!RunWithDialog(window, title, button, action).Opened)
            throw new InvalidOperationException($"confirmation '{title}' did not open");
    }

    private static RoutingListsDocument EnabledSwitchLibrary(bool ordinary)
    {
        var library = new RoutingListsDocument
        {
            Enabled = true, Seeded = true,
            Lists =
            {
                new RouteList
                {
                    Id = Guid.NewGuid().ToString("D"), Name = "openai-work", Server = "vpn:" + FirstId,
                    Enabled = true, Apps = { "list.exe" }, Domains = { "list.example" }
                }
            }
        };
        if (ordinary)
            library.Ordinary.Add(new OrdinaryRules
            {
                Server = "vpn:" + FirstId, Apps = { "ordinary.exe" }, Domains = { "ordinary.example" }
            });
        return library;
    }

    private static ClientConfig Compiled(RoutingListsDocument library)
    {
        var config = new ClientConfig
        {
            PrimaryProfileId = FirstId,
            Servers =
            {
                new() { ProfileId = FirstId, ServerIp = "8.8.8.8", ConnectionName = "Amsterdam" },
                new() { ProfileId = SecondId, ServerIp = "9.9.9.9", ConnectionName = "Berlin" }
            },
            RoutingLists = library
        };
        RoutingListsCompiler.Compile(config, library, null);
        return config;
    }

    private static RouteList List(string name, string? server, bool enabled, params string[] apps) => new()
    {
        Id = Guid.NewGuid().ToString("D"), Name = name, Server = server, Enabled = enabled, Apps = apps.ToList()
    };

    private static OrdinaryRules Ordinary(string server, params string[] apps) =>
        new() { Server = server, Apps = apps.ToList() };

    private static ServerEntry[] Rows(MainViewModel model) =>
        model.SavedClientProfiles.Select(tab => tab.ToServerEntry()).ToArray();

    private static async Task WaitAsync(Func<bool> condition, string what)
    {
        for (int attempt = 0; attempt < 500; attempt++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("timed out waiting for " + what);
    }

    private static void Pump(Window window) =>
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    /// <summary>
    /// Shows a window modally and drives it from the nested dispatcher loop: the production export
    /// window closes itself with DialogResult after saving, which requires a modal ShowDialog.
    /// </summary>
    private static async Task RunModalAsync(Window dialog, Func<Task> actions)
    {
        Exception? failure = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = dialog.Dispatcher.InvokeAsync(async () =>
        {
            try { await actions(); }
            catch (Exception error) { failure = error; }
            finally
            {
                if (dialog.IsVisible) dialog.Close();
                done.TrySetResult();
            }
        }, DispatcherPriority.ApplicationIdle);
        dialog.ShowDialog();
        await done.Task;
        if (failure != null) throw new InvalidOperationException("the export dialog scenario failed", failure);
    }

    private static void Fire(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    /// <summary>Runs an action that opens a modal confirmation and clicks the named button.</summary>
    private static (bool Opened, string Text) RunWithDialog(Window owner, string title, string buttonText, Action action)
    {
        bool opened = false;
        string text = "";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<Window>()
                .FirstOrDefault(candidate => candidate != owner && candidate.Title == title);
            if (dialog == null) return;
            var button = FindButton(dialog, buttonText);
            if (button == null) return;
            opened = true;
            text = DialogText(dialog);
            timer.Stop();
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        };
        timer.Start();
        try { action(); }
        finally { timer.Stop(); }
        return (opened, text);
    }

    private static string DialogText(Window dialog) => string.Join(" ", Elements(dialog).OfType<TextBlock>().Select(text => text.Text));

    private static Button? FindButton(DependencyObject parent, string text)
    {
        foreach (var button in Elements(parent).OfType<Button>())
        {
            string? label = button.Content switch
            {
                string value => value,
                TextBlock block => block.Text,
                _ => null
            };
            if (label?.Contains(text, StringComparison.Ordinal) == true) return button;
        }
        return null;
    }

    private static IEnumerable<T> Elements<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) yield break;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in Elements<T>(child)) yield return nested;
        }
    }

    private static IEnumerable<DependencyObject> Elements(DependencyObject? parent)
    {
        if (parent == null) yield break;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var nested in Elements(child)) yield return nested;
        }
    }

    private static void EnsureResources()
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        if (!resources.Any(item => item.Source?.OriginalString.Contains("PresentationFramework.Fluent") == true))
            resources.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.xaml")
            });
        if (!resources.Any(item => item.Source?.OriginalString.Contains("TabPages") == true))
            resources.Add(new ResourceDictionary { Source = new Uri("/MIGA;component/Views/TabPages.xaml", UriKind.Relative) });
    }

    private static IDialogService SilentDialog()
    {
        var proxy = DispatchProxy.Create<IDialogService, SilentProxy>();
        return proxy;
    }

    private sealed class ActiveService(ClientConfigService config) : ILocalServiceManager
    {
        public ServiceControllerStatus Status { get; set; } = ServiceControllerStatus.Running;
        public ServiceControllerStatus? GetStatus() => Status;
        public void Start() { }
        public void Stop() { }
        public void ReloadConfig() { }
        public Task<bool> HasAppliedConfigurationAsync(string path, string revision) => Task.FromResult(true);
        public async Task ReloadAndWaitForAppliedConfigurationAsync(string configPath, string revision,
            CancellationToken token)
        {
            var snapshot = await config.ReadSnapshotAsync();
            if (snapshot.Revision != revision)
                throw new InvalidOperationException("the service received the wrong revision");
        }
    }

    public class SilentProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.ReturnType switch
        {
            _ when targetMethod?.ReturnType == typeof(bool) => false,
            _ when targetMethod?.ReturnType == typeof(string) => null,
            _ when targetMethod?.ReturnType == typeof(UnsavedChangesDecision) => UnsavedChangesDecision.Cancel,
            _ => null
        };
    }
}
