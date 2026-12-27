using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow
{
    private readonly StackPanel transitFields = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly ComboBox transitPicker = new() { MinHeight = 34, Width = 340, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock transitPath = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBlock transitHint = AdminLayout.Caption("");
    private readonly TextBlock transitExplanation = AdminLayout.Caption("");
    private readonly TextBlock transitPreserves = AdminLayout.Caption(MirrorTransport.KeepEntry);
    private readonly TextBlock transitNotice = AdminLayout.Caption("");
    private readonly WrapPanel transitRetryActions = new() { Visibility = Visibility.Collapsed };
    private readonly Grid transitDetails = new() { Margin = new Thickness(0, 8, 0, 8) };
    private readonly DispatcherTimer transitPoll = new() { Interval = TimeSpan.FromSeconds(2) };
    private Button transitDetailsButton = null!, transitRetry = null!, transitCancel = null!;
    private WrapPanel transitHeading = null!;
    private ScrollViewer transitScroll = null!;
    private StackPanel transitEditor = null!, transitDetailsPage = null!;
    private TextBlock transitDetailsName = null!;
    private double transitEditorOffset;
    private MirrorTransport.Detail? transitSnapshot;
    private MirrorTransport.Detail? transitPeerSnapshot;
    private MirrorTransport.Capabilities? transitCapabilities;
    private ServerAdminRequest? transitLegacyPeerChannel;
    private (MirrorTransport.Capabilities? Target, MirrorTransport.Capabilities? Mirror)? transitCreateCapabilities;
    private string? transitRouteId;
    private string? transitChangePhase;
    private bool transitLegacy, transitLoading, transitStatusLoading, transitPaused, transitConflict, transitModeUnconfirmed;
    private bool transitAutoConfirmed;
    private int transitView;
    private string? ChosenTransitMode => (transitPicker.SelectedItem as ComboBoxItem)?.Tag as string;
    private string SelectedTransitMode => ChosenTransitMode ?? "auto";
    private bool CanEditTransitMode => clients.SelectedItem is ClientRow
        { Route: { EntryIp: not null, Target: null, Issued: true, Revoked: false, Pending: false } } &&
        !transitLegacy && !transitLoading && !transitConflict &&
        transitRouteId is { } id && PeekTransitChange(id) == null &&
        transitSnapshot is { Pending: false, Mode: not "unknown" };
    private bool HasTransitDraft => CanEditTransitMode && transitSnapshot is { } snapshot &&
        (SelectedTransitMode != snapshot.Mode ||
         transitAutoConfirmed && SelectedTransitMode == "auto" && CanUpgradeTransitMode(snapshot, "auto"));

    private bool CanUpgradeTransitMode(MirrorTransport.Detail current, string mode) =>
        !current.Managed && transitCapabilities is { Upgrade: true } capability &&
        capability.Managed.Contains(mode) && capability.Managed.Contains(current.Mode) &&
        mode is "auto" or "miga" or "https";

    private void AddTransitFields(StackPanel box)
    {
        foreach (string mode in MirrorTransport.Modes)
        {
            var item = new ComboBoxItem { Content = MirrorTransport.Label(mode), Tag = mode };
            if (mode == "auto")
                item.PreviewMouseUp += (_, args) =>
                {
                    if (args.ChangedButton == MouseButton.Left && item.IsSelected) transitAutoConfirmed = true;
                };
            transitPicker.Items.Add(item);
        }
        transitPicker.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && transitPicker.IsDropDownOpen && ChosenTransitMode == "auto")
                transitAutoConfirmed = true;
        };
        transitPicker.SelectionChanged += (_, _) =>
        {
            if (ChosenTransitMode != "auto") transitAutoConfirmed = false;
            UpdateTransitPicker();
        };
        transitFields.Children.Add(new Label { Content = "Протокол между серверами", Target = transitPicker });
        transitFields.Children.Add(transitPath);
        transitFields.Children.Add(transitPicker);
        transitFields.Children.Add(transitExplanation);
        transitFields.Children.Add(transitHint);
        transitFields.Children.Add(transitPreserves);
        box.Children.Add(transitFields);
        via.ModeChanged += (_, _) =>
        {
            transitCreateCapabilities = null;
            UpdateTransitPicker();
        };
        via.SelectionApplied += async (_, _) => await DiscoverCreationTransportAsync();
    }

    private async Task DiscoverCreationTransportAsync()
    {
        transitCreateCapabilities = null;
        UpdateTransitPicker();
        var view = transitView;
        if (clients.SelectedItem != null || MirrorChannel == null ||
            Mirrors.FirstOrDefault(item => item.Id == via.SelectedId) is not { } mirror) return;
        try
        {
            var target = await MirrorTransport.DiscoverAsync(request);
            var relay = await MirrorChannel(mirror);
            var peer = await MirrorTransport.DiscoverAsync(relay);
            if (closed || transitView != view || via.SelectedId != mirror.Id) return;
            transitCreateCapabilities = (target, peer);
            UpdateTransitPicker();
        }
        catch (Exception error) when (Recoverable(error)) { }
    }

    private void AddTransitActions(StackPanel fields, WrapPanel heading, ScrollViewer scroll)
    {
        transitHeading = heading;
        transitHeading.Visibility = Visibility.Collapsed;
        transitScroll = scroll;
        transitEditor = fields;
        var editorStyle = new Style(typeof(StackPanel), fields.Style);
        var avoidOverlay = new MultiDataTrigger();
        avoidOverlay.Conditions.Add(new System.Windows.Condition(new Binding(nameof(UIElement.Visibility)) { Source = transitFields }, Visibility.Visible));
        avoidOverlay.Conditions.Add(new System.Windows.Condition(
            new Binding(nameof(ScrollViewer.ComputedVerticalScrollBarVisibility)) { Source = scroll }, Visibility.Visible));
        avoidOverlay.Setters.Add(new Setter(MarginProperty, new Thickness(0, 0, SystemParameters.VerticalScrollBarWidth, 0)));
        editorStyle.Triggers.Add(avoidOverlay);
        fields.Style = editorStyle;
        transitDetailsPage = new StackPanel();
        var title = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var back = AddButton("‹ К приглашению", () =>
        {
            CloseTransitDetails();
            transitDetailsButton.Focus();
            return Task.CompletedTask;
        }, title);
        title.Children.Add(new TextBlock { Text = "Сведения о маршруте", FontSize = 18, VerticalAlignment = VerticalAlignment.Center });
        transitDetailsPage.Children.Add(title);
        transitDetailsName = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        transitDetailsPage.Children.Add(transitDetailsName);
        transitDetailsPage.Children.Add(transitDetails);
        transitDetailsPage.SizeChanged += (_, _) => ArrangeTransitHops();
        transitDetailsButton = AddButton("Сведения о маршруте", async () =>
        {
            transitEditorOffset = scroll.VerticalOffset;
            scroll.Content = transitDetailsPage;
            scroll.ScrollToTop();
            back.Focus();
            RenderTransitDetails();
            await PollTransitDetailsAsync();
            if (!closed && TransitDetailsOpen) transitPoll.Start();
        }, heading);
        AutomationProperties.SetLiveSetting(transitNotice, AutomationLiveSetting.Polite);
        transitNotice.Visibility = Visibility.Collapsed;
        fields.Children.Add(transitNotice);
        transitRetry = AddButton("Проверить результат", RetryTransitChangeAsync, transitRetryActions);
        transitCancel = AddButton("Отменить изменение", CancelTransitChangeAsync, transitRetryActions);
        fields.Children.Add(transitRetryActions);
        transitPoll.Tick += async (_, _) =>
        {
            RenderTransitDetails();
            if (!running) await PollTransitDetailsAsync();
        };
        Closed += (_, _) => transitPoll.Stop();
    }

    private bool TransitDetailsOpen => ReferenceEquals(transitScroll.Content, transitDetailsPage);

    private void CloseTransitDetails()
    {
        transitPoll.Stop();
        if (!TransitDetailsOpen) return;
        transitScroll.Content = transitEditor;
        transitScroll.ScrollToVerticalOffset(transitEditorOffset);
    }

    private void SelectTransitMode(string? mode) =>
        transitPicker.SelectedItem = transitPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, mode));

    private void ConfigureTransitEditor(ClientRow? row)
    {
        transitView++;
        CloseTransitDetails();
        transitSnapshot = null;
        transitPeerSnapshot = null;
        transitCreateCapabilities = null;
        transitChangePhase = null;
        transitCapabilities = null;
        transitLegacyPeerChannel = null;
        transitLegacy = transitLoading = transitStatusLoading = transitConflict = false;
        transitModeUnconfirmed = false;
        transitAutoConfirmed = false;
        transitPaused = false;
        transitDetails.Tag = null;
        SetTransitNotice("");
        transitRouteId = row?.Route is { EntryIp: not null } route ? route.Id : null;
        SelectTransitMode(row == null ? attempt?.Draft.TransportMode ?? (attempt?.Draft.MirrorId == null ? "auto" : "tls") : null);
        if (transitRouteId is { } id)
            _ = LoadTransitEditorAsync(id, transitView);
        else UpdateTransitPicker();
    }

    private void LeaveTransitEditor()
    {
        transitView++;
        transitRouteId = null;
        CloseTransitDetails();
    }

    private async Task LoadTransitEditorAsync(string id, int view, bool force = false)
    {
        if (transitLoading && !force) return;
        transitLoading = true;
        transitDetails.Tag = null;
        UpdateTransitPicker();
        try
        {
            var pending = GetTransitChange(id);
            if (pending != null)
            {
                SelectTransitMode(pending.Mode);
                SetTransitNotice(MirrorTransport.CheckResult);
            }
            var capabilities = await MirrorTransport.DiscoverAsync(request, id);
            var snapshot = capabilities == null ? null : await ReadTransitDetailAsync(id);
            MirrorTransport.Detail? peerSnapshot = null;
            ServerAdminRequest? peer = null;
            if (snapshot?.Managed != true && clients.SelectedItem is ClientRow { Route: { Target: null, EntryIp: { } entry } } &&
                MirrorChannel != null && Mirrors.FirstOrDefault(option => option.Host == entry) is { } mirror)
            {
                try
                {
                    var channel = await MirrorChannel(mirror);
                    if (await MirrorTransport.DiscoverAsync(channel, id) != null)
                    {
                        peerSnapshot = await ReadTransitDetailAsync(id, channel);
                        peer = channel;
                    }
                }
                catch (Exception error) when (Recoverable(error)) { }
            }
            if (closed || view != transitView) return;
            transitCapabilities = capabilities;
            transitLegacy = capabilities == null;
            transitLegacyPeerChannel = capabilities == null ? peer : null;
            transitPeerSnapshot = peerSnapshot;
            transitSnapshot = snapshot ?? peerSnapshot;
            transitModeUnconfirmed = false;
            SelectTransitMode(pending?.Mode ?? transitSnapshot?.Mode ?? (transitLegacy ? "tls" : null));
            TryRenderTransitDetails();
        }
        catch (Exception error) when (Recoverable(error) || error is UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            if (closed || view != transitView) return;
            transitModeUnconfirmed = true;
            if (PeekTransitChange(id) == null && ChosenTransitMode == transitSnapshot?.Mode) SelectTransitMode(null);
            SetTransitNotice(error is SshCommandFailure { ServerErrorCode: "permission_denied" }
                ? "Изменение доступно администратору."
                : "Повторите проверку кнопкой «Обновить данные».");
            transitConflict = true;
        }
        finally
        {
            if (view == transitView)
            {
                transitLoading = false;
                UpdateTransitPicker();
                TryRenderTransitDetails();
            }
        }
    }

    private void UpdateTransitPicker()
    {
        if (transitDetailsButton == null) return;
        var row = clients.SelectedItem as ClientRow;
        var route = row?.Route;
        var mirror = Mirrors.FirstOrDefault(item => item.Id == via.SelectedId);
        var routeMirror = route?.Target != null ? serverName ?? route.EntryIp
            : route?.Mirror ?? (string.IsNullOrWhiteSpace(mirror?.Name) ? mirror?.Host : mirror.Name);
        var target = route?.Target != null ? Mirrors.FirstOrDefault(item => item.Host == route.Target)?.Name ?? route.Target
            : serverName ?? observedChannel?.Host;
        bool creating = row == null && via.MirrorEnabled && mirror != null;
        bool editingRoute = route is { EntryIp: not null };
        transitFields.Visibility = creating || editingRoute ? Visibility.Visible : Visibility.Collapsed;
        transitPath.Text = $"Зеркало {routeMirror ?? "—"} → Сервер {target ?? "—"}";
        transitHeading.Visibility = transitDetailsButton.Visibility = editingRoute ? Visibility.Visible : Visibility.Collapsed;
        var change = transitRouteId == null ? null : PeekTransitChange(transitRouteId);
        bool editable = route is { EntryIp: not null, Target: null, Issued: true, Revoked: false, Pending: false };
        bool checkingMode = editingRoute && (transitLoading || transitModeUnconfirmed);
        transitPicker.Visibility = checkingMode && change == null ? Visibility.Collapsed : Visibility.Visible;
        transitPicker.IsEnabled = creating ? attempt == null : CanEditTransitMode;
        bool refresh = transitConflict || change == null && transitSnapshot?.Pending == true;
        transitRetry.Visibility = (editable && (change != null || refresh) || editingRoute && transitModeUnconfirmed) && !transitLoading
            ? Visibility.Visible : Visibility.Collapsed;
        transitCancel.Visibility = editable && change is { Cancel: null } &&
            transitChangePhase is "selecting" or "prepared" or "barrier" ? Visibility.Visible : Visibility.Collapsed;
        transitRetryActions.Visibility = transitRetry.Visibility == Visibility.Visible || transitCancel.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        transitRetry.Content = refresh ? "Обновить данные" : "Проверить результат";
        foreach (ComboBoxItem item in transitPicker.Items)
        {
            string mode = (string)item.Tag;
            item.IsEnabled = mode == SelectedTransitMode || (creating ? CreationModeHint(mode) == null : transitSnapshot?.Managed == true
                ? transitCapabilities?.Managed.Contains(mode) == true
                : mode is "auto" or "tls" || transitCapabilities is { Upgrade: true } capabilities && capabilities.Managed.Contains(mode));
        }
        transitExplanation.Text = checkingMode ? "" : !creating && !editable ? "Изменение доступно администратору целевого сервера." : SelectedTransitMode switch
        {
            "auto" => "Сначала MIGA 3.0, затем HTTPS (MASQUE), затем TLS 1.3.",
            "https" => "Сначала H3. Если он недоступен, используется H2.",
            _ => "При обрыве повторяем подключение в выбранном режиме."
        };
        transitPreserves.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        transitHint.Text = creating ? CreationModeHint(SelectedTransitMode) ?? "" :
            transitLoading ? "Проверяем…" :
            transitModeUnconfirmed ? "Режим не подтверждён" :
            transitSnapshot is { Managed: false } targetMode && transitPeerSnapshot is { Mode: not "unknown" } peerMode &&
                peerMode.Mode != targetMode.Mode
            ? $"Серверы хранят разные настройки. Зеркало — {MirrorTransport.Label(peerMode.Mode)}. Сервер — {MirrorTransport.Label(targetMode.Mode)}."
            : transitLegacy
            ? transitLegacyPeerChannel == null ? "Эта версия сервера поддерживает TLS 1.3 без изменения режима."
                : "Режим сохранён на зеркале. Для изменения обновите целевой сервер."
            : transitSnapshot?.Pending == true ? "Серверы ещё согласуют изменение."
            : transitSnapshot is { Managed: false, Mode: "auto", Path: "tls" }
                ? "Сейчас работает TLS 1.3. Выбор «Автоматически» сохранён."
                : MirrorTransport.Reason(transitSnapshot == null ? null : MirrorTransport.ReadString(transitSnapshot.Data, "https_reason")) ?? "";
        transitHint.Visibility = transitHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private string? CreationModeHint(string mode)
    {
        if (transitCreateCapabilities is not { } capabilities) return null;
        try
        {
            _ = MirrorTransport.Plan(mode, capabilities.Target, capabilities.Mirror);
            return null;
        }
        catch (ServerAdminAccessException error) { return error.Message; }
    }

    private async Task<MirrorTransport.Detail> ReadTransitDetailAsync(string id, ServerAdminRequest? channel = null)
    {
        var started = Stopwatch.GetTimestamp();
        var data = await MirrorTransport.ReadAsync(channel ?? request, "inspect", id);
        var snapshot = new MirrorTransport.Detail(data, started);
        _ = snapshot.Revision;
        if (snapshot.Mode == "unknown") throw new InvalidDataException();
        return snapshot;
    }

    private async Task PollTransitDetailsAsync()
    {
        if (transitStatusLoading || transitRouteId is not { } id || !TransitDetailsOpen) return;
        var view = transitView;
        transitStatusLoading = true;
        try
        {
            var status = await request(Guid.Empty, "access", "status", null);
            if (closed || view != transitView) return;
            transitPaused = Flag(status, "paused");
            if (transitCapabilities != null || transitLegacyPeerChannel != null)
            {
                var snapshot = await ReadTransitDetailAsync(id, transitLegacyPeerChannel);
                if (closed || view != transitView) return;
                // A fresh status can be displayed while the editor retains its original CAS revision.
                transitDetails.Tag = snapshot;
            }
        }
        catch (Exception error) when (Recoverable(error)) { }
        finally
        {
            if (view == transitView)
            {
                transitStatusLoading = false;
                RenderTransitDetails();
            }
        }
    }

    private void TryRenderTransitDetails()
    {
        if (TransitDetailsOpen) RenderTransitDetails();
    }

    private void RenderTransitDetails()
    {
        if (clients.SelectedItem is not ClientRow { Route: { EntryIp: not null } route } row) return;
        bool checkingMode = transitLoading || transitModeUnconfirmed;
        var snapshot = transitDetails.Tag as MirrorTransport.Detail ?? (checkingMode ? null : transitSnapshot);
        string? mirror = route.Target == null ? route.Mirror : serverName ?? route.EntryIp;
        string? server = route.Target == null ? serverName ?? observedChannel?.Host
            : Mirrors.FirstOrDefault(option => option.Host == route.Target)?.Name ?? route.Target;
        bool blocked = route.Revoked || route.Disabled || row.ExpiresAt > 0 && row.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hops = snapshot?.Diagnostics(blocked, transitPaused) ??
            [blocked ? "Доступ закрыт" : transitPaused ? "VPN на паузе" : "Нет данных", transitLegacy && !checkingMode ? "TLS 1.3" : "—",
             "—", "—", "—", "Нет свежих данных", "—", transitLegacy ? "Эта версия сервера не передаёт сведения о связи." : "—"];
        if (snapshot is { Managed: false } targetMode && transitPeerSnapshot is { Mode: not "unknown" } peerMode &&
            peerMode.Mode != targetMode.Mode)
            hops[1] += $" на сервере · {MirrorTransport.Label(peerMode.Mode)} на зеркале";
        if (snapshot == null && checkingMode)
            hops[1] = transitLoading ? "Проверяем…" : "Режим не подтверждён";
        transitDetails.Children.Clear();
        transitDetailsName.Text = row.Name;
        AddTransitHop("Устройство → Зеркало", mirror, blocked ? "Доступ закрыт" : transitPaused ? "VPN на паузе" : "Нет данных",
            ["Протокол устройства", "Адрес входа", "Задержка", "Пробы без ответа в срок", "Измерения"],
            [route.ProtocolLabel, route.EntryPort is { } port ? $"{route.EntryIp}:{port}" : route.EntryIp, "—", "—", "Нет свежих данных"]);
        AddTransitHop("Зеркало → Сервер", $"{mirror ?? "—"} → {server ?? "—"}", hops[0],
            ["Выбранный режим", "Фактический протокол", "Задержка (медиана)", "Пробы без ответа в срок", "Измерения",
             "Последний переход", "Причина"], hops[1..]);
        ArrangeTransitHops();
    }

    private void AddTransitHop(string title, string? name, string status, string[] labels, string[] values)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(AdminLayout.Caption($"{name ?? "—"} · {status}"));
        for (int i = 0; i < labels.Length; i++)
        {
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition());
            var key = AdminLayout.Caption(labels[i]);
            key.Margin = new Thickness(0, 0, 8, 0);
            line.Children.Add(key);
            var value = AdminLayout.Caption(values[i]);
            Grid.SetColumn(value, 1);
            line.Children.Add(value);
            stack.Children.Add(line);
        }
        var border = new Border
        {
            Child = stack, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12),
            VerticalAlignment = VerticalAlignment.Top
        };
        border.SetResourceReference(Border.BorderBrushProperty, "TextFillColorSecondaryBrush");
        transitDetails.Children.Add(border);
    }

    private void ArrangeTransitHops()
    {
        if (transitDetails.Children.Count != 2) return;
        bool sideBySide = transitDetailsPage.ActualWidth >= 640;
        if (sideBySide && transitDetails.ColumnDefinitions.Count == 0)
        {
            transitDetails.ColumnDefinitions.Add(new ColumnDefinition());
            transitDetails.ColumnDefinitions.Add(new ColumnDefinition());
        }
        if (!sideBySide) transitDetails.ColumnDefinitions.Clear();
        if (transitDetails.RowDefinitions.Count == 0)
        {
            transitDetails.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            transitDetails.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        var second = (FrameworkElement)transitDetails.Children[1];
        Grid.SetColumn(second, sideBySide ? 1 : 0);
        Grid.SetRow(second, sideBySide ? 0 : 1);
        second.Margin = sideBySide ? new Thickness(12, 0, 0, 0) : new Thickness(0, 12, 0, 0);
    }

    private void SetTransitNotice(string notice)
    {
        transitNotice.Text = notice;
        transitNotice.Visibility = notice.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (transitNotice.Visibility == Visibility.Visible) transitNotice.BringIntoView();
    }
}
