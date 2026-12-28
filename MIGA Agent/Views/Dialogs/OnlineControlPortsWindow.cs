using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

internal sealed class OnlineControlPortsWindow : Window
{
    private Window DialogOwner => Window.GetWindow(body) ?? this;

    private const string Scope = "control_ports";
    private readonly StackPanel body = new() { Margin = new Thickness(16) };
    private readonly TextBox firstPort = new();
    private readonly TextBox lastPort = new();
    private readonly TextBlock current = new();
    private readonly NotificationCenter notifications;
    private NotificationEntry? progress;
    private readonly Button outcome;
    private readonly Button save;
    private readonly Button checkRange;
    private readonly Button changeRange;
    private readonly Button? apply;
    private readonly Button? import;
    private readonly TextBlock writeHint = AdminLayout.Caption("");
    private readonly Func<JsonElement, Task>? applyProfile;
    private readonly ServerAdminRequest request;
    private readonly Func<Guid?>? readPendingOperation;
    private readonly Func<(string Host, string? ProfileId)> controlEntryTarget;
    private long revision;
    private bool rangeConfirmed;
    private bool awgConfirmed;
    private readonly bool supportsAwg;
    private readonly Func<bool>? isCurrent;
    private long readGeneration;
    private bool CanWrite => rangeConfirmed && (!supportsAwg || awgConfirmed) && isCurrent?.Invoke() != false;
    private Guid? pendingId;
    private Dictionary<string, object?>? pendingCommand;
    private string? packageId;

