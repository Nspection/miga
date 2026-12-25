using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

internal enum ServerManagementSection { All, Diagnostics, Sessions, Settings }

internal sealed class ServerManagementWindow : Window
{
    private Window DialogOwner => Window.GetWindow(body) ?? this;

    private readonly ServerAdminRequest request;
    private readonly StackPanel body = new() { Margin = new Thickness(16) };
    private readonly NotificationCenter notifications;
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBox dns = new();
    private readonly TextBox limit = new();
    private readonly ComboBox log = new() { ItemsSource = new[] { "none", "error", "warning", "info", "debug" } };
    private readonly ListBox sessions = new() { DisplayMemberPath = nameof(SessionRow.Display), MinHeight = 96, MaxHeight = 160 };
    private JsonElement settings;
    private bool selfReported;
    private bool udpReports;
    private readonly TextBlock statusReport = Report(), networkReport = Report(), timeReport = Report(), udpReport = Report();
    private static TextBlock Report() => new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

    private Action<List<SessionRow>>? showSessions;
    private sealed record SessionRow(string Id, string Client, string ClientKey, string Protocol, bool Active, bool Self)
    {
        public string Display => $"{(Self ? "Ваш сеанс · " : "")}{Client} · {Protocol} · {(Active ? "активен" : "ожидает подключения")}";
    }

