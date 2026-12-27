using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views;

public partial class RoutingEditor
{
    private void RefreshOverlapActions()
    {
        if (ListOverlaps == null || ManualOverlaps == null) return;
        var rows = _model?.PlanLists().Conflicts ?? [];
        int remaining = rows.Count(row => row.Selected == null);
        int origins = rows.SelectMany(row => row.Origins).Select(source => source.Fingerprint).Distinct().Count();
        foreach (var (panel, summary, missing, all) in new[]
        {
            (ListOverlaps, ListOverlapSummary, ListNewOverlaps, ListAllOverlaps),
            (ManualOverlaps, ManualOverlapSummary, ManualNewOverlaps, ManualAllOverlaps)
        })
        {
            panel.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            summary.Text = $"Пересечения маршрутов · Не назначено {remaining} из {rows.Count} · Исходных правил {origins}";
            missing.Visibility = remaining == 0 ? Visibility.Collapsed : Visibility.Visible;
            missing.Content = $"Открыть новые ({remaining})";
            all.Content = $"Открыть все ({rows.Count})";
        }
    }

    private void NewOverlaps_Click(object sender, RoutedEventArgs e) => OpenOverlaps(missingOnly: true);
    private void AllOverlaps_Click(object sender, RoutedEventArgs e) => OpenOverlaps(missingOnly: false);