    internal OnlineControlPortsWindow(ServerAdminRequest request, string host, Func<JsonElement, Task>? applyProfile,
        string? profileId = null, Func<Guid?>? readPendingOperation = null,
        Func<(string Host, string? ProfileId)>? readControlEntryTarget = null, Func<bool>? directSession = null,
        Func<Button, Func<bool>, Task>? importProfile = null, bool supportsAwg = false, Func<bool>? isCurrent = null)
    {
        this.request = request;
        this.supportsAwg = supportsAwg;
        this.isCurrent = isCurrent;
        this.readPendingOperation = readPendingOperation;
        controlEntryTarget = readControlEntryTarget ?? (() => (host, profileId));
        this.applyProfile = applyProfile;
        Title = "Управляющие порты MIGA — " + host;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        MaxHeight = SystemParameters.WorkArea.Height;
        notifications = NotificationHost.Attach(this);
        var ports = new StackPanel();
        body.Children.Add(AdminLayout.Card(ports));
        ports.Children.Add(AdminLayout.Caption("Управляющие порты UDP", true));
        ports.Children.Add(current);
        ports.Children.Add(AdminLayout.Pair(
            AdminLayout.Field("Первый порт", firstPort, "От 1024"),
            AdminLayout.Field("Последний порт", lastPort, "До 65535")));
        var actions = new WrapPanel();
        ports.Children.Add(actions);
        checkRange = Add(actions, "Проверить диапазон", async () =>
        {
            var result = await request(Guid.Empty, Scope, "check", ReadRange());
            Notify($"Диапазон доступен. Резерв портов для сеансов: {result.GetProperty("available")}.");
        });
        Add(actions, "По умолчанию", () =>
        {
            firstPort.Text = "10000";
            lastPort.Text = "15000";
            return Task.CompletedTask;
        });
        changeRange = Add(actions, "Обновить диапазон", async () =>
        {
            if (!CanWrite || (pendingId != null && (pendingCommand == null || readPendingOperation == null))) return;
            bool retrying = pendingId != null;
            var fields = ReadRange();
            fields["revision"] = pendingCommand?.GetValueOrDefault("revision") ?? revision;
            if (pendingId != null && !pendingCommand!.SequenceEqual(fields))
                throw new ServerAdminOutcomeUnknownException();
            var currentWrite = CaptureWrite();
            const string message = "Сменить управляющие порты после проверки входа через новый диапазон?";
            if (!(ConfirmRange?.Invoke(message) ?? MessageDialog.Confirm(DialogOwner, message, Title)) || !currentWrite())
                return;
            if (pendingCommand == null || !pendingCommand.SequenceEqual(fields))
            {
                pendingCommand = fields;
                pendingId = Guid.NewGuid();
                ShowOutcome();
            }
            JsonElement response;
            try { response = await request(pendingId!.Value, Scope, "begin", fields); }
            catch (SshCommandFailure error) when (ServerAdminOperations.IsRejected(error))
            {
                if (retrying) throw new ServerAdminOutcomeUnknownException();
                ClearPending();
                await Refresh();
                throw;
            }
            if (response.TryGetProperty("ticket", out var ticket))
            {
                if (!currentWrite()) return;
                if (progress is { } active)
                    notifications.UpdateProgress(active, "Управляющие порты", "Проверяется вход через новый диапазон…");
                var target = controlEntryTarget();
                await ServerAdministration.CheckUdpAsync(target.Host, ticket, confirmControlEntry: true, profileId: directSession?.Invoke() == true ? null : target.ProfileId);
            }
            await WaitForResult(response.GetProperty("id").GetString()!, response);
        });
        outcome = Add(actions, "Проверить исход", async () =>
        {
            if (pendingId is not Guid id)
            {
                await Refresh();
                if (pendingId is not Guid found)
                    return;
                id = found;
            }
            await WaitForResult(id.ToString("N"), await ReadStatus(id.ToString("N")));
        });
        outcome.Visibility = Visibility.Collapsed;
        checkRange.IsEnabled = changeRange.IsEnabled = false;
        Add(actions, "Обновить данные", Refresh);
        ports.Children.Add(writeHint);
        if (supportsAwg) AddAwgPorts();
        var packages = new StackPanel();
        body.Children.Add(AdminLayout.Card(packages));
        packages.Children.Add(AdminLayout.Caption("Обновление для других устройств", true));
        packages.Children.Add(AdminLayout.Caption("Передайте подписанный файл .miga-ports на устройства, где сохранён этот сервер."));
        var files = new WrapPanel();
        packages.Children.Add(files);
        if (importProfile != null)
        {
            import = new Button { Content = "Импорт обновления портов", Margin = new Thickness(0, 0, 6, 6), IsEnabled = false };
            AdminLayout.Action(import);
            import.Click += async (_, _) =>
            {
                var currentWrite = CaptureWrite();
                if (currentWrite()) await importProfile(import, currentWrite);
            };
            files.Children.Add(import);
        }
        save = Add(files, "Сохранить пакет…", async () =>
        {
            var picker = new SaveFileDialog
            {
                FileName = "miga-control-ports.miga-ports", DefaultExt = ".miga-ports",
                Filter = "Обновление портов MIGA (*.miga-ports)|*.miga-ports"
            };
            if (picker.ShowDialog(DialogOwner) == true)
                await File.WriteAllTextAsync(picker.FileName, (await ReadPackage()).GetRawText());
        });
        save.Visibility = Visibility.Collapsed;
        save.IsEnabled = false;
        if (applyProfile != null)
        {
            apply = Add(files, "Обновить профиль", ApplyProfile);
            apply.Visibility = Visibility.Collapsed;
            apply.IsEnabled = false;
        }
        var content = (FrameworkElement)Content;
        RoutedEventHandler? initialize = null;
        initialize = async (_, _) =>
        {
            content.Loaded -= initialize;
            await Run(Refresh);
        };
        content.Loaded += initialize;

    }

    private readonly TextBox awg2 = new() { MaxLength = 5 };
    private readonly TextBox awg31 = new() { MaxLength = 5 };
    private readonly TextBlock currentAwg = new() { Text = "Загрузка портов…" };
    private Button applyAwg = null!;
    private (int Two, int Three) activeAwg;
    internal Func<string, bool>? ConfirmAwg { get; set; }
    internal Func<string, bool>? ConfirmRange { get; set; }

    private void AddAwgPorts()
    {
        var panel = new StackPanel();
        body.Children.Add(AdminLayout.Card(panel));
        panel.Children.Add(AdminLayout.Caption("Порты AmneziaWG", true));
        panel.Children.Add(currentAwg);
        panel.Children.Add(AdminLayout.Pair(AdminLayout.Field("AmneziaWG 2.0", awg2, ""),
            AdminLayout.Field("AmneziaWG 3.1", awg31, "")));
        applyAwg = Add(panel, "Применить", ChangeAwgAsync);
        applyAwg.HorizontalAlignment = HorizontalAlignment.Left;
        applyAwg.IsEnabled = false;
        awg2.TextChanged += Changed;
        awg31.TextChanged += Changed;
        void Changed(object sender, TextChangedEventArgs args) => UpdateWriteActions();
    }