    internal ServerManagementWindow(ServerAdminRequest request, string host, string server, Func<string, Task>? import = null,
                                    Func<JsonElement, Task>? applyPorts = null, string? profileId = null,
                                    ServerManagementSection section = ServerManagementSection.All,
                                    Func<string, bool>? canDisconnectClient = null,
                                    Func<Guid, string, string, Task<JsonElement>>? disconnectSession = null,
                                    Func<Task<ISshManager>>? sshDiagnostics = null, bool viaMirror = false,
                                    string? clientRemovalIdentity = null)
    {
        this.request = section == ServerManagementSection.All ? ServerAdministration.WithMutationRetries(request) : request;
        Title = (section switch
        {
            ServerManagementSection.Diagnostics => "Проверка — ",
            ServerManagementSection.Sessions => "Сеансы — ",
            ServerManagementSection.Settings => "Настройки службы — ",
            _ => "Управление службой MIGA — "
        }) + server;
        Width = 640;
        Height = 650;
        MinWidth = 430;
        MinHeight = 390;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var tools = new StackPanel();
        body.Children.Add(tools);
        var invitations = Add(tools, "Приглашения", () =>
        {
            new ServerClientsWindow(this.request, import ?? (_ => Task.CompletedTask), server: server)
                { Owner = DialogOwner, TargetIdentity = clientRemovalIdentity }.ShowDialog();
            return Task.CompletedTask;
        });
        invitations.Visibility = section == ServerManagementSection.All ? Visibility.Visible : Visibility.Collapsed;
        StackPanel Group(string title)
        {
            var content = new StackPanel();
            var box = AdminLayout.Card(content);
            content.Children.Add(AdminLayout.Caption(title, true));
            tools.Children.Add(box);
            return content;
        }
        var state = Group("Состояние сервера");
        var checks = new WrapPanel();
        state.Children.Add(checks);
        Add(checks, "Состояние и версия", () => ShowDetails("status"));
        Add(checks, "Проверить сеть", () => ShowDetails("network"));
        state.Children.Add(statusReport);
        state.Children.Add(networkReport);
        var clock = Group("Время сервера");
        var clockButtons = new WrapPanel();
        clock.Children.Add(clockButtons);
        clock.Children.Add(timeReport);
        Add(clockButtons, "Проверить время", () => ShowDetails("time"));
        Add(clockButtons, "Синхронизировать время…", async () =>
        {
            if (!MessageDialog.Confirm(DialogOwner, "Запустить синхронизацию часов на сервере?", Title)) return;
            await this.request(Guid.NewGuid(), "server", "sync_time", null);
            timeReport.Text = "Запрос принят. Нажмите «Проверить время», чтобы узнать результат.";
        });
        var statusCard = (Border)state.Parent;
        var clockCard = (Border)clock.Parent;
        tools.Children.Remove(statusCard);
        tools.Children.Remove(clockCard);
        tools.Children.Add(AdminLayout.Pair(statusCard, clockCard));
        var udp = Group("Диагностика UDP");
        var explanation = Report();
        explanation.Text = "Проверка в обоих направлениях не меняет порты службы.";
        udp.Children.Add(explanation);
        var range = new WrapPanel { Margin = new Thickness(0, 8, 0, 6) };
        udp.Children.Add(range);
        TextBox Port(string title, string value, string tip)
        {
            var group = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
            var input = new TextBox { Text = value, MaxLength = 5, MinWidth = 208 };
            group.Children.Add(new Label { Content = title, Target = input, Padding = new Thickness(0, 0, 0, 4) });
            group.Children.Add(input);
            group.Children.Add(new TextBlock { Text = tip, Margin = new Thickness(0, 3, 0, 6) });
            range.Children.Add(group);
            return input;
        }
        var low = Port("Порт или начало диапазона", "0", "0 — автоматически · 1024–65535");
        var high = Port("Конец диапазона", "", "Для одного порта оставьте пустым");
        var probeButtons = new WrapPanel();
        udp.Children.Add(probeButtons);
        udp.Children.Add(udpReport);
        var cancel = new Button { Content = "Отменить", Visibility = Visibility.Collapsed };
        CancellationTokenSource? scan = null;
        cancel.Click += (_, _) => scan?.Cancel();
        Closed += (_, _) => scan?.Cancel();
        Button Probe(string label, bool serverSide, bool quick = false)
        {
            var start = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4) };
            probeButtons.Children.Add(start);
            start.Click += async (_, _) =>
            {
                if (viaMirror)
                {
                    notifications.Show("Проверка UDP", ServerAdministration.MirrorProbeWarning, NotificationKind.Warning);
                    return;
                }
                if (scan != null) return;
                if (!TryRange(quick ? "0" : low.Text, quick ? "" : high.Text, out var first, out var last))
                {
                    udpReport.Text = "Укажите порт или диапазон от 1024 до 65535. Для автоматического выбора введите 0 без конца диапазона.";
                    return;
                }
                using var cancellation = scan = new CancellationTokenSource();
                foreach (Button b in probeButtons.Children) b.IsEnabled = b == cancel;
                cancel.Visibility = Visibility.Visible;
                range.IsEnabled = false;
                bool selectServerPort = serverSide && sshDiagnostics == null;
                int total = selectServerPort ? 1 : last - first + 1;
                int delivered = 0, returned = 0, sent = 0, known = 0, tested = 0;
                try
                {
                    for (int port = first; port < first + total; port++)
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        udpReport.Text = $"Проверяем UDP · {label} · выполнено {tested} из {total}";
                        string endpoint;
                        if (serverSide && sshDiagnostics != null)
                        {
                            var result = await ServerUdpProbe.CheckAsync(await sshDiagnostics(), host, (ushort)port, cancellation.Token);
                            delivered += result.ServerReceived;
                            sent += result.ServerSent;
                            returned += result.ClientReceived;
                            known += result.ClientSent;
                            endpoint = $"{result.Address}:{result.Port}";
                        }
                        else
                        {
                            Dictionary<string, object?>? fields = udpReports || selectServerPort ? new() { ["report"] = true } : null;
                            if (selectServerPort)
                            {
                                fields!["server_low"] = first;
                                fields["server_high"] = last;
                            }
                            var ticket = await this.request(Guid.NewGuid(), "udp_probe", "prepare", fields).WaitAsync(cancellation.Token);
                            cancellation.Token.ThrowIfCancellationRequested();
                            int remote = ticket.GetProperty("port").GetInt32();
                            if (selectServerPort && first != 0 && (remote < first || remote > last))
                                throw new InvalidDataException("Сервер выбрал порт за пределами диапазона.");
                            int selected = 0;
                            bool reply = await ServerAdministration.CheckUdpAsync(host, ticket, localPort: selectServerPort ? 0 : port,
                                observePort: p => selected = p, cancellation: cancellation.Token);
                            cancellation.Token.ThrowIfCancellationRequested();
                            endpoint = $"{(quick ? "Быстрая проверка" : serverSide ? "Порт сервера" : "Порт Windows")} · Windows {selected} ↔ {host}:{remote}";
                            if (reply) returned++;
                            if (udpReports || selectServerPort)
                            {
                                var report = await this.request(Guid.NewGuid(), "udp_probe", "status",
                                    new Dictionary<string, object?> { ["id"] = ticket.GetProperty("id").GetString() }).WaitAsync(cancellation.Token);
                                delivered += report.GetProperty("received").GetInt32();
                                sent += report.GetProperty("sent").GetInt32();
                                known++;
                            }
                            else if (reply) { known++; delivered++; sent++; }
                        }
                        tested++;
                        udpReport.Text = $"{endpoint} · портов проверено {tested} из {total}\n" +
                            (known == 0 ? "Доставка на сервер не подтверждена. Проверенный ответ не получен." :
                            $"Клиент → сервер · {delivered} из {known}\nСервер → клиент · {returned} из {sent}") +
                            (!serverSide && tested > known ? $"\nБез отчёта сервера · {tested - known}" : "");
                        await Task.Yield();
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { udpReport.Text = $"Проверка отменена. Проверено портов · {tested}."; }
                catch (Exception error) when (error is TimeoutException or OperationCanceledException or ServerAdminOutcomeUnknownException)
                {
                    udpReport.Text = "Истекло время ожидания. Нет подтверждённых данных о доставке.";
                }
                catch (SshCommandFailure error) when (error.ServerErrorCode is "probe_port_unavailable" or "probe_busy" or "probe_expired")
                {
                    udpReport.Text = error.ServerErrorCode switch
                    {
                        "probe_port_unavailable" => "Нет свободного порта сервера в этом диапазоне. Выберите другой диапазон.",
                        "probe_busy" => "Сервер уже выполняет проверки UDP. Повторите через несколько секунд.",
                        _ => "Время проверки истекло. Нет подтверждённых данных о доставке."
                    };
                }
                catch (System.Net.Sockets.SocketException) { udpReport.Text = "Не удалось открыть UDP-порт. Проверьте, свободен ли он."; }
                catch (ServerUdpProbe.ProbeException error) { udpReport.Text = error.Message; }
                catch (Exception error) { udpReport.Text = SshCommandErrors.UserMessage(error, useSshFallback: serverSide); }
                finally
                {
                    scan = null;
                    range.IsEnabled = true;
                    cancel.Visibility = Visibility.Collapsed;
                    foreach (Button b in probeButtons.Children) b.IsEnabled = true;
                }
            };
            return start;
        }
        Probe("Проверить UDP", false, quick: true);
        Probe("Проверить из Windows", false);
        var serverProbe = Probe("Проверить с сервера", true);
        serverProbe.Visibility = Visibility.Collapsed;
        probeButtons.Children.Add(cancel);
        var ports = Add(tools, "Управляющие порты…", () =>
        {
            if (viaMirror)
            {
                notifications.Show("Проверка UDP", ServerAdministration.MirrorProbeWarning, NotificationKind.Warning);
                return Task.CompletedTask;
            }
            new OnlineControlPortsWindow(this.request, host, applyPorts, profileId) { Owner = DialogOwner }.ShowDialog();
            return Task.CompletedTask;
        });
        ports.Visibility = Visibility.Collapsed;
        var detailStyle = new Style(typeof(TextBlock));
        detailStyle.Triggers.Add(new Trigger
        {
            Property = TextBlock.TextProperty, Value = "",
            Setters = { new Setter(VisibilityProperty, Visibility.Collapsed) }
        });
        details.Style = detailStyle;
        body.Children.Add(details);

