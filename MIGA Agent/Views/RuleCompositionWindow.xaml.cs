using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using MIGA_Agent.Models;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent.Views;

public partial class RuleCompositionWindow : Window
{
    private static readonly StringComparer Compare = StringComparer.OrdinalIgnoreCase;
    private readonly RuleList original;
    private readonly string[][] fields;
    private readonly Dictionary<string, string> owners;
    private readonly HashSet<string> selected = new(Compare);
    private readonly HashSet<string> existing = new(Compare);
    private readonly Func<RuleList, bool>? save;
    private readonly Func<bool>? delete;
    private readonly bool picker;
    private bool done;
    private int tab;
    private string[] preview = [];
    private string[] files = [];
    private Row[] found = [];
    private ExeAvatar.Catalog? catalog;

    internal RuleCompositionWindow(RuleList list, string assignment, Dictionary<string, string> usage,
        Func<RuleList, bool>? store = null, Func<bool>? remove = null)
    {
        original = list;
        owners = usage;
        fields = [list.Apps, list.Domains, list.Ips];
        save = store;
        delete = remove;
        picker = store == null;
        InitializeComponent();
        Title = picker ? "Выбор приложений" : remove == null ? "Создать список" : "Изменить список";
        ListName.Text = list.Name;
        if (list.InactiveIpv6 is { Length: > 0 } ipv6)
            assignment += $" · IPv6 выключены ({ipv6.Length})";
        Assignment.Text = (list.Source == null ? "" : $"Каталог v{list.Version} · ") + assignment;
        Assignment.ToolTip = Assignment.Text;
        DeleteList.Visibility = remove == null ? Visibility.Collapsed : Visibility.Visible;
        if (picker)
        {
            existing.UnionWith(list.Apps);
            ListName.Visibility = Assignment.Visibility = Header.Children[0].Visibility = Visibility.Collapsed;
            Tabs.Items.RemoveAt(2);
            ((TabItem)Tabs.Items[0]).Header = "Запущенные";
            ((TabItem)Tabs.Items[1]).Header = "Установленные";
            Choose.Content = "Проводник…";
            Clear.Visibility = Input.Visibility = Trash.Visibility = Visibility.Collapsed;
        }
        Refresh();
        Loaded += async (_, _) =>
        {
            catalog = await ExeAvatar.Load();
            if (IsVisible && picker) Refresh();
        };
    }

    private sealed class Row(string value, string detail, bool enabled, bool picker) : ObservableObject
    {
        public string Value => value;
        public string Detail => detail;
        public bool Enabled => enabled;
        public Visibility DetailVisible => detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DeleteVisible => picker ? Visibility.Collapsed : Visibility.Visible;
        public string DeleteHint => "Удалить " + value;
        public bool Selected { get; set => SetProperty(ref field, value); }
    }

