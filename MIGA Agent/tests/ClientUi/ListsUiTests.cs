using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;

internal static class ListsUiTests
{
    internal static Task RunEditOnlyAsync(string directory) => CheckEditRetryAsync(directory);

    internal static async Task RunAsync(string directory)
    {
        await CheckToggleAsync(directory);
        await CheckToggleConflictAsync(directory);
        await CheckDeleteAllTabAsync(directory);
        await CheckSharedIdAsync(directory);
        await CheckFullModeKeepsServerPickerAsync(directory);
        await CheckExchangeAsync(directory);
        await CheckEnableErrorRollsBackToggleAsync(directory);
        await CheckCompositionSkipAsync(directory);
        await CheckReplaceRetryAsync(directory);
        await CheckReplacePreviewInvalidatedAsync(directory);
        await CheckEditRetryAsync(directory);
        await CheckServerFixAsync(directory);
        Console.WriteLine("Lists UI: toggle, conflict, per-tab delete-all, SharedId, full mode, exchange, add/replace/edit fixes passed");
    }

    private static async Task CheckToggleAsync(string directory)
    {
        var (window, model) = await OpenAsync(directory, "toggle.json", enabledFirst: false);
        try
        {
            var panel = (ListsPanel)window.FindName("ListsPanel");
            var toggle = Toggle(panel, "openai-draft");
            var list = model.Lists.Find(IdOf(model, "openai-draft"))!;
            if (list.Enabled) throw new InvalidOperationException("draft list started enabled");
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (!list.Enabled) throw new InvalidOperationException("toggle click did not enable the list");
        }
        finally { window.Close(); }
    }

