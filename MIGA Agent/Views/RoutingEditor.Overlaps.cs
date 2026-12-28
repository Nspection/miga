using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views;

public partial class RoutingEditor
{
    private static readonly DependencyPropertyKey IsEditingOverlapsPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsEditingOverlaps), typeof(bool), typeof(RoutingEditor), new PropertyMetadata(false));
    public static readonly DependencyProperty IsEditingOverlapsProperty = IsEditingOverlapsPropertyKey.DependencyProperty;
    public bool IsEditingOverlaps => (bool)GetValue(IsEditingOverlapsProperty);

    private bool _applyingOverlapChoices;
    private bool _returnToManualRules;
    private bool _overlapListsMode;
    private readonly Dictionary<bool, OverlapDraft> _overlapDrafts = [];
    private RulePlan? _fallbacksForPlan;
    private RulePlan? _fallbacksForAppliedPlan;
    private Dictionary<string, List<RulePlan.Fallback>> _overlapFallbacks = [];
    private Action? _refreshOpenOverlaps;

    private sealed record OverlapDraft(Dictionary<string, string> Stamps, Dictionary<string, string?> Saved,
        Dictionary<string, string?> Choices, Stack<(string Key, string? Before)[]> History);

    private void ResetOverlapDrafts()
    {
        _overlapDrafts.Clear();
        if (OverlapView.Visibility == Visibility.Visible) CloseOverlaps();
    }

    private void CloseOverlaps()
    {
        if (_applyingOverlapChoices) return;
        _refreshOpenOverlaps = null;
        OverlapView.Visibility = Visibility.Collapsed;
        OverlapContent.Content = null;
        bool manual = _returnToManualRules || _model?.UsingRoutingLibrary != true;
        ManualPanel.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        ListsPanel.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
        NotifyNoticeSlotChanged();
        RefreshServers();
    }

    private void RefreshOverlapActions()
    {
        if (ListOverlaps == null || ManualOverlaps == null) return;
        var plan = _model?.PlanLists();
        var rows = plan?.Conflicts ?? [];
        var applied = AppliedOverlapChoices(rows);
        var unassigned = rows.Where(row => applied[row.Key] == null).ToArray();
        int remaining = unassigned.Length;
        int origins = rows.SelectMany(row => row.Origins).Select(source => source.Fingerprint).Distinct().Count();
        string outcomes = remaining == 0 ? "" : FormatOverlapOutcomes(unassigned, OverlapFallbacks(plan!));
        foreach (var (panel, summary, missing, all) in new[]
        {
            (ListOverlaps, ListOverlapSummary, ListNewOverlaps, ListAllOverlaps),
            (ManualOverlaps, ManualOverlapSummary, ManualNewOverlaps, ManualAllOverlaps)
        })
        {
            panel.Visibility = rows.Count == 0 && plan?.CompilationError == null ? Visibility.Collapsed : Visibility.Visible;
            summary.Text = plan?.CompilationError ??
                $"Пересечения маршрутов · Не назначено {remaining} из {rows.Count} · Исходных правил {origins}" +
                (outcomes.Length == 0 ? "" : Environment.NewLine + outcomes);
            missing.Visibility = remaining == 0 ? Visibility.Collapsed : Visibility.Visible;
            missing.Content = $"Открыть новые ({remaining})";
            all.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            all.Content = $"Открыть все ({rows.Count})";
        }
    }

    private void NewOverlaps_Click(object sender, RoutedEventArgs e) => OpenOverlaps(missingOnly: true);
    private void AllOverlaps_Click(object sender, RoutedEventArgs e) => OpenOverlaps(missingOnly: false);

    private Dictionary<string, string?> AppliedOverlapChoices(IReadOnlyList<RulePlan.Conflict> conflicts)
    {
        var applied = (_model?.PlanAppliedRoutes()?.Conflicts ?? []).ToDictionary(row => row.Key);
        return conflicts.ToDictionary(row => row.Key, row =>
            applied.TryGetValue(row.Key, out var prior) && prior.Stamp == row.Stamp ? prior.Selected : null);
    }

    private void OpenOverlaps(bool missingOnly)
    {
        var model = _model!;
        var snapshot = model.RoutingSnapshot();
        var plan = model.PlanLists();
        var conflicts = plan.Conflicts;
        if (conflicts.Count == 0) return;
        int originCount = conflicts.SelectMany(row => row.Origins).Select(origin => origin.Fingerprint).Distinct().Count();
        var labels = model.SavedClientProfiles.Select(model.RoutingServerLabel).ToArray();
        var initial = model.StagedRoutingChoices?.Items ?? [];
        var saved = AppliedOverlapChoices(conflicts);
        var appliedPlan = model.PlanAppliedRoutes();
        var diskChoices = ReadDiskChoices();
        bool listsMode = model.UsingRoutingLibrary;
        var stamps = conflicts.ToDictionary(row => row.Key, row => row.Stamp);
        var choices = conflicts.ToDictionary(row => row.Key, row => row.Selected);
        var history = new Stack<(string Key, string? Before)[]>();
        if (_overlapDrafts.TryGetValue(listsMode, out var draft))
        {
            int matching = 0;
            foreach (var row in conflicts)
            {
                if (!draft.Stamps.TryGetValue(row.Key, out var stamp) || stamp != row.Stamp ||
                    draft.Saved[row.Key] != saved[row.Key]) continue;
                choices[row.Key] = draft.Choices[row.Key];
                matching++;
            }
            if (matching == conflicts.Count && matching == draft.Stamps.Count) history = draft.History;
        }
        _overlapDrafts[listsMode] = new(stamps, saved, choices, history);
        bool hasUnappliedSelection = conflicts.Any(row => saved[row.Key] == null && choices[row.Key] != null);
        var fallbacks = OverlapFallbacks(plan);
        var selected = new HashSet<string>();
        const int pageSize = 100;
        int page = 0;
        _returnToManualRules = ManualPanel.Visibility == Visibility.Visible;
        _overlapListsMode = model.UsingRoutingLibrary;
        ManualPanel.Visibility = Visibility.Collapsed;
        ListsPanel.Visibility = Visibility.Collapsed;
        OverlapView.Visibility = Visibility.Visible;
        var panel = new DockPanel();
        OverlapContent.Content = panel;
        NotifyNoticeSlotChanged();

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var back = new Button { Style = (Style)FindResource("MigaBackButton"), ToolTip = "Назад" };
        AutomationProperties.SetName(back, "Назад к правилам");
        back.Click += (_, _) => CloseOverlaps();
        header.Children.Add(back);
        var heading = LabelText("Пересечения маршрутов", true);
        heading.FontSize = 23;
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        top.Children.Add(header);

        var card = new Border { Style = (Style)FindResource("MigaListCard") };
        var inner = new DockPanel();
        card.Child = inner;
        panel.Children.Add(card);
        var controls = new StackPanel();
        DockPanel.SetDock(controls, Dock.Top);
        inner.Children.Add(controls);
        var searchBar = new DockPanel();
        var filter = new ComboBox { MinWidth = 140, ItemsSource = new[] { "Все", "Не назначен", "Назначен" },
            SelectedIndex = missingOnly && !hasUnappliedSelection ? 1 : 0 };
        AutomationProperties.SetName(filter, "Статус");
        DockPanel.SetDock(filter, Dock.Right);
        searchBar.Children.Add(filter);
        var filterLabel = new Label
        {
            Content = "Показать", Target = filter, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0), Padding = new Thickness(0)
        };
        DockPanel.SetDock(filterLabel, Dock.Right);
        searchBar.Children.Add(filterLabel);
        var search = new TextBox { MinHeight = 32 };
        AutomationProperties.SetName(search, "Поиск по правилу или источнику");
        searchBar.Children.Add(new Label
        {
            Content = "Поиск", Target = search, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(0)
        });
        searchBar.Children.Add(search);
        controls.Children.Add(searchBar);
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
        controls.Children.Add(actions);
        var bulk = new WrapPanel();
        controls.Children.Add(bulk);
        var bulkHelp = LabelText("Нет общего сервера для выбранных участков. Снимите отметки с части участков или назначьте серверы по одному.");
        bulkHelp.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(bulkHelp, AutomationLiveSetting.Polite);
        controls.Children.Add(bulkHelp);
        var status = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var apply = ActionButton("Применить");
        apply.Style = (Style)FindResource("PrimaryRuleAction");
        DockPanel.SetDock(apply, Dock.Right);
        status.Children.Add(apply);
        var message = LabelText("");
        message.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        status.Children.Add(message);
        controls.Children.Add(status);
        var outcomes = LabelText("");
        AutomationProperties.SetLiveSetting(outcomes, AutomationLiveSetting.Polite);
        controls.Children.Add(outcomes);
        var additional = LabelText("");
        AutomationProperties.SetLiveSetting(additional, AutomationLiveSetting.Polite);
        controls.Children.Add(additional);
        var columns = new DockPanel { Margin = new Thickness(40, 8, 0, 4) };
        var serverColumn = LabelText("Сервер", true);
        serverColumn.Width = 220;
        DockPanel.SetDock(serverColumn, Dock.Right);
        columns.Children.Add(serverColumn);
        columns.Children.Add(LabelText("Правило", true));
        controls.Children.Add(columns);
        var list = new StackPanel();
        inner.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var previousPage = ActionButton("Предыдущая страница");
        var nextPage = ActionButton("Следующая страница");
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
            foreach (var (key, value) in last) choices[key] = value;
            Render();
        };
        fill.Click += (_, _) =>
        {
            if (destinations.SelectedItem is not Destination { Profile: not null } target) return;
            var changes = selected.Where(key => choices[key] != target.Profile).Select(key => (key, choices[key])).ToArray();
            if (changes.Length == 0) return;
            history.Push(changes);
            foreach (var (key, _) in changes) choices[key] = target.Profile;
            Render();
        };
        destinations.SelectionChanged += (_, _) => fill.IsEnabled = destinations.SelectedItem is Destination { Profile: not null };
        search.TextChanged += (_, _) => { page = 0; Render(); };
        filter.SelectionChanged += (_, _) => { page = 0; Render(); };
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
            string warning = AdditionalChanges();
            if (warning != additional.Text)
            {
                additional.Text = warning;
                additional.Visibility = warning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            var changed = conflicts.Where(row => choices[row.Key] != saved[row.Key]).ToArray();
            if (changed.Length == 0) return;
            var keys = conflicts.Where(row => choices[row.Key] != null || choices[row.Key] != saved[row.Key])
                .Select(row => (row.Lists, row.Category, row.Area)).ToHashSet();
            var picks = initial.Where(item => !keys.Contains((item.Lists, item.Category, item.Area))).Concat(
                conflicts.Where(row => choices[row.Key] != null).Select(row => row.Choose(choices[row.Key]!)))
                .OrderBy(item => item.Lists).ThenBy(item => item.Category, StringComparer.Ordinal)
                .ThenBy(item => item.Area, StringComparer.Ordinal).ToArray();
            var shownFallbacks = conflicts.Where(row => choices[row.Key] == null)
                .ToDictionary(row => row.Key, row => fallbacks.GetValueOrDefault(row.Key) ?? []);
            _applyingOverlapChoices = true;
            panel.IsEnabled = false;
            message.Text = "Проверяем маршруты…";
            bool succeeded;
            try { succeeded = await model.ApplyRoutingChoicesAsync(new(1, picks, RetainWorkingRoutes: true), shownFallbacks); }
            finally
            {
                _applyingOverlapChoices = false;
                panel.IsEnabled = true;
            }
            RefreshOverlapActions();
            if (succeeded)
            {
                initial = model.StagedRoutingChoices?.Items ?? [];
                history.Clear();
                RefreshAppliedState();
                Render();
                message.Text = model.PlanAppliedRoutes()?.HasBlocks == true
                    ? "Маршруты сохранены. Участки без безопасного маршрута заблокированы до назначения сервера."
                    : "Маршруты сохранены.";
            }
            else
            {
                if (!ReferenceEquals(appliedPlan, model.PlanAppliedRoutes()))
                {
                    RefreshAppliedState();
                    Render();
                }
                message.Text = model.ApplyPreparedError;
            }
        };
        _refreshOpenOverlaps = () =>
        {
            if (!_applyingOverlapChoices && !ReferenceEquals(appliedPlan, model.PlanAppliedRoutes()))
            {
                RefreshAppliedState();
                Render();
            }
        };
        Render();
        Keyboard.Focus(search);

        Dictionary<(bool Lists, string Category, string Area), RoutingChoice> ReadDiskChoices() =>
            model.SavedActiveRoutingChoices.ToDictionary(item => (item.Lists, item.Category, item.Area));

        void RefreshAppliedState()
        {
            appliedPlan = model.PlanAppliedRoutes();
            foreach (var (key, value) in AppliedOverlapChoices(conflicts)) saved[key] = value;
            diskChoices = ReadDiskChoices();
            fallbacks = OverlapFallbacks(model.PlanLists());
        }

        IEnumerable<Destination> Options(IEnumerable<int> candidates) =>
            candidates.Where(i => snapshot.Servers[i].ProfileId != null)
                .GroupBy(i => snapshot.Servers[i].ProfileId).Where(group => group.Count() == 1)
                .Select(group => new Destination(labels[group.First()], group.Key));

        string AdditionalChanges()
        {
            var otherChanges = model.PendingChanges.Where(change => change.Key is not
                ("routing-choices" or "rule-lists" or "routing-state") && !change.Key.StartsWith("rules:", StringComparison.Ordinal))
                .Select(change => change.Text).ToArray();
            var notes = new List<string>();
            if (!model.DnsResolverEnabled && conflicts.Any(row => row.Category == "domain"))
                notes.Add("При выключенном Fake IP порядок выбора маршрута — приложение, фактический IP, затем домен. Домен учитывается, если правило приложения или IP не определило выход.");
            if (otherChanges.Length > 0)
                notes.Add("При применении также будут сохранены другие ожидающие изменения:" + Environment.NewLine +
                    string.Join(Environment.NewLine, otherChanges));
            return string.Join(Environment.NewLine, notes);
        }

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
            var allowed = rows.FirstOrDefault()?.Candidates.ToHashSet() ?? [];
            foreach (var row in rows)
            {
                allowed.IntersectWith(row.Candidates);
                if (allowed.Count == 0) break;
            }
            allowed.RemoveWhere(index => snapshot.Servers[index].ProfileId is not { } profile ||
                rows.Any(row => HasDuplicateProfile(row, profile)));
            var prior = destinations.SelectedItem as Destination;
            var options = Options(allowed.Order()).ToArray();
            var placeholder = new Destination("Выберите сервер", null);
            destinations.ItemsSource = new[] { placeholder }.Concat(options);
            destinations.SelectedItem = options.FirstOrDefault(option => option == prior) ?? placeholder;
            destinations.IsEnabled = options.Length > 0;
            bulkHelp.Visibility = rows.Length > 0 && options.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            fill.IsEnabled = destinations.SelectedItem is Destination { Profile: not null };
        }

        bool HasDuplicateProfile(RulePlan.Conflict row, string profile)
        {
            int matches = 0;
            foreach (int index in row.Candidates)
                if (snapshot.Servers[index].ProfileId == profile && ++matches > 1) return true;
            return false;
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
            bool hasAppliedLag = diskChoices.Count > 0 && model.HasAppliedLag;
            message.Text = $"Участков {conflicts.Count} · Исходных правил {originCount} · Не назначено {notAssigned} · В черновике {pending}";
            outcomes.Text = FormatOverlapOutcomes(conflicts.Where(row => choices[row.Key] == null), fallbacks);
            outcomes.Visibility = outcomes.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            apply.Content = $"Применить ({pending})";
            apply.Visibility = pending != 0 ? Visibility.Visible : Visibility.Collapsed;
            apply.IsEnabled = pending != 0;
            additional.Text = AdditionalChanges();
            additional.Visibility = additional.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            previousPage.Visibility = nextPage.Visibility = found.Length > pageSize ? Visibility.Visible : Visibility.Collapsed;
            previousPage.IsEnabled = page != 0;
            nextPage.IsEnabled = page + pageSize < found.Length;
            undo.Visibility = history.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
            buttons.Visibility = found.Length > pageSize || history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            list.Children.Clear();
            if (filter.SelectedIndex == 1 && choices.Any(row => row.Value != null && saved[row.Key] != row.Value))
            {
                if (conflicts.Count > pageSize)
                    list.Children.Add(ActionButton("Показать все", () => filter.SelectedIndex = 0));
                else
                    list.Children.Add(LabelText("Фильтр скрывает назначенные участки."));
            }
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
                    history.Push([(row.Key, choices[row.Key])]);
                    choices[row.Key] = target.Profile;
                    Render();
                };
                DockPanel.SetDock(picker, Dock.Right);
                line.Children.Add(picker);
                var effects = choices[row.Key] == null ? fallbacks.GetValueOrDefault(row.Key) : null;
                var rowOutcomes = effects?.Select(effect => DescribeOverlapOutcome(effect, labels)).Distinct().ToArray();
                var origins = row.Origins.Select(origin => $"{origin.Value} · {origin.Label} · {labels[origin.Server]}");
                string headerText = $"{row.Area} · Исходных правил {row.Origins.Length}" +
                    ChoiceStatus(row, hasAppliedLag) +
                    (row.Stale ? " · Выберите сервер заново: источники или доступ изменились" : "");
                var detail = new Expander
                {
                    Header = rowOutcomes == null ? LabelText(headerText) : LabelText(headerText + Environment.NewLine +
                        string.Join(Environment.NewLine, rowOutcomes)),
                    Content = LabelText(string.Join(Environment.NewLine, rowOutcomes is { Length: > 1 }
                        ? effects!.Select(effect => $"{effect.Area} · {DescribeOverlapOutcome(effect, labels)}").Concat(origins)
                        : origins))
                };
                line.Children.Add(detail);
                list.Children.Add(line);
            }
        }

        string ChoiceStatus(RulePlan.Conflict row, bool hasAppliedLag)
        {
            var choice = choices[row.Key];
            var applied = saved[row.Key];
            if (choice == applied) return applied == null ? "" : " · Применено";

            var disk = diskChoices.GetValueOrDefault((row.Lists, row.Category, row.Area));
            string status = hasAppliedLag && disk?.Profile == choice && disk?.Sources == row.Stamp
                ? " · Сохранено, ждёт применения" : " · В черновике";
            return applied == null ? status : status + Environment.NewLine + "Действует: " +
                Options(row.Candidates).Single(option => option.Profile == applied).Label;
        }
    }

    private const string RetainedOverlapRoute = "Сохранится прежний маршрут";
    private const string BlockedOverlapRoute = "Заблокирован до назначения сервера";
    private const string PendingOverlapBlock = "Будет заблокирован";

    private static string DescribeOverlapOutcome(RulePlan.Fallback effect, string[] labels) =>
        effect.Server is int index ? $"{RetainedOverlapRoute} · {labels[index]}" :
            effect.AlreadyBlocked ? BlockedOverlapRoute : PendingOverlapBlock;

    private Dictionary<string, List<RulePlan.Fallback>> OverlapFallbacks(RulePlan plan)
    {
        var applied = _model!.PlanAppliedRoutes();
        if (!ReferenceEquals(_fallbacksForPlan, plan) || !ReferenceEquals(_fallbacksForAppliedPlan, applied))
        {
            _overlapFallbacks = RulePlan.DescribeOverlapFallbacks(_model.OverlapFallbackSnapshot(), applied);
            _fallbacksForPlan = plan;
            _fallbacksForAppliedPlan = applied;
        }
        return _overlapFallbacks;
    }

    private static string FormatOverlapOutcomes(IEnumerable<RulePlan.Conflict> rows,
        Dictionary<string, List<RulePlan.Fallback>> fallbacks)
    {
        int retained = 0;
        int blocked = 0;
        int pending = 0;
        foreach (var row in rows)
        {
            if (!fallbacks.TryGetValue(row.Key, out var areas)) continue;
            if (areas.Any(area => area.Server != null)) retained++;
            if (areas.Any(area => area.AlreadyBlocked)) blocked++;
            if (areas.Any(area => area.Server == null && !area.AlreadyBlocked)) pending++;
        }
        var statuses = new List<string>();
        if (retained > 0) statuses.Add($"{RetainedOverlapRoute} · {retained}");
        if (blocked > 0) statuses.Add($"{BlockedOverlapRoute} · {blocked}");
        if (pending > 0) statuses.Add($"{PendingOverlapBlock} · {pending}");
        return string.Join(Environment.NewLine, statuses);
    }

    private sealed record Destination(string Label, string? Profile);
}