    private bool TryReadAwg(out (int Two, int Three) ports)
    {
        ports = default;
        if (!ushort.TryParse(awg2.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var two) ||
            !ushort.TryParse(awg31.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var three) ||
            two < 1024 || three < 1024 || two == three) return false;
        ports = (two, three);
        return true;
    }

    private static (int Two, int Three) ReadAwg(JsonElement result)
    {
        var two = result.GetProperty("awg2").GetInt32();
        var three = result.GetProperty("awg31").GetInt32();
        if (two is < 1024 or > 65535 || three is < 1024 or > 65535 || two == three) throw new InvalidDataException();
        return (two, three);
    }

    private void DisplayAwg((int Two, int Three) ports)
    {
        activeAwg = ports;
        currentAwg.Text = $"Сейчас 2.0 — {ports.Two}, 3.1 — {ports.Three}";
        awg2.Text = ports.Two.ToString(CultureInfo.InvariantCulture);
        awg31.Text = ports.Three.ToString(CultureInfo.InvariantCulture);
        applyAwg.IsEnabled = false;
    }

    internal async Task ReadAwgAsync()
    {
        currentAwg.Text = activeAwg.Two == 0 ? "Порты AmneziaWG не подтверждены. Обновите данные." :
            $"Последние подтверждённые порты: 2.0 — {activeAwg.Two}, 3.1 — {activeAwg.Three}. Обновите данные.";
        awgConfirmed = false;
        UpdateWriteActions();
        try
        {
            var ports = ReadAwg(await request(Guid.NewGuid(), "access", "ports", new Dictionary<string,object?>()));
            if (isCurrent?.Invoke() == false)
                throw new ServerAdminAccessException("Доступ к серверу изменился. Откройте раздел заново.");
            DisplayAwg(ports);
            awgConfirmed = true;
        }
        catch (Exception error) when (error is ServerAdminAccessException ||
            error is SshCommandFailure { ServerErrorCode: "permission_denied" or "admin_identity_changed" })
        {
            activeAwg = default;
            awg2.Clear();
            awg31.Clear();
            currentAwg.Text = "Порты AmneziaWG не подтверждены для текущего доступа.";
            throw;
        }
        finally { UpdateWriteActions(); }
    }

    internal Task ChangeAwgAsync() => ConfirmAwgChangeAsync(true);

    private async Task ConfirmAwgChangeAsync(bool allowNewPreview)
    {
        if (!CanWrite || !TryReadAwg(out var ports) || ports == activeAwg) return;
        var currentWrite = CaptureWrite();
        var fields = new Dictionary<string,object?> { ["awg2"] = ports.Two, ["awg31"] = ports.Three };
        try
        {
            var check = await request(Guid.NewGuid(), "access", "check_ports", fields);
            if (ReadAwg(check) != ports) throw new InvalidDataException();
            string text = (allowNewPreview ? "" : "Список затронутых доступов изменился. Проверьте новые данные.\n") +
                $"AmneziaWG 2.0 — {activeAwg.Two} → {ports.Two}\nAmneziaWG 3.1 — {activeAwg.Three} → {ports.Three}\n" +
                (check.TryGetProperty("invitations", out var invitations) ? $"Затронуто приглашений — {invitations.GetInt32()}.\n" : "") +
                $"Затронуто устройств — {check.GetProperty("affected").GetInt32()}.\n\n" +
                "Прямые приглашения и файлы .conf со старым портом могут перестать работать. Получите новое приглашение или конфигурацию роутера в разделе «Приглашения». Подключения через зеркало сохранятся.";
            if (!(ConfirmAwg?.Invoke(text) ?? MessageDialog.ConfirmAction(DialogOwner, text, "Изменить порты AmneziaWG?", "Изменить", "Отмена")) ||
                !currentWrite()) return;
            if (check.TryGetProperty("impact_token", out var impact))
            {
                if (impact.GetString() is not { Length: 64 } token || !token.All(char.IsAsciiHexDigitLower))
                    throw new InvalidDataException();
                fields["expected_impact"] = token;
            }
            fields["expected_awg2"] = activeAwg.Two;
            fields["expected_awg31"] = activeAwg.Three;
            var result = ReadAwg(await request(Guid.NewGuid(), "access", "set_ports", fields));
            if (result != ports) throw new InvalidDataException();
            DisplayAwg(result);
            Notify("Порты AmneziaWG изменены.");
        }
        catch (SshCommandFailure e) when (allowNewPreview && e.ServerErrorCode == "revision_conflict" && fields.ContainsKey("expected_impact"))
        {
            var current = ReadAwg(await request(Guid.NewGuid(), "access", "ports", new Dictionary<string,object?>()));
            if (current != activeAwg) { DisplayAwg(current); throw; }
            await ConfirmAwgChangeAsync(false);
        }
        catch (SshCommandFailure e) when (e.ServerErrorCode is "revision_conflict" or "port_rollback_failed")
        {
            await ReadAwgAsync();
            throw;
        }
    }