    private void OpenOverlaps(bool missingOnly)
    {
        var model = _model!;
        var snapshot = model.RoutingSnapshot();
        var conflicts = RulePlan.Create(snapshot, checkPaused: true).Conflicts;
        if (conflicts.Count == 0) return;
        var labels = model.SavedClientProfiles.Select(model.RoutingServerLabel).ToArray();
        var initial = model.StagedRoutingChoices?.Items ?? [];
        var applied = (model.AppliedRoutingChoices?.Items ?? []).ToDictionary(
            choice => (choice.Lists, choice.Category, choice.Area));
        var saved = conflicts.ToDictionary(row => row.Key, row =>
            applied.TryGetValue((row.Lists, row.Category, row.Area), out var prior) && prior.Sources == row.Stamp
                ? prior.Profile : null);
        var choices = conflicts.ToDictionary(row => row.Key, row => row.Selected);
        var selected = new HashSet<string>();
        var history = new Stack<Dictionary<string, string?>>();
        const int pageSize = 100;
        int page = 0;
        var dialog = Dialog("Пересечения маршрутов", out var panel, out var buttons);
        dialog.Width = Math.Min(900, SystemParameters.WorkArea.Width);
        dialog.Height = Math.Min(740, SystemParameters.WorkArea.Height);
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        var heading = LabelText("Пересечения маршрутов", true);
        heading.FontSize = 23;
        top.Children.Add(heading);
        var searchBar = new DockPanel();
        var filter = new ComboBox { MinWidth = 140, ItemsSource = new[] { "Все", "Не назначен", "Назначен" },
            SelectedIndex = missingOnly ? 1 : 0, Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetName(filter, "Статус");
        DockPanel.SetDock(filter, Dock.Right);
        searchBar.Children.Add(filter);
        var search = new TextBox { MinHeight = 32 };
        AutomationProperties.SetName(search, "Поиск по правилу или источнику");
        searchBar.Children.Add(search);
        top.Children.Add(searchBar);
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
        top.Children.Add(actions);
        var bulk = new WrapPanel();
        top.Children.Add(bulk);
        var message = LabelText("");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        top.Children.Add(message);
        var list = new StackPanel();
        panel.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var apply = ActionButton("Применить");
        apply.Style = (Style)FindResource("PrimaryRuleAction");
        buttons.Children.Add(apply);
        var previousPage = ActionButton("Назад");
        var nextPage = ActionButton("Далее");
        buttons.Children.Insert(0, previousPage);
        buttons.Children.Insert(1, nextPage);
        var undo = ActionButton("Отменить выбор");
        buttons.Children.Insert(2, undo);
        var count = LabelText("");
        bulk.Children.Add(count);
        var destinations = new ComboBox { MinWidth = 230, DisplayMemberPath = nameof(Destination.Label) };
        AutomationProperties.SetName(destinations, "Сервер для отмеченных участков");
        bulk.Children.Add(destinations);
        var fill = ActionButton("Заполнить");
        bulk.Children.Add(fill);
        previousPage.Click += (_, _) => { page -= pageSize; Render(); };
        nextPage.Click += (_, _) => { page += pageSize; Render(); };
        undo.Click += (_, _) =>
        {
            if (!history.TryPop(out var last)) return;
            choices = last;
            Render();
        };
        fill.Click += (_, _) =>
        {
            if (destinations.SelectedItem is not Destination target) return;
            history.Push(new(choices));
            foreach (string key in selected) choices[key] = target.Profile;
            Render();
        };
        destinations.SelectionChanged += (_, _) => fill.IsEnabled = destinations.SelectedItem is Destination;
        search.TextChanged += (_, _) => { page = 0; Render(); };
        filter.SelectionChanged += (_, _) => { page = 0; Render(); };
        bool applying = false;
        dialog.Closing += (_, e) => e.Cancel = applying;
        apply.Click += async (_, _) =>
        {
            var now = model.RoutingSnapshot();
            var current = RulePlan.Create(now, checkPaused: true).Conflicts.ToDictionary(row => row.Key);
            if (current.Count != conflicts.Count || conflicts.Any(row =>
                !current.TryGetValue(row.Key, out var candidate) || candidate.Stamp != row.Stamp))
            {
                message.Text = "Состав пересечений изменился. Откройте список заново и подтвердите новый охват.";
                apply.IsEnabled = false;
                return;
            }
            var changed = conflicts.Where(row => choices[row.Key] != saved[row.Key]).ToArray();
            if (changed.Length == 0) return;
            var keys = conflicts.Where(row => choices[row.Key] != null || changed.Contains(row))
                .Select(row => (row.Lists, row.Category, row.Area)).ToHashSet();
            var picks = initial.Where(item => !keys.Contains((item.Lists, item.Category, item.Area))).Concat(
                conflicts.Where(row => choices[row.Key] != null).Select(row => row.Choose(choices[row.Key]!)))
                .OrderBy(item => item.Lists).ThenBy(item => item.Category, StringComparer.Ordinal)
                .ThenBy(item => item.Area, StringComparer.Ordinal).ToArray();
            applying = true;
            panel.IsEnabled = false;
            message.Text = "Проверяем маршруты…";
            bool succeeded;
            try { succeeded = await model.ApplyRoutingChoicesAsync(new(1, picks, RetainWorkingRoutes: true)); }
            finally
            {
                applying = false;
                panel.IsEnabled = true;
            }
            RefreshOverlapActions();
            if (succeeded)
            {
                foreach (var row in changed) saved[row.Key] = choices[row.Key];
                initial = picks;
                history.Clear();
                Render();
                message.Text = "Маршруты сохранены.";
            }
            else message.Text = model.ApplyPreparedError;
        };
        Render();
        dialog.ShowDialog();

        IEnumerable<Destination> Options(IEnumerable<int> candidates) =>
            candidates.Where(i => snapshot.Servers[i].ProfileId != null).Select(i => new Destination(labels[i], snapshot.Servers[i].ProfileId));

        void SelectRows(IEnumerable<RulePlan.Conflict> rows)
        {
            selected.Clear();
            selected.UnionWith(rows.Select(row => row.Key));
            Render();
        }

        void UpdateCounts(RulePlan.Conflict[] found, RulePlan.Conflict[] visible)
        {
            int outside = selected.Count - visible.Count(row => selected.Contains(row.Key));
            count.Text = $"Выбрано {selected.Count} из {found.Length}" + (outside == 0 ? "" : $" · На других страницах {outside}");
            var rows = found.Where(row => selected.Contains(row.Key)).ToArray();
            IEnumerable<int> allowed = rows.Length == 0 ? [] : rows.Skip(1).Aggregate(
                rows[0].Candidates.AsEnumerable(), (set, row) => set.Intersect(row.Candidates));
            var prior = destinations.SelectedItem as Destination;
            var options = Options(allowed).ToArray();
            destinations.ItemsSource = options;
            destinations.SelectedItem = options.FirstOrDefault(option => option == prior);
            fill.IsEnabled = destinations.SelectedItem != null;
        }

        void Render()
        {
            var term = search.Text.Trim();
            var found = conflicts.Where(row => (filter.SelectedIndex switch
            {
                1 => choices[row.Key] == null,
                2 => choices[row.Key] != null,
                _ => true
            }) && (row.Area.Contains(term, StringComparison.OrdinalIgnoreCase) || row.Origins.Any(origin =>
                origin.Label.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                origin.Value.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                labels[origin.Server].Contains(term, StringComparison.OrdinalIgnoreCase)))).ToArray();
            selected.IntersectWith(found.Select(row => row.Key));
            page = Math.Min(page, Math.Max(0, (found.Length - 1) / pageSize * pageSize));
            var visible = found.Skip(page).Take(pageSize).ToArray();
            actions.Children.Clear();
            actions.Children.Add(ActionButton($"Выбрать все ({found.Length})", () => SelectRows(found)));
            actions.Children.Add(ActionButton("Снять все", () => SelectRows([])));
            var unresolved = found.Where(row => choices[row.Key] == null).ToArray();
            actions.Children.Add(ActionButton($"Выбрать неназначенные ({unresolved.Length})", () => SelectRows(unresolved)));
            if (found.Length > pageSize)
                actions.Children.Add(ActionButton($"Видимые {visible.Length}", () => SelectRows(visible)));
            UpdateCounts(found, visible);
            int pending = conflicts.Count(row => choices[row.Key] != saved[row.Key]);
            int notAssigned = conflicts.Count(row => choices[row.Key] == null);
            message.Text = $"Участков {conflicts.Count} · Не назначено {notAssigned} · В черновике {pending}";
            apply.Content = $"Применить ({pending})";
            apply.IsEnabled = pending != 0;
            previousPage.IsEnabled = page != 0;
            nextPage.IsEnabled = page + pageSize < found.Length;
            undo.IsEnabled = history.Count != 0;
            list.Children.Clear();
            if (filter.SelectedIndex == 1 && choices.Any(row => row.Value != null && saved[row.Key] != row.Value))
                list.Children.Add(ActionButton("Показать все", () => filter.SelectedIndex = 0));
            if (visible.Length == 0) list.Children.Add(LabelText("Нет совпадений. Измените поиск или фильтр."));
            foreach (var row in visible)
            {
                var line = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                var mark = new CheckBox { IsChecked = selected.Contains(row.Key), Margin = new Thickness(0, 8, 12, 0) };
                AutomationProperties.SetName(mark, $"Отметить {row.Area}");
                mark.Checked += (_, _) => { selected.Add(row.Key); UpdateCounts(found, visible); };
                mark.Unchecked += (_, _) => { selected.Remove(row.Key); UpdateCounts(found, visible); };
                line.Children.Add(mark);
                var options = new[] { new Destination("Не назначен", null) }.Concat(Options(row.Candidates)).ToArray();
                var picker = new ComboBox { MinWidth = 220, MaxWidth = 310, DisplayMemberPath = nameof(Destination.Label), ItemsSource = options,
                    SelectedItem = options.FirstOrDefault(option => option.Profile == choices[row.Key]) };
                AutomationProperties.SetName(picker, $"Сервер для {row.Area}");
                picker.SelectionChanged += (_, _) =>
                {
                    if (picker.SelectedItem is not Destination target) return;
                    history.Push(new(choices));
                    choices[row.Key] = target.Profile;
                    Render();
                };
                DockPanel.SetDock(picker, Dock.Right);
                line.Children.Add(picker);
                var detail = new Expander
                {
                    Header = $"{row.Area} · Исходных правил {row.Origins.Length}" +
                        (row.Stale ? " · Выберите сервер заново: источники или доступ изменились" : ""),
                    Content = LabelText(string.Join(Environment.NewLine, row.Origins.Select(origin =>
                        $"{origin.Value} · {origin.Label} · {labels[origin.Server]}")))
                };
                line.Children.Add(detail);
                list.Children.Add(line);
            }
        }
    }

    private sealed record Destination(string Label, string? Profile);
}
