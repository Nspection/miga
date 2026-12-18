using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MIGA_Agent.Services;
using Rules = MIGA_Agent.Models.RuleList;
using Result = MIGA_Agent.Services.RuleCatalog.Result;

namespace MIGA_Agent.Views;

public partial class RoutingEditor
{
    internal Func<string, string, long, int, Task<Result[]>> LoadCatalog { get; set; } =
        (source, query, id, page) => RuleCatalog.Load(source, query, id, page);

    private sealed class CatalogRow(Result entry, Rules? local, bool taken,
        Dictionary<long, Result> selection, Action changed)
    {
        public Result Entry => entry;
        public string Name => entry.Name;
        public string Author => entry.Author;
        public string PlatformLabel => entry.PlatformLabel;
        public long Version => entry.Version;
        public bool Available => local == null ? !taken : entry.Version > local.Version;
        public string ActionLabel => local == null ? taken ? "Название занято" : "Добавить" :
            Available ? $"Обновить · v{local.Version} → v{Version}" : $"Уже добавлен · v{local.Version}";
        public bool Selected
        {
            get => selection.ContainsKey(entry.Id);
            set
            {
                if (value && Available) selection[entry.Id] = entry;
                else selection.Remove(entry.Id);
                changed();
            }
        }
    }

    internal static (List<Rules> Lists, string Diff) PrepareCatalog(
        IEnumerable<Rules> original, string source, IEnumerable<Result> entries)
    {
        var lists = original.ToList();
        var lines = new List<string>();
        var ids = new HashSet<long>();
        foreach (var entry in entries)
        {
            if (!ids.Add(entry.Id)) throw new InvalidDataException("Список повторяется в ответе каталога.");
            var old = RuleCatalog.LocalCopy(lists, source, entry.Id);
            var list = entry.ToList(old?.Source ?? source, old?.Id);
            if (old != null)
            {
                if (entry.Version <= old.Version)
                    throw new InvalidDataException($"«{old.Name}» уже установлен в версии v{old.Version} или новее.");
                list = list with { Name = old.Name, InactiveIpv6 = old.InactiveIpv6, UnassignedEnabled = old.UnassignedEnabled };
                lists[lists.IndexOf(old)] = list;
            }
            else lists.Add(list);
            lines.Add(old == null ? $"Добавить без назначения · {list.Name} · v{list.Version}"
                : $"Обновить · {list.Name} · v{old.Version} → v{list.Version}");
            var previous = old == null ? [] : RuleLines(old).ToArray();
            var current = RuleLines(list).ToArray();
            int count = lines.Count;
            lines.AddRange(current.Except(previous).Select(value => "+ " + value));
            lines.AddRange(previous.Except(current).Select(value => "− " + value));
            if (count == lines.Count) lines.Add(old == null ? "Нет правил." : "Состав правил не изменился.");
            lines.Add("");
        }
        RulePlan.Validate(new() { RuleLists = lists });
        return (lists, string.Join(Environment.NewLine, lines));
    }

    private static IEnumerable<string> RuleLines(Rules list) => list.Apps.Select(x => "Приложение · " + x)
        .Concat(list.Domains.Select(x => "Домен · " + x)).Concat(list.Ips.Select(x => "IP · " + x));