    private async Task<JsonElement> ReadPackage() => await request(Guid.Empty, Scope, "package",
        new Dictionary<string, object?> { ["id"] = packageId ?? throw new InvalidDataException() });

    private async Task ApplyProfile()
    {
        var currentWrite = CaptureWrite();
        if (applyProfile == null || controlEntryTarget().ProfileId == null || !currentWrite()) return;
        var package = await ReadPackage();
        if (!currentWrite()) return;
        await applyProfile(package);
        Notify("Новый диапазон сохранён в VPN-профиле.");
    }

    private async Task<JsonElement> ReadStatus(string id) => await request(Guid.Empty, Scope, "status",
        new Dictionary<string, object?> { ["id"] = id });

    private void ShowOutcome() => outcome.Visibility = Visibility.Visible;

    private void ClearPending()
    {
        pendingId = null;
        pendingCommand = null;
        outcome.Visibility = Visibility.Collapsed;
    }

    private Func<bool> CaptureWrite()
    {
        var generation = readGeneration;
        var target = controlEntryTarget();
        return () => CanWrite && generation == readGeneration && controlEntryTarget() == target;
    }

    private async Task Refresh()
    {
        readGeneration++;
        rangeConfirmed = false;
        awgConfirmed = false;
        UpdateWriteActions();
        try { await ReadMigaPortsAsync(); }
        catch (Exception error) { Notify(SshCommandErrors.UserMessage(error), NotificationKind.Error); }
        if (supportsAwg)
        {
            try { await ReadAwgAsync(); }
            catch (Exception error) { Notify(SshCommandErrors.UserMessage(error), NotificationKind.Error); }
        }
        UpdateWriteActions();
    }

    private async Task ReadMigaPortsAsync()
    {
        var previous = current.Text;
        current.Text = previous.StartsWith("Действующий диапазон:", StringComparison.Ordinal)
            ? previous.Replace("Действующий диапазон:", "Последний подтверждённый диапазон:", StringComparison.Ordinal)
            : previous.Length == 0 ? "Диапазон ещё не подтверждён. Обновите данные." : previous;
        var result = await request(Guid.Empty, Scope, "get", null);
        if (isCurrent?.Invoke() == false)
            throw new ServerAdminAccessException("Доступ к серверу изменился. Откройте раздел заново.");
        var range = result.GetProperty("control_ports");
        var first = range[0].GetInt32();
        var last = range[1].GetInt32();
        var confirmedRevision = result.GetProperty("revision").GetInt64();
        Guid? confirmedPending = result.TryGetProperty("pending_id", out var pending)
            ? Guid.ParseExact(pending.GetString()!, "N") : readPendingOperation?.Invoke() ?? pendingId;
        packageId = result.TryGetProperty("package_id", out var package) ? package.GetString() : null;
        if (confirmedPending != pendingId) pendingCommand = null;
        pendingId = confirmedPending;
        revision = confirmedRevision;
        current.Text = $"Действующий диапазон: {first}–{last}";
        firstPort.Text = pendingCommand?.GetValueOrDefault("first_port") is ushort intendedFirst
            ? intendedFirst.ToString(CultureInfo.InvariantCulture) : first.ToString(CultureInfo.InvariantCulture);
        lastPort.Text = pendingCommand?.GetValueOrDefault("last_port") is ushort intendedLast
            ? intendedLast.ToString(CultureInfo.InvariantCulture) : last.ToString(CultureInfo.InvariantCulture);
        rangeConfirmed = checkRange.IsEnabled = true;
        outcome.Visibility = pendingId == null ? Visibility.Collapsed : Visibility.Visible;
        UpdatePackageActions();
    }

