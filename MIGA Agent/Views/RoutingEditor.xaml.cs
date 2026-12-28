using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Services;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent.Views;

public partial class RoutingEditor : UserControl
{
    private MainViewModel? _model;
    private RedirectKind _kind;
    private IReadOnlyList<RedirectItemViewModel> _all = [];
    private RuleRow[] _visible = [];
    private bool _loading;
    private bool _editingList;
    private readonly Dictionary<(string Profile, RedirectKind Kind), (bool Editing, string Text)> _drafts = [];
    private (string Profile, RedirectKind Kind)? _inputContext;
    private string? _requestedProfile;
    internal NotificationCenter Notifications { get; set; } = new();

    public RoutingEditor()
    {
        InitializeComponent();
        HideDisabled.IsChecked = File.Exists(HideDisabledPath);
        OverlapView.IsVisibleChanged += (_, _) => SetValue(IsEditingOverlapsPropertyKey, OverlapView.IsVisible);
        OverlapView.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Escape || _applyingOverlapChoices) return;
            args.Handled = true;
            CloseOverlaps();
        };
    }

    private void Editor_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_model != null)
        {
            _model.PropertyChanged -= ModelChanged;
            _model.NetworkDraftDiscarded -= ResetOverlapDrafts;
        }
        _drafts.Clear();
        _overlapDrafts.Clear();
        _fallbacksForPlan = null;
        _fallbacksForAppliedPlan = null;
        _overlapFallbacks.Clear();
        _inputContext = null;
        _model = e.NewValue as MainViewModel;
        if (OverlapView?.Visibility == Visibility.Visible) CloseOverlaps();
        if (_model != null)
        {
            _model.PropertyChanged += ModelChanged;
            _model.NetworkDraftDiscarded += ResetOverlapDrafts;
        }
        RefreshServers();
    }

    private void Editor_VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) RefreshServers();
    }

    /// <summary>Slot of the update card in the panel that is currently visible (MIGA-22).</summary>
    internal System.Windows.Controls.ContentControl? UpdateNoticeSlot =>
        OverlapView.Visibility == Visibility.Visible ? OverlapNoticeSlot :
        ListsPanel.Visibility == Visibility.Visible ? ListsNoticeSlot :
        ManualPanel.Visibility == Visibility.Visible ? ManualNoticeSlot : null;

    /// <summary>Raised when the visible panel (and therefore the notice slot) changes.</summary>
    internal event Action? UpdateNoticeSlotChanged;

    private void NotifyNoticeSlotChanged() => UpdateNoticeSlotChanged?.Invoke();

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.UsingRoutingLibrary))
        {
            if (OverlapView.Visibility == Visibility.Visible)
            {
                if (_applyingOverlapChoices || _overlapListsMode == _model!.UsingRoutingLibrary) return;
                CloseOverlaps();
            }
            ListsPanel.Visibility = _model!.UsingRoutingLibrary ? Visibility.Visible : Visibility.Collapsed;
            ManualPanel.Visibility = _model.UsingRoutingLibrary ? Visibility.Collapsed : Visibility.Visible;
            NotifyNoticeSlotChanged();
            RefreshServers();
        }
        else if (IsVisible && e.PropertyName == nameof(MainViewModel.RouteClientProfiles)) RefreshServers();
        else if (IsVisible && e.PropertyName == nameof(MainViewModel.HasPendingVpnChanges))
        {
            RefreshOverlapActions();
            _refreshOpenOverlaps?.Invoke();
        }
    }

    internal void ShowProfile(string profileKey)
    {
        if (OverlapView.Visibility == Visibility.Visible) CloseOverlaps();
        ListFilter.Clear();
        ManualPanel.Visibility = Visibility.Collapsed;
        ListsPanel.Visibility = Visibility.Visible;
        NotifyNoticeSlotChanged();
        _requestedProfile = profileKey;
        ResetInput();
        if (IsVisible) RefreshServers();
    }

    private void RefreshServers()
    {
        if (ServerBox == null || RuleList == null || OverlapView.Visibility == Visibility.Visible) return;
        bool lists = _model?.UsingRoutingLibrary == true;
        BackToLists.Visibility = lists ? Visibility.Visible : Visibility.Collapsed;
        if (!lists)
        {
            ManualPanel.Visibility = Visibility.Visible;
            ListsPanel.Visibility = Visibility.Collapsed;
            NotifyNoticeSlotChanged();
        }
        var selected = ServerBox.SelectedItem as ServerTabViewModel;
        var servers = _model?.RouteClientProfiles.ToArray() ?? [];
        _loading = true;
        ServerBox.ItemsSource = servers;
        var requested = _requestedProfile is { } key ? servers.FirstOrDefault(server => MainViewModel.RuleProfileKey(server.ToServerEntry(includeRules: false)) == key) : null;
        _requestedProfile = null;
        ServerBox.SelectedItem = requested ?? (servers.Contains(selected) ? selected :
            servers.Contains(_model?.HomePrimary) ? _model!.HomePrimary : servers.FirstOrDefault());
        SetFilterOptions(servers, requested);
        _loading = false;
        RefreshLists();
        RefreshOverlapActions();
        if (selected != SelectedServer) ResetInput();
        RefreshRules();
    }

    private ServerTabViewModel? SelectedServer => ServerBox.SelectedItem as ServerTabViewModel;

    private void ServerBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || RuleList == null) return;
        ResetInput();
        RefreshRules();
    }

    private void Category_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out RedirectKind kind) || kind == _kind) return;
        _kind = kind;
        ResetInput();
        RefreshRules();
    }

    private void ResetInput()
    {
        FindRuleBox.Clear();
        EditorStatus.Text = "";
    }

    private void SwitchDraft(ServerTabViewModel? server, bool library)
    {
        (string, RedirectKind)? next = server == null || library ? null :
            (MainViewModel.RuleProfileKey(server.ToServerEntry(includeRules: false)), _kind);
        if (_inputContext == next) return;

        if (_inputContext is { } previous && (_editingList || AddRuleBox.Text.Length != 0))
            _drafts[previous] = (_editingList, AddRuleBox.Text);
        _inputContext = next;
        if (next is { } key && _drafts.Remove(key, out var draft))
            SetListEditing(draft.Editing, draft.Text);
        else
            SetListEditing(false);
    }

    private void RefreshRules()
    {
        var server = SelectedServer;
        _all = server == null ? [] : _model!.GetServerRoutingRules(_kind, server);
        ApplicationTab.Content = $"Приложения ({server?.RedirectProcesses.Count ?? 0})";
        DomainTab.Content = $"Домены ({server?.RedirectDomains.Count ?? 0})";
        AddressTab.Content = $"IP ({server?.RedirectIps.Count ?? 0})";
        EditorFields.IsEnabled = server != null;
        SwitchDraft(server, false);
        EditorStatus.Text = server is null ? "Добавьте сервер на вкладке «Мои серверы»." : "";
        RuleColumnTitle.Text = _kind switch
        {
            RedirectKind.Process => "Приложение",
            RedirectKind.Domain => "Домен",
            _ => "IP-адрес или диапазон"
        };
        RefreshComposer();
        FilterRules();
    }

    private void FindRuleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (RuleList != null) FilterRules();
    }

    private void FilterRules()
    {
        var selected = _visible.Where(row => row.Selected).Select(row => row.Item).ToHashSet();
        _visible = _all.Where(item => item.Value.Contains(FindRuleBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(item => new RuleRow(item, null) { Selected = selected.Contains(item) }).ToArray();
        RuleList.ItemsSource = _visible;
        RefreshControls();
    }

    private void RefreshControls()
    {
        int selected = _visible.Count(row => row.Selected);
        bool filtered = !string.IsNullOrWhiteSpace(FindRuleBox.Text);
        SelectAllBox.IsChecked = selected == 0 ? false : selected == _visible.Length ? true : null;
        SelectAllBox.IsEnabled = _visible.Length != 0;
        ListMenuButton.IsEnabled = !_editingList && _all.Count != 0;
        DeleteButton.IsEnabled = !_editingList && selected != 0;
        SelectionActions.Visibility = selected == 0 ? Visibility.Collapsed : Visibility.Visible;
        SelectedRuleCount.Text = $"Выбрано {selected}";
        RuleCount.Text = SelectedServer == null ? "" : filtered ? $"Найдено {_visible.Length} из {_all.Count}" : $"Правил {_all.Count}";
        EmptyRules.Visibility = SelectedServer != null && _visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyRules.Text = filtered ? "Поиск ничего не нашёл" : "Правил пока нет";
        RefreshAddButton();
    }

    private string RuleInputHelp => _kind switch
    {
        RedirectKind.Process => "Одно имя EXE на строку, например browser.exe.",
        RedirectKind.Domain => "Домен или маска поддоменов, например *.example.org.",
        _ => "IPv4/IPv6, CIDR или диапазон, по одному на строку."
    };

    private void RefreshComposer()
    {
        bool applications = _kind == RedirectKind.Process;
        ComposerTitle.Content = _editingList ? "Редактировать список" : "Новые правила";
        AddButton.Content = _editingList ? "Готово" : "Добавить правила";
        AddHelp.Text = RuleInputHelp;
        CloseEditButton.Visibility = _editingList ? Visibility.Visible : Visibility.Collapsed;
        PickButton.Visibility = _editingList ? Visibility.Collapsed : Visibility.Visible;
        PickButton.Content = applications ? "Процессы…" : "Перенести с другого сервера…";
        PickButton.ToolTip = applications ? "Выбрать из списка приложений и процессов" : null;
        PickButton.Margin = new Thickness(0, 6, applications ? 3 : 0, 0);
        BrowseExeButton.Visibility = !_editingList && applications ? Visibility.Visible : Visibility.Collapsed;
        TransferButton.Visibility = BrowseExeButton.Visibility;
    }

    private void RefreshAddButton() =>
        AddButton.IsEnabled = SelectedServer != null && (_editingList || !string.IsNullOrWhiteSpace(AddRuleBox.Text));

    private void AddRuleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (AddButton != null) RefreshAddButton();
    }

    private void RuleSelected_Click(object sender, RoutedEventArgs e) => RefreshControls();

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SetVisibleSelection(_visible.Any(row => !row.Selected));

    private void ClearSelection_Click(object sender, RoutedEventArgs e) => SetVisibleSelection(false);

    private void SetVisibleSelection(bool select)
    {
        foreach (var row in _visible) row.Selected = select;
        RuleList.Items.Refresh();
        RefreshControls();
    }

    private void ListMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = ListMenuButton.ContextMenu;
        menu.PlacementTarget = ListMenuButton;
        menu.IsOpen = true;
    }

    private void EditList_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedServer is not { } server) return;
        SetListEditing(true, _model!.GetRoutingRuleList(_kind, server));
        EditorStatus.Text = "";
        AddRuleBox.Focus();
    }

    private void CloseEdit_Click(object sender, RoutedEventArgs e)
    {
        SetListEditing(false);
        EditorStatus.Text = "";
        AddRuleBox.Focus();
    }

    private void SetListEditing(bool editing, string text = "")
    {
        _editingList = editing;
        AddRuleBox.Text = text;
        RefreshComposer();
        RefreshControls();
    }

    private bool ResolveManualConflict(Models.ClientConfig candidate, int index, List<string> warnings)
    {
        var servers = _model!.SavedClientProfiles.ToArray();
        var item = ManualRules(candidate.Servers[index], _model.RoutingServerLabel(servers[index]));
        return ResolveActivation(candidate, item, index, true, warnings, servers);
    }

    private void SaveList()
    {
        if (SelectedServer is not { } server) return;
        bool declined = false;
        bool Confirm(string action, IReadOnlyList<string> changes)
        {
            var dialog = new IssuesDialog("Подтвердите изменение списка",
                $"Правки для «{server.DisplayName}» будут сохранены при применении изменений.", changes, action)
                { Owner = Window.GetWindow(this) };
            declined = dialog.ShowDialog() != true;
            return !declined;
        }

        bool replaced = _model!.ReplaceRoutingRules(_kind, server, AddRuleBox.Text, Confirm, out string report, allowOverlaps: true);
        if (replaced || (!declined && report.Length == 0)) SetListEditing(false);
        if (replaced) RefreshRules();
        Notify(report, replaced ? NotificationKind.Success : NotificationKind.Warning);
    }

    private void Delete_Click(object sender, RoutedEventArgs e) => DeleteRules(all: false);
    private void DeleteAll_Click(object sender, RoutedEventArgs e) => DeleteRules(all: true);

    private void DeleteRules(bool all)
    {
        if (_editingList || SelectedServer is not { } server) return;
        var items = all ? _all : _visible.Where(row => row.Selected).Select(row => row.Item).ToArray();
        bool Confirm(int count) => MessageDialog.Confirm(Window.GetWindow(this),
            $"Удалить правил: {count}. Сервер «{server.DisplayName}», категория «{CategoryName()}».",
            "Удалить правила", defaultYes: false);
        int removed = _model!.DeleteServerRoutingRules(_kind, server, items, Confirm);
        if (removed == 0) return;
        RefreshRules();
        Notify($"Удалено правил: {removed}. Примените изменения для сохранения.", NotificationKind.Success);
    }

    private string CategoryName() => _kind switch
    {
        RedirectKind.Process => "Приложения", RedirectKind.Domain => "Домены", _ => "IP"
    };

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_editingList) SaveList();
        else AddRules([], AddRuleBox.Text);
    }

    private void BrowseExe_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Выбрать приложения Windows", Filter = "Программы Windows (*.exe)|*.exe", Multiselect = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            AddRules(ExeAvatar.Register(dialog.FileNames).ToArray(), string.Empty);
    }

    private void AddRules(IEnumerable<string> selected, string typed)
    {
        if (SelectedServer is not { } server) return;
        var invalid = typed.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => RoutingRuleInput.Normalize(_kind, value) == null).ToArray();
        if (invalid.Length != 0)
        {
            Notify($"Неверный ввод: {string.Join(", ", invalid.Take(3))}. {AddHelp.Text}", NotificationKind.Warning);
            return;
        }
        bool assigned = _model!.AssignRoutingRules(_kind, server, selected, typed, ConfirmTransfer, out string report, allowOverlaps: true);
        if (assigned)
        {
            AddRuleBox.Clear();
            RefreshRules();
        }
        Notify(report, assigned ? NotificationKind.Success : NotificationKind.Warning);
    }

    private bool ConfirmTransfer(string target, IReadOnlyList<string> rules) => new IssuesDialog("Подтвердите перенос правил",
        $"Перенести правила ({rules.Count}) на «{target}»?", rules, "Подтвердить перенос") { Owner = Window.GetWindow(this) }.ShowDialog() == true;

    private void Pick_Click(object sender, RoutedEventArgs e) => ShowRulePicker(transferOnly: _kind != RedirectKind.Process);

    private void Transfer_Click(object sender, RoutedEventArgs e) => ShowRulePicker(transferOnly: true);

    private void ShowRulePicker(bool transferOnly)
    {
        if (SelectedServer is not { } server) return;
        var picker = new RoutingAssignmentsWindow(_model!, _kind, server, transferOnly) { Owner = Window.GetWindow(this) };
        if (picker.ShowDialog() != true) return;
        RefreshRules();
        Notify(picker.Report, NotificationKind.Success);
    }

    private void Notify(string message, NotificationKind kind)
    {
        EditorStatus.Text = message;
        EditorStatus.SetResourceReference(ForegroundProperty, kind == NotificationKind.Warning
            ? "SystemFillColorCriticalBrush" : "TextFillColorPrimaryBrush");
        ((ScrollViewer)EditorStatus.Parent).ScrollToTop();
    }

    private sealed class RuleRow(RedirectItemViewModel item, IEnumerable<string>? sources)
    {
        public bool Editable => sources == null;
        public string Label => sources == null ? Item.Value : $"{Item.Value}  ·  {string.Join(", ", sources)}";
        public RedirectItemViewModel Item { get; } = item;
        public bool Selected { get; set; }
    }
}
