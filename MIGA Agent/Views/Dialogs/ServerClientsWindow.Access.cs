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
    private sealed record Route(string Id, string Protocol, string? Mirror, bool Disabled, bool Issued, bool Pending, bool Revoked, string? EntryIp, bool Failed, string? Target = null, string? Binding = null, string? Actor = null)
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
            if (!route.Issued || route.Target != null)
            {
                await RemoveRouteAsync(row);
                return;
            }
            GuardOwnRoute(row);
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
        bool readOnly = route is { Revoked:true } or { Issued:false } or { Target:not null };
        issueRouter.Visibility = showDevices.Visibility = route?.Awg == true && !readOnly ? Visibility.Visible : Visibility.Collapsed;
        issueRouter.IsEnabled = route is { Issued:true, Disabled:false, Pending:false };
        toggleAccess.Visibility = route == null || route.Revoked ? Visibility.Collapsed : Visibility.Visible;
        toggleAccess.Content = route is { Issued:false } ? "Отменить настройку" : route?.Target != null ? "Удалить с зеркала" : route?.Disabled == true ? "Включить" : "Отключить";
        extra.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
        if (saveChanges != null) saveChanges.IsEnabled = !readOnly && row?.HasDetails == true && route?.Pending != true;
        if (row == null)
        {
            create.Content = attempt == null ? "Создать" : "Продолжить";
            if (attempt != null) FillDraft(attempt.Draft);
        }
        if (route != null) clientIdentity.Text = RouteDetail(row!) + (readOnly ? "" : "\nДля смены маршрута или протокола создайте новое приглашение.");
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
        var draft = new RouteDraft(name.Text, limit.Text, days.Text, role.IsChecked == true, selected, via.SelectedId, mirror?.Host);
        clientIdentity.Text = mirror == null ? "Проверяем настройки сервера…" : $"Проверяем сервер и зеркало {mirror.Name}…";
        ServerAdminRequest? relay = null;
        if (mirror != null)
        {
            try { relay = await MirrorChannel!(mirror); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
            {
                throw new ServerAdminAccessException($"Зеркало «{mirror.Name}» недоступно. Проверьте подключение, права и версию MIGA.");
            }
        }
        if (relay != null && mirror!.Host == observedChannel?.Host)
            throw new ServerAdminAccessException("Зеркало и целевой сервер должны отличаться.");
        var now = await ServerTimeAsync(request, Title, mirror != null);
        if (relay != null)
        {
            var peerTime = await ServerTimeAsync(relay, mirror!.Name, true);
            if (Math.Abs((now - peerTime).TotalSeconds) > 300)
                throw new ServerAdminAccessException("Время серверов расходится. Проверьте синхронизацию времени.");
        }
        if (attempt != null && attempt.Draft != draft)
            throw new ServerAdminAccessException("Сначала проверьте предыдущую выдачу в списке приглашений. Отмените незавершённую настройку перед изменением параметров.");
        if (attempt == null)
        {
            // Start the term after the mirror preflight. A retry must carry the identical timestamp.
            if (timed.IsChecked == true)
                options["expires_at"] = now.AddDays(int.Parse(days.Text, System.Globalization.CultureInfo.InvariantCulture)).ToUnixTimeSeconds();
            Remember(new Attempt(draft, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), options));
        }
        var action = attempt!;
        JsonElement reply;
        try { reply = await IssueStepAsync(request, action.Create, "create", action.Options); }
        catch (SshCommandFailure ex) when (ex.ServerErrorCode is "invalid_expiry" or "invalid_role" or "invalid_limit" or
            "invalid_name" or "route_limit" or "client_revoked" or "route_cycle")
        {
            ForgetAttempt();
            clientIdentity.Text = SshCommandErrors.UserMessage(ex);
            throw;
        }
        if (relay != null)
        {
            clientIdentity.Text = "Целевой сервер подготовлен. Проверяем связь с зеркалом…";
            var reserved = await IssueStepAsync(relay, action.Reserve, "reserve", reply.Deserialize<Dictionary<string,object?>>());
            if (reserved.GetProperty("entry_ip").GetString() != mirror!.Host ||
                reserved.GetProperty("route_id").GetString() != reply.GetProperty("route_id").GetString()) throw new InvalidDataException();
            clientIdentity.Text = "Места зарезервированы. Проверяем готовность обоих серверов…";
            reply = await IssueStepAsync(request, action.Commit, "commit", reserved.Deserialize<Dictionary<string,object?>>());
        }
        var value = ProtocolInvitation.ReadIssuedInvitation(reply);
        var identity = ProtocolInvitation.Parse(value);
        if ((identity.AccessProtocol ?? "miga") != selected || (identity.PinnedPort != 0) != (mirror != null) ||
            mirror != null && identity.Host != mirror.Host || identity.RequiresClaim != (role.IsChecked == true) ||
            reply.TryGetProperty("invitation", out var fallback) && fallback.GetString() != value)
            throw new ServerAdminAccessException("Сервер не подтвердил выбранный маршрут, протокол или права.");
        return reply;
    }

    private async IAsyncEnumerable<JsonElement> Pages(string operation, string? id = null)
    {
        var data = new Dictionary<string, object?>();
        if (id != null) data["id"] = id;
        var seen = new HashSet<string>();
        while (true)
        {
            var page = await request(Guid.Empty, "access", operation, data);
            foreach (var item in page.GetProperty("rows").EnumerateArray()) yield return item;
            if (page.GetProperty("next").GetString() is not string next) yield break;
            if (!seen.Add(next)) throw new InvalidDataException();
            data["after"] = next;
        }
    }

    private async Task MergeRoutesAsync(List<ClientRow> rows)
    {
        accessSummary.Text = "Нет данных";
        try
        {
            var status = await request(Guid.Empty, "access", "status", null);
            string Count(string key) => status.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.ToString() : "Нет данных";
            accessSummary.Text = $"Собственные {Count("own")} · Транзитные {Count("transit")} · Всего {Count("total")}";
        }
        catch (Exception ex) when (Recoverable(ex)) { ScheduleRefresh(); }
        int retries = 0;
        await foreach (var item in Pages("list"))
        {
            var host = item.GetProperty("mirror_ip").GetString();
            var route = new Route(item.GetProperty("id").GetString()!, item.GetProperty("protocol").GetString()!,
                Mirrors.FirstOrDefault(m => m.Host == host)?.Name ?? host, item.GetProperty("disabled").GetInt32() != 0,
                item.GetProperty("issued").GetBoolean(), item.GetProperty("pending").GetInt32() != 0,
                item.TryGetProperty("revoked", out var revoked) && revoked.GetInt32() != 0, host, item.TryGetProperty("error", out _),
                item.TryGetProperty("target_ip", out var target) ? target.GetString() : null,
                item.TryGetProperty("binding", out var binding) ? binding.GetString() : null,
                item.TryGetProperty("actor", out var actor) ? actor.ToString() : null);
            if (route.Revoked)
            {
                if (attempt?.Create.ToString("N") == route.Id) ForgetAttempt();
                if (retries++ < 3 && await SyncRouteAsync(route)) continue;
                ScheduleRefresh();
            }
            if (route.Target != null)
            {
                var title = item.GetProperty("name").GetString() + " — Зеркало " + route.Target;
                var active = item.TryGetProperty("active", out var count) && count.ValueKind == JsonValueKind.Number
                    ? count.GetInt32() : -1;
                rows.Add(new(route.Id, title, item.GetProperty("limit").GetUInt32(), active, "user", item.GetProperty("revision").GetUInt64(),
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
                Sessions = rows[index].HasDetails ? rows[index].Sessions : -1
            };
            else rows.Add(new(client ?? route.Id, item.GetProperty("name").GetString()!, item.GetProperty("limit").GetUInt32(),
                item.TryGetProperty("active", out var countOwn) && countOwn.ValueKind == JsonValueKind.Number && countOwn.TryGetInt32(out var own) ? own : -1,
                item.GetProperty("role").GetString()!, revision, ExpiresAt: item.GetProperty("expires_at").GetInt64(), Route: route));
        }
    }

    private async Task DevicesAsync()
    {
        if (clients.SelectedItem is not ClientRow { Route: { Awg:true } route }) return;
        devices.Children.Clear();
        await foreach (var d in Pages("devices", route.Id))
        {
            var id = d.GetProperty("id").GetString()!;
            var revoked = d.GetProperty("revoked").GetInt32() != 0;
            var last = d.GetProperty("last_seen").GetInt64();
            string seen = last == 0 ? "нет данных" : DateTimeOffset.FromUnixTimeSeconds(last).ToLocalTime().ToString("g");
            var line = new WrapPanel { Margin = new Thickness(0,8,0,0) };
            line.Children.Add(AdminLayout.Caption($"{d.GetProperty("name")} · {d.GetProperty("address")} · {id} · " +
                $"Последняя активность {seen}\n{DeviceTraffic(d)}" +
                (revoked ? " · Отозвано" : "")));
            if (!revoked)
            {
                AddButton("Перевыпустить", () => ExportRouterAsync(id), line);
                AddButton("Отозвать устройство", async () =>
                {
                    if (!MessageDialog.Confirm(DialogOwner, "Отозвать ключ устройства и все его копии?", Title)) return;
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

    private async Task ExportRouterAsync(string? device, string deviceName = "")
    {
        if (clients.SelectedItem is not ClientRow { Route: { Awg:true } route } row) return;
        if (row.ExpiresAt > 0 && row.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new ServerAdminAccessException("Срок приглашения истёк. Продлите его перед выдачей.");
        const string warning = KeyWarning;
        var data = new Dictionary<string, object?> { ["id"] = route.Id };
        if (device != null)
        {
            if (!MessageDialog.Confirm(DialogOwner, warning + "\nПеревыпустить ключ? Старый ключ и все его копии перестанут работать.", Title)) return;
            data["device_id"] = device;
        }
        else data["name"] = RouterDeviceName(deviceName);
        var result = await request(Guid.NewGuid(), "access", device == null ? "router" : "reissue", data);
        var config = result.GetProperty("config").GetString()!;
        var panel = new StackPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Title = "Роутер / AmneziaWG", Owner = DialogOwner, Width = 590, Height = 680,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        panel.Children.Add(new TextBlock { Text = warning, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(AdminLayout.Caption("В Keenetic откройте «Другие подключения» → WireGuard, импортируйте .conf и выберите устройства в политике доступа. Правила MIGA не переносятся."));
        var buttons = new WrapPanel { Margin = new Thickness(0,12,0,12) };
        var view = new ContentControl();
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void Button(string text, Action click)
        {
            var button = new Button { Content = text };
            AdminLayout.Action(button);
            button.Click += (_,_) =>
            {
                message.Text = "";
                try { click(); }
                catch (Exception) { message.Text = "Не удалось выполнить действие. Выберите другой способ экспорта."; }
            };
            buttons.Children.Add(button);
        }
        Button("Сохранить .conf", () =>
        {
            var save = new Microsoft.Win32.SaveFileDialog { FileName = "MIGA.conf", Filter = "AmneziaWG|*.conf", DefaultExt = ".conf" };
            if (save.ShowDialog(dialog) == true) File.WriteAllText(save.FileName, config);
        });
        Button("Показать текст", () => view.Content = new TextBox { IsReadOnly = true, Text = config, TextWrapping = TextWrapping.Wrap });
        Button("Копировать", () => { Clipboard.SetText(config); message.Text = "Скопировано. Очистите буфер обмена после импорта."; });
        Button("QR", () =>
        {
            try { view.Content = new Image { Source = InvitationWindow.CreateTextQr(config), Width = 440 }; }
            catch (QRCoder.Exceptions.DataTooLongException) { message.Text = "Конфигурация не помещается в QR. Сохраните файл или скопируйте текст."; }
        });
        panel.Children.Add(buttons);
        panel.Children.Add(message);
        panel.Children.Add(view);
        dialog.ShowDialog();
        await DevicesAsync();
    }
}
