using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;
using Rules = MIGA_Agent.Models.RuleList;

namespace MIGA_Agent.Views;

public partial class RoutingEditor
{
    private void Search_Changed(object sender, TextChangedEventArgs e) => RefreshLists();

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        ManualPanel.Visibility = Visibility.Collapsed;
        ListsPanel.Visibility = Visibility.Visible;
        RefreshLists();
    }

    private void OpenManual(ServerTabViewModel tab)
    {
        ServerBox.SelectedItem = tab;
        ListsPanel.Visibility = Visibility.Collapsed;
        ManualPanel.Visibility = Visibility.Visible;
        RefreshRules();
    }

    private static Button ActionButton(string text, Action? click = null)
    {
        var button = new Button { Content = text, Margin = new Thickness(6, 2, 0, 2), Padding = new Thickness(10, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center };
        if (click != null) button.Click += (_, _) => click();
        return button;
    }

    private const int RemoveWidth = 32;

    private static Button TrashButton(string tooltip, string accessibleName, Action click)
    {
        var remove = ActionButton("\uE74D", click);
        remove.FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets");
        remove.FontSize = 16;
        remove.Width = RemoveWidth;
        remove.Height = 30;
        remove.Padding = new Thickness(0);
        remove.Cursor = Cursors.Hand;
        remove.ToolTip = tooltip;
        System.Windows.Automation.AutomationProperties.SetName(remove, accessibleName);
        return remove;
    }

    private static TextBlock LabelText(string value, bool bold = false) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 4, 2),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
    };

    private static Rules Manual(ServerTabViewModel tab) => new("", $"Ручной список · {tab.DisplayName}",
        tab.RedirectProcesses.Select(x => x.Value).ToArray(), tab.RedirectDomains.Select(x => x.Value).ToArray(),
        tab.RedirectIps.Select(x => x.Value).ToArray());

    private void Conflicts_Click(object sender, RoutedEventArgs e)
    {
        var issues = _model!.PlanLists().Warnings;
        new IssuesDialog("Конфликты маршрутов", "Правила и серверы", issues, "Закрыть")
            { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void RefreshLists()
    {
        if (_model == null || ListRows == null || _loading || !IsVisible || ListsPanel.Visibility != Visibility.Visible) return;
        var servers = _model.RouteClientProfiles.ToArray();
        ListRows.Children.Clear();
        ListStatus.Text = "";
        var issues = _model.PlanLists().Warnings;
        Conflicts.Visibility = issues.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Conflicts.Content = $"Конфликты маршрутов ({issues.Count}) · Подробнее…";
        if (issues.Count > 0) ListStatus.Text = "Устраните конфликты перед применением. " + issues[0];
        int hidden = 0;
        var query = ListFilter.Text.Trim();
        foreach (var server in servers.OrderByDescending(s => s == SelectedServer))
            Add(Manual(server), server, true);
        foreach (var list in _model.RuleLists)
        {
            var owners = servers.Where(t => t.RuleBinding.Lists.ContainsKey(list.Id)).ToArray();
            if (owners.Length == 0) Add(list, null, false);
            foreach (var owner in owners) Add(list, owner, false);
        }
        HiddenCount.Text = hidden > 0 ? $"Скрыто · {hidden}" : "";
        if (ListRows.Children.Count == 0)
        {
            ListRows.Children.Add(LabelText(servers.Length == 0 && _model.RuleLists.Count == 0
                ? "Создайте список или импортируйте его из каталога." : "Ничего не найдено."));
            if (_filter != AllLists || hidden > 0 || query.Length > 0)
                ListRows.Children.Add(ActionButton("Сбросить фильтры", () =>
                {
                    _filter = AllLists;
                    ListFilter.Clear();
                    HideDisabled.IsChecked = false;
                    RefreshServers();
                    HideDisabled_Click(this, new RoutedEventArgs());
                }));
        }

        void Add(Rules item, ServerTabViewModel? server, bool manual)
        {
            if (_filter == Assigned && server == null || _filter == Unassigned && server != null ||
                _filter.Server != null && _filter.Server != server) return;
            bool Match(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (!Match(item.Name) && !(server != null && Match(server.SelectionLabel)) &&
                !item.Apps.Concat(item.Domains).Concat(item.Ips).Concat(item.InactiveIpv6 ?? []).Any(Match)) return;
            bool active = server != null && (manual ? server.RuleBinding.Manual : server.RuleBinding.Lists[item.Id]);
            if (server != null && !active && HideDisabled.IsChecked == true) { hidden++; return; }
            var row = new Grid { Margin = new Thickness(4, 8, 4, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(138) });
            void Place(FrameworkElement element, int column)
            {
                Grid.SetColumn(element, column);
                element.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(element);
            }
            var info = new StackPanel();
            Place(info, 0);
            info.Children.Add(LabelText(item.Name, true));
            string summary = $"Правил · {item.Count}";
            if (item.Source != null) summary += $"   ·   Каталог · v{item.Version}";
            if (_model.IsFullRouting) summary += "   ·   Пауза в полном режиме";
            if (server?.Enabled == false) summary += "   ·   Сервер выключен";
            if (item.InactiveIpv6 is { Length: > 0 }) summary += $"   ·   Неактивных IPv6 · {item.InactiveIpv6.Length}";
            info.Children.Add(LabelText(summary));
            if (item.Source != null)
            {
                var update = ActionButton("Обновить", () => Catalog(item));
                update.ToolTip = item.Source;
                update.HorizontalAlignment = HorizontalAlignment.Left;
                info.Children.Add(update);
            }
            if (manual) Place(LabelText(server!.DisplayName), 1);
            else Place(Picker($"Сервер для {item.Name}", _targets, _targets.Single(c => c.Server == server),
                choice => Assign(item, server, choice.Server, server == null ? item.UnassignedEnabled ?? true : active)), 1);
            if (server == null) Place(LabelText("Не назначен"), 2);
            else
            {
                var check = new CheckBox { Content = "Активен", IsChecked = active, Margin = new Thickness(10, 0, 0, 0) };
                System.Windows.Automation.AutomationProperties.SetName(check, $"{item.Name} · {server.SelectionLabel} · Активен");
                check.Click += (_, _) =>
                {
                    if (manual && !active) Activate(item, server, [], true);
                    else if (manual)
                    {
                        server.RuleBinding = server.RuleBinding with { Manual = false };
                        Changed();
                    }
                    else Assign(item, server, server, !active);
                };
                Place(check, 2);
            }
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Place(actions, 3);
            if (manual)
            {
                actions.Margin = new Thickness(0, 0, RemoveWidth + 6, 0);
                actions.Children.Add(ActionButton("Открыть", () => OpenManual(server!)));
            }
            else
            {
                actions.Children.Add(ActionButton("Изменить", () => Edit(item)));
                actions.Children.Add(TrashButton("Удалить список с устройства", $"Удалить список «{item.Name}» с устройства",
                    () => DeleteList(item, Window.GetWindow(this))));
            }
            ListRows.Children.Add(row);
            ListRows.Children.Add(new Separator());
        }
    }

    private void Assign(Rules item, ServerTabViewModel? from, ServerTabViewModel? to, bool enable)
    {
        if (to == null)
        {
            if (from != null && Confirm($"Убрать список «{item.Name}» с сервера «{from.SelectionLabel}»? Список останется на устройстве."))
            {
                from.RuleBinding.Lists.Remove(item.Id);
                Changed();
            }
            else RefreshLists();
            return;
        }
        if (from != to && to.RuleBinding.Lists.GetValueOrDefault(item.Id)) enable = true;
        var transfers = _model!.Servers.Where(s => s != to && s.RuleBinding.Lists.GetValueOrDefault(item.Id)
            && enable && (s == from || s.Enabled && to.Enabled)).ToArray();
        if (from != to || transfers.Length > 0)
        {
            string message = transfers.Length > 0
                ? $"Перенести активность «{item.Name}» с {string.Join(", ", transfers.Select(s => $"«{s.SelectionLabel}»"))} на «{to.SelectionLabel}»? Прежние назначения сохранятся выключенными."
                : $"Назначить список «{item.Name}» серверу «{to.SelectionLabel}»? " +
                  (enable ? "Список будет активен." : "Список останется выключенным.");
            if (!to.Enabled) message += " Сервер выключен и не будет запущен.";
            if (!Confirm(message)) { RefreshLists(); return; }
        }
        if (enable)
        {
            Activate(item, to, transfers, false);
            return;
        }
        to.RuleBinding.Lists[item.Id] = false;
        Changed();
    }

    private bool Confirm(string text) => MessageDialog.Confirm(Window.GetWindow(this), text, "Списки правил", defaultYes: false);

    private void Changed()
    {
        _model!.ListsChanged();
        RefreshLists();
    }

    private void Create_Click(object sender, RoutedEventArgs e) => Edit(null);
    private void Browse_Click(object sender, RoutedEventArgs e) => Catalog(null);

    private Window Dialog(string title, out DockPanel panel, out StackPanel buttons)
    {
        var parent = Window.GetWindow(this);
        panel = new DockPanel { Margin = new Thickness(18) };
        buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        buttons.Children.Add(new Button { Content = "Отмена", IsCancel = true, Padding = new Thickness(10, 5, 10, 5) });
        return new Window { Title = title, Owner = parent, Icon = parent.Icon, ShowInTaskbar = false,
            Width = 560, Height = 480, MinWidth = 450, MinHeight = 340, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel };
    }

    private bool DeleteList(Rules list, Window? owner)
    {
        var message = $"Удалить список «{list.Name}» с устройства и снять его со всех серверов?";
        if (list.Source != null) message += " Публикация в каталоге сохранится.";
        if (!MessageDialog.Confirm(owner, message, "Удаление списка", defaultYes: false)) return false;
        _model!.RuleLists.Remove(list);
        foreach (var server in _model.Servers) server.RuleBinding.Lists.Remove(list.Id);
        Changed();
        return true;
    }

    private void Edit(Rules? before)
    {
        var dialog = Dialog(before == null ? "Создать список" : "Изменить список", out var panel, out var buttons);
        var name = new TextBox { Text = before?.Name ?? "", MaxLength = 100, Margin = new Thickness(0, 0, 0, 10) };
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        header.Children.Add(LabelText("Название"));
        header.Children.Add(name);
        var error = LabelText("");
        DockPanel.SetDock(error, Dock.Bottom);
        panel.Children.Add(error);
        var tabs = new TabControl();
        panel.Children.Add(tabs);
        TextBox Category(string title, string[]? values)
        {
            var box = new TextBox { Text = string.Join(Environment.NewLine, values ?? []), AcceptsReturn = true,
                VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, ToolTip = "По одному правилу в строке" };
            tabs.Items.Add(new TabItem { Header = title, Content = box });
            return box;
        }
        var apps = Category("Приложения", before?.Apps);
        var domains = Category("Домены", before?.Domains);
        var ips = Category("IP", before?.Ips);
        if (before?.InactiveIpv6 is { Length: > 0 } inactive)
            Category("IPv6 · выключены", inactive).IsReadOnly = true;
        if (before != null) buttons.Children.Add(ActionButton("Удалить список…", () =>
        {
            if (DeleteList(before, dialog)) dialog.Close();
        }));
        buttons.Children.Add(ActionButton("Готово", () =>
        {
            try
            {
                static string[] Read(TextBox box, RedirectKind kind) => RuleCatalog.Normalize(kind,
                    box.Text.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                var result = new Rules(before?.Id ?? Guid.NewGuid().ToString(), name.Text.Trim(), Read(apps, RedirectKind.Process),
                    Read(domains, RedirectKind.Domain), Read(ips, RedirectKind.Ip), before?.Source, before?.RemoteId ?? 0, before?.Version ?? 0);
                RulePlan.Validate(new() { RuleLists = [result] });
                if (!Store(result, dialog)) return;
                dialog.Close();
                Changed();
            }
            catch (Exception ex) { error.Text = ex.Message; }
        }));
        dialog.ShowDialog();
    }

    private bool Store(Rules list, Window dialog)
    {
        var all = _model!.RuleLists;
        int index = all.FindIndex(l => l.Id == list.Id);
        if (index < 0 && list.Source != null && RuleCatalog.LocalCopy(all, list.Source, list.RemoteId) != null)
            throw new InvalidDataException("Этот список уже добавлен.");
        if (all.Any(l => l.Id != list.Id && l.Name.Equals(list.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Список с таким именем уже есть.");
        if (index >= 0) list = list with { InactiveIpv6 = all[index].InactiveIpv6, UnassignedEnabled = all[index].UnassignedEnabled };
        var candidate = _model.RoutingSnapshot();
        if (index < 0) candidate.RuleLists.Add(list); else candidate.RuleLists[index] = list;
        if (!ResolveNamedEdits(candidate, [list], dialog)) return false;
        if (index < 0) all.Add(list); else all[index] = candidate.RuleLists[index];
        return true;
    }

}