    private void Catalog(Rules? before)
    {
        if (_model == null) return;
        string source;
        try { source = before?.Source ?? RuleCatalog.Source; }
        catch (Exception ex) { ListStatus.Text = ex.Message; return; }
        if (!RuleCatalog.Valid(source)) { ListStatus.Text = "Укажите источник правил в настройках."; return; }

        var dialog = Dialog(before == null ? "Каталог правил" : "Обновление списка", out var panel, out var buttons);
        dialog.Width = Math.Min(820, SystemParameters.WorkArea.Width);
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        header.Children.Add(LabelText(source));
        var tools = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
        if (before == null) header.Children.Add(tools);
        var entirePage = new CheckBox { Content = "Вся страница", VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0) };
        tools.Children.Add(entirePage);
        var search = new TextBox { MaxLength = 100 };
        System.Windows.Automation.AutomationProperties.SetName(search, "Поиск по каталогу");
        var status = LabelText("");
        header.Children.Add(status);
        var results = (DataGrid)((DataTemplate)FindResource("CatalogTable")).LoadContent();
        var preview = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(results);
        int page = 1;
        string query = "";
        var selected = new Dictionary<long, Result>();
        var original = _model.RuleLists.ToArray();
        List<Rules>? pending = null;
        bool busy = false;
        bool reviewing = false;
        var back = ActionButton("К выбору");
        var view = ActionButton("Просмотр");
        var accept = ActionButton("Импортировать");
        var next = ActionButton("→");
        var prior = ActionButton("←");
        back.Click += (_, _) => ShowResults();
        view.Click += (_, _) =>
        {
            if (results.SelectedItem is CatalogRow row) Review([row.Entry], true);
        };
        accept.Click += (_, _) =>
        {
            if (!reviewing)
            {
                Review(selected.Values.ToArray(), false);
                return;
            }
            if (pending == null) return;
            if (!_model.RuleLists.SequenceEqual(original) || !_model.CanInteractWithConfiguration)
            {
                status.Text = "Настройки изменились. Откройте каталог заново.";
                return;
            }
            try
            {
                var candidate = _model.RoutingSnapshot();
                candidate.RuleLists = [.. pending];
                var edited = pending.Where(l => original.Any(old => old.Id == l.Id && old != l));
                if (!ResolveNamedEdits(candidate, edited, dialog)) return;
                pending = candidate.RuleLists;
            }
            catch (InvalidDataException ex)
            {
                status.Text = "Библиотека не изменена. " + ex.Message;
                return;
            }
            _model.RuleLists.Clear();
            _model.RuleLists.AddRange(pending);
            dialog.Close();
            Changed();
        };
        buttons.Children.Add(back);
        buttons.Children.Add(view);
        buttons.Children.Add(accept);
        IEnumerable<CatalogRow> AvailableRows() => results.Items.OfType<CatalogRow>().Where(row => row.Available);
        entirePage.Click += (_, _) =>
        {
            var available = AvailableRows().ToArray();
            bool select = available.Any(row => !row.Selected);
            foreach (var row in available)
                if (select) selected[row.Entry.Id] = row.Entry;
                else selected.Remove(row.Entry.Id);
            results.Items.Refresh();
            RefreshActions();
        };
        results.SelectionChanged += (_, _) => RefreshActions();
        next.Click += (_, _) => Browse(query, page + 1);
        prior.Click += (_, _) => Browse(query, page - 1);
        var find = ActionButton("Найти", () => Browse(search.Text.Trim(), 1));
        search.KeyDown += (_, e) => { if (e.Key == Key.Enter) Browse(search.Text.Trim(), 1); };
        foreach (var button in new[] { next, prior, find })
        {
            DockPanel.SetDock(button, Dock.Right);
            tools.Children.Add(button);
        }
        tools.Children.Add(search);

        void RefreshActions()
        {
            results.IsEnabled = tools.IsEnabled = !busy;
            tools.Visibility = reviewing ? Visibility.Collapsed : Visibility.Visible;
            var available = AvailableRows().ToArray();
            int marked = available.Count(row => row.Selected);
            entirePage.IsEnabled = available.Length != 0;
            entirePage.IsChecked = marked == 0 ? false : marked == available.Length ? true : null;
            prior.IsEnabled = page > 1;
            next.IsEnabled = results.Items.Count > 0;
            back.Visibility = reviewing && before == null ? Visibility.Visible : Visibility.Collapsed;
            view.Visibility = !reviewing && before == null ? Visibility.Visible : Visibility.Collapsed;
            view.IsEnabled = !busy && results.SelectedItem != null;
            accept.Visibility = (!reviewing && before == null || pending != null) ? Visibility.Visible : Visibility.Collapsed;
            accept.IsEnabled = !busy && (reviewing ? pending != null : selected.Count > 0);
            int updates = selected.Values.Count(r => RuleCatalog.LocalCopy(original, source, r.Id) != null);
            accept.Content = before != null ? "Обновить" : !reviewing && updates == 0 ? $"Импортировать ({selected.Count})"
                : updates == 0 ? $"Добавить ({selected.Count})" : updates == selected.Count ? $"Обновить ({updates})"
                : $"Добавить ({selected.Count - updates}) и обновить ({updates})";
        }