    private void UpdatePackageActions()
    {
        save.Visibility = packageId == null ? Visibility.Collapsed : Visibility.Visible;
        save.IsEnabled = packageId != null;
        if (apply != null)
        {
            bool hasProfile = packageId != null && controlEntryTarget().ProfileId != null;
            apply.IsEnabled = hasProfile && CanWrite;
            apply.Visibility = hasProfile ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdateWriteActions()
    {
        checkRange.IsEnabled = rangeConfirmed;
        changeRange.IsEnabled = CanWrite && (pendingId == null || pendingCommand != null && readPendingOperation != null);
        if (import != null) import.IsEnabled = CanWrite;
        if (applyAwg != null)
            applyAwg.IsEnabled = CanWrite && TryReadAwg(out var ports) && ports != activeAwg;
        UpdatePackageActions();
        writeHint.Text = CanWrite ? "" : "Данные о портах не подтверждены полностью. Для изменения портов или профиля обновите данные.";
        writeHint.Visibility = CanWrite ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task WaitForResult(string id, JsonElement result)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (result.GetProperty("state").GetString() is "pending" or "confirmed")
        {
            if (watch.Elapsed >= TimeSpan.FromSeconds(35))
            {
                Notify("Смена ещё обрабатывается. Проверьте исход операции.", NotificationKind.Warning);
                return;
            }
            await Task.Delay(600);
            result = await ReadStatus(id);
        }
        if (result.GetProperty("state").GetString() is not ("committed" or "rolled_back"))
            throw new ServerAdminOutcomeUnknownException();
        ClearPending();
        await Refresh();
        if (result.GetProperty("state").GetString() == "committed")
        {
            packageId = id;
            UpdatePackageActions();
            Notify("Новый диапазон подтверждён. Подписанный пакет готов.");
            await ApplyProfile();
        }
        else
            Notify("Смена отменена. Прежний диапазон действует.");
    }

    private Dictionary<string, object?> ReadRange()
    {
        if (!ushort.TryParse(firstPort.Text, NumberStyles.None, CultureInfo.InvariantCulture, out ushort first) ||
            !ushort.TryParse(lastPort.Text, NumberStyles.None, CultureInfo.InvariantCulture, out ushort last) ||
            first < 1024 || last < first)
            throw new InvalidDataException("Введите диапазон портов от 1024 до 65535.");
        return new() { ["first_port"] = first, ["last_port"] = last };
    }

    private Button Add(Panel panel, string label, Func<Task> operation)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(8, 4, 8, 4) };
        AdminLayout.Action(button, label == "Проверить диапазон");
        panel.Children.Add(button);
        button.Click += async (_, _) => { if (button.IsEnabled) await Run(operation); };
        return button;
    }

    private async Task Run(Func<Task> operation)
    {
        if (progress != null) return;
        body.IsEnabled = false;
        var notification = notifications.ShowProgress("Управляющие порты");
        progress = notification;
        try { await operation(); }
        catch (ControlPortsProfileException error) { Notify(error.Message, NotificationKind.Error); }
        catch (Exception error) { Notify(SshCommandErrors.UserMessage(error), NotificationKind.Error); }
        finally
        {
            progress = null;
            notifications.Dismiss(notification);
            body.IsEnabled = true;
            UpdateWriteActions();
        }
    }

    private void Notify(string message, NotificationKind kind = NotificationKind.Information) =>
        notifications.Show("Управляющие порты", message, kind);
}