        var sessionHeading = new TextBlock { Text = "Сеансы", FontWeight = FontWeights.SemiBold };
        body.Children.Add(sessionHeading);
        body.Children.Add(sessions);
        var sessionActions = new WrapPanel();
        body.Children.Add(sessionActions);
        Add(sessionActions, "Обновить сеансы", ReadSessions);
        async Task Disconnect(SessionRow row)
        {
            if (!CanDisconnect(row) ||
                !MessageDialog.Confirm(DialogOwner, "Отключить выбранный сеанс?", Title)) return;
            Guid id = Guid.NewGuid();
            if (disconnectSession != null) await disconnectSession(id, row.Id, row.ClientKey);
            else await this.request(id, "session", "disconnect", new Dictionary<string, object?> { ["id"] = row.Id });
            await ReadSessions();
        }
        var disconnect = Add(sessionActions, "Отключить сеанс…", () =>
            sessions.SelectedItem is SessionRow row ? Disconnect(row) : Task.CompletedTask);
        disconnect.IsEnabled = false;
        disconnect.Visibility = Visibility.Collapsed;
        disconnect.ToolTip = "Свой сеанс можно завершить из карточки сервера или по SSH владельца.";
        ToolTipService.SetShowOnDisabled(disconnect, true);
        sessions.SelectionChanged += (_, _) =>
        {
            bool hasSelection = sessions.SelectedItem is SessionRow;
            disconnect.IsEnabled = sessions.SelectedItem is SessionRow row && CanDisconnect(row);
            disconnect.Visibility = hasSelection && disconnect.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        };