    private static async Task CheckToggleConflictAsync(string directory)
    {
        var (window, model) = await OpenAsync(directory, "conflict.json", enabledFirst: true, overlapping: true);
        try
        {
            var panel = (ListsPanel)window.FindName("ListsPanel");
            var toggle = Toggle(panel, "openai-draft");
            var list = model.Lists.Find(IdOf(model, "openai-draft"))!;
            bool sawDialog = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) =>
            {
                var dialog = Application.Current.Windows.OfType<Window>()
                    .FirstOrDefault(candidate => candidate != window && candidate.Title == "Список нельзя включить");
                if (dialog == null) return;
                sawDialog = true;
                timer.Stop();
                dialog.Close();
            };
            timer.Start();
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            timer.Stop();
            if (!sawDialog) throw new InvalidOperationException("conflict dialog did not open");
            if (list.Enabled) throw new InvalidOperationException("conflicting list stayed enabled");
        }
        finally { window.Close(); }
    }

    private static async Task CheckDeleteAllTabAsync(string directory)
    {
        var config = new ClientConfigService(Path.Combine(directory, "lists-ui-delete.json"));
        var library = Library(enabledFirst: true, overlapping: false, withHosts: true);
        var client = Client(library);
        RoutingListsCompiler.Compile(client, library, null);
        await config.SaveAsync(client);
        var model = new MainViewModel(new SilentService(), config, SilentDialog());
        await model.Initialization;
        var id = IdOf(model, "openai-work");
        var window = new RoutingListWindow(model, id);
        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var addresses = (RadioButton)window.FindName("AddressesTab");
            addresses.IsChecked = true;
            addresses.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var deleteAll = (Button)window.FindName("DeleteAllButton");
            if (!Equals(deleteAll.Content, "Удалить все (2)"))
                throw new InvalidOperationException($"wrong address count: {deleteAll.Content}");
            deleteAll.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var list = model.Lists.Find(id)!;
            if (list.Apps.Count != 1 || list.Domains.Count != 1 || list.Ipv4.Count != 0 || list.Ipv6.Count != 0)
                throw new InvalidOperationException("delete-all touched another tab or kept addresses");
        }
        finally { window.Close(); }
    }

    private static async Task<(MainWindow Window, MainViewModel Model)> OpenAsync(string directory, string file,
        bool enabledFirst, bool overlapping = false, bool enableDraft = false, string? sharedId = null, bool full = false)
    {
        var config = new ClientConfigService(Path.Combine(directory, file));
        var library = Library(enabledFirst, overlapping, withHosts: false, enableDraft: enableDraft);
        var client = Client(library, sharedId, full);
        RoutingListsCompiler.Compile(client, library, null);
        await config.SaveAsync(client);
        var model = new MainViewModel(new SilentService(), config, SilentDialog());
        await model.Initialization;
        EnsureResources();
        var window = new MainWindow(model, new NotificationCenter(), SilentDialog());
        window.Show();
        var nav = (RadioButton)window.FindName("NavRoutes");
        nav.IsChecked = true;
        nav.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        if (!((FrameworkElement)window.FindName("ListsPanel")).IsVisible)
            throw new InvalidOperationException("lists panel is not visible in lists mode");
        return (window, model);
    }

    private static RoutingListsDocument Library(bool enabledFirst, bool overlapping, bool withHosts,
        bool enableDraft = false)
    {
        string first = new('a', 32), second = new('b', 32);
        var work = new RouteList
        {
            Id = Guid.NewGuid().ToString("D"), Name = "openai-work", Server = "vpn:" + first, Enabled = enabledFirst,
            Apps = { "chatgpt.exe" }, Domains = { "openai.com" },
        };
        if (withHosts)
        {
            work.Ipv4.Add("104.18.32.0-104.18.32.255");
            work.Ipv6.Add("2001:db8::/32");
        }
        var draft = new RouteList
        {
            Id = Guid.NewGuid().ToString("D"), Name = "openai-draft", Server = "vpn:" + second,
            Enabled = enableDraft,
            Apps = { overlapping ? "chatgpt.exe" : "draft.exe" }, Domains = { "draft.example" },
        };
        return new RoutingListsDocument { Enabled = true, Seeded = true, Lists = { work, draft } };
    }

    private static ClientConfig Client(RoutingListsDocument library, string? sharedId = null, bool full = false) => new()
    {
        PrimaryProfileId = new string('a', 32),
        RoutingMode = full ? "full" : "split",
        FullRoutingProfileId = full ? new string('a', 32) : "",
        Servers =
        {
            new ServerEntry { ProfileId = new string('a', 32), ServerIp = "8.8.8.8", ConnectionName = "Amsterdam",
                SharedId = sharedId },
            new ServerEntry { ProfileId = new string('b', 32), ServerIp = "9.9.9.9", ConnectionName = "Berlin" },
            new ServerEntry { ProfileId = new string('c', 32), ServerIp = "1.1.1.1", ConnectionName = "Helsinki" },
        },
        RoutingLists = library,
    };

    private static async Task CheckSharedIdAsync(string directory)
    {
        var (window, model) = await OpenAsync(directory, "shared.json", enabledFirst: true,
            sharedId: "11111111-1111-4111-8111-111111111111");
        try
        {
            var panel = (ListsPanel)window.FindName("ListsPanel");
            var row = Rows(panel).Single(item => item.Name == "openai-work");
            if (row.Status != "Действует" || !row.CanToggle)
                throw new InvalidOperationException($"SharedId profile was treated as unavailable: {row.Status}");
            if (!((TextBlock)panel.FindName("CountText")).Text.Contains("1 действует"))
                throw new InvalidOperationException("SharedId profile was not counted as active");
        }
        finally { window.Close(); }
    }

    private static async Task CheckFullModeKeepsServerPickerAsync(string directory)
    {
        var (window, model) = await OpenAsync(directory, "full.json", enabledFirst: true, full: true);
        try
        {
            var profile = (ComboBox)window.FindName("HomeProfileBox");
            var lists = (FrameworkElement)window.FindName("ListsTunnelPanel");
            if (profile.Visibility != Visibility.Visible || lists.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("full mode hid the primary server picker");
        }
        finally { window.Close(); }
    }

    private static async Task CheckExchangeAsync(string directory)
    {
        var (window, model) = await OpenAsync(directory, "exchange.json", enabledFirst: true);
        try
        {
            var nav = (RadioButton)window.FindName("NavShare");
            nav.IsChecked = true;
            nav.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.UpdateLayout();
            if (((Button)window.FindName("ShareSettingsButton")).Visibility != Visibility.Collapsed ||
                ((Button)window.FindName("LoadMigaDataButton")).Visibility != Visibility.Visible ||
                ((Button)window.FindName("ReadMigaQrButton")).Visibility != Visibility.Visible ||
                ((Button)window.FindName("ShareAccessButton")).Visibility != Visibility.Visible ||
                ((TextBlock)window.FindName("ListsExchangeNote")).Visibility != Visibility.Visible)
                throw new InvalidOperationException("lists mode hid invitation/access exchange");
        }
        finally { window.Close(); }
    }

    private static async Task CheckEnableErrorRollsBackToggleAsync(string directory)
    {
        var config = new ClientConfigService(Path.Combine(directory, "enable-error.json"));
        var client = new ClientConfig
        {
            PrimaryProfileId = new string('a', 32),
            Servers =
            {
                new ServerEntry { ProfileId = new string('a', 32), ServerIp = "8.8.8.8",
                    ConnectionName = "Amsterdam", RedirectDomains = { "bad domain" } },
            },
        };
        await config.SaveAsync(client);
        var model = new MainViewModel(new SilentService(), config, SilentDialog());
        await model.Initialization;
        string configBefore = await File.ReadAllTextAsync(config.ConfigFilePath);
        EnsureResources();
        var window = new MainWindow(model, new NotificationCenter(), SilentDialog());
        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var toggle = (ToggleButton)window.FindName("ListsModeToggle");
            bool confirmed = RunWithDialog(window, "Включить маршруты по спискам?", "Включить", () =>
            {
                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            });
            if (!confirmed) throw new InvalidOperationException("lists-mode confirmation did not open");
            if (toggle.IsChecked == true || model.Lists.IsEnabled)
                throw new InvalidOperationException("failed seed left the lists toggle enabled");
            if (await File.ReadAllTextAsync(config.ConfigFilePath) != configBefore)
                throw new InvalidOperationException("failed seed changed config.json");
        }
        finally { window.Close(); }
    }

    private static async Task CheckCompositionSkipAsync(string directory)
    {
        var (main, model) = await OpenAsync(directory, "skip.json", enabledFirst: true, enableDraft: true);
        var list = model.Lists.Lists.Single(item => item.Name == "openai-work");
        var window = new RoutingListWindow(model, list.Id);
        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            ((TextBox)window.FindName("AddBox")).Text = "draft.exe\nunique.exe";
            bool clicked = RunWithDialog(window, "Состав не сохранён", "Убрать совпадающие элементы",
                () => ((Button)window.FindName("AddButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            if (!clicked) throw new InvalidOperationException("composition conflict dialog did not open");
            if (!list.Apps.Contains("unique.exe") || list.Apps.Contains("draft.exe"))
                throw new InvalidOperationException("skip-conflicting retry did not add only the non-conflicting value");
            if (((TextBox)window.FindName("AddBox")).Text.Length != 0)
                throw new InvalidOperationException("successful retry did not clear the input");
            string status = ((TextBlock)window.FindName("StatusText")).Text;
            if (status.Contains("не сохранён", StringComparison.Ordinal))
                throw new InvalidOperationException($"successful retry kept the failure text: {status}");
            if (status.Contains("Ничего не добавлено", StringComparison.Ordinal))
                throw new InvalidOperationException("successful retry reported that nothing was added");

            ((TextBox)window.FindName("AddBox")).Text = "draft.exe";
            bool skippedAll = RunWithDialog(window, "Состав не сохранён", "Убрать совпадающие элементы",
                () => ((Button)window.FindName("AddButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            if (!skippedAll) throw new InvalidOperationException("all-conflicting retry dialog did not open");
            status = ((TextBlock)window.FindName("StatusText")).Text;
            if (!status.Contains("Ничего не добавлено", StringComparison.Ordinal))
                throw new InvalidOperationException($"all-conflicting retry lied about adding: {status}");
            if (((TextBox)window.FindName("AddBox")).Text != "draft.exe")
                throw new InvalidOperationException("all-conflicting retry cleared the input");
        }
        finally { window.Close(); main.Close(); }
    }

    private static async Task CheckReplaceRetryAsync(string directory)
    {
        var (main, model) = await OpenAsync(directory, "replace-retry.json", enabledFirst: true, enableDraft: true);
        var list = model.Lists.Lists.Single(item => item.Name == "openai-work");
        var window = new RoutingListReplaceWindow(model, list);
        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            ((TextBox)window.FindName("HostsBox")).Text = "draft.example\nnew.example";
            var check = (Button)window.FindName("CheckButton");
            check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            bool clicked = RunWithDialog(window, "Состав не сохранён", "Убрать совпадающие элементы",
                () => check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            if (!clicked) throw new InvalidOperationException("replace conflict dialog did not open");
            if (!list.Domains.SequenceEqual(new[] { "new.example" }))
                throw new InvalidOperationException("replace retry did not skip only the conflicting host");
        }
        finally { window.Close(); main.Close(); }
    }

    private static async Task CheckReplacePreviewInvalidatedAsync(string directory)
    {
        var (main, model) = await OpenAsync(directory, "replace-preview.json", enabledFirst: true);
        var list = model.Lists.Lists.Single(item => item.Name == "openai-work");
        var window = new RoutingListReplaceWindow(model, list);
        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var hosts = (TextBox)window.FindName("HostsBox");
            var check = (Button)window.FindName("CheckButton");
            hosts.Text = "preview.example";
            check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (!Equals(check.Content, "Заменить состав"))
                throw new InvalidOperationException("first replace click did not build a preview");
            hosts.Text = "changed.example";
            if (!Equals(check.Content, "Проверить замену"))
                throw new InvalidOperationException("editing the composition did not invalidate the preview");
            check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (!list.Domains.SequenceEqual(new[] { "openai.com" }))
                throw new InvalidOperationException("edited composition was applied without a fresh preview");
        }
        finally { window.Close(); main.Close(); }
    }

    private static async Task CheckEditRetryAsync(string directory)
    {
        var (main, model) = await OpenAsync(directory, "edit-retry.json", enabledFirst: true, enableDraft: true);
        var list = model.Lists.Lists.Single(item => item.Name == "openai-work");
        var window = new RoutingListWindow(model, list.Id);
        try
        {
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var rules = (ListBox)window.FindName("RuleList");
            rules.SelectedIndex = 0;
            bool promptSeen = false;
            bool conflictClicked = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) =>
            {
                if (!promptSeen)
                {
                    var prompt = Application.Current.Windows.OfType<Window>()
                        .FirstOrDefault(candidate => candidate != window && candidate.Title == "Изменить правило");
                    if (prompt == null) return;
                    var box = FindAll<TextBox>(prompt).FirstOrDefault();
                    var save = FindButton(prompt, "Сохранить");
                    if (box == null || save == null) return;
                    box.Text = "draft.exe";
                    promptSeen = true;
                    save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    return;
                }
                var dialog = Application.Current.Windows.OfType<Window>()
                    .FirstOrDefault(candidate => candidate != window && candidate.Title == "Состав не сохранён");
                if (dialog == null) return;
                var remove = FindButton(dialog, "Убрать совпадающие элементы");
                if (remove == null) return;
                conflictClicked = true;
                timer.Stop();
                remove.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            };
            timer.Start();
            try
            {
                rules.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = Control.MouseDoubleClickEvent,
                });
            }
            finally { timer.Stop(); }
            if (!promptSeen || !conflictClicked)
                throw new InvalidOperationException("edit conflict dialog did not open");
            if (!list.Apps.Contains("chatgpt.exe") || list.Apps.Contains("draft.exe"))
                throw new InvalidOperationException("edit retry removed the old rule or kept the conflicting one");
            string status = ((TextBlock)window.FindName("StatusText")).Text;
            if (!status.Contains("Ничего не добавлено", StringComparison.Ordinal))
                throw new InvalidOperationException($"edit retry did not run or did not report skipped values: {status}");
        }
        finally { window.Close(); main.Close(); }
    }

    private static async Task CheckServerFixAsync(string directory)
    {
        // Disable the other list: the server chosen in the real ComboBox must survive.
        await ServerConflictScenarioAsync(directory, "server-disable.json", "Выключить", (model, a, b, target) =>
        {
            if (a.Server != target || b.Enabled)
                throw new InvalidOperationException("disable-other lost the selected server");
        });

        // Move to the other list's server: the action's target is the other server.
        await ServerConflictScenarioAsync(directory, "server-move.json", "Сменить сервер", (model, a, b, target) =>
        {
            if (a.Server != "vpn:" + new string('b', 32) || !b.Enabled)
                throw new InvalidOperationException("move-server did not apply the other server");
        });

        // Remove exact common entries: the chosen server must survive and the overlap must disappear.
        await ServerConflictScenarioAsync(directory, "server-remove.json", "Убрать", (model, a, b, target) =>
        {
            if (a.Server != target || !b.Enabled || a.Apps.Contains("chatgpt.exe"))
                throw new InvalidOperationException("remove-common did not keep the chosen server or entries");
        });
    }

    private static async Task ServerConflictScenarioAsync(string directory, string file, string actionButton,
        Action<MainViewModel, MIGA_Agent.Models.RouteList, MIGA_Agent.Models.RouteList, string> assert)
    {
        var (main, model, panel, combo) = await OpenServerConflictAsync(directory, file);
        try
        {
            var a = model.Lists.Lists.Single(item => item.Name == "openai-work");
            var b = model.Lists.Lists.Single(item => item.Name == "openai-draft");
            string target = "vpn:" + new string('c', 32);
            var choice = combo.Items.Cast<ListsPanel.ServerChoice>().Single(item => item.Key == target);
            bool clicked = RunWithDialog(main, "Список нельзя переключить", actionButton, () => combo.SelectedItem = choice);
            if (!clicked) throw new InvalidOperationException($"{file}: server conflict dialog did not open");
            assert(model, model.Lists.Lists.Single(item => item.Id == a.Id),
                model.Lists.Lists.Single(item => item.Id == b.Id), target);
        }
        finally { main.Close(); }
    }

    private static async Task<(MainWindow Window, MainViewModel Model, ListsPanel Panel, ComboBox Combo)>
        OpenServerConflictAsync(string directory, string file)
    {
        var (window, model) = await OpenAsync(directory, file, enabledFirst: true);
        var b = model.Lists.Lists.Single(item => item.Name == "openai-draft");
        b.Enabled = true; // direct draft state used only to produce the conflict in the dialog
        b.Apps.Clear();
        b.Apps.Add("chatgpt.exe");
        var panel = (ListsPanel)window.FindName("ListsPanel");
        var rows = (ItemsControl)panel.FindName("RowsControl");
        var row = rows.Items.Cast<ListsPanel.ListRow>().Single(item => item.Name == "openai-work");
        var container = (DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(row);
        var combo = FindAll<ComboBox>(container).First(item => item.IsEditable);
        return (window, model, panel, combo);
    }

    private static bool RunWithDialog(Window owner, string title, string buttonText, Action action)
    {
        bool clicked = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<Window>()
                .FirstOrDefault(candidate => candidate != owner && candidate.Title == title);
            if (dialog == null) return;
            var button = FindButton(dialog, buttonText);
            if (button == null) return;
            clicked = true;
            timer.Stop();
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        };
        timer.Start();
        try { action(); }
        finally { timer.Stop(); }
        return clicked;
    }

    private static Button? FindButton(DependencyObject parent, string text)
    {
        foreach (var button in FindAll<Button>(parent))
        {
            string? label = button.Content switch
            {
                string value => value,
                TextBlock block => block.Text,
                _ => null,
            };
            if (label?.Contains(text, StringComparison.Ordinal) == true) return button;
        }
        return null;
    }

    private static IReadOnlyList<ListsPanel.ListRow> Rows(ListsPanel panel) =>
        ((ItemsControl)panel.FindName("RowsControl")).Items.Cast<ListsPanel.ListRow>().ToArray();

    private static string IdOf(MainViewModel model, string name) =>
        model.Lists.Lists.Single(list => list.Name == name).Id;

    private static ToggleButton Toggle(ListsPanel panel, string name)
    {
        var rows = (ItemsControl)panel.FindName("RowsControl");
        var row = rows.Items.Cast<ListsPanel.ListRow>().Single(item => item.Name == name);
        var container = (DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(row);
        return FindAll<ToggleButton>(container).FirstOrDefault(toggle =>
            Equals(toggle.Content, "Включить") || Equals(toggle.Content, "Выключить"))
            ?? throw new InvalidOperationException($"toggle not found for {name}");
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) yield break;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in FindAll<T>(child)) yield return nested;
        }
    }

    private static IDialogService SilentDialog()
    {
        var proxy = DispatchProxy.Create<IDialogService, SilentProxy>();
        return proxy;
    }

    private static void EnsureResources()
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        if (!resources.Any(item => item.Source?.OriginalString.Contains("PresentationFramework.Fluent") == true))
            resources.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.xaml"),
            });
        if (!resources.Any(item => item.Source?.OriginalString.Contains("TabPages") == true))
            resources.Add(new ResourceDictionary { Source = new Uri("/MIGA;component/Views/TabPages.xaml", UriKind.Relative) });
    }

    private sealed class SilentService : ILocalServiceManager
    {
        public ServiceControllerStatus? GetStatus() => null;
        public void Start() { }
        public void Stop() { }
        public void ReloadConfig() { }
        public Task ReloadAndWaitForAppliedConfigurationAsync(string configPath, string revision, CancellationToken token) =>
            Task.CompletedTask;
    }

    public class SilentProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.ReturnType switch
        {
            _ when targetMethod?.ReturnType == typeof(bool) => false,
            _ when targetMethod?.ReturnType == typeof(string) => null,
            _ when targetMethod?.ReturnType == typeof(UnsavedChangesDecision) => UnsavedChangesDecision.Cancel,
            _ => null,
        };
    }
}
