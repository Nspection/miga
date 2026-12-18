using System.Windows.Automation;
using System.Windows.Media;
using MIGA_Agent.Services;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using MIGA_Agent.Models;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views;

public partial class RuleCompositionWindow : Window
{
    private static readonly StringComparer Compare = StringComparer.OrdinalIgnoreCase;
    private readonly RuleList original;
    private readonly string[][] fields;
    private readonly Dictionary<string, string> owners;
    private readonly HashSet<string> selected = new(Compare);
    private readonly HashSet<string> existing = new(Compare);
    private readonly Func<RuleList, Task<bool>>? save;
    private bool saving;

    private readonly bool picker;
    private bool done;
    private int tab;
    private string[] preview = [];
    private string[] files = [];
    private Row[] found = [];
    private ExeAvatar.Catalog? catalog;

    internal RuleCompositionWindow(RuleList list, string assignment, Dictionary<string, string> usage,
        Func<RuleList, bool>? store = null, bool editing = false, ExeAvatar.Catalog? source = null,
        Func<RuleList, Task<bool>>? storeAsync = null)
    {
        original = list;
        owners = usage;
        fields = [list.Apps, list.Domains, list.Ips];
        save = storeAsync ?? (store == null ? null : item => Task.FromResult(store(item)));

        picker = save == null;
        catalog = source;
        InitializeComponent();
        var colors = ThemePreference.DarkFrame
            ? "edf4fe 192230 b2c2d8 35455a 202d3d 008cff 83caff 183959 ff9eaa 77dbb6 031629 91a5be 3b3b3b 757575"
            : "15253b ffffff 55687d dae3ec f4f7fb 1674c5 1167af e6f3ff b12c39 087852 ffffff 65778c ffffff d3d3d3";
        var keys = "fg panel sub line soft accent link tint red green on control checkFace unavailable";
        foreach (var (key, color) in keys.Split().Zip(colors.Split()))
            Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + color));
        Title = picker ? "Выбор приложений" : editing ? "Изменить список" : "Создать список";
        ListName.Text = list.Name;
        if (list.InactiveIpv6 is { Length: > 0 } ipv6)
            assignment += $" · IPv6 выключены ({ipv6.Length})";
        Assignment.Text = (list.Source == null ? "Локальный · " : $"Каталог · v{list.Version} · ") + Status(assignment);
        Assignment.ToolTip = Assignment.Text;
        if (picker)
        {
            Width = 676;
            MinWidth = 560;
            Height = 719;
            Header.Visibility = Visibility.Collapsed;
            PickerHeader.Visibility = Visibility.Visible;
            existing.UnionWith(list.Apps);
            Tabs.Items.RemoveAt(2);
            AutomationProperties.SetName(Tabs, "Источники приложений");
            ((TabItem)Tabs.Items[0]).Header = "Запущенные";
            ((TabItem)Tabs.Items[1]).Header = "Установленные";
            ChooseTitle.Text = "Выбрать файлы…";
            Choose.ClearValue(BackgroundProperty);
            Choose.ClearValue(ForegroundProperty);
            ((System.Windows.Shapes.Path)((Viewbox)SourceIcon.Children[0]).Child).Data =
                Geometry.Parse("M2 6V4h8l2 3h10v13H2z");
            Search.Tag = "Название или EXE";
            AutomationProperties.SetName(Search, (string)Search.Tag);
            Clear.Visibility = Input.Visibility = Trash.Visibility = Visibility.Collapsed;
        }
        AutomationProperties.SetName(Choose, ChooseTitle.Text);
        Refresh();
        Loaded += async (_, _) =>
        {
            if (picker) Search.Focus();
            if (catalog != null) return;
            var loaded = await ExeAvatar.Load();
            if (!IsVisible) return;
            CatalogReady(loaded);
            var titled = await Task.Run(() => ExeAvatar.WithTitles(loaded));
            if (IsVisible) CatalogReady(titled);
        };
    }

    private static string Status(string text) => text.Replace(" · активно", " · активен").Replace(" · отключено", " · отключён");

    private sealed record Usage(string Text, bool Active, Thickness Gap);

    private sealed class Row(string value, string detail, bool enabled, bool picker, ExeAvatar.AppInfo? info) : ObservableObject
    {
        public string Value => value;
        public ExeAvatar.AppInfo? Info => info;
        public string? App => info?.Name;
        public string Display => info?.Title ?? value;
        public string Accessible => $"{Display} {App} {(enabled ? "" : "Уже в списке")} {detail}".Trim();
        public Usage[] Links => detail.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select((line, i) => new Usage(Status(line), line.EndsWith(" · активно"), new Thickness(0, i == 0 ? 0 : 4, 0, 0))).ToArray();
        public bool Enabled => enabled;
        public Visibility Included => enabled ? Visibility.Collapsed : Visibility.Visible;
        public Visibility AppVisible => App == null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DetailVisible => detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DeleteVisible => picker ? Visibility.Collapsed : Visibility.Visible;
        public string DeleteHint => "Удалить " + value;
        public bool Selected { get; set => SetProperty(ref field, value); }
    }

    private void Rename(object sender, RoutedEventArgs e) { ListName.Focus(); ListName.SelectAll(); }
    private void ResetFilter(object sender, RoutedEventArgs e) { Search.Clear(); Search.Focus(); }

    internal void CatalogReady(ExeAvatar.Catalog loaded)
    {
        catalog = loaded;
        if (picker) ReconcileFiles([]);
        Refresh();
    }

    internal void ImportFiles(IEnumerable<string> paths)
    {
        var chosen = ExeAvatar.Register(paths).Distinct(Compare).ToArray();
        if (chosen.Length == 0) return;
        selected.UnionWith(chosen.Except(existing, Compare));
        ReconcileFiles(chosen);
        Refresh();
    }

    private void ReconcileFiles(string[] chosen)
    {
        files = files.Union(chosen, Compare).Except(catalog?.Running ?? [], Compare)
            .Except(catalog?.Installed ?? [], Compare).ToArray();
        if (files.Length == 0 && Tabs.Items.Count == 3)
        {
            if (Tabs.SelectedIndex == 2) Tabs.SelectedIndex = 1;
            Tabs.Items.RemoveAt(2);
        }
        if (files.Length > 0 && Tabs.Items.Count == 2)
            Tabs.Items.Add(new TabItem { Header = "Проводник" });
        if (files.Intersect(chosen, Compare).Any()) Tabs.SelectedIndex = 2;
    }

    private void CategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Rows == null || e.OriginalSource != Tabs || Tabs.SelectedIndex < 0) return;
        tab = Tabs.SelectedIndex;
        if (!picker) { selected.Clear(); Search.Clear(); }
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
            for (int i = 0; i < fields.Length; i++)
                ((TabItem)Tabs.Items[i]).Tag = fields[i].Length.ToString();
            Choose.Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
            InputTitle.Text = tab == 0 ? "Ввести" : "Ввести правила";
            AutomationProperties.SetName(Input, InputTitle.Text);
            Clear.IsEnabled = fields[tab].Length > 0;
        }
        AutomationProperties.SetLabeledBy(Body, (TabItem)Tabs.Items[tab]);
        var values = picker ? tab switch { 0 => catalog?.Running ?? [], 1 => catalog?.Installed ?? [], _ => files } : fields[tab];
        var query = Search.Text.Trim();
        found = values.Select(value =>
        {
            bool included = existing.Contains(value);
            var detail = picker ? owners.GetValueOrDefault(value, "") : "";
            var display = picker || tab == 0
                ? catalog?.Describe(value) ?? new ExeAvatar.AppInfo(value, ExeAvatar.Display(value), value[0]) : null;
            return new Row(value, detail, !included, picker, display) { Selected = included || selected.Contains(value) };
        }).Where(row => row.Value.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.Display.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Rows.ItemsSource = found;
        bool loading = picker && catalog == null && tab != 2;
        Empty.Text = loading ? "Загрузка приложений…" : query.Length == 0 ? "Пока нет правил" : "Ничего не найдено";
        Blank.Visibility = found.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Hint.Text = tab == 0 || picker ? "Выберите приложения или введите имена EXE" : "Введите правила вручную или вставьте список";
        Hint.Visibility = !loading && query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResetSearch.Visibility = !loading && query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        int count = found.Count(r => r.Enabled);
        int visible = found.Count(r => r.Enabled && r.Selected);
        All.IsChecked = visible == 0 ? false : visible == count ? true : null;
        All.IsEnabled = count != 0;
        All.Content = (count == found.Length ? "Все" : "Доступно") + $" ({count})";
        int hidden = selected.Count - visible;
        Count.Text = $"Выбрано {selected.Count}";
        HiddenCount.Text = $"скрыто {hidden}";
        HiddenCount.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = selected.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!picker) return;
        Save.Content = $"Добавить {selected.Count}";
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
        // WPF has already toggled an indeterminate checkbox to false by Click.
        bool selectAll = found.Any(row => row.Enabled && !row.Selected);
        foreach (var row in found.Where(r => r.Enabled))
        {
            row.Selected = selectAll;
            if (row.Selected) selected.Add(row.Value); else selected.Remove(row.Value);
        }
        UpdateSelection();
    }

    private void ResetClicked(object sender, RoutedEventArgs e) { selected.Clear(); Refresh(); }
    private void DeleteSelected(object sender, RoutedEventArgs e) => Set(fields[tab].Except(selected, Compare), keepFilter: true);
    private void DeleteOne(object sender, RoutedEventArgs e)
    {
        var value = ((Row)((Button)sender).DataContext).Value;
        fields[tab] = fields[tab].Where(x => x != value).ToArray();
        selected.Remove(value);
        Refresh();
    }

    private void ClearClicked(object sender, RoutedEventArgs e)
    {
        if (Confirm($"Очистить «{((TabItem)Tabs.Items[tab]).Header}»?",
            $"Будут удалены все правила категории ({fields[tab].Length}), включая скрытые поиском. Остальные вкладки и назначение сохранятся.", $"Удалить все {fields[tab].Length}")) Set([]);
    }

    private bool Confirm(string title, string message, string action)
    {
        var panel = new StackPanel { Background = Background };
        var popup = new Window
        {
            Owner = this, Title = title, Width = 496, SizeToContent = SizeToContent.Height, MaxHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = Background, Foreground = Foreground, FontSize = 14, Content = panel
        };
        foreach (var key in Resources.Keys) popup.Resources[key] = Resources[key];
        var heading = new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.Bold };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        panel.Children.Add(new Border { Style = (Style)Resources["Strip"], Child = heading });
        panel.Children.Add(new ScrollViewer { MaxHeight = 250, Margin = new Thickness(20,12,20,12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap } });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20,12,20,12),
            HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(buttons);
        var cancel = new Button { Content = "Отмена", Style = (Style)Resources["Flat"], IsCancel = true };
        bool retry = action == "Повторить";
        var accept = new Button { Content = action, Style = (Style)Resources[retry ? "Primary" : typeof(Button)] };
        if (!retry) accept.Foreground = (Brush)Resources["red"];
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        accept.Click += (_, _) => popup.DialogResult = true;
        popup.Loaded += (_, _) => (retry ? accept : cancel).Focus();
        return popup.ShowDialog() == true;
    }

    private void Set(IEnumerable<string> values, bool keepFilter = false)
    {
        fields[tab] = values.ToArray();
        selected.Clear();
        Error.Text = "";
        if (!keepFilter) Search.Clear();
        Refresh();
    }

    private void ChooseClicked(object sender, RoutedEventArgs e)
    {
        if (picker)
        {
            var browse = new OpenFileDialog { Filter = "Приложения Windows (*.exe)|*.exe", Multiselect = true };
            if (browse.ShowDialog(this) != true) return;
            ImportFiles(browse.FileNames);
            return;
        }
        var window = new RuleCompositionWindow(original with { Apps = fields[0] }, "", owners) { Owner = this, Icon = Icon };
        if (window.ShowDialog() == true) Set(fields[0].Union(window.selected, Compare));
    }

    private void InputClicked(object sender, RoutedEventArgs e)
    {
        Browser.Visibility = Save.Visibility = Visibility.Collapsed;
        Bulk.Visibility = Apply.Visibility = Visibility.Visible;
        Tabs.IsEnabled = false;
        Error.Text = "";
        Raw.Tag = tab switch
        {
            0 => "firefox.exe\nportable.exe",
            1 => "example.org\n*.example.org",
            _ => "192.0.2.1\n198.51.100.0/24\n203.0.113.1-203.0.113.9"
        };
        Example.Text = "Например, " + Raw.Tag.ToString()!.Replace("\n", ", ");
        Mode.SelectedIndex = 0;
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
            Raw.Text, Mode.SelectedIndex == 1);
        preview = result.Next;
        int n = Raw.Text.Split(['\r', '\n', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Length;
        var lines = result.Errors.Where(x => x.StartsWith("Строка ")).Select(x => x.Split(' ')[1]).Distinct().ToArray();
        Diff.Text = $"Добавится {result.Added} · удалится {result.Removed}";
        Totals.Text = $"Итого {preview.Length} из 10000 · Повторов {n - result.Errors.Count(x => x.StartsWith("Строка ")) - result.Added}";
        Issues.Text = lines.Length > 0 ? "Проверьте строки " + string.Join(", ", lines) :
            preview.Length > 10000 ? $"Превышен лимит на {preview.Length - 10000}" : "";
        Apply.IsEnabled = result.Errors.Length == 0 && n > 0;
    }

    private void EndInput()
    {
        Bulk.Visibility = Apply.Visibility = Visibility.Collapsed;
        Browser.Visibility = Save.Visibility = Visibility.Visible;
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
        if (saving && !done) { e.Cancel = true; return; }
        if (!done && !picker && (ListName.Text != original.Name || !fields[0].SequenceEqual(original.Apps) ||
            !fields[1].SequenceEqual(original.Domains) || !fields[2].SequenceEqual(original.Ips) ||
            Bulk.Visibility == Visibility.Visible && Raw.Text.Length > 0))
            e.Cancel = !Confirm("Отменить изменения?", "Черновик будет удалён. Сохранённые списки останутся без изменений.", "Отбросить");
    }
    private async void SaveClicked(object sender, RoutedEventArgs e)
    {
        if (saving) return;
        if (!picker && string.IsNullOrWhiteSpace(ListName.Text))
        {
            Error.Text = "Введите название списка";
            ListName.Focus();
            return;
        }
        try
        {
            saving = true;
            IsEnabled = false;
            if (save != null && !await save(original with { Name = ListName.Text.Trim(), Apps = fields[0], Domains = fields[1], Ips = fields[2] })) return;
            done = true;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            if (Confirm("Сбой записи", "Сохранённые данные не изменились. Повторите попытку или вернитесь к редактированию.\n" + ex.Message, "Повторить"))
                _ = Dispatcher.InvokeAsync(() => SaveClicked(sender, e));
        }
        catch (Exception ex) { Error.Text = ex.Message; }
        finally { saving = false; IsEnabled = true; }
    }
}