        bool CanDisconnect(SessionRow row) => !row.Self && (selfReported || canDisconnectClient?.Invoke(row.ClientKey) != false);

        if (section == ServerManagementSection.Sessions)
        {
            var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            body.Children.Remove(sessionHeading);
            sessions.DisplayMemberPath = "";
            sessions.MaxHeight = double.PositiveInfinity;
            sessions.BorderThickness = new Thickness(0);
            sessions.Background = System.Windows.Media.Brushes.Transparent;
            ScrollViewer.SetHorizontalScrollBarVisibility(sessions, ScrollBarVisibility.Disabled);
            body.Children.Remove(sessionActions);
            DockPanel.SetDock(sessionActions, Dock.Right);
            heading.Children.Add(sessionActions);
            sessionHeading.VerticalAlignment = VerticalAlignment.Center;
            heading.Children.Add(sessionHeading);
            body.Children.Insert(body.Children.IndexOf(sessions), heading);
            sessionHeading.FontSize = 18;
            showSessions = rows =>
            {
                sessionHeading.Text = $"Сеансы MIGA · {rows.Count}";
                sessions.Items.Clear();
                foreach (var row in rows)
                {
                    var info = new StackPanel();
                    info.Children.Add(AdminLayout.Caption(row.Client, true));
                    info.Children.Add(AdminLayout.Caption((row.Active ? "Активен" : "Ожидает подключения") + " · UDP " + row.Protocol));
                    if (row.Self) info.Children.Add(AdminLayout.Caption("Ваш сеанс"));
                    else if (CanDisconnect(row))
                    {
                        var button = Add(info, "Отключить", () => Disconnect(row));
                        button.HorizontalAlignment = HorizontalAlignment.Left;
                        button.SetResourceReference(Control.ForegroundProperty, "SiteBadIcon");
                    }
                    var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
                    sessions.Items.Add(new ListBoxItem { Content = AdminLayout.Card(info),
                        Template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = presenter },
                        HorizontalContentAlignment = HorizontalAlignment.Stretch });
                }
            };
        }

        int settingsStart = body.Children.Count;
        var settings = new StackPanel();
        body.Children.Add(AdminLayout.Card(settings));
        settings.Children.Add(AdminLayout.Caption("Настройки службы", true));
        settings.Children.Add(AdminLayout.Field("Сервер DNS (IPv4)", dns, "Например, 1.1.1.1"));
        settings.Children.Add(AdminLayout.Pair(
            AdminLayout.Field("Журналирование", log, "Подробность записей на сервере"),
            AdminLayout.Field("Максимум сеансов", limit, "От 1 до 512 · общий лимит сервера")));
        var settingActions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        settings.Children.Add(settingActions);
        AdminLayout.Action(Add(settingActions, "Сохранить", SaveSettings), true);
        Add(settingActions, "Обновить настройки", ReadSettings);
        var hint = AdminLayout.Caption("Лимит отдельного приглашения задаётся в разделе «Приглашения».");
        hint.Margin = new Thickness(0);
        var note = AdminLayout.Card(hint);
        note.SetResourceReference(Border.BackgroundProperty, "VpsTintBrush");
        body.Children.Add(note);
        Closing += (_, args) =>
        {
            if (HasDraft() && !MessageDialog.Confirm(DialogOwner, "Закрыть без сохранения настроек?", Title))
                args.Cancel = true;
        };
        if (section is ServerManagementSection.Diagnostics or ServerManagementSection.Sessions)
            foreach (UIElement field in body.Children.Cast<UIElement>().Skip(settingsStart)) field.Visibility = Visibility.Collapsed;
        if (section == ServerManagementSection.Settings)
            foreach (var field in new UIElement[] { tools, sessionHeading, sessions, sessionActions }) field.Visibility = Visibility.Collapsed;
        if (section == ServerManagementSection.Sessions) tools.Visibility = Visibility.Collapsed;
        if (section == ServerManagementSection.Diagnostics)
            foreach (var field in new UIElement[] { sessionHeading, sessions, sessionActions }) field.Visibility = Visibility.Collapsed;
        notifications = NotificationHost.Attach(this);
        var content = (FrameworkElement)Content;
        RoutedEventHandler? initialize = null;
        initialize = async (_, _) =>
        {
            content.Loaded -= initialize;
            await Run(async () =>
            {
                var capabilities = await this.request(Guid.Empty, "client", "capabilities", null);
                if (!capabilities.TryGetProperty("management", out _))
                {
                    foreach (UIElement item in body.Children)
                        if (item != tools && item != details) item.Visibility = Visibility.Collapsed;
                    foreach (UIElement item in tools.Children.Cast<UIElement>().Skip(1)) item.Visibility = Visibility.Collapsed;
                    details.Text = "Эта версия сервера поддерживает управление приглашениями.";
                    return;
                }
                if (section == ServerManagementSection.All && capabilities.TryGetProperty("control_ports", out var feature) && feature.GetInt32() == 1)
                    ports.Visibility = Visibility.Visible;
                udpReports = sshDiagnostics == null && capabilities.TryGetProperty("udp_probe_report", out var report) && report.ValueKind == JsonValueKind.True;
                bool serverPorts = capabilities.TryGetProperty("udp_probe_port", out var supported) && supported.ValueKind == JsonValueKind.True;
                if (sshDiagnostics != null || serverPorts)
                {
                    serverProbe.Visibility = Visibility.Visible;
                    if (sshDiagnostics == null) explanation.Text += " Сервер выберет один свободный порт из диапазона.";
                }
                else explanation.Text += " Для выбора порта сервера обновите MIGA на VPS или подключитесь по SSH.";
                selfReported = capabilities.TryGetProperty("session_self", out var self) && self.ValueKind == JsonValueKind.True;
                if (section == ServerManagementSection.Sessions) await ReadSessions();
                else if (section != ServerManagementSection.Settings) await ShowDetails("status");
                if (section is ServerManagementSection.All or ServerManagementSection.Settings) await ReadSettings();
            });
        };
        content.Loaded += initialize;
    }

    internal static bool TryRange(string start, string end, out int first, out int last)
    {
        last = 0;
        if (!int.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out first)) return false;
        if (end.Length == 0) last = first;
        else if (!int.TryParse(end, NumberStyles.None, CultureInfo.InvariantCulture, out last)) return false;
        return first == 0 && end.Length == 0 || first >= 1024 && first <= last && last <= 65535;
    }

    private Button Add(Panel panel, string label, Func<Task> action)
    {
        var button = new Button { Content = label, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 4) };
        AdminLayout.Action(button);
        panel.Children.Add(button);
        button.Click += async (_, _) => await Run(action);
        return button;
    }

    private async Task Run(Func<Task> operation)
    {
        body.IsEnabled = false;
        var progress = notifications.ShowProgress("Управление сервером");
        try { await operation(); }
        catch (Exception error) { notifications.Show("Управление сервером", SshCommandErrors.UserMessage(error), NotificationKind.Error); }
        finally
        {
            notifications.Dismiss(progress);
            body.IsEnabled = true;
        }
    }

    private async Task ShowDetails(string operation)
    {
        var result = await request(Guid.Empty, "server", operation, null);
        var counters = result.TryGetProperty("udp_sent", out var udp) && result.TryGetProperty("tun_written", out var tun)
            ? $"\nОтправлено UDP · {udp}   Записано TUN · {tun}" : "";
        var output = operation switch { "status" => statusReport, "network" => networkReport, _ => timeReport };
        output.Text = operation switch
        {
            "status" => $"Служба {(result.GetProperty("running").GetBoolean() ? "запущена" : "остановлена")}. " +
                $"Версия {result.GetProperty("version").GetString()}. Сеансов MIGA {result.GetProperty("sessions")} из {result.GetProperty("max_sessions")}.",
            "network" => $"Интерфейс {result.GetProperty("interface").GetString()}\n" +
                $"Ошибки UDP (приём / отправка): {result.GetProperty("udp_receive_errors")} / {result.GetProperty("udp_send_errors")}\n" +
                $"Ошибки TUN (чтение / запись): {result.GetProperty("tun_read_errors")} / {result.GetProperty("tun_write_errors")}" + counters,
            "time" => $"Время сервера: {DateTimeOffset.FromUnixTimeSeconds(result.GetProperty("unix_time").GetInt64()):u}\n" +
                $"Синхронизация NTP: {result.GetProperty("ntp_synchronized").ValueKind switch
                {
                    JsonValueKind.True => "подтверждена",
                    JsonValueKind.False => "не подтверждена",
                    _ => "состояние недоступно"
                }}. {result.GetProperty("sync_request").GetString() switch
                {
                    "running" => "Запрос выполняется.",
                    "requested" => "Команда синхронизации выполнена.",
                    "failed" => "Команда синхронизации завершилась с ошибкой.",
                    _ => ""
                }}",
            _ => throw new InvalidDataException()
        };
    }

    private async Task ReadSessions()
    {
        var rows = new List<SessionRow>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var fields = cursor is null ? null : new Dictionary<string, object?> { ["after"] = cursor };
            var result = await request(Guid.Empty, "session", "list", fields);
            foreach (var row in result.GetProperty("sessions").EnumerateArray())
            {
                string client = row.GetProperty("client_id").GetString() ?? "";
                rows.Add(new(row.GetProperty("id").GetString() ?? "", client, ProtocolInvitation.ParseClientId(client),
                    row.GetProperty("protocol").GetString() ?? "", row.GetProperty("state").GetString() == "active",
                    row.TryGetProperty("self", out var self) && self.ValueKind == JsonValueKind.True));
            }
            cursor = result.GetProperty("next").GetString();
            if (cursor is not null && (!cursors.Add(cursor) || cursors.Count > 512)) throw new InvalidDataException();
        } while (cursor is not null);
        if (showSessions != null)
        {
            showSessions(rows);
            details.Text = rows.Count == 0 ? "Открытых сеансов MIGA нет." : "";
            return;
        }
        sessions.ItemsSource = rows;
        details.Text = rows.Count == 0 ? "Открытых сеансов MIGA нет." : $"Сеансов: {rows.Count}.";
    }

    private void DisplaySettings(JsonElement result)
    {
        settings = result;
        dns.Text = settings.GetProperty("dns_server").GetString() ?? "";
        log.SelectedItem = settings.GetProperty("log_level").GetString();
        limit.Text = settings.GetProperty("max_sessions").GetInt32().ToString(CultureInfo.InvariantCulture);
    }

    private bool HasDraft() => settings.ValueKind == JsonValueKind.Object &&
        (dns.Text.Trim() != settings.GetProperty("dns_server").GetString() ||
         log.SelectedItem as string != settings.GetProperty("log_level").GetString() ||
         limit.Text != settings.GetProperty("max_sessions").GetInt32().ToString(CultureInfo.InvariantCulture));

    private async Task ReadSettings()
    {
        if (HasDraft() && !MessageDialog.Confirm(DialogOwner, "Заменить несохранённые настройки данными сервера?", Title)) return;
        DisplaySettings(await request(Guid.Empty, "settings", "get", null));
        details.Text = settings.TryGetProperty("dns_reconcile_pending", out var pending) && pending.ValueKind == JsonValueKind.True
            ? "Сервер ещё не подтвердил применение DNS." : "";
    }

    private async Task SaveSettings()
    {
        if (settings.ValueKind != JsonValueKind.Object || log.SelectedItem is not string level ||
            !int.TryParse(limit.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count is < 1 or > 512)
            throw new InvalidDataException("Укажите лимит сеансов от 1 до 512 и уровень журналирования.");
        var address = dns.Text.Trim();
        if (address.Split('.').Length != 4 || !System.Net.IPAddress.TryParse(address, out var parsed) ||
            parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || parsed.ToString() != address)
            throw new InvalidDataException("Укажите IPv4-адрес DNS-сервера.");
        var changes = new Dictionary<string, object?> { ["revision"] = settings.GetProperty("revision").GetUInt64() };
        if (settings.GetProperty("dns_server").GetString() != dns.Text.Trim()) changes["dns_server"] = dns.Text.Trim();
        if (settings.GetProperty("log_level").GetString() != level) changes["log_level"] = level;
        if (settings.GetProperty("max_sessions").GetInt32() != count) changes["max_sessions"] = count;
        if (changes.Count == 1) return;
        DisplaySettings(await request(Guid.NewGuid(), "settings", "set", changes));
        details.Text = "Настройки сохранены и применены.";
    }
}
