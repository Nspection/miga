using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent.Views;

/// <summary>W3–W5, W8, W10: the draft list library, edited only through the row.</summary>
public partial class ListsPanel : UserControl
{
    private readonly ObservableCollection<ListRow> _rows = new();
    private MainViewModel? _model;
    private bool _updating;
    private bool _filtering;

    internal IDialogService? Dialogs { get; set; }
    internal event Action? AddServerRequested;

    public ListsPanel()
    {
        InitializeComponent();
        RowsControl.ItemsSource = _rows;
        Loaded += (_, _) => Refresh();
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) Refresh(); };
    }

    internal void Attach(MainViewModel model)
    {
        if (_model != null)
        {
            _model.PropertyChanged -= ModelChanged;
            _model.Lists.PropertyChanged -= ListsChanged;
            _model.Lists.Changed -= Refresh;
        }
        _model = model;
        _model.PropertyChanged += ModelChanged;
        _model.Lists.PropertyChanged += ListsChanged;
        _model.Lists.Changed += Refresh;
        Refresh();
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SavedClientProfiles) or nameof(MainViewModel.CanInteractWithConfiguration))
            Refresh();
    }

    private void ListsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Refresh();

    internal void Refresh()
    {
        if (_model == null || RowsControl == null) return;
        var draft = _model.Lists.Draft;
        _updating = true;
        try
        {
            _rows.Clear();
            var rows = _model.SavedClientProfiles.Where(tab => !tab.RequiresInvitation).ToArray();
            var options = rows.Select(tab => new ServerChoice(ListServerKey.Of(tab.ToServerEntry()),
                tab.DisplayName)).ToList();
            options.Add(new ServerChoice("", "+ Добавить сервер…", IsAdd: true));
            if (draft != null)
            {
                var applied = _model.Lists.Applied;
                foreach (var list in draft.Lists)
                {
                    _rows.Add(new ListRow(list, options, applied?.Lists.FirstOrDefault(candidate => candidate.Id == list.Id),
                        rows));
                }
            }
            EmptyPanel.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PendingStrip.Visibility = _rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            int active = _rows.Count(row => row.Status == "Действует");
            CountText.Text = _rows.Count == 0 ? "" :
                $"{_rows.Count} {Plural(_rows.Count, "список", "списка", "списков")} · {active} действует";
            bool pending = HasRoutingChanges(draft, _model.Lists.Applied, rows.Select(tab => tab.ToServerEntry()).ToArray());
            PendingText.Text = pending ? "Есть неприменённые изменения" : "Применено";
            PendingStrip.Background = pending
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xF7, 0xE8))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEA, 0xF6, 0xF1));
            PendingStrip.BorderBrush = pending
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xD4, 0xA9))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC7, 0xE2, 0xD6));
            PendingText.Foreground = pending
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7A, 0x4E, 0x00))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x11, 0x60, 0x3D));
            ApplyButton.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _updating = false;
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_model?.ApplyConfigurationCommand.CanExecute(null) == true)
            _model.ApplyConfigurationCommand.Execute(null);
    }

    private void NewList_Click(object sender, RoutedEventArgs e)
    {
        if (_model == null || Dialogs == null) return;
        string? name = Dialogs.ShowInputDialog("Название списка", "Новый список");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            _model.Lists.CreateList(name);
            Refresh();
        }
        catch (Exception ex) { Dialogs.ShowError(ex.Message, "Список"); }
    }

    private void OpenList_Click(object sender, RoutedEventArgs e)
    {
        if (_model == null || (sender as FrameworkElement)?.DataContext is not ListRow row) return;
        new RoutingListWindow(_model, row.List.Id) { Owner = Window.GetWindow(this) }.ShowDialog();
        Refresh();
    }

    private void RowMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_model == null || Dialogs == null || sender is not Button button || button.DataContext is not ListRow row) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("Добавить элементы…", () => OpenEntries(row)));
        menu.Items.Add(Item("Редактировать список…", () => OpenReplace(row)));
        menu.Items.Add(Item("Очистить список", () => ClearList(row)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Переименовать…", () => Rename(row)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Удалить список…", () => Delete(row), "Правила исчезнут, сервер останется"));
        menu.IsOpen = true;
    }

    /// <summary>W10: confirmation belongs to the menu command; cancel must not touch the draft.</summary>
    private void ClearList(ListRow row)
    {
        if (_model == null) return;
        if (!ListsDialogs.ConfirmClear(Window.GetWindow(this), row.List)) return;
        _model.Lists.Clear(row.List.Id);
        Refresh();
    }

    private MenuItem Item(string header, Action action, string? tooltip = null)
    {
        var item = new MenuItem { Header = header, ToolTip = tooltip };
        item.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception ex) { Dialogs?.ShowError(ex.Message, "Список"); }
        };
        return item;
    }

    private void OpenEntries(ListRow row)
    {
        if (_model == null) return;
        new RoutingListWindow(_model, row.List.Id) { Owner = Window.GetWindow(this) }.ShowDialog();
        Refresh();
    }

    private void OpenReplace(ListRow row)
    {
        if (_model == null) return;
        new RoutingListReplaceWindow(_model, row.List) { Owner = Window.GetWindow(this) }.ShowDialog();
        Refresh();
    }

    private void Rename(ListRow row)
    {
        if (_model == null || Dialogs == null) return;
        string? name = Dialogs.ShowInputDialog("Название списка", "Переименовать список", row.List.Name);
        if (string.IsNullOrWhiteSpace(name) || name == row.List.Name) return;
        _model.Lists.Rename(row.List.Id, name);
        Refresh();
    }

    private void Delete(ListRow row)
    {
        if (_model == null || Dialogs == null) return;
        if (!ListsDialogs.ConfirmDelete(Window.GetWindow(this), _model, row.List)) return;
        _model.Lists.Delete(row.List.Id);
        Refresh();
    }

    private void EnabledToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_model == null || sender is not ToggleButton { DataContext: ListRow row } toggle) return;
        bool enabled = toggle.IsChecked == true;
        if (enabled == row.List.Enabled) return;
        var conflicts = _model.Lists.SetListEnabled(row.List.Id, enabled, Rows());
        if (conflicts.Count > 0)
            ListsDialogs.ResolveConflict(Window.GetWindow(this), _model, row.List.Id, conflicts, "enable", Rows());
        Refresh();
    }

    private void ServerCombo_Loaded(object sender, RoutedEventArgs e)
    {
        if (_model == null || sender is not ComboBox combo || combo.DataContext is not ListRow row) return;
        combo.ItemsSource = row.ServerOptions;
        _updating = true;
        combo.SelectedItem = row.ServerOptions.FirstOrDefault(option => option.Key == row.List.Server);
        combo.Text = row.ServerDisplay;
        _updating = false;
        combo.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => FilterServer(combo, row)));
    }

    private void ServerCombo_DropDownOpened(object sender, EventArgs e)
    {
        if (sender is not ComboBox combo || combo.DataContext is not ListRow row) return;
        if (combo.Text != row.ServerDisplay)
            FilterServer(combo, row);
        else
        {
            _filtering = true;
            combo.ItemsSource = row.ServerOptions;
            _filtering = false;
        }
    }

    private void FilterServer(ComboBox combo, ListRow row)
    {
        if (_model == null || _filtering || !combo.IsDropDownOpen) return;
        string query = (combo.Text ?? "").Trim();
        if (query == row.ServerDisplay) return;
        var filtered = row.ServerOptions
            .Where(option => option.IsAdd || option.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _filtering = true;
        combo.ItemsSource = filtered;
        combo.Text = query;
        _filtering = false;
    }

    private void ServerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_model == null || _updating || _filtering || sender is not ComboBox combo ||
            combo.DataContext is not ListRow row || combo.SelectedItem is not ServerChoice choice) return;
        if (choice.IsAdd)
        {
            AddServerRequested?.Invoke();
            _updating = true;
            combo.SelectedItem = row.ServerOptions.FirstOrDefault(option => option.Key == row.List.Server);
            combo.Text = row.ServerDisplay;
            _updating = false;
            return;
        }
        if (choice.Key == row.List.Server) return;
        var conflicts = _model.Lists.SetListServer(row.List.Id, choice.Key, Rows());
        if (conflicts.Count > 0)
        {
            var fixes = new List<RoutingListsViewModel.ServerFix>();
            while (conflicts.Count > 0)
            {
                bool chosen = false;
                IReadOnlyList<ListConflict>? remaining = null;
                ListsDialogs.ResolveConflict(Window.GetWindow(this), _model, row.List.Id, conflicts, "server", Rows(),
                    onServerFix: fix =>
                    {
                        fixes.Add(fix);
                        remaining = _model.Lists.ResolveServerChange(row.List.Id, choice.Key, fixes, Rows());
                        chosen = true;
                        return remaining;
                    });
                if (!chosen || remaining == null || remaining.Count == 0) break;
                conflicts = remaining;
            }
        }
        Refresh();
    }

    private IReadOnlyList<ServerEntry> Rows() =>
        _model?.SavedClientProfiles.Select(tab => tab.ToServerEntry()).ToArray() ?? Array.Empty<ServerEntry>();

    private static bool HasRoutingChanges(RoutingListsDocument? draft, RoutingListsDocument? applied,
        IReadOnlyList<ServerEntry> rows)
    {
        if (applied == null) return false;
        if (draft == null) return true;
        var left = Contributions(draft, rows);
        var right = Contributions(applied, rows);
        if (left.Count != right.Count || left.Keys.Any(key => !right.ContainsKey(key))) return true;
        return left.Any(pair => !SameContribution(pair.Value, right[pair.Key]));
    }

    private static Dictionary<string, RouteList> Contributions(RoutingListsDocument? document,
        IReadOnlyList<ServerEntry> rows) =>
        document == null
            ? new Dictionary<string, RouteList>()
            : document.Lists.Where(list => list.Enabled && list.Server != null &&
                    rows.Any(row => ListServerKey.Matches(row, list.Server)))
                .ToDictionary(list => list.Id, RoutingListsCompiler.Contribution);

    private static bool SameContribution(RouteList? left, RouteList? right)
    {
        if (left == null || right == null) return left == right;
        var a = RoutingListsCompiler.Contribution(left);
        var b = RoutingListsCompiler.Contribution(right);
        if (!a.Enabled && !b.Enabled) return true;
        return a.Enabled == b.Enabled && a.Server == b.Server &&
            a.Apps.SequenceEqual(b.Apps, StringComparer.OrdinalIgnoreCase) &&
            a.Ipv4.SequenceEqual(b.Ipv4, StringComparer.Ordinal) &&
            a.Domains.SequenceEqual(b.Domains, StringComparer.Ordinal);
    }

    private static bool Pending(RouteList list, RouteList? applied, IReadOnlyList<ServerEntry> rows) =>
        applied != null && !SameContribution(Effective(list, rows), Effective(applied, rows));

    private static RouteList? Effective(RouteList? list, IReadOnlyList<ServerEntry> rows) =>
        list is not { Enabled: true, Server: { } server } || !rows.Any(row => ListServerKey.Matches(row, server))
            ? null : RoutingListsCompiler.Contribution(list);

    private static string Plural(int count, string one, string few, string many)
    {
        int mod100 = count % 100, mod10 = count % 10;
        return mod100 is >= 11 and <= 14 ? many : mod10 == 1 ? one : mod10 is >= 2 and <= 4 ? few : many;
    }

    public sealed class ServerChoice(string key, string name, bool IsAdd = false)
    {
        public string Key { get; } = key;
        public string Name { get; } = name;
        public bool IsAdd { get; } = IsAdd;
    }

    public sealed class ListRow
    {
        public ListRow(RouteList list, IReadOnlyList<ServerChoice> options, RouteList? applied,
            IReadOnlyList<ServerTabViewModel> profiles)
        {
            List = list;
            ServerOptions = options;
            Pending = ListsPanel.Pending(list, applied, profiles.Select(tab => tab.ToServerEntry()).ToArray());
            var profile = list.Server == null ? null : profiles.FirstOrDefault(tab =>
                !tab.RequiresInvitation && ListServerKey.Of(tab.ToServerEntry()) == list.Server);
            ServerDisplay = list.Server == null ? "Сервер не выбран" : profile?.DisplayName ?? "Сервер недоступен";
            Status = list.Server == null ? "Нет сервера" : profile == null ? "Сервер недоступен" :
                list.Enabled ? "Действует" : "Черновик";
            StatusDetail = "";
            Composition = $"{list.Domains.Count} {Plural(list.Domains.Count, "домен", "домена", "доменов")} · " +
                $"{list.Ipv4.Count + list.Ipv6.Count} {Plural(list.Ipv4.Count + list.Ipv6.Count, "адрес", "адреса", "адресов")} · " +
                $"{list.Apps.Count} {Plural(list.Apps.Count, "приложение", "приложения", "приложений")}";
        }

        public RouteList List { get; }
        public IReadOnlyList<ServerChoice> ServerOptions { get; }
        public string Name => List.Name;
        public string ServerDisplay { get; }
        public string Composition { get; }
        public string Status { get; }
        public string StatusDetail { get; }
        public bool Pending { get; }
        public bool IsEnabled => List.Enabled;
        public string ToggleLabel => List.Enabled ? "Выключить" : "Включить";
        public bool CanToggle => List.Server != null && Status != "Сервер недоступен";
    }
}
