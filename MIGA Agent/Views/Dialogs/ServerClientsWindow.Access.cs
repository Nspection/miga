using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MIGA_Agent.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow
{
    private sealed record Route(string Id, string Protocol, string? Mirror, bool Disabled, bool Issued, bool Pending, bool Revoked, string? EntryIp, bool Failed, string? Target = null, string? Binding = null, string? Actor = null, bool CreatorInactive = false, long ActorExpires = 0, bool Shared = false, int? EntryPort = null)
    {
        public bool Awg => Protocol is "awg2" or "awg31";
        public string ProtocolLabel => Protocol switch { "awg2" => "AmneziaWG 2.0", "awg31" => "AmneziaWG 3.1", _ => "MIGA" };
        public string Description => (Protocol switch { "awg2" => "AmneziaWG 2.0", "awg31" => "AmneziaWG 3.1", _ => "MIGA" }) +
            (Mirror == null ? " · Напрямую" : " · Через зеркало · " + Mirror) +
            (Revoked ? " · Отозвано, ожидается очистка" : Failed ? " · Служба недоступна" : !Issued || Pending ? " · Настройка не завершена" : Disabled ? " · Отключено" : " · Включено");
    }

    internal MirrorOption[] Mirrors { get; init; } = [];
    internal Func<MirrorOption, Task<ServerAdminRequest>>? MirrorChannel { get; init; }
    private readonly MirrorPicker via = new();
    private readonly ComboBox protocol = new() { ItemsSource = new[] { "MIGA", "AmneziaWG 2.0", "AmneziaWG 3.1" }, SelectedIndex = 0, MinHeight = 34 };
    private readonly Expander extra = new() { Header = "Дополнительно", Margin = new Thickness(0,12,0,0) };
    private readonly ToggleButton timed = new() { Width = 40, Height = 22, Margin = new Thickness(0,0,10,0) };
    private readonly StackPanel transport = new();
    private readonly TextBlock accessSummary = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel devices = new();
    private Button issueRouter = null!, toggleAccess = null!, showDevices = null!;
    private bool supportsAccess;

    private void AddRouteFields(StackPanel fields, Grid access)
    {
        var box = new StackPanel { Margin = new Thickness(0,10,0,0) };
        box.Children.Add(AdminLayout.Caption("Количество — предел одновременных подключений по приглашению. При 0 действует общий лимит сервера."));
        box.Children.Add(access);
        timed.Template = via.Switch.Template;
        role.Checked += (_,_) =>
        {
            if (clients.SelectedItem == null) { limit.Text = "1"; limit.IsEnabled = false; }
        };
        role.Unchecked += (_,_) => { if (clients.SelectedItem == null) limit.IsEnabled = true; };
        var term = new WrapPanel { MinHeight = 38 };
        term.Children.Add(timed);
        term.Children.Add(new Label { Content = "Ограничить срок приглашения", Target = timed });
        expiryField.Children.Insert(0, term);
        timed.Checked += (_,_) => { days.Text = "7"; days.Visibility = expiryLabel.Visibility = Visibility.Visible; };
        timed.Unchecked += (_,_) => { days.Clear(); days.Visibility = expiryLabel.Visibility = Visibility.Collapsed; };
        ((Label)via.Children[0]).Content = "Через зеркало";
        transport.Children.Add(via);
        transport.Children.Add(new Label { Content = "Протокол", Target = protocol });
        transport.Children.Add(protocol);
        protocol.SelectionChanged += (_,_) =>
        {
            if (protocol.SelectedIndex > 0) role.IsChecked = false;
            UpdateRoleEditor();
        };
        box.Children.Add(transport);
        AddTransitFields(box);
        extra.Content = box;
        fields.Children.Add(extra);
    }

    private void AddRouteActions(StackPanel fields)
    {
        issueRouter = AddButton("Роутер / AmneziaWG", ShowRouterFormAsync);
        showDevices = AddButton("Устройства", DevicesAsync);
        toggleAccess = AddButton("Отключить", async () =>
        {
            if (clients.SelectedItem is not ClientRow { Route: { } route } row) return;
            if (route.Revoked) return;
            GuardOwnRoute(row);
            if (!route.Disabled && await DependencyWarningAsync(row) is { Length: > 0 } warning &&
                !MessageDialog.Confirm(DialogOwner, warning + "Отключить администратора?", Title)) return;
            var data = new Dictionary<string, object?> { ["id"] = route.Id, ["revision"] = row.Revision, ["enabled"] = route.Disabled };
            await request(Guid.NewGuid(), "access", "update", data);
            showList?.Invoke();
            await RefreshAsync();
        });
        fields.Children.Add(devices);
    }

    private void ConfigureRouteEditor(ClientRow? row)
    {
        var route = row?.Route;
        devices.Children.Clear();
        transport.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        extra.IsExpanded = row != null;
        timed.Visibility = ((Panel)timed.Parent).Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        timed.IsChecked = false;
        days.Visibility = expiryLabel.Visibility = row != null ? Visibility.Visible : Visibility.Collapsed;
        via.Configure(Mirrors, null);
        if (row == null) limit.IsEnabled = role.IsChecked != true;
        protocol.SelectedIndex = route?.Protocol switch { "awg2" => 1, "awg31" => 2, _ => 0 };
        bool readOnly = row?.RouteUnconfirmed == true || route is { Revoked:true } or { Issued:false } or { Target:not null };
        issueRouter.Visibility = showDevices.Visibility = route?.Awg == true && !readOnly ? Visibility.Visible : Visibility.Collapsed;
        issueRouter.IsEnabled = route is { Issued:true, Disabled:false, Pending:false };
        toggleAccess.Visibility = route is { Revoked: false, Issued: true, Target: null } ? Visibility.Visible : Visibility.Collapsed;
        toggleAccess.Content = route?.Disabled == true ? "Включить" : "Отключить";
        extra.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
        if (saveChanges != null) saveChanges.IsEnabled = !readOnly && row?.HasDetails == true && route?.Pending != true;
        if (row == null)
        {
            create.Content = attempt == null ? "Создать" : attempt.Transport == null ? "Продолжить" : "Проверить результат";
            if (attempt != null) FillDraft(attempt.Draft);
        }
        if (route != null) clientIdentity.Text = RouteDetail(row!) + (readOnly ? "" : route.EntryIp != null
            ? "\nДля смены зеркала или протокола устройства создайте новое приглашение."
            : "\nДля смены маршрута или протокола создайте новое приглашение.");
        ConfigureTransitEditor(row);
        UpdateTransitIssuanceLock();
    }

    private void UpdateTransitIssuanceLock()
    {
        bool locked = clients.SelectedItem == null && attempt?.Transport != null;
        via.IsEnabled = protocol.IsEnabled = timed.IsEnabled = !locked;
        if (clients.SelectedItem == null)
        {
            name.IsEnabled = days.IsEnabled = !locked;
            limit.IsEnabled = !locked && role.IsChecked != true;
        }
        UpdateRoleEditor();
        UpdateTransitPicker();
    }

    private async Task<JsonElement> CreateRouteAsync(Dictionary<string, object?> options)
    {
        if (!supportsAccess) throw new ServerAdminAccessException("Для выбранного протокола или зеркала обновите MIGA на VPS.");
        if (role.IsChecked == true && limit.Text != "1") throw new ServerAdminAccessException("Для администратора укажите количество 1.");
        var mirror = Mirrors.SingleOrDefault(m => m.Id == via.SelectedId);
        var selected = protocol.SelectedIndex switch { 1 => "awg2", 2 => "awg31", _ => "miga" };
        options.Remove("one_time");
        options["protocol"] = selected;
        if (mirror != null) options["mirror_ip"] = mirror.Host;
        if (via.MirrorEnabled && mirror == null) throw new ServerAdminAccessException("Выберите доступное зеркало.");
        var draft = new RouteDraft(name.Text, limit.Text, days.Text, role.IsChecked == true, selected, via.SelectedId, mirror?.Host,
            mirror == null || attempt is { Draft.TransportMode: null } ? null : SelectedTransitMode);
        bool continuing = attempt != null;
        if (attempt != null && attempt.Draft != draft)
            throw new ServerAdminAccessException("Сначала проверьте предыдущую выдачу в списке приглашений. Отмените незавершённую настройку перед изменением параметров.");
        clientIdentity.Text = mirror == null ? "Проверяем настройки сервера…" : $"Проверяем сервер и зеркало {mirror.Name}…";
        ServerAdminRequest? relay = null;
        if (mirror != null)
        {
            try { relay = await MirrorChannel!(mirror); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
            {
                if (attempt?.Transport is not { TargetV2: true })
                    throw new ServerAdminAccessException($"Зеркало «{mirror.Name}» недоступно. Проверьте подключение, права и версию MIGA.");
            }
        }
        if (relay != null && mirror!.Host == observedChannel?.Host)
            throw new ServerAdminAccessException("Зеркало и целевой сервер должны отличаться.");
        if (attempt == null)
        {
            var now = await PreflightAsync(draft, relay, mirror?.Name);
            if (timed.IsChecked == true)
                options["expires_at"] = now.AddDays(int.Parse(days.Text, System.Globalization.CultureInfo.InvariantCulture)).ToUnixTimeSeconds();
            MirrorTransport.IssuancePlan? plan = null;
            if (relay != null)
            {
                var targetCapabilities = await MirrorTransport.DiscoverAsync(request);
                var mirrorCapabilities = await MirrorTransport.DiscoverAsync(relay);
                plan = MirrorTransport.Plan(draft.TransportMode!, targetCapabilities, mirrorCapabilities);
                if (!plan.TargetV2 && !plan.MirrorV2) plan = null;
            }
            Remember(new Attempt(draft, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), options, plan));
        }
        var action = attempt!;
        reservedPort = null;
        var actor = observedChannel?.Initiator;
        var reply = action.Transport is { TargetV2: true }
            ? await IssueTransportAsync(action, relay, continuing)
            : await IssueAsync(action, relay, continuing);
        var value = ProtocolInvitation.ReadIssuedInvitation(reply);
        var identity = ProtocolInvitation.Parse(value);
        if ((identity.AccessProtocol ?? "miga") != selected || (identity.PinnedPort != 0) != (mirror != null) ||
            mirror != null && (identity.Host != mirror.Host || action.Transport != null && identity.PinnedPort != reservedPort) ||
            identity.RequiresClaim != (role.IsChecked == true) ||
            reply.TryGetProperty("invitation", out var fallback) && fallback.GetString() != value)
            throw new ServerAdminAccessException("Сервер не подтвердил выбранный маршрут, протокол или права.");
        newRouter = null;
        if (selected != "miga")
        {
            string id = action.Create.ToString("N");
            if (reply.GetProperty("id").GetString() != id || identity.ClientId != id.ToUpperInvariant() ||
                actor != observedChannel?.Initiator) throw new InvalidDataException();
            var target = await InspectRouterAsync(id, selected, mirror?.Host);
            if (identity.Host != target.Host || identity.FirstPort != target.Port || mirror != null && target.Port != reservedPort ||
                identity.ServerKeyFingerprint != target.Certificate || actor != observedChannel?.Initiator)
                throw new ServerAdminAccessException("Сервер не подтвердил вход или сертификат приглашения.");
            if (actor != null && TargetIdentity != null || !managedByCard && ssh != null)
                newRouter = new(target with { InvitationName = action.Draft.Name, MirrorName = mirror?.Name }, RouterChannel(), TargetIdentity ?? target.Certificate, actor ?? "ssh", "Keenetic", null);
        }
        return reply;
    }

    private async IAsyncEnumerable<JsonElement> Pages(string operation, string? id = null, string? snapshot = null)
    {
        var data = new Dictionary<string, object?>();
        if (id != null) data["id"] = id;
        if (snapshot != null) data["snapshot"] = snapshot;
        string last = "";
        while (true)
        {
            var page = await request(Guid.Empty, "access", operation, data);
            if (snapshot != null && page.GetProperty("snapshot").GetString() != snapshot) throw new InvalidDataException();
            var before = last;
            foreach (var item in page.GetProperty("rows").EnumerateArray())
            {
                string key = item.GetProperty("id").GetString()!;
                if (string.CompareOrdinal(key, last) <= 0) throw new InvalidDataException();
                last = key;
                yield return item;
            }
            if (page.GetProperty("next").GetString() is not string next) yield break;
            if (last == before || next != last) throw new InvalidDataException();
            data["after"] = next;
        }
    }

    private async Task MergeRoutesAsync(List<ClientRow> rows, bool mainListComplete)
    {
        accessSummary.Text = "Обновляем данные…";
        var routes = new List<JsonElement>();
        string summary = "Нет данных · сервер не подтвердил статистику";
        bool missingStatus = false;
        for (int retry = 0; ; retry++)
        {
            routes.Clear();
            JsonElement status;
            try { status = await request(Guid.Empty, "access", "status", null); }
            catch (Exception ex) when (Recoverable(ex))
            {
                // A failed statistics probe must not hide the routes needed for recovery.
                // Load every page, but publish no counters without a matching summary.
                missingStatus = true;
                accessSummary.Text = summary;
                await foreach (var item in Pages("list")) routes.Add(item);
                ScheduleRefresh();
                break;
            }
            try
            {
                dependenciesSupported = Flag(status, "dependencies_v1");
                var snapshot = Flag(status, "snapshot_v1") ? status.GetProperty("snapshot").GetString() ?? throw new InvalidDataException() : null;
                accessSummary.Text = SessionSummary.Format(status);
                await foreach (var item in Pages("list", snapshot: snapshot)) routes.Add(item);
                summary = accessSummary.Text;
                break;
            }
            catch (SshCommandFailure error) when (error.ServerErrorCode == "snapshot_expired" && retry == 0) { }
        }
        if (mainListComplete) await CheckCancelledMirrorsAsync();
        int retries = 0;
        foreach (var item in routes)
        {
            var host = item.GetProperty("mirror_ip").GetString();
            var target = MirrorTransport.ReadString(item, "target_ip");
            if (target != null) host ??= MirrorTransport.ReadString(item, "entry_ip");
            var route = new Route(item.GetProperty("id").GetString()!, item.GetProperty("protocol").GetString()!,
                Mirrors.FirstOrDefault(m => m.Host == host)?.Name ?? host, item.GetProperty("disabled").GetInt32() != 0,
                item.GetProperty("issued").GetBoolean(), item.GetProperty("pending").GetInt32() != 0,
                item.TryGetProperty("revoked", out var revoked) && revoked.GetInt32() != 0, host, item.TryGetProperty("error", out _),
                target,
                item.TryGetProperty("binding", out var binding) ? binding.GetString() : null,
                item.TryGetProperty("actor", out var actor) ? actor.ToString() : null,
                Flag(item, "creator_inactive"), item.TryGetProperty("actor_expires_at", out var expiry) &&
                    expiry.ValueKind == JsonValueKind.Number ? expiry.GetInt64() : 0,
                item.TryGetProperty("limit_mode", out var mode) && mode.GetString() == "shared",
                item.TryGetProperty("entry_port", out var port) && port.ValueKind == JsonValueKind.Number ? port.GetInt32() : null);
            if (mainListComplete && route.Revoked && !removals.ContainsKey(route.Id) && !closedRemovals.Contains(route.Id))
            {
                if (attempt?.Create.ToString("N") == route.Id)
                {
                    if (!route.Issued && attempt.Draft.MirrorId != null) QueueMirrorCheck(attempt);
                    else ForgetAttempt();
                }
                bool queued = Guid.TryParseExact(route.Id, "N", out var queuedId) && pendingMirrorChecks.ContainsKey(queuedId);
                if (!queued && retries++ < 3 && await SyncRouteAsync(route)) continue;
                ScheduleRefresh();
            }
            if (route.Target != null)
            {
                var title = item.GetProperty("name").GetString() + " — Зеркало " + route.Target;
                var active = item.TryGetProperty("active", out var count) && count.ValueKind == JsonValueKind.Number
                    ? count.GetInt32() : -1;
                rows.Add(new(route.Id, title, item.TryGetProperty("effective_limit", out var effective) && effective.ValueKind == JsonValueKind.Number ? effective.GetUInt32() : item.GetProperty("limit").GetUInt32(), active, "user", item.GetProperty("revision").GetUInt64(),
                    ExpiresAt: item.GetProperty("expires_at").GetInt64(), Route: route));
                continue;
            }
            var client = item.TryGetProperty("client_id", out var field) ? field.GetString() : null;
            var index = rows.FindIndex(r => r.Id == client);
            var revision = item.GetProperty("revision").GetUInt64();
            if (index >= 0) rows[index] = rows[index] with
            {
                Route = route, Revision = revision, HasDetails = true,
                Name = item.GetProperty("name").GetString()!, Limit = item.GetProperty("limit").GetUInt32(),
                Role = item.GetProperty("role").GetString()!, ExpiresAt = item.GetProperty("expires_at").GetInt64(),
                Sessions = item.TryGetProperty("active", out var native)
                    ? native.ValueKind == JsonValueKind.Number ? native.GetInt32() : -1
                    : rows[index].HasDetails ? rows[index].Sessions : -1
            };
            else rows.Add(new(client ?? route.Id, item.GetProperty("name").GetString()!, item.GetProperty("limit").GetUInt32(),
                item.TryGetProperty("active", out var countOwn) && countOwn.ValueKind == JsonValueKind.Number && countOwn.TryGetInt32(out var own) ? own : -1,
                item.GetProperty("role").GetString()!, revision, ExpiresAt: item.GetProperty("expires_at").GetInt64(), Route: route));
        }
        if (missingStatus)
            for (int index = 0; index < rows.Count; index++)
                rows[index] = rows[index] with { Sessions = -1 };
        accessSummary.Text = summary;
    }

    private async Task DevicesAsync()
    {
        if (clients.SelectedItem is not ClientRow { Route: { Awg:true } route }) return;
        devices.Children.Clear();
        var all = new List<JsonElement>();
        await foreach (var device in Pages("devices", route.Id)) all.Add(device);
        if (closed || (clients.SelectedItem as ClientRow)?.Route?.Id != route.Id) return;
        foreach (var d in all)
        {
            var id = d.GetProperty("id").GetString()!;
            var revoked = d.GetProperty("revoked").GetInt32() != 0;
            var last = d.GetProperty("last_seen").GetInt64();
            string seen = last == 0 ? "нет данных" : DateTimeOffset.FromUnixTimeSeconds(last).ToLocalTime().ToString("g");
            string kind = d.GetProperty("kind").GetString() switch
            {
                "router" => "Роутер",
                "device" => "Приложение",
                _ => "Неизвестный тип"
            };
            bool router = kind == "Роутер";
            string title = $"{kind} · {d.GetProperty("name")} · {d.GetProperty("address")} · ID {id}";
            var line = new WrapPanel { Margin = new Thickness(0,8,0,0) };
            line.Children.Add(AdminLayout.Caption(title + " · " +
                $"Последняя активность {seen}\n{DeviceTraffic(d)}" +
                (revoked ? " · Отозвано" : "")));
            if (!revoked)
            {
                if (router) AddButton("Перевыпустить", () => ExportRouterAsync(id, d.GetProperty("name").GetString()!, title), line);
                AddButton("Отозвать устройство", async () =>
                {
                    if (!MessageDialog.Confirm(DialogOwner, title + "\nОтозвать ключ устройства и все его копии?", Title)) return;
                    await request(Guid.NewGuid(), "access", "revoke_device", new Dictionary<string,object?>
                        { ["id"] = route.Id, ["device_id"] = id });
                    await DevicesAsync();
                }, line);
            }
            devices.Children.Add(line);
        }
        if (devices.Children.Count == 0) devices.Children.Add(AdminLayout.Caption("Устройств пока нет"));
    }

    private const string KeyWarning = "Файл, текст и QR содержат один закрытый ключ. Передавайте его только владельцу устройства. Скопировать его можно только сейчас.";

    private Task ShowRouterFormAsync()
    {
        if (clients.SelectedItem is not ClientRow { Route: { Awg:true } route } row) return Task.CompletedTask;
        devices.Children.Clear();
        var deviceName = new TextBox { Text = "Keenetic", MaxLength = 256 };
        devices.Children.Add(AdminLayout.Caption("Роутер / AmneziaWG", true));
        devices.Children.Add(AdminLayout.Caption($"{row.Name} · {route.Description}"));
        devices.Children.Add(AdminLayout.Field("Имя устройства", deviceName, ""));
        devices.Children.Add(AdminLayout.Caption("Отдельные ключ и IP. Устройство займёт одно место из общего лимита при подключении."));
        devices.Children.Add(new TextBlock { Text = KeyWarning, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.Bold });
        var issue = AddButton("Выдать конфигурацию", () => ExportRouterAsync(null, deviceName.Text), devices);
        AdminLayout.Action(issue, true);
        issue.Margin = new Thickness(0, 10, 0, 0);
        issue.HorizontalAlignment = HorizontalAlignment.Left;
        deviceName.Focus();
        deviceName.SelectAll();
        issue.BringIntoView();
        return Task.CompletedTask;
    }

    internal static string RouterDeviceName(string value)
    {
        string name = value.Trim();
        if (name.Length == 0 || name.Contains('\0') || System.Text.Encoding.UTF8.GetByteCount(name) > 256)
            throw new ServerAdminAccessException("Введите имя устройства длиной до 256 байт UTF-8.");
        return name;
    }

    internal static string DeviceTraffic(JsonElement d) =>
        // The server receives what the device sends.
        $"Отправлено {d.GetProperty("rx")} Б · Получено {d.GetProperty("tx")} Б";

    private RouterExport? newRouter;
    internal Func<ServerAdminChannel, ServerAdminRequest>? BindRouterRequest { get; init; }
    private ServerAdminRequest RouterChannel() => BindRouterRequest != null && observedChannel != null
        ? BindRouterRequest(observedChannel) : request;

    private async Task<RouterTarget> InspectRouterAsync(string id, string selected, string? mirror)
    {
        var row = await request(Guid.Empty, "access", "inspect", new Dictionary<string, object?> { ["id"] = id });
        if (!Flag(row, "found") || !Flag(row, "issued") || Flag(row, "revoked") || Flag(row, "pending") ||
            row.GetProperty("id").GetString() != id || row.GetProperty("mode").GetString() != "target" ||
            row.GetProperty("mirror_ip").GetString() != mirror ||
            row.TryGetProperty("protocol", out var protocol) && protocol.GetString() != selected)
            throw new InvalidDataException();
        string host = mirror ?? row.GetProperty("target_ip").GetString()!;
        if (row.TryGetProperty("entry_ip", out var entry) && entry.GetString() != host)
            throw new ServerAdminAccessException("Сервер не подтвердил адрес входа.");
        int port = row.TryGetProperty("entry_port", out var field) && field.ValueKind == JsonValueKind.Number
            ? field.GetInt32() : mirror == null
                ? (await request(Guid.Empty, "access", "ports", null)).GetProperty(selected).GetInt32()
                : reservedPort ?? throw new ServerAdminAccessException("Сервер не подтвердил порт зеркала. Обновите MIGA на VPS.");
        return new(id, selected, host, port, row.GetProperty("certificate_sha256").GetString()!.ToUpperInvariant(), mirror != null)
        {
            TargetHost = row.GetProperty("target_ip").GetString() ?? throw new InvalidDataException(),
            TargetName = serverName
        };
    }

    private int? reservedPort;
    private async Task ExportRouterAsync(string? device, string deviceName = "", string? title = null)
    {
        if (clients.SelectedItem is not ClientRow { Route: { Awg:true } route } row) return;
        reservedPort = null;
        var target = await InspectRouterAsync(route.Id, route.Protocol, route.EntryIp);
        if (closed || (clients.SelectedItem as ClientRow)?.Route?.Id != route.Id) return;
        var export = new RouterExport(target with { InvitationName = row.Name, MirrorName = route.Mirror }, RouterChannel(), TargetIdentity ?? target.Certificate,
            observedChannel?.Initiator ?? "ssh", device == null ? RouterDeviceName(deviceName) : deviceName, device, title);
        var dialog = new Window { Title = "Роутер / AmneziaWG", Owner = DialogOwner, Width = 560,
            MaxHeight = SystemParameters.WorkArea.Height, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        export.Attach(dialog);
        dialog.ShowDialog();
        await DevicesAsync();
    }
}