    private void CategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Rows == null || Tabs.SelectedIndex < 0) return;
        tab = Tabs.SelectedIndex;
        if (!picker) selected.Clear();
        Search.Clear();
        Refresh();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Rows != null) Refresh();
    }

    private void Refresh()
    {
        if (!picker)
        {
            string[] names = ["Приложения", "Домены", "IP"];
            for (int i = 0; i < fields.Length; i++)
                ((TabItem)Tabs.Items[i]).Header = $"{names[i]} · {fields[i].Length}";
            Choose.Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
            Clear.IsEnabled = fields[tab].Length > 0;
        }
        SearchTitle.Text = picker || tab == 0 ? "Поиск по имени или EXE" : "Поиск";
        var values = picker ? (tab == 0 ? catalog?.Running : catalog?.Installed) ?? [] : fields[tab];
        if (picker) values = values.Union(files, Compare).Order(Compare).ToArray();
        var query = Search.Text.Trim();
        found = values.Where(v => v.Contains(query, StringComparison.OrdinalIgnoreCase)).Select(value =>
        {
            bool included = existing.Contains(value);
            var detail = picker || tab == 0 ? owners.GetValueOrDefault(value, "") : "";
            if (included) detail = ("Уже в списке\n" + detail).Trim();
            return new Row(value, detail, !included, picker) { Selected = included || selected.Contains(value) };
        }).ToArray();
        Rows.ItemsSource = found;
        Empty.Text = picker && catalog == null ? "Загрузка приложений…" : "Ничего не найдено";
        Empty.Visibility = found.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        int count = found.Count(r => r.Enabled);
        int visible = found.Count(r => r.Enabled && r.Selected);
        All.IsChecked = visible == count && count != 0;
        All.IsEnabled = count != 0;
        All.Content = $"Все ({count})";
        int hidden = selected.Count - visible;
        Count.Text = selected.Count == 0 ? "" : $"Выбрано {selected.Count}" + (hidden > 0 ? $" · скрыто {hidden}" : "");
        Actions.Visibility = selected.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!picker) return;
        Save.Content = $"Добавить ({selected.Count})";
        Error.Text = existing.Count + selected.Count > 10000 ? "Допустимо до 10 000 приложений" : "";
        Save.IsEnabled = selected.Count > 0 && Error.Text == "";
    }

    private void Toggle(object sender, RoutedEventArgs e)
    {
        var row = (Row)((CheckBox)sender).DataContext;
        if (row.Selected) selected.Add(row.Value); else selected.Remove(row.Value);
        UpdateSelection();
    }

    private void AllClicked(object sender, RoutedEventArgs e)
    {
        foreach (var row in found.Where(r => r.Enabled))
        {
            row.Selected = All.IsChecked == true;
            if (row.Selected) selected.Add(row.Value); else selected.Remove(row.Value);
        }
        UpdateSelection();
    }

    private void ResetClicked(object sender, RoutedEventArgs e) { selected.Clear(); Refresh(); }
    private void DeleteSelected(object sender, RoutedEventArgs e) => Set(fields[tab].Except(selected, Compare));
    private void DeleteOne(object sender, RoutedEventArgs e)
    {
        var value = ((Row)((Button)sender).DataContext).Value;
        fields[tab] = fields[tab].Where(x => x != value).ToArray();
        selected.Remove(value);
        Refresh();
    }

    private void ClearClicked(object sender, RoutedEventArgs e)
    {
        if (MessageDialog.Confirm(this, $"Удалить все правила категории ({fields[tab].Length}), включая скрытые? Остальные категории сохранятся.",
            $"Очистить «{((TabItem)Tabs.Items[tab]).Header}»?", defaultYes: false)) Set([]);
    }

    private void Set(IEnumerable<string> values)
    {
        fields[tab] = values.ToArray();
        selected.Clear();
        Error.Text = "";
        Search.Clear();
        Refresh();
    }

    private void ChooseClicked(object sender, RoutedEventArgs e)
    {
        if (picker)
        {
            var browse = new OpenFileDialog { Filter = "Приложения Windows (*.exe)|*.exe", Multiselect = true };
            if (browse.ShowDialog(this) != true) return;
            var chosen = ExeAvatar.Register(browse.FileNames).ToArray();
            files = files.Union(chosen, Compare).ToArray();
            selected.UnionWith(chosen.Except(existing, Compare));
            Search.Clear();
            Refresh();
            return;
        }
        var window = new RuleCompositionWindow(original with { Apps = fields[0] }, "", owners) { Owner = this, Icon = Icon };
        if (window.ShowDialog() == true) Set(fields[0].Union(window.selected, Compare));
    }

    private void InputClicked(object sender, RoutedEventArgs e)
    {
        Browser.Visibility = Footer.Visibility = Visibility.Collapsed;
        Bulk.Visibility = Visibility.Visible;
        Tabs.IsEnabled = false;
        Error.Text = "";
        Example.Text = "По одному в строке · " + (tab switch
        {
            0 => "firefox.exe, portable.exe",
            1 => "site.org, *.example.org",
            _ => "192.0.2.5, 192.0.2.0/24"
        });
        Append.IsChecked = true;
        Raw.Clear();
        PreviewChanged(sender, e);
        Raw.Focus();
    }

    internal static (string[] Next, string[] Errors, int Added, int Removed) Preview(
        string[] current, RedirectKind kind, string raw, bool replace)
    {
        var next = new HashSet<string>(Compare);
        if (!replace) next.UnionWith(current);
        List<string> errors = [];
        int number = 0;
        foreach (var line in raw.ReplaceLineEndings("\n").Split('\n'))
        {
            number++;
            foreach (string value in line.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (RoutingRuleInput.Normalize(kind, value) is { } valid) next.Add(valid);
                else errors.Add($"Строка {number} · {value}");
            }
        }
        if (next.Count > 10000) errors.Add("Допустимо до 10 000 правил в категории");
        int removed = current.Count(x => !next.Contains(x));
        return ([.. next], [.. errors], next.Count - current.Length + removed, removed);
    }

    private void PreviewChanged(object sender, RoutedEventArgs e)
    {
        if (Raw == null) return;
        var result = Preview(fields[tab], tab switch { 0 => RedirectKind.Process, 1 => RedirectKind.Domain, _ => RedirectKind.Ip },
            Raw.Text, Replace.IsChecked == true);
        preview = result.Next;
        Issues.Text = result.Errors.Length == 0 ? $"+{result.Added}  −{result.Removed} · станет {preview.Length}" :
            string.Join(Environment.NewLine, result.Errors);
        Apply.IsEnabled = result.Errors.Length == 0 && preview.Length > 0;
    }

    private void EndInput()
    {
        Bulk.Visibility = Visibility.Collapsed;
        Browser.Visibility = Footer.Visibility = Visibility.Visible;
        Tabs.IsEnabled = true;
    }

    private void ApplyClicked(object sender, RoutedEventArgs e) { Set(preview); EndInput(); }
    private void Cancel(object sender, RoutedEventArgs e)
    {
        if (Bulk.Visibility == Visibility.Visible) EndInput(); else Close();
    }
    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Cancel(sender, e); }
    }
    private void ClosingEditor(object? sender, CancelEventArgs e)
    {
        if (!done && !picker && (ListName.Text != original.Name || !fields[0].SequenceEqual(original.Apps) ||
            !fields[1].SequenceEqual(original.Domains) || !fields[2].SequenceEqual(original.Ips) ||
            Bulk.Visibility == Visibility.Visible && Raw.Text.Length > 0))
            e.Cancel = !MessageDialog.Confirm(this, "Черновик не будет сохранён.", "Отбросить изменения?", defaultYes: false);
    }
    private void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (delete?.Invoke() == true) { done = true; Close(); }
    }
    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (save != null && !save(original with { Name = ListName.Text.Trim(), Apps = fields[0], Domains = fields[1], Ips = fields[2] })) return;
            done = true;
            DialogResult = true;
        }
        catch (Exception ex) { Error.Text = ex.Message; }
    }
}