        void ShowResults()
        {
            pending = null;
            reviewing = false;
            panel.Children.Remove(preview);
            if (!panel.Children.Contains(results)) panel.Children.Add(results);
            status.Text = $"Страница {page} · Найдено {results.Items.Count}";
            RefreshActions();
        }

        async void Browse(string term, int target)
        {
            if (busy) return;
            busy = true;
            RefreshActions();
            status.Text = "Загрузка…";
            try
            {
                var entries = await LoadCatalog(source, term, 0, target);
                if (!dialog.IsVisible) return;
                if (entries.DistinctBy(r => r.Id).Count() != entries.Length)
                    throw new InvalidDataException("Каталог вернул повторяющиеся списки.");
                query = term;
                page = target;
                results.ItemsSource = entries.Select(r => new CatalogRow(r, RuleCatalog.LocalCopy(original, source, r.Id),
                    original.Any(l => l.Name.Equals(r.Name.Trim(), StringComparison.OrdinalIgnoreCase)), selected, RefreshActions)).ToArray();
                ShowResults();
            }
            catch (Exception ex) { status.Text = CatalogError(ex); }
            finally { busy = false; RefreshActions(); }
        }

        async void Review(Result[] entries, bool viewOnly)
        {
            if (busy) return;
            busy = true;
            RefreshActions();
            try
            {
                var loaded = new List<Result>();
                var ids = before == null ? entries.Select(r => r.Id).ToArray() : [before.RemoteId];
                foreach (long id in ids)
                {
                    status.Text = $"Загрузка · {loaded.Count + 1} из {ids.Length}…";
                    var row = (await LoadCatalog(source, "", id, 1)).Single();
                    if (!dialog.IsVisible) return;
                    if (row.Id != id) throw new InvalidDataException("Источник вернул другой список.");
                    loaded.Add(row);
                }
                if (viewOnly || before != null && loaded.Single().Version <= before.Version)
                {
                    var list = loaded.Single().ToList(source);
                    status.Text = viewOnly ? $"{list.Name} · v{list.Version} · Правил {list.Count}"
                        : $"Установлена версия v{before!.Version}. На сайте v{list.Version}. Обновлений нет.";
                    preview.Text = string.Join(Environment.NewLine, RuleLines(list));
                }
                else
                {
                    var batch = PrepareCatalog(original, source, loaded);
                    pending = batch.Lists;
                    preview.Text = batch.Diff;
                    status.Text = loaded.Any(r => RuleCatalog.LocalCopy(original, source, r.Id) != null)
                        ? "Проверьте изменения. Обновление заменит правила, включая местные правки. Назначения и активность сохранятся."
                        : "Проверьте состав списков. Новые списки добавятся без назначения.";
                }
                reviewing = true;
                panel.Children.Remove(results);
                panel.Children.Add(preview);
                preview.ScrollToHome();
            }
            catch (Exception ex) { status.Text = CatalogError(ex); }
            finally { busy = false; RefreshActions(); }
        }

        dialog.Loaded += (_, _) =>
        {
            if (before == null) Browse("", 1);
            else Review([], false);
        };
        dialog.ShowDialog();
    }

    private static string CatalogError(Exception ex) => ex is System.Net.Http.HttpRequestException
        { HttpRequestError: System.Net.Http.HttpRequestError.SecureConnectionError }
        ? "Не удалось установить защищённое соединение. Проверьте адрес репозитория и доверие к сертификату в Windows."
        : "Не удалось загрузить списки. " + ex.Message;
}
