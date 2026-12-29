using System.IO;
using System.Windows.Input;
using MIGA_Agent.Updater;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;

internal static class CompositionTests
{
    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Composition check failed");
    }

    private static void CheckUsage()
    {
        var named = new RuleList(Guid.NewGuid().ToString(), "Named", ["both.exe"], [], []);
        var current = new RuleList(Guid.NewGuid().ToString(), "Edited", ["current.exe"], [], []);
        var a = new ServerEntry { RedirectProcesses = ["firefox.exe", "both.exe"] };
        var b = new ServerEntry { Enabled = false, RedirectProcesses = ["firefox.exe"] };
        a.Binding.Lists[named.Id] = true;
        b.Binding.Lists[current.Id] = true;
        var config = new ClientConfig { Servers = [a, b], RuleLists = [named, current] };
        void Verify(string manual, string lists)
        {
            var (assignment, owners) = RoutingEditor.CompositionUsage(config, ["A", "B"], current.Id);
            Check(assignment == "B · отключено" && !owners.ContainsKey("current.exe"));
            Check(owners["FIREFOX.exe"] == $"Ручной список · A · {manual}\nРучной список · B · отключено");
            Check(owners["both.exe"] == $"Ручной список · A · {manual}\nNamed · A · {lists}");
            var route = RulePlan.Create(config).Routes[0].RedirectProcesses;
            Check(route.Contains("firefox.exe") == (manual == "активно"));
            Check(route.Contains("both.exe") == (manual == "активно" || lists == "активно"));
        }
        Verify("активно", "активно");
        a.Binding = a.Binding with { Manual = false };
        Verify("отключено", "активно");
        config.RoutingState = new(1, false, true);
        Verify("активно", "отключено");
        config.RoutingMode = "full";
        Verify("приостановлено · полный режим", "отключено");
        config.RoutingState = new(1, true, true);
        Verify("отключено", "приостановлено · полный режим");
        Console.WriteLine("PASS manual and named usage matches effective routes, combined/disabled/paused modes");
    }

    internal static void Limits()
    {
        CheckUsage();
        var input = RuleCompositionWindow.Preview(["old.exe"], RedirectKind.Process, "Demo.exe\n\n!\ndemo.EXE", true);
        Check(input.Errors.Single().StartsWith("Строка 3") && input.Added == 1 && input.Removed == 1);
        var ids = Enumerable.Range(0, 10000);
        string[] apps = ids.Select(i => $"app{i}.exe").ToArray();
        string[] domains = ids.Select(i => $"d{i}.org").ToArray();
        string[] ips = ids.Select(i => $"8.8.{i / 256}.{i % 256}").ToArray();
        string[] v6 = ids.Select(i => $"2001:db8::{i+1:x}").ToArray();
        var server = new ServerEntry { ProfileId = "a", ServerIp = "example.org", ConnectionName = "A", RedirectProcesses = ["manual.exe"] };
        var old = new RouteList { Id = Guid.NewGuid().ToString(), Name = "Test", Server = "vpn:a",
            Domains = [.. domains[..8000]], Ipv4 = [.. ips[..5000]] };
        var config = new ClientConfig { Servers = [server], RoutingLists = new() { Lists = [old] } };
        ClientConfigCodec.MigrateLibrary(config);
        ClientConfig Read(byte[] bytes) => ClientConfigCodec.Decode(System.Text.Encoding.UTF8.GetString(bytes), out _);
        var migrated = Read(RulePlan.Encode(config, new()));
        Check(migrated.RuleLists.Single().Count == 13000 && !migrated.Servers.Single().Binding.Lists[old.Id]);
        Check(migrated.Servers.Single().RedirectProcesses.SequenceEqual(["manual.exe"]));
        foreach (int n in new[] { 9999, 10000 })
        {
            config.RuleLists[0] = new(old.Id, old.Name, apps[..n], domains[..n], ips[..n], "https://example.org", 1, 3)
                { InactiveIpv6 = v6[..n] };
            var list = Read(RulePlan.Encode(config, new())).RuleLists.Single();
            Check(list.Count == n * 3 && list.InactiveIpv6?.Length == n && list.Version == 3);
        }
        var saved = RulePlan.Encode(config, new());
        var full = config.RuleLists.Single();
        foreach (var invalid in new[] { full with { Apps = [.. apps, "extra.exe"] },
            full with { Domains = [.. domains, "extra.org"] }, full with { Ips = [.. ips, "8.9.0.1"] },
            full with { InactiveIpv6 = [.. v6, "::1"] } })
        {
            try { RulePlan.Validate(new() { RuleLists = [invalid] }); throw new Exception("Overflow accepted"); }
            catch (InvalidDataException) { }
        }
        Check(Read(saved).RuleLists.Single().Count == 30000);
        Console.WriteLine("PASS composition preview, migration 8000+5000, 9999/10000/10001 x4, catalog and binding");
    }

    internal static void Portable()
    {
        var source = new ExeAvatar.Catalog(["known.exe", "both.exe"], ["both.exe", "installed.exe"]);
        var before = new RuleList(Guid.NewGuid().ToString(), "Test", ["both.exe"], [], []);
        var picker = new RuleCompositionWindow(before, "", new(), source: source);
        picker.ImportFiles(["Known.exe", "KNOWN.EXE", "Both.exe", "Installed.exe"]);
        Check(picker.Tabs.Items.Count == 2 && picker.Save.Content.Equals("Добавить 2"));
        Check(picker.All.Content.Equals("Доступно (1)"));
        picker.Search.Text = "none";
        picker.Tabs.SelectedIndex = 1;
        Check(picker.Rows.Items.Count == 0 && picker.HiddenCount.Text.Contains("скрыто 2"));
        picker.Search.Clear();
        picker.ImportFiles(["Portable.exe", "known.exe", "PORTABLE.EXE"]);
        Check(picker.Tabs.SelectedIndex == 2 && picker.Rows.Items.Count == 1 && picker.Save.Content.Equals("Добавить 3"));
        picker.Close();
        var late = new RuleCompositionWindow(before, "", new());
        late.ImportFiles(["installed.exe", "Portable.exe"]);
        late.CatalogReady(source);
        Check(late.Tabs.SelectedIndex == 2 && late.Rows.Items.Count == 1 && late.Save.Content.Equals("Добавить 2"));
        late.Close();
        var known = new RuleCompositionWindow(before, "", new());
        known.ImportFiles(["installed.exe"]);
        known.CatalogReady(source);
        Check(known.Tabs.Items.Count == 2 && known.All.IsChecked == true && known.Save.IsEnabled);
        known.Close();
        var portable = new RuleCompositionWindow(before, "", new(), source: source);
        portable.ImportFiles(["Portable.exe"]);
        portable.All.IsChecked = false;
        portable.All.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(portable.Rows.Items.Count == 1 && portable.Tabs.Items.Count == 3 && !portable.Save.IsEnabled);
        portable.ImportFiles(["PORTABLE.EXE"]);
        Check(portable.Save.IsEnabled && portable.Rows.Items.Count == 1);
        portable.Close();
        Console.WriteLine("PASS known, mixed, unique EXE, last unchecked, reselect, late catalogs, disabled, filtered selection");
    }

    private static void LongPicker()
    {
        var names = Enumerable.Range(0, 500).Select(i => $"entry{i}.exe").ToArray();
        var list = new RuleList(Guid.NewGuid().ToString(), "Scroll", [], [], []);
        var picker = new RuleCompositionWindow(list, "", new(), source: new(names, []))
            { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        picker.Show();
        try
        {
            picker.UpdateLayout();
            var scroll = (ScrollViewer)System.Windows.Media.VisualTreeHelper.GetChild(picker.Rows, 0);
            var first = (ContentPresenter)picker.Rows.ItemContainerGenerator.ContainerFromIndex(0);
            var row = (Border)System.Windows.Media.VisualTreeHelper.GetChild(first, 0);
            Rect Bounds() => new(row.TranslatePoint(new Point(), picker.Rows), row.RenderSize);
            // Hover and keyboard focus both request Auto. Exercise the same layout
            // transition without moving the user's pointer over an invisible window.
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            picker.UpdateLayout();
            Rect before = Bounds();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            picker.UpdateLayout();
            Console.WriteLine($"WPF picker Hidden -> Auto: {before} -> {Bounds()}");
            Check(scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible && before == Bounds());
            scroll.ClearValue(ScrollViewer.VerticalScrollBarVisibilityProperty);
            scroll.ScrollToEnd();
            picker.UpdateLayout();
            Check(scroll.VerticalOffset > 0 && picker.Rows.ItemContainerGenerator.ContainerFromIndex(names.Length - 1) != null);
        }
        finally { picker.Close(); }
        Console.WriteLine("PASS WPF scroll to last row in 500-item picker");
    }

    private static void PartialSelection()
    {
        var list = new RuleList(Guid.NewGuid().ToString(), "Selection",
            ["alpha.exe", "alpine.exe", "beta.exe", "other.exe"], [], []);
        var dialog = new RuleCompositionWindow(list, "", new(), _ => true, source: new([], []))
            { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        dialog.Show();
        void Space()
        {
            foreach (var key in new[] { Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
                dialog.All.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog.All),
                    Environment.TickCount, Key.Space) { RoutedEvent = key });
        }
        try
        {
            dialog.Search.Text = "beta";
            Space();
            dialog.Search.Text = "alpha";
            Space();
            dialog.Search.Text = "alp";
            Check(dialog.All.IsChecked == null && dialog.HiddenCount.Text == "скрыто 1");
            Space();
            Check(dialog.All.IsChecked == true && dialog.Count.Text == "Выбрано 3");
            Space();
            Check(dialog.All.IsChecked == false && dialog.Count.Text == "Выбрано 1");
            Space();
            dialog.Trash.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(dialog.Search.Text == "alp" && dialog.Rows.Items.Count == 0);
            dialog.Search.Clear();
            Check(dialog.Rows.Items.Count == 1);
        }
        finally { dialog.Hide(); }
        Console.WriteLine("PASS WPF Space from partial selection, hidden marks, deletion preserves filter");
    }

    internal static async Task RetryAfterFailure(string? snapshot = null)
    {
        var list = new RuleList(Guid.NewGuid().ToString(), "Retry", [], [], []);
        int attempts = 0;
        bool focused = false;
        var dialog = new RuleCompositionWindow(list, "", new(), candidate =>
        {
            if (++attempts == 1) throw new IOException("Simulated failure");
            return candidate.Name == "Draft";
        }, source: new([], [])) { ShowActivated = false, Opacity = 0 };
        var action = dialog.Dispatcher.InvokeAsync(() =>
        {
            dialog.ListName.Text = "Draft";
            dialog.Dispatcher.InvokeAsync(() =>
            {
                var popup = dialog.OwnedWindows.OfType<Window>().SingleOrDefault();
                if (popup == null) return;
                try
                {
                    var buttons = (StackPanel)((StackPanel)popup.Content).Children[2];
                    var retry = (Button)buttons.Children[1];
                    focused = popup.Title == "Сбой записи" && retry.Content.Equals("Повторить") &&
                        (retry.IsKeyboardFocused || FocusManager.GetFocusedElement(popup) == retry);
                    if (snapshot != null)
                    {
                        var panel = (StackPanel)popup.Content;
                        panel.UpdateLayout();
                        var frame = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth),
                            (int)Math.Ceiling(panel.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        frame.Render(panel);
                        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(frame));
                        using var stream = File.Create(snapshot);
                        png.Save(stream);
                    }
                    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                finally { if (popup.IsVisible) popup.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            dialog.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.Dispatcher.InvokeAsync(() => { if (dialog.IsVisible) dialog.Hide(); }, DispatcherPriority.ApplicationIdle);
        }, DispatcherPriority.ApplicationIdle);
        bool? result = dialog.ShowDialog();
        await action;
        if (result != true || attempts != 2 || !focused)
            throw new Exception($"Retry result {result}, attempts {attempts}, focus {focused}, {dialog.Error.Text}");
        Console.WriteLine("PASS WPF failed write, focus retry, draft retained");
    }

    internal static async Task Run(bool demo)
    {
        var list = new RuleList(Guid.NewGuid().ToString(), "Работа", ["firefox.exe", "portable.exe"],
            ["example.org", "*.example.net"], ["8.8.8.8"], "https://example.org", 1, 3);
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string exe in new[] { "explorer.exe", "chrome.exe", "firefox.exe", "telegram.exe", "msedge.exe" })
            owners[exe] = "Общение · Германия · активно\nМедиа · Франция · отключено";
        RuleCompositionWindow Open() => new(list, "Финляндия · активно", owners,
            candidate => { RulePlan.Validate(new() { RuleLists = [candidate] }); list = candidate; return true; }, editing: true);
        if (demo)
        {
            while (Open().ShowDialog() == true) Console.WriteLine($"Saved {list.Count} · reopening");
            return;
        }
        Portable();
        PartialSelection();
        LongPicker();
        await RetryAfterFailure();
        var portableDirectory = Directory.CreateTempSubdirectory("miga-portable-");
        try
        {
            var file = Path.Combine(portableDirectory.FullName, "Portable.exe");
            File.WriteAllText(file, "test fixture");
            list = list with { Apps = ["firefox.exe", "second.exe"] };
            await EditAndReopen(file);
            Check(File.ReadAllText(file) == "test fixture");
        }
        finally { portableDirectory.Delete(recursive: true); }

        async Task EditAndReopen(string file)
        {
            var dialog = Open();
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.ShowActivated = false;
            dialog.Opacity = 0;
            var operation = dialog.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    dialog.ListName.Text = "Draft";
                    foreach (bool accept in new[] { false, true })
                    {
                        var choose = dialog.Dispatcher.InvokeAsync(async () =>
                        {
                            var picker = dialog.OwnedWindows.OfType<RuleCompositionWindow>().Single();
                            try
                            {
                                using var process = System.Diagnostics.Process.GetCurrentProcess();
                                picker.Search.Text = process.ProcessName + ".exe";
                                // ApplicationIdle does not imply that background process enumeration has completed.
                                for (int i = 0; i < 600 && picker.Rows.Items.Count == 0; i++)
                                    await Task.Delay(50);
                                if (picker.Rows.Items.Count != 1)
                                    throw new Exception($"Process picker: {picker.Rows.Items.Count}, state: {picker.Empty.Text}");
                                picker.All.IsChecked = true;
                                picker.All.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                                Check(picker.Save.IsEnabled);
                                picker.Tabs.SelectedIndex = 1;
                                Check(picker.Save.IsEnabled);
                                picker.Search.Clear();
                                picker.ImportFiles([file]);
                                Check(picker.Tabs.SelectedIndex == 2 && picker.Save.Content.Equals("Добавить 2"));
                                if (accept) Click(picker.Save);
                            }
                            finally { if (picker.IsVisible) picker.Close(); }
                        }, DispatcherPriority.ApplicationIdle);
                        Click(dialog.Choose);
                        choose.Task.Unwrap().GetAwaiter().GetResult();
                        Check(dialog.ListName.Text == "Draft" && dialog.Rows.Items.Count == (accept ? 4 : 2));
                    }
                    dialog.Tabs.SelectedIndex = 1;
                    Click(dialog.Input);
                    dialog.Raw.Text = "a.org\n\n!";
                    Check(!dialog.Apply.IsEnabled && dialog.Issues.Text.Contains("Проверьте строки 3"));
                    dialog.Raw.Text = "A.org\na.org";
                    Click(dialog.Apply);
                    dialog.Search.Text = "example";
                    dialog.All.IsChecked = true;
                    dialog.All.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    dialog.Search.Text = "zzz";
                    Check(dialog.HiddenCount.Text.Contains("скрыто 2"));
                    Click(dialog.Trash);
                    Click(dialog.Save);
                }
                finally { if (dialog.IsVisible) dialog.Hide(); }
            }, DispatcherPriority.ApplicationIdle);
            var saved = dialog.ShowDialog();
            await operation;
            Check(saved == true);
            Check(list.Name == "Draft" && list.Domains.SequenceEqual(["a.org"]) && list.Version == 3 && list.Apps.Length == 4 && list.Apps.Contains("portable.exe"));
            var reopened = Open();
            Check(reopened.Rows.Items.Count == 4);
            reopened.ShowActivated = false;
            reopened.Opacity = 0;
            var remove = reopened.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    reopened.Search.Text = "portable.exe";
                    Check(reopened.Rows.Items.Count == 1);
                    reopened.All.IsChecked = true;
                    reopened.All.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Click(reopened.Trash);
                    Click(reopened.Save);
                }
                finally { if (reopened.IsVisible) reopened.Hide(); }
            }, DispatcherPriority.ApplicationIdle);
            Check(reopened.ShowDialog() == true);
            await remove;
            Check(!list.Apps.Contains("portable.exe") && list.Version == 3);
        }
        Console.WriteLine("PASS WPF process and portable file, cancel, accept, filter, hidden selection, bulk, save, reopen, remove rule without deleting file");
        var root = Directory.CreateTempSubdirectory("miga-composition-");
        try { await SourceChecks(root.FullName); }
        finally { root.Delete(true); }
    }

    private static async Task SourceChecks(string root)
    {
        var options = new UpdateOptions { InstalledVersionOverride = "1.4.5", UpdatesRoot = root,
            BackupRoot = root, RecoveryRoot = root, InstallDirectory = root,
            OfficialOrigin = UpdateOptions.DefaultOfficialOrigin };
        var store = new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false);
        using var coordinator = new UpdateCoordinator(options, new FileUpdateStateStore(options, false, false, false),
            sourceStore: store, lastCheck: new UpdateLastCheckStore(Path.Combine(root, "last")));
        int calls = 0;
        async Task<SourcePreflightResult> Simulated(string origin, string channel,
            IProgress<IReadOnlyList<SourcePreflightStep>> progress, CancellationToken token)
        {
            calls++;
            var steps = UpdateSourcePreflight.InitialSteps();
            if (calls == 1) await Task.Delay(5000, token);
            if (calls == 2) return SourcePreflightResult.Failed(steps, "TLS", true);
            return new(true, steps.Select(s => s with { Status = SourcePreflightStatus.Done }).ToArray(), null, false);
        }
        var dialog = new UpdateSourceWindow(coordinator, Simulated) { ShowActivated = false, Opacity = 0 };
        dialog.Show();
        var address = dialog.AddressBox;
        void Click() => dialog.CheckSourceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        address.Text = "https://45.90.16.221:443/";
        Click();
        Click();
        for (int i = 0; i < 100 && address.IsReadOnly; i++) await Task.Delay(10);
        Check(dialog.ResultText.Text == UpdateTexts.SourceCheckCancelled);
        Click();
        Check(dialog.ResultText.Text == "TLS" && !dialog.SaveSourceButton.IsEnabled && address.Text.EndsWith(":443/"));
        address.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(address), 0, Key.Enter)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Check(calls == 3 && dialog.ResultText.Text == UpdateTexts.SourceAlreadySelected &&
            !dialog.SaveSourceButton.IsEnabled && store.ReadSelection() == null);
        address.Text = "https://mirror.example.org";
        Click();
        Check(dialog.SaveSourceButton.IsEnabled);
        coordinator.SaveSiteSource(address.Text);
        var choice = store.ReadSelection();
        address.Text = "https://MIRROR.example.org:443/";
        Click();
        Check(dialog.ResultText.Text == UpdateTexts.SourceAlreadySelected && !dialog.SaveSourceButton.IsEnabled &&
            choice == store.ReadSelection());
        address.Text = options.OfficialOrigin;
        Click();
        Check(!dialog.SaveSourceButton.IsEnabled && dialog.ResultText.Text == UpdateTexts.SourceIsOfficial);
        coordinator.SaveOfficialSource();
        Click();
        Check(dialog.ResultText.Text == UpdateTexts.SourceAlreadySelected && !dialog.SaveSourceButton.IsEnabled);
        dialog.Close();
        Console.WriteLine("PASS simulated preflight, cancellation, TLS error, retry Enter, default, custom, reset");
    }
}
