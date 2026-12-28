using System.IO;
using System.Globalization;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow : Window
{
    private Window DialogOwner => Window.GetWindow(root) ?? this;

    private readonly ISshManager? ssh;
    private readonly bool managedByCard;
    private readonly Action<Guid>? invitationDisplayed;
    private readonly string? serverName;
    private bool running;
    private Action? showList;
    private Action? showNew;
    private readonly Label expiryLabel = new();
    private Button? saveChanges;
    private bool editing;
    private bool HasDraft => editing && (clients.SelectedItem is ClientRow row
        ? row.HasDetails && (name.Text != row.Name || limit.Text != row.Limit.ToString(CultureInfo.InvariantCulture) ||
            days.Text.Length > 0 || (role.IsChecked == true) != (row.Role == "admin") || HasTransitDraft)
        : name.Text.Length > 0 || timed.IsChecked == true || protocol.SelectedIndex > 0 || via.MirrorEnabled || limit.Text != "1" || role.IsChecked == true);

    private bool CanLeaveEditor() => !HasDraft || MessageBox.Show(DialogOwner,
        "Отказаться от несохранённых изменений приглашения?", "Параметры доступа",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    private bool issuanceInFlight;
    private bool closed;
    private readonly ServerAdminRequest request;
    private readonly Func<string, Task> applyInvitation;
    private readonly Func<IReadOnlySet<string>, Task>? syncLocalInvitations;
    internal Func<ServerAdminRequest, Task>? SyncPinnedInvitations { get; init; }
    internal Action? OpenServiceSettings { get; init; }
    private readonly ListBox clients = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        MaxHeight = double.PositiveInfinity
    };
    private readonly TextBlock emptyList = new()
    {
        Text = "Приглашений пока нет", HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly StackPanel settingsGroup = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBox maxSessions = new() { Text = "64", Width = 80 };
    private readonly TextBox name = new();
    private readonly TextBox limit = new() { Text = "1", Width = 96, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox days = new() { Width = 96, HorizontalAlignment = HorizontalAlignment.Left, MaxLength = 5 };
    private readonly StackPanel expiryField = new() { Visibility = Visibility.Collapsed };
    private readonly CheckBox role = new() { Content = "Администратор", IsChecked = false };
    private readonly StackPanel roleField = new() { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock roleHint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private ServerAdminChannel? observedChannel;
    private ClientRow[] previousRows = [];
    private string? previousBinding;
    private string? roleRestriction;
    private readonly TextBlock clientIdentity = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private bool supportsClientRoles;
    private bool supportsAdminClaim;
    private ulong? settingsRevision;
    private bool modern;
    private bool idempotentIssuance;
    private readonly NotificationCenter notifications;
    private readonly Grid root = new() { Margin = new Thickness(16) };
    private readonly WrapPanel actions = new() { Margin = new Thickness(0, 8, 0, 4) };
    private readonly List<Button> selectedActions = [];
    private Button create = null!;
    private readonly TextBlock editorTitle = new() {Text = "Создать приглашение", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6)};
    private sealed record ClientRow(string Id, string Name, uint Limit, int Sessions, string Role, ulong? Revision, bool HasDetails = true, long ExpiresAt = 0, bool Pending = false, Route? Route = null, bool RouteUnconfirmed = false, bool Stale = false)
    {
        public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : StringInfo.GetNextTextElement(Name);
        public bool Editable => !RouteUnconfirmed && Route?.Target == null;
        private string TransitStatus => Route!.Revoked ? "Отозвано" : Route.Disabled ? "Отключено" :
            ExpiresAt > 0 && ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? "Срок истёк" :
            !Route.Issued ? "Настройка не завершена" : "Действует";
        public string Access => Stale ? "Последние подтверждённые данные · требуется обновление" :
            RouteUnconfirmed ? "Маршрут и права изменения не подтверждены" :
            !Editable ? TransitStatus + " · " + Route!.ProtocolLabel : !HasDetails ? "Сведения недоступны" :
            (Route?.Description ?? "MIGA · Напрямую") + " · " + (Pending ? "Администратор · ожидает активации" : Role == "admin" ? "Администратор" : "VPN") +
            (ExpiresAt > 0 ? $" · до {DateTimeOffset.FromUnixTimeSeconds(ExpiresAt).ToLocalTime():g}" : "") + $" · ID {Id}";
        public string Count => Sessions < 0 ? "Нет данных · активность не подтверждена" :
            $"{(Route?.Target != null ? "Транзитных" : "Сеансов")} {Sessions} / {(Route?.Shared == true || Limit == 0 ? "общий" : Limit.ToString(CultureInfo.InvariantCulture))}" + (Editable ? "  ›" : "");
        public string Display => !Editable ? $"{Name} · {Access} · {Count}" : !HasDetails ? $"ID {Id} — сведения недоступны" : $"{Name} — подключений: {Sessions}, лимит: {(Limit == 0 ? "общий лимит сервера" : Limit.ToString(CultureInfo.InvariantCulture))}" +
            (Role == "admin" ? " · Администратор сервера" : " · Пользователь") +
            (ExpiresAt > 0 ? $" · до {DateTimeOffset.FromUnixTimeSeconds(ExpiresAt).ToLocalTime():g}" : "");
    }

    public ServerClientsWindow(ISshManager ssh, Func<string, Task> applyInvitation, bool sharing = false, string? server = null, Func<Task>? connectThisDevice = null,
        Func<IReadOnlySet<string>, Task>? syncLocalInvitations = null)
        : this(ServerAdministration.ViaSsh(ssh), applyInvitation, sharing, server, connectThisDevice, syncLocalInvitations, ssh)
    {
    }

    internal ServerClientsWindow(ServerAdminRequest request, Func<string, Task> applyInvitation, bool sharing = false, string? server = null,
        Func<Task>? connectThisDevice = null, Func<IReadOnlySet<string>, Task>? syncLocalInvitations = null,
        ISshManager? ssh = null, bool managedByCard = false, Action<Guid>? invitationDisplayed = null)
    {
        serverName = string.IsNullOrWhiteSpace(server) ? null : server;
        this.ssh = ssh;
        this.managedByCard = managedByCard;
        this.invitationDisplayed = invitationDisplayed;
        Closing += (_, args) => args.Cancel |= issuanceInFlight || (managedByCard && !CanLeaveEditor());
        Closed += (_, _) => closed = true;
        this.request = managedByCard ? request : ServerAdministration.WithMutationRetries(request);
        this.applyInvitation = applyInvitation;
        this.syncLocalInvitations = syncLocalInvitations;
        Title = sharing ? "Поделиться — создать приглашение для устройства" : "Приглашения" + (string.IsNullOrWhiteSpace(server) ? "" : " — " + server);
        Width = 960;
        Height = 540;
        MinWidth = 850;
        MinHeight = 365;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = root;

        var settings = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        settings.Children.Add(new Label { Content = "Максимум подключений сервера (1–512)", Target = maxSessions, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 0, 8, 0) });
        maxSessions.Margin = new Thickness(0, 0, 8, 0);
        settings.Children.Add(maxSessions);
        var saveSettings = new Button { Content = "Сохранить лимит сервера", Padding = new Thickness(12, 5, 12, 5) };
        saveSettings.Click += async (_, _) => await RunAsync(SaveSettingsAsync);
        settings.Children.Add(saveSettings);
        var summary = new DockPanel();
        var configure = new Button { Content = managedByCard ? "Настройки" : "Настроить" };
        AdminLayout.Action(configure);
        DockPanel.SetDock(configure, Dock.Right);
        summary.Children.Add(configure);
        var total = AdminLayout.Caption("", true);
        total.SetBinding(TextBlock.TextProperty, new Binding(nameof(TextBox.Text)) { Source = maxSessions, StringFormat = "Общий лимит · {0}" });
        summary.Children.Add(total);
        settingsGroup.Children.Add(summary);
        settingsGroup.Children.Add(settings);
        settings.Visibility = Visibility.Collapsed;
        configure.Click += (_, _) =>
        {
            if (managedByCard)
            {
                OpenServiceSettings?.Invoke();
                return;
            }
            bool expand = settings.Visibility != Visibility.Visible;
            settings.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            configure.Content = expand ? "Свернуть" : "Настроить";
        };
        Grid.SetRow(settingsGroup, 2);
        root.Children.Add(settingsGroup);

        var list = new DockPanel();
        Grid.SetRow(list, 1);
        root.Children.Add(list);
        var listHeader = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(listHeader, Dock.Top);
        list.Children.Add(listHeader);
        DockPanel.SetDock(removalSummary, Dock.Top);
        AutomationProperties.SetLiveSetting(removalSummary, AutomationLiveSetting.Polite);
        list.Children.Add(removalSummary);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,16,0) };
        listHeader.Children.Add(commands);
        var begin = new Button { Content = "Создать приглашение", Margin = new Thickness(0, 0, 8, 4), Padding = new Thickness(12, 7, 12, 7) };
        AdminLayout.Action(begin, true);
        commands.Children.Add(begin);
        var refresh = new Button { Content = "Обновить приглашения", Padding = new Thickness(12, 7, 12, 7) };
        AutomationProperties.SetName(refresh, "Обновить список");
        refresh.Click += async (_, _) => await RunAsync(RefreshAsync);
        AdminLayout.Action(refresh);
        refresh.Margin = new Thickness(0,0,0,4);
        commands.Children.Add(refresh);
        clients.SetResourceReference(BackgroundProperty, "VpsSurfaceBrush");
        clients.BorderThickness = new Thickness(0);
        clients.ItemTemplate = InvitationTemplate();
        var clientStyle = new Style(typeof(ListBoxItem), TryFindResource(typeof(ListBoxItem)) as Style);
        clientStyle.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        clientStyle.Setters.Add(new Setter(AutomationProperties.NameProperty, new Binding(nameof(ClientRow.Display))));
        clients.ItemContainerStyle = clientStyle;
        ScrollViewer.SetHorizontalScrollBarVisibility(clients, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(clients, ScrollBarVisibility.Auto);
        ScrollViewer.SetCanContentScroll(clients, true);
        VirtualizingPanel.SetScrollUnit(clients, ScrollUnit.Pixel);
        if (connectThisDevice != null)
        {
            var listActions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(listActions, Dock.Bottom);
            list.Children.Add(listActions);
            AddButton("Подключить это устройство", connectThisDevice, listActions);
        }
        var listContent = new Grid();
        listContent.Children.Add(clients);
        emptyList.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        listContent.Children.Add(emptyList);
        list.Children.Add(listContent);
        var fields = new StackPanel();
        var scroll = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var routeDetailsAction = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        clients.SelectionChanged += (_, _) =>
        {
            if (clients.SelectedItem is ClientRow row)
            {
                editorTitle.Text = row.RouteUnconfirmed ? "Сведения о приглашении" : row.HasDetails ? "Изменить приглашение" : "Сведения недоступны";
                name.Text = row.Name;
                limit.Text = row.HasDetails ? row.Limit.ToString(CultureInfo.InvariantCulture) : "";
                role.IsChecked = row.Role == "admin";
                clientIdentity.Text = row.RouteUnconfirmed ? $"ID {row.Id} · {row.Access}. Обновите список." :
                    row.Revision is { } revision ? $"ID {row.Id} · ревизия {revision}" : $"ID {row.Id}";
            }
            else
            {
                editorTitle.Text = "Создать приглашение";
                clientIdentity.Text = "";
                name.Clear();
                limit.Text = "1";
                role.IsChecked = false;
            }
            days.Clear();
            UpdateRoleEditor();
            bool editable = clients.SelectedItem is null or ClientRow { HasDetails: true, Editable: true, Route: null or { Issued: true, Revoked: false } };
            name.IsEnabled = limit.IsEnabled = days.IsEnabled = editable;
            foreach (var button in selectedActions) button.IsEnabled = clients.SelectedItem is ClientRow { HasDetails: true, RouteUnconfirmed: false }
                and not ClientRow { Route: { Issued:false } or { Revoked:true } };
            if (clients.SelectedItem != null) ShowEditor();
            UpdateRemovalPresentation();
        };
        Grid.SetRow(scroll, 1);
        scroll.Visibility = Visibility.Collapsed;
        root.Children.Add(scroll);
        var cancel = new Button { Content = "‹ К приглашениям", Margin = new Thickness(0, 0, 0, 10) };
        fields.Children.Add(cancel);
        void ShowEditor()
        {
            editing = true;
            expiryLabel.Content = clients.SelectedItem == null ? "Срок в днях (от 1)" : "Срок в днях (0 — бессрочно, пусто — без изменения)";
            ConfigureRouteEditor(clients.SelectedItem as ClientRow);
            list.Visibility = settingsGroup.Visibility = Visibility.Collapsed;
            scroll.Visibility = Visibility.Visible;
            scroll.ScrollToTop();
            create.Visibility = clients.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
            foreach (var button in selectedActions)
                button.Visibility = clients.SelectedItem is null or ClientRow { Editable: false } or ClientRow { Route: { Revoked:true } or { Issued:false } } ? Visibility.Collapsed : Visibility.Visible;
            UpdateRoleEditor();
        }
        void ShowList()
        {
            editing = false;
            LeaveTransitEditor();
            clients.SelectedItem = null;
            name.Clear();
            days.Clear();
            limit.Text = "1";
            role.IsChecked = false;
            scroll.Visibility = Visibility.Collapsed;
            list.Visibility = Visibility.Visible;
            settingsGroup.Visibility = modern || ssh != null ? Visibility.Visible : Visibility.Collapsed;
            begin.Focus();
        }
        showList = ShowList;
        showNew = () => { ShowList(); ShowEditor(); name.Focus(); };
        cancel.Click += async (_, _) =>
        {
            if (!CanLeaveEditor()) return;
            ShowList();
            if (attempt != null) await RunAsync(RefreshClientsOnlyAsync);
        };
        begin.Click += (_, _) => { ShowEditor(); name.Focus(); };
        editorTitle.FontSize = 18;
        fields.Children.Add(editorTitle);
        fields.Children.Add(clientIdentity);
        fields.Children.Add(routeDetailsAction);
        var identity = new Grid();
        identity.ColumnDefinitions.Add(new ColumnDefinition());
        identity.ColumnDefinitions.Add(new ColumnDefinition());
        limit.Width = days.Width = double.NaN;
        limit.HorizontalAlignment = days.HorizontalAlignment = HorizontalAlignment.Stretch;
        var nameField = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        nameField.Children.Add(new Label { Content = "Имя", Target = name, Padding = new Thickness(0, 0, 0, 4) });
        nameField.Children.Add(name);
        identity.Children.Add(nameField);
        var limitField = new StackPanel();
        limitField.Children.Add(new Label { Content = "Количество", Target = limit, Padding = new Thickness(0, 0, 0, 4) });
        limit.ToolTip = "Если указан 0, действует только общий лимит сервера.";
        limitField.Children.Add(limit);
        Grid.SetColumn(limitField, 1);
        identity.Children.Add(limitField);
        fields.Children.Add(identity);
        expiryLabel.Target = days;
        expiryField.Children.Add(expiryLabel);
        expiryField.Children.Add(days);
        var access = new Grid { Margin = new Thickness(0, 12, 0, 12) };
        access.ColumnDefinitions.Add(new ColumnDefinition());
        access.ColumnDefinitions.Add(new ColumnDefinition());
        expiryField.Margin = new Thickness(0, 0, 12, 0);
        access.Children.Add(expiryField);
        roleField.Children.Add(role);
        roleField.Children.Add(roleHint);
        role.Checked += (_, _) => UpdateRoleEditor();
        role.Unchecked += (_, _) => UpdateRoleEditor();
        Grid.SetColumn(roleField, 1);
        access.Children.Add(roleField);
        AddRouteFields(fields, access);
        AddTransitActions(fields, routeDetailsAction, scroll);
        AutomationProperties.SetLiveSetting(removalDetail, AutomationLiveSetting.Polite);
        fields.Children.Add(removalDetail);
        fields.Children.Add(actions);
        create = new Button { Content = "Создать", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36 };
        create.Click += async (_, _) => await RunAsync(AddAsync);
        Accent(create);
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(create, 2);
        create.VerticalAlignment = VerticalAlignment.Bottom;
        create.Margin = new Thickness(12, 0, 0, 0);
        identity.Children.Add(create);
        listHeader.Children.Add(accessSummary);
        var save = AddButton("Сохранить изменения", UpdateAsync);
        saveChanges = save;
        Accent(save);
        selectedActions.Add(save);
        selectedActions.Add(AddButton("Отключить текущие сеансы…", () => SelectedAsync("disconnect")));
        deleteInvitation = AddButton(RemoveInvitationLabel, () => SelectedAsync("revoke"));
        UpdateRemovalPresentation();
        foreach (var button in selectedActions) button.IsEnabled = false;

        AddRouteActions(fields);
        if (sharing) ShowEditor();
        notifications = NotificationHost.Attach(this);
        if (Content is Grid overlay && overlay.Children.OfType<NotificationHost>().FirstOrDefault() is { } host)
            settingsGroup.SizeChanged += (_, _) => host.Margin = new Thickness(0, 0, 12, 18 + settingsGroup.ActualHeight);
        var content = (FrameworkElement)Content;
        RoutedEventHandler? initialize = null;
        initialize = async (_, _) =>
        {
            content.Loaded -= initialize;
            await RunAsync(async () =>
        {
            try
            {
                var features = await this.request(Guid.Empty, "client", "capabilities", null);
                modern = features.TryGetProperty("management", out var management) && management.GetInt32() == 1;
                idempotentIssuance = features.TryGetProperty("add_request_id", out var issuance) && issuance.GetBoolean();
                if (observedChannel == null)
                {
                    expiryField.Visibility = features.TryGetProperty("client_expiry", out var expiry) &&
                        expiry.ValueKind == JsonValueKind.True ? Visibility.Visible : Visibility.Collapsed;
                    supportsAccess = features.TryGetProperty("access_v1", out var accessFeature) && accessFeature.ValueKind == JsonValueKind.True;
                    supportsAdminClaim = features.TryGetProperty("admin_claim", out var claim) && claim.ValueKind == JsonValueKind.True;
                    supportsClientRoles = features.TryGetProperty("client_roles", out var roles) && roles.ValueKind == JsonValueKind.True;
                    if (supportsClientRoles && ssh != null)
                    {
                        try
                        {
                            var service = await this.request(Guid.Empty, "server", "status", null);
                            if (!service.GetProperty("running").GetBoolean())
                                roleRestriction = "Изменение роли по SSH доступно при запущенной службе MIGA.";
                        }
                        catch (SshCommandFailure)
                        {
                            roleRestriction = "Не удалось подтвердить доступность изменения роли по SSH.";
                        }
                    }
                    UpdateRoleEditor();
                }
            }
            catch (SshCommandFailure) when (ssh != null) { }
            settingsGroup.Visibility = !editing && (modern || ssh != null) ? Visibility.Visible : Visibility.Collapsed;
            LoadRemovals();
            await RefreshAsync();
            await RestoreAttemptAsync();
            StartRemovalWorkers();
        });
        };
        content.Loaded += initialize;
    }

    private static void Accent(Button button)
    {
        button.SetResourceReference(BackgroundProperty, "AccentFillColorDefaultBrush");
        button.SetResourceReference(ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
        button.FontWeight = FontWeights.SemiBold;
    }

    private static DataTemplate InvitationTemplate()
    {
        var line = new FrameworkElementFactory(typeof(Border));
        line.SetResourceReference(Border.BorderBrushProperty, "VpsOutlineBrush");
        line.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 1));
        line.SetValue(Border.PaddingProperty, new Thickness(10, 12, 10, 12));
        var row = new FrameworkElementFactory(typeof(DockPanel));
        line.AppendChild(row);
        static FrameworkElementFactory Text(string field, bool bold = false)
        {
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding(field));
            label.SetValue(TextBlock.FontSizeProperty, bold ? 15d : 13d);
            label.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            if (bold) label.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            return label;
        }
        var icon = new FrameworkElementFactory(typeof(Border));
        icon.SetValue(DockPanel.DockProperty, Dock.Left);
        icon.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        icon.SetValue(WidthProperty, 38d);
        icon.SetValue(HeightProperty, 38d);
        icon.SetValue(MarginProperty, new Thickness(0, 0, 12, 0));
        icon.SetResourceReference(Border.BackgroundProperty, "VpsTintBrush");
        var initial = Text(nameof(ClientRow.Initial), true);
        initial.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        initial.SetResourceReference(TextBlock.ForegroundProperty, "VpsTabBrush");
        icon.AppendChild(initial);
        row.AppendChild(icon);
        var count = Text(nameof(ClientRow.Count));
        count.SetValue(DockPanel.DockProperty, Dock.Right);
        row.AppendChild(count);
        var info = new FrameworkElementFactory(typeof(StackPanel));
        info.AppendChild(Text(nameof(ClientRow.Name), true));
        var roleLabel = Text(nameof(ClientRow.Access));
        roleLabel.SetValue(MarginProperty, new Thickness(0, 3, 0, 0));
        roleLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        info.AppendChild(roleLabel);
        row.AppendChild(info);
        return new DataTemplate { VisualTree = line };
    }

    internal void ObserveChannel(ServerAdminChannel channel)
    {
        observedChannel = channel;
        supportsAccess = channel.Supports("access_v1");
        expiryField.Visibility = channel.Supports("client_expiry") ? Visibility.Visible : Visibility.Collapsed;
        supportsAdminClaim = channel.Supports("admin_claim");
        supportsClientRoles = channel.Supports("client_roles");
        roleRestriction = channel.ClientRoleRestriction;
        UpdateRoleEditor();
    }

    private void UpdateRoleEditor()
    {
        bool canClearDraft = (role.IsChecked == true) != (clients.SelectedItem is ClientRow { Role: "admin" });
        roleField.Visibility = Visibility.Visible;
        bool promote = clients.SelectedItem is ClientRow { Role: "user" } && role.IsChecked == true;
        bool cancelClaim = clients.SelectedItem is ClientRow { Pending: true } && role.IsChecked != true;
        if (saveChanges != null)
        {
            saveChanges.Content = promote ? "Новое приглашение администратора…" : "Сохранить изменения";
            saveChanges.IsEnabled = !cancelClaim &&
                clients.SelectedItem is ClientRow { HasDetails: true, Editable: true, Route: null or
                    { Issued: true, Revoked: false, Pending: false } } row &&
                (!removals.TryGetValue(RemovalKey(row), out var removal) || removal.Stopped);
        }
        if (clients.SelectedItem is ClientRow selected)
            foreach (var action in selectedActions.Where(b => b != saveChanges))
                action.Visibility = selected is { Editable: false } or { Route: { Revoked: true } or { Issued: false } } || cancelClaim || (selected.Pending || selected.Route?.Awg == true) && Equals(action.Content, "Отключить текущие сеансы…")
                    ? Visibility.Collapsed : Visibility.Visible;
        var restriction = roleRestriction ?? (clients.SelectedItem is not ClientRow { Role: "admin" } && !supportsAdminClaim
            ? "Для одноразовых приглашений администратора обновите MIGA на сервере." : null);
        role.IsEnabled = supportsClientRoles && clients.SelectedItem is not ClientRow { HasDetails: false } and not ClientRow { RouteUnconfirmed: true } &&
            (clients.SelectedItem != null || attempt?.Transport == null) && (restriction == null || canClearDraft);
        roleHint.Text = restriction ?? (promote
            ? "Администратор получит отдельное одноразовое приглашение. У остальных сохранится обычный VPN."
            : cancelClaim ? "Удалите это приглашение. Для обычного VPN выдайте новое."
            : role.IsChecked == true
            ? "Один администратор на одном устройстве. Может управлять и удалять MIGA с подтверждением."
            : "Только подключение к VPN.");
        if (protocol.SelectedIndex > 0 || clients.SelectedItem is ClientRow { Route: not null })
        {
            role.IsEnabled = false;
            roleHint.Text = protocol.SelectedIndex > 0 ? "AmneziaWG · только VPN-доступ." : "Для изменения роли создайте новое приглашение.";
        }
        roleHint.Visibility = Visibility.Visible;
    }

    private Button AddButton(string text, Func<Task> action, Panel? panel = null)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
        button.Click += async (_, _) => await RunAsync(action);
        (panel ?? actions).Children.Add(button);
        return button;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (running) return;
        running = true;
        root.IsEnabled = false;
        var progress = notifications.ShowProgress("Приглашения");
        try { await action(); }
        catch (Exception error)
        {
            var message = SshCommandErrors.InvitationMessage(error);
            if (editing && clients.SelectedItem == null)
            {
                clientIdentity.Text = message + (attempt == null ? "" :
                    "\nПараметры сохранены. Продолжите эту выдачу или вернитесь к списку для отмены незавершённой настройки.");
                create.Content = attempt == null ? "Создать" : attempt.Transport == null ? "Продолжить" : "Проверить результат";
            }
            notifications.Show("Приглашения", message, NotificationKind.Error);
        }
        finally
        {
            notifications.Dismiss(progress);
            running = false;
            root.IsEnabled = true;
        }
    }

    private async Task RefreshAsync()
    {
        await RefreshClientsAsync();
        if (modern || ssh != null)
        {
            try
            {
                var configuration = await request(Guid.Empty, "settings", "get", null);
                settingsRevision = configuration.TryGetProperty("revision", out var currentRevision) ? currentRevision.GetUInt64() : null;
                maxSessions.Text = configuration.GetProperty("max_sessions").GetInt32().ToString(CultureInfo.InvariantCulture);
                settingsGroup.IsEnabled = true;
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                settingsGroup.IsEnabled = false;
                maxSessions.Text = "Нет данных";
                notifications.Show("Приглашения", "Не удалось загрузить настройки сервера.", NotificationKind.Warning);
            }
        }
    }

    private async Task RefreshClientsAsync(bool syncInvitations = true)
    {
        var rows = new List<ClientRow>();
        var activeIds = syncInvitations && syncLocalInvitations != null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        bool complete = true;
        try
        {
            do
            {
                var response = await request(Guid.Empty, "client", "list",
                    cursor is null ? null : new Dictionary<string, object?> { ["after"] = cursor });
                bool legacy = cursor is null && response.ValueKind == JsonValueKind.Array;
                var page = legacy ? response : response.GetProperty("clients");
                foreach (var item in page.EnumerateArray())
                {
                    string id = item.GetProperty("id").GetString() ?? "";
                    activeIds?.Add(ProtocolInvitation.ParseClientId(id));
                    if (item.TryGetProperty("name_unavailable", out _))
                    {
                        rows.Add(new(id, "", 0, 0, "", null, HasDetails: false));
                        continue;
                    }
                    string label = item.TryGetProperty("name", out var clientName) ? clientName.GetString() ?? "" :
                        System.Text.Encoding.UTF8.GetString(ServerAdministration.DecodeBase64Url(item.GetProperty("name_b64").GetString() ?? ""));
                    rows.Add(new(id, label, item.GetProperty("limit").GetUInt32(),
                        item.GetProperty("sessions").GetInt32(),
                        item.TryGetProperty("role", out var clientRole) ? clientRole.GetString() ?? "user" : "user",
                        item.TryGetProperty("revision", out var revision) ? revision.GetUInt64() : null,
                        ExpiresAt: item.TryGetProperty("expires_at", out var expiry) ? expiry.GetInt64() : 0,
                        Pending: item.TryGetProperty("one_time", out var pending) && pending.ValueKind == JsonValueKind.True));
                }
                cursor = legacy ? null : response.GetProperty("next").GetString();
                if (cursor is not null && !cursors.Add(cursor)) throw new InvalidDataException();
            }
            while (cursor is not null);
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            complete = false;
            activeIds = null;
        }
        if (supportsAccess)
        {
            // Publish route metadata only after all pages have been classified.
            var merged = new List<ClientRow>(rows);
            try
            {
                await MergeRoutesAsync(merged, complete);
                rows = merged;
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                complete = false;
                accessSummary.Text = string.Join("\n", new[] { accessSummary.Text,
                    "Не удалось загрузить маршруты приглашений." });
            }
            for (int index = 0; index < rows.Count; index++)
                if (rows[index].Route == null || !rows[index].Revision.HasValue)
                    rows[index] = rows[index] with { RouteUnconfirmed = true };
        }
        if (!complete)
        {
            if (rows.Count == 0 && previousBinding != null && observedChannel?.RemovalBinding == previousBinding)
                rows.AddRange(previousRows.Select(row => row with { Route = null, RouteUnconfirmed = true, Stale = true, Sessions = -1 }));
            notifications.Show("Приглашения", "Список загружен не полностью. Обновим автоматически.", NotificationKind.Warning);
            ScheduleRefresh();
        }
        else if (observedChannel is { } confirmed)
        {
            previousBinding = confirmed.RemovalBinding;
            previousRows = rows.ToArray();
        }
        if (closed) return;
        emptyList.Text = complete ? "Приглашений пока нет" : "Не удалось загрузить список";
        OverlayRemovals(rows);
        rows = rows.OrderBy(row => row.Name, StringComparer.Ordinal).ToList();
        string? selectedId = (clients.SelectedItem as ClientRow)?.Id;
        clients.ItemsSource = new ObservableCollection<ClientRow>(rows);
        emptyList.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (selectedId != null)
        {
            clients.SelectedItem = rows.FirstOrDefault(row => row.Id == selectedId);
            if (clients.SelectedItem == null) showList?.Invoke();
        }
        if (complete && supportsAccess && syncInvitations && SyncPinnedInvitations != null)
        {
            try { await SyncPinnedInvitations(request); }
            catch (Exception ex) when (Recoverable(ex))
            {
                notifications.Show("Мои серверы", "Не удалось проверить закреплённые профили. Обновите список после восстановления связи.", NotificationKind.Warning);
            }
        }
        if (complete && syncLocalInvitations is { } sync && activeIds != null) await sync(activeIds);
    }

    private async Task SaveSettingsAsync()
    {
        if (!int.TryParse(maxSessions.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count is < 1 or > 512)
            throw new InvalidDataException();
        var patch = new Dictionary<string, object?> { ["max_sessions"] = count };
        if (settingsRevision.HasValue) patch["revision"] = settingsRevision.Value;
        await request(modern ? Guid.NewGuid() : Guid.Empty, "settings", "set", patch);
        await RefreshAsync();
    }

    private Dictionary<string, object?> Options(ClientRow? row = null)
    {
        if (supportsAccess && (row == null || row.Name != name.Text)) ValidateRouteName(name.Text);
        if (string.IsNullOrWhiteSpace(name.Text) || name.Text.Length > 256 || name.Text.Contains('\0') ||
            !uint.TryParse(limit.Text, NumberStyles.None, CultureInfo.InvariantCulture, out uint count))
            throw new InvalidDataException();
        var fields = new Dictionary<string, object?>();
        if (row is null || row.Name != name.Text) fields["name"] = name.Text;
        if (row is null || row.Limit != count) fields["limit"] = count;
        if (row != null ? days.Text.Length > 0 : timed.IsChecked == true)
        {
            if (expiryField.Visibility != Visibility.Visible ||
                !int.TryParse(days.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var duration) || row == null && duration < 1)
                throw new InvalidDataException("Укажите срок действия приглашения в днях. Для нового доступа нужен минимум один день.");
            fields["expires_at"] = duration == 0 ? 0L : DateTimeOffset.UtcNow.AddDays(duration).ToUnixTimeSeconds();
        }
        string selectedRole = role.IsChecked == true ? "admin" : "user";
        if ((row is null && selectedRole == "admin") || (row is not null && row.Role != selectedRole))
        {
            if (roleRestriction != null) throw new ServerAdminAccessException(roleRestriction);
            fields["role"] = selectedRole;
        }
        return fields;
    }

    private string? confirmedInvitation;
    internal bool ConfirmsImport(string fingerprint, string value) =>
        TargetIdentity == fingerprint && value == confirmedInvitation;

    private async Task AddAsync()
    {
        Guid id = managedByCard || modern || idempotentIssuance || ssh == null ? Guid.NewGuid() : Guid.Empty;
        bool administrative = role.IsChecked == true;
        var options = Options();
        if (administrative && !supportsAdminClaim)
            throw new InvalidDataException("Для одноразовых приглашений администратора обновите MIGA на сервере.");
        if (administrative) options["one_time"] = true;
        JsonElement result;
        issuanceInFlight = true;
        try
        {
            if (supportsAccess || protocol.SelectedIndex > 0 || via.MirrorEnabled)
            {
                if (!via.ValidateChoice()) return;
                result = await CreateRouteAsync(options);
            }
            else if (attempt != null)
                throw new ServerAdminAccessException("Не удалось проверить предыдущую выдачу. Восстановите управление сервером.");
            else result = await request(id, "client", "add", options);
        }
        finally { issuanceInFlight = false; }
        string value = ProtocolInvitation.ReadIssuedInvitation(result);
        if (!ProtocolInvitation.Parse(value).RequiresClaim && options.ContainsKey("one_time"))
            throw new InvalidDataException("Сервер не подтвердил одноразовое приглашение.");
        if (closed) return;

        clients.SelectedItem = null;
        days.Clear();
        role.IsChecked = false;
        var invitation = new InvitationWindow(applyInvitation, true, value, true, administrative) { Owner = DialogOwner };
        newRouter?.Attach(invitation);
        newRouter = null;
        invitation.ContentRendered += (_, _) =>
        {
            invitationDisplayed?.Invoke(id);
            try { ForgetAttempt(); }
            catch (IOException) { notifications.Show("Приглашения", "Не удалось удалить сохранённую попытку.", NotificationKind.Warning); }
        };
        confirmedInvitation = value;
        try { invitation.ShowDialog(); }
        finally { confirmedInvitation = null; }
        showList?.Invoke();
        await RefreshAsync();
    }

    private async Task UpdateAsync()
    {
        if (clients.SelectedItem is not ClientRow { HasDetails: true, Editable: true } row) return;
        if (row.Role != "admin" && role.IsChecked == true)
        {
            if (!supportsAdminClaim) throw new InvalidDataException("Обновите MIGA на сервере для одноразовой выдачи.");
            if (!MessageDialog.Confirm(DialogOwner,
                "Создать отдельное приглашение администратора для одного устройства? Исходный VPN и его параметры останутся без изменений.", Title)) return;
            var label = name.Text;
            showNew?.Invoke();
            name.Text = label;
            role.IsChecked = true;
            return;
        }
        if (row.Pending && role.IsChecked != true)
            throw new ServerAdminAccessException("Для прекращения выдачи удалите приглашение.");
        var patch = Options(row);
        if (patch.Count > 0) GuardOwnRoute(row);
        if (!await SaveTransitChangeAsync(row)) return;
        if (patch.Count == 0) return;
        patch["id"] = row.Id;
        if (row.Revision.HasValue) patch["revision"] = row.Revision.Value;
        if (row.Route != null && patch.ContainsKey("expires_at") && days.Text != "0")
            patch["expires_at"] = (await ServerTimeAsync(request, Title)).AddDays(int.Parse(days.Text, CultureInfo.InvariantCulture)).ToUnixTimeSeconds();
        await MutateSelectionAsync("update", patch, OptionsForDraft(row));
    }

    private async Task SelectedAsync(string operation)
    {
        if (clients.SelectedItem is not ClientRow { HasDetails: true, RouteUnconfirmed: false } row) return;
        if (operation == "revoke")
        {
            await RemoveInvitationAsync(row);
            return;
        }
        if (!MessageDialog.Confirm(DialogOwner, "Отключить текущие сеансы? Устройство сможет подключиться снова.", Title)) return;
        var fields = new Dictionary<string, object?> { ["id"] = row.Id };
        await MutateSelectionAsync(operation, fields, OptionsForDraft(row));
    }

    private Dictionary<string, object?> OptionsForDraft(ClientRow row)
    {
        var draft = new Dictionary<string, object?>();
        if (name.Text != row.Name) draft["name"] = name.Text;
        if (limit.Text != row.Limit.ToString(CultureInfo.InvariantCulture)) draft["limit"] = limit.Text;
        if ((role.IsChecked == true) != (row.Role == "admin"))
            draft["role"] = role.IsChecked == true ? "admin" : "user";
        if (days.Text.Length > 0) draft["days"] = days.Text;
        return draft;
    }

    private async Task MutateSelectionAsync(string operation, Dictionary<string, object?> fields,
        IReadOnlyDictionary<string, object?> draft)
    {
        try
        {
            if (clients.SelectedItem is ClientRow { Route: { } route } && operation != "disconnect")
            {
                fields["id"] = route.Id;
                await request(Guid.NewGuid(), "access", operation, fields);
            }
            else await request(modern || ssh == null ? Guid.NewGuid() : Guid.Empty, "client", operation, fields);
        }
        catch (SshCommandFailure error) when (error.ServerErrorCode == "revision_conflict")
        {
            await RefreshClientsAsync(syncInvitations: false);
            if (clients.SelectedItem is not ClientRow { HasDetails: true, Editable: true } latest)
            {
                notifications.Show("Приглашения", "Приглашение больше недоступно. Проверьте обновлённый список.", NotificationKind.Warning);
                return;
            }
            if (draft.TryGetValue("name", out var editedName)) name.Text = editedName?.ToString() ?? "";
            if (draft.TryGetValue("limit", out var editedLimit)) limit.Text = Convert.ToString(editedLimit, CultureInfo.InvariantCulture) ?? "";
            if (draft.TryGetValue("days", out var editedDays)) days.Text = editedDays?.ToString() ?? "";
            if (draft.TryGetValue("role", out var editedRole)) role.IsChecked = editedRole as string == "admin";
            notifications.Show("Приглашения", $"На сервере изменилось приглашение. Актуальная ревизия {latest.Revision}. {latest.Display}. " +
                "Ваши правки сохранены в полях. Проверьте их перед повторным сохранением.", NotificationKind.Warning);
            return;
        }
        if (operation != "disconnect") showList?.Invoke();
        await RefreshAsync();
    }
}
