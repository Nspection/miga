using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent.Views;

/// <summary>W6: one composition form for apps, domains and addresses.</summary>
public partial class RoutingListWindow : Window
{
    private readonly MainViewModel _model;
    private readonly string _listId;
    private RedirectKind _kind = RedirectKind.Process;
    private RuleRow[] _visible = [];
    private EntryItem[] _all = [];

    internal RoutingListWindow(MainViewModel model, string listId)
    {
        _model = model;
        _listId = listId;
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    private RouteList List => _model.Lists.Find(_listId) ?? throw new InvalidOperationException("Список не найден");

    private IReadOnlyList<ServerEntry> Rows() =>
        _model.SavedClientProfiles.Select(tab => tab.ToServerEntry()).ToArray();

    private void Refresh()
    {
        var list = List;
        TitleText.Text = $"Состав списка «{list.Name}»";
        var profile = ListServerKey.Find(_model, list.Server);
        StateText.Text = list.Server == null ? "Нет сервера" : profile == null ? "Сервер недоступен" :
            list.Enabled ? "Действует" : "Черновик";
        ServerText.Text = list.Server == null ? "Сервер не выбран" : profile?.DisplayName ?? "Сервер недоступен";
        AppsTab.Content = $"Приложения ({list.Apps.Count})";
        DomainsTab.Content = $"Домены ({list.Domains.Count})";
        AddressesTab.Content = $"Адреса ({list.Ipv4.Count + list.Ipv6.Count})";
        _all = Values(list).ToArray();
        AddTitle.Text = _kind == RedirectKind.Process ? "Добавить приложения" : _kind == RedirectKind.Domain ? "Добавить домены" : "Добавить адреса";
        AddHelp.Text = _kind switch
        {
            RedirectKind.Process => "Введите имя EXE, например browser.exe. Для списка используйте отдельные строки.",
            RedirectKind.Domain => "Домен, *.example.org — по одному в строке. Дубли между списками допустимы — проверим при включении.",
            _ => "IPv4, CIDR или диапазон — по одному в строке. Дубли между списками допустимы — проверим при включении.",
        };
        ProcessButton.Visibility = BrowseButton.Visibility = _kind == RedirectKind.Process ? Visibility.Visible : Visibility.Collapsed;
        AssignedButton.Visibility = Visibility.Visible;
        Filter();
    }

    private IEnumerable<EntryItem> Values(RouteList list) => _kind switch
    {
        RedirectKind.Process => list.Apps.Select(value => new EntryItem(value)),
        RedirectKind.Domain => list.Domains.Select(value => new EntryItem(value)),
        _ => list.Ipv4.Select(value => new EntryItem(value))
            .Concat(list.Ipv6.Select(value => new EntryItem(value, IsIpv6: true))),
    };

    private void Filter()
    {
        var selected = _visible.Where(row => row.Selected).Select(row => row.Raw).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _visible = _all.Where(item => item.Value.Contains(FindBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(item => new RuleRow(item) { Selected = selected.Contains(item.Value) }).ToArray();
        RuleList.ItemsSource = _visible;
        RefreshControls();
    }

    private void RefreshControls()
    {
        int selected = _visible.Count(row => row.Selected);
        RuleCount.Text = $"Правила · в списке {_all.Length}, выбрано {selected}";
        DeleteAllButton.Content = $"Удалить все ({_all.Length})";
        DeleteAllButton.IsEnabled = _all.Length > 0;
        AddButton.IsEnabled = !string.IsNullOrWhiteSpace(AddBox.Text);
        PreviewText.Text = string.IsNullOrWhiteSpace(AddBox.Text) ? "" : $"Добавятся {Lines().Length}" +
            (_kind == RedirectKind.Process ? " · имена EXE нормализуются" : " · повторы будут объединены");
    }

    private string[] Lines() => AddBox.Text.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void AddBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshControls();
    private void FindBox_TextChanged(object sender, TextChangedEventArgs e) => Filter();
    private void RuleSelected_Click(object sender, RoutedEventArgs e) => RefreshControls();

    private void Category_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out RedirectKind kind)) return;
        _kind = kind;
        FindBox.Clear();
        AddBox.Clear();
        Refresh();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _visible) row.Selected = true;
        RuleList.Items.Refresh();
        RefreshControls();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _visible) row.Selected = false;
        RuleList.Items.Refresh();
        RefreshControls();
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var rows = _visible.Where(row => row.Selected).ToArray();
        if (rows.Length == 0) return;
        var ipv6 = rows.Where(row => row.IsIpv6).Select(row => row.Raw).ToArray();
        var ipv4 = rows.Where(row => !row.IsIpv6).Select(row => row.Raw).ToArray();
        if (ipv4.Length > 0) _model.Lists.RemoveEntries(_listId, _kind, ipv4);
        if (ipv6.Length > 0) _model.Lists.RemoveIpv6(_listId, ipv6);
        Refresh();
    }

    private void DeleteAll_Click(object sender, RoutedEventArgs e)
    {
        if (_all.Length == 0) return;
        _model.Lists.ClearEntries(_listId, _kind);
        Refresh();
    }

    private void Add_Click(object sender, RoutedEventArgs e) => AddValues(Lines());

    private void AddValues(IEnumerable<string> values)
    {
        var items = values.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).ToArray();
        if (items.Length == 0) return;
        try
        {
            var conflicts = _model.Lists.SaveEntries(_listId, _kind, items, Rows());
            if (conflicts.Count > 0)
            {
                StatusText.Text = "Состав не сохранён.";
                ListsDialogs.ResolveConflict(this, _model, _listId, conflicts, "edit", Rows(),
                    onCompositionRetry: () => RetrySkipping(items));
            }
            else
            {
                AddBox.Clear();
                StatusText.Text = "Изменения сохранены в черновике.";
            }
            Refresh();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void RetrySkipping(string[] items)
    {
        try
        {
            int before = Values(List).Count();
            var remaining = _model.Lists.SaveEntries(_listId, _kind, items, Rows(), skipConflicting: true);
            int added = Values(List).Count() - before;
            if (remaining.Count > 0)
            {
                StatusText.Text = "Состав не сохранён: остались пересечения.";
            }
            else if (added == 0)
            {
                StatusText.Text = "Все элементы уже есть в других списках. Ничего не добавлено.";
            }
            else
            {
                AddBox.Clear();
                StatusText.Text = $"Добавлено {added}, совпадающие пропущены.";
            }
            Refresh();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void RuleList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RuleList.SelectedItem is not RuleRow row) return;
        string? edited = PromptValue("Изменить правило", row.Raw);
        if (edited == null || edited.Trim() == row.Raw) return;
        edited = edited.Trim();
        try
        {
            if (row.IsIpv6)
            {
                string? oldIpv6 = RoutingRuleInput.NormalizeIpv6(row.Raw);
                string? newIpv6 = RoutingRuleInput.NormalizeIpv6(edited);
                if (oldIpv6 == null || newIpv6 == null) throw new InvalidDataException("Неверный формат IPv6.");
                if (oldIpv6 == newIpv6) return;
                _model.Lists.ReplaceIpv6(_listId, row.Raw, edited);
            }
            else
            {
                string? oldNormalized = RoutingRuleInput.Normalize(_kind, row.Raw);
                string? newNormalized = RoutingRuleInput.Normalize(_kind, edited);
                if (oldNormalized == null || newNormalized == null)
                    throw new InvalidDataException("Неверный формат правила.");
                if (oldNormalized == newNormalized) return;
                var conflicts = _model.Lists.SaveEntries(_listId, _kind, new[] { edited }, Rows());
                if (conflicts.Count > 0)
                {
                    StatusText.Text = "Состав не сохранён.";
                    ListsDialogs.ResolveConflict(this, _model, _listId, conflicts, "edit", Rows(),
                        onCompositionRetry: () => RetryEdit(row.Raw, edited));
                    return;
                }
                _model.Lists.RemoveEntries(_listId, _kind, new[] { row.Raw });
            }
            Refresh();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void RetryEdit(string oldValue, string newValue)
    {
        try
        {
            var remaining = _model.Lists.SaveEntries(_listId, _kind, new[] { newValue }, Rows(), skipConflicting: true);
            if (remaining.Count > 0)
            {
                StatusText.Text = "Состав не сохранён: остались пересечения.";
                return;
            }
            string? target = RoutingRuleInput.Normalize(_kind, newValue);
            bool present = target != null && Values(List).Any(item =>
                RoutingRuleInput.Normalize(_kind, item.Value) == target);
            if (present)
            {
                _model.Lists.RemoveEntries(_listId, _kind, new[] { oldValue });
                StatusText.Text = "Изменения сохранены в черновике.";
            }
            else
            {
                StatusText.Text = "Все элементы уже есть в других списках. Ничего не добавлено.";
            }
            Refresh();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private string? PromptValue(string title, string value)
    {
        var window = new Window
        {
            Title = title, Owner = this, Width = 480, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
        };
        var box = new TextBox { Text = value, Margin = new Thickness(12), MinWidth = 400 };
        var ok = new Button { Content = "Сохранить", MinWidth = 80, IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Отмена", MinWidth = 80, IsCancel = true };
        ok.Click += (_, _) => { window.DialogResult = true; window.Close(); };
        cancel.Click += (_, _) => { window.DialogResult = false; window.Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 0, 12, 12) };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var panel = new StackPanel();
        panel.Children.Add(box); panel.Children.Add(buttons);
        window.Content = panel;
        return window.ShowDialog() == true ? box.Text : null;
    }

    private void Process_Click(object sender, RoutedEventArgs e)
    {
        string[] names;
        try
        {
            names = System.Diagnostics.Process.GetProcesses()
                .Select(process => process.ProcessName + ".exe")
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Не удалось прочитать процессы: {ex.Message}";
            return;
        }
        var picked = PickValues("Процессы и приложения", names);
        if (picked.Length > 0) AddValues(picked);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбрать .exe", Filter = "Программы Windows (*.exe)|*.exe", Multiselect = true,
        };
        if (dialog.ShowDialog(this) == true)
            AddValues(dialog.FileNames.Select(System.IO.Path.GetFileName).OfType<string>());
    }

    private void Assigned_Click(object sender, RoutedEventArgs e)
    {
        var values = _model.SavedClientProfiles
            .SelectMany(tab => _kind switch
            {
                RedirectKind.Process => tab.RedirectProcesses.Select(item => item.Value),
                RedirectKind.Domain => tab.RedirectDomains.Select(item => item.Value),
                _ => tab.RedirectIps.Select(item => item.Value),
            })
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        var picked = PickValues("Выбрать из назначенных", values);
        if (picked.Length > 0) AddValues(picked);
    }

    private string[] PickValues(string title, IReadOnlyList<string> values)
    {
        var window = new Window
        {
            Title = title, Owner = this, Width = 520, Height = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, ResizeMode = ResizeMode.CanResize,
        };
        var rows = values.Select(value => new PickRow(value)).ToArray();
        var list = new ListBox { Margin = new Thickness(12), ItemsSource = rows };
        // Build the template in code: a CheckBox bound to Value/Selected.
        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetBinding(CheckBox.ContentProperty, new System.Windows.Data.Binding(nameof(PickRow.Value)));
        check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            new System.Windows.Data.Binding(nameof(PickRow.Selected)) { Mode = System.Windows.Data.BindingMode.TwoWay });
        list.ItemTemplate = new DataTemplate { VisualTree = check };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12) };
        var ok = new Button { Content = "Добавить", MinWidth = 80, IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
        ok.Click += (_, _) => { window.DialogResult = true; window.Close(); };
        var cancel = new Button { Content = "Отмена", MinWidth = 80, IsCancel = true };
        cancel.Click += (_, _) => { window.DialogResult = false; window.Close(); };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(list, 0); Grid.SetRow(buttons, 1);
        grid.Children.Add(list); grid.Children.Add(buttons);
        window.Content = grid;
        return window.ShowDialog() == true ? rows.Where(row => row.Selected).Select(row => row.Value).ToArray() : [];
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    public sealed class RuleRow(EntryItem item)
    {
        public string Raw => item.Value;
        public bool IsIpv6 => item.IsIpv6;
        public string Value => item.IsIpv6 ? "IPv6 · " + item.Value : item.Value;
        public bool Selected { get; set; }
    }

    public sealed class EntryItem(string value, bool IsIpv6 = false)
    {
        public string Value { get; } = value;
        public bool IsIpv6 { get; } = IsIpv6;
    }

    public sealed class PickRow(string value)
    {
        public string Value { get; } = value;
        public bool Selected { get; set; }
    }
}
