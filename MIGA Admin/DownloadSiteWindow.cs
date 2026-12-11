using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

/// <summary>
/// MIGA-1 «Сайт загрузок…» (DESIGNER §9): publishes the owner download page from a signed
/// site-bundle folder, syncs the signed release from the official channel, checks HTTPS and
/// can disable/enable the site. Publication and disabling never restart the VPN service: the
/// mirror module only manages a static site tree and miga-site.service.
/// </summary>
internal sealed class DownloadSiteWindow : Window
{
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MergeTimeout = TimeSpan.FromHours(2);
    private readonly ISshManager _ssh;
    private readonly string _host;
    private string _origin;
    private readonly TextBox _state = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Height = 150,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Padding = new Thickness(10, 6, 10, 6),
    };
    private readonly TextBlock _https = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _operation = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _address = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _updateAddress = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _addressText = new() { IsReadOnly = true, Height = 26, Padding = new Thickness(6, 3, 6, 3) };
    private readonly TextBox _updateAddressText = new() { IsReadOnly = true, Height = 26, Padding = new Thickness(6, 3, 6, 3) };
    private readonly Button _refresh = new() { Content = "Проверить состояние", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _checkHttps = new() { Content = "Проверить HTTPS", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _sync = new() { Content = "Обновить сайт", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _publish = new() { Content = "Опубликовать из папки…", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _disable = new() { Content = "Отключить сайт…", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _enable = new() { Content = "Включить сайт…", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _journal = new() { Content = "Открыть журнал", Padding = new Thickness(12, 5, 12, 5) };
    private bool _busy;

    public DownloadSiteWindow(ISshManager sshManager, string displayName, string host, string? origin)
    {
        _ssh = sshManager;
        _host = host;
        // The origin is the public site address the owner pointed DNS at; without it the
        // window still shows the state and can sync from the official channel.
        _origin = string.IsNullOrWhiteSpace(origin) ? string.Empty : origin!.TrimEnd('/');
        Title = $"Сайт загрузок — {displayName} · {host}";
        Width = 680;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(520, SystemParameters.WorkArea.Height - 40);
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = BuildLayout();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private FrameworkElement BuildLayout()
    {
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = "Сайт загрузок",
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Публикация и отключение сайта не останавливают VPN и службу MIGA.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        panel.Children.Add(new TextBlock { Text = "Состояние сайта", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(_state);
        panel.Children.Add(new TextBlock { Text = "HTTPS", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) });
        panel.Children.Add(_https);
        panel.Children.Add(new TextBlock { Text = "Адрес сайта", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) });
        panel.Children.Add(_addressText);
        var copySite = new Button { Content = "Копировать адрес", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 4, 0, 0) };
        copySite.Click += (_, _) => CopyToClipboard(_addressText.Text, copySite);
        panel.Children.Add(copySite);
        panel.Children.Add(new TextBlock { Text = "Адрес обновлений", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 2) });
        panel.Children.Add(_updateAddressText);
        var copyManifest = new Button { Content = "Копировать ссылку", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 4, 0, 0) };
        copyManifest.Click += (_, _) => CopyToClipboard(_updateAddressText.Text, copyManifest);
        panel.Children.Add(copyManifest);

        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 4) };
        _refresh.Click += async (_, _) => await RunAsync("Проверяем состояние сайта…", RefreshAsync, StatusTimeout);
        _checkHttps.Click += async (_, _) => await RunAsync("Проверяем HTTPS…", CheckHttpsAsync, ActionTimeout);
        _sync.Click += async (_, _) => await RunAsync("Синхронизируем подписанный выпуск с официального канала…", SyncAsync, MergeTimeout);
        _publish.Click += async (_, _) => await RunAsync("Публикуем из папки…", PublishFromFolderAsync, MergeTimeout);
        _disable.Click += async (_, _) => await RunAsync("Отключаем сайт…", DisableAsync, ActionTimeout);
        _enable.Click += async (_, _) => await RunAsync("Включаем сайт…", EnableAsync, ActionTimeout);
        _journal.Click += async (_, _) => await RunAsync("Читаем журнал…", JournalAsync, ActionTimeout);
        foreach (var button in new[] { _refresh, _checkHttps, _sync, _publish, _disable, _enable, _journal })
            actions.Children.Add(button);
        panel.Children.Add(actions);
        panel.Children.Add(new TextBlock
        {
            Text = "«Обновить сайт» синхронизирует общий подписанный выпуск с официального канала. " +
                   "«Опубликовать из папки…» загружает папку, подготовленную системой подписи MIGA " +
                   "(подписанный набор сайта и файлы MSI/APK).",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x53, 0x61, 0x7B)),
            Margin = new Thickness(0, 6, 0, 8),
        });
        panel.Children.Add(_operation);
        var close = new Button
        {
            Content = "Закрыть",
            MinWidth = 100,
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsCancel = true,
            Margin = new Thickness(0, 10, 0, 0),
        };
        close.Click += (_, _) => Close();
        panel.Children.Add(close);
        return new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private string Module => "sudo -n /usr/bin/python3 /usr/local/lib/miga-admin/current/miga-mirror.py";

    private void CopyToClipboard(string? text, Button button)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetText(text);
            _operation.Text = "Адрес скопирован.";
        }
        catch (Exception error)
        {
            _operation.Text = "Не удалось скопировать адрес: " + error.Message;
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        foreach (var button in new[] { _refresh, _checkHttps, _sync, _publish, _disable, _enable, _journal })
            button.IsEnabled = !busy;
    }

    private async Task RunAsync(string caption, Func<Task> action, TimeSpan timeout)
    {
        if (_busy) return;
        SetBusy(true);
        _operation.Text = caption;
        try
        {
            await action();
            if (_operation.Text == caption) _operation.Text = "Готово.";
        }
        catch (Exception error)
        {
            _operation.Text = error.Message;
            _operation.Foreground = new SolidColorBrush(Color.FromRgb(0xA1, 0x2A, 0x35));
        }
        finally
        {
            SetBusy(false);
            if (_operation.Text != caption) { }
        }
    }

    private async Task<JsonDocument?> ExecuteMirrorAsync(string arguments, TimeSpan timeout)
    {
        var output = await _ssh.ExecuteCheckedAsync($"{Module} {arguments}", timeout);
        var line = output.Split('\n').LastOrDefault(part => part.TrimStart().StartsWith('{'));
        if (line == null) throw new InvalidOperationException("Сайт загрузок не ответил. Проверьте установку админ-комплекта MIGA на VPS.");
        return JsonDocument.Parse(line);
    }

    private async Task RefreshAsync()
    {
        using var document = await ExecuteMirrorAsync("status", StatusTimeout);
        var root = document.RootElement;
        if (!(root.TryGetProperty("ok", out var ok) && ok.GetBoolean()))
        {
            var error = root.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : "unknown";
            throw new InvalidOperationException(error == "not_configured"
                ? "Сайт загрузок не настроен на этом VPS."
                : "Не удалось прочитать состояние сайта. Проверьте установку админ-комплекта MIGA на VPS.");
        }
        if (root.TryGetProperty("origin", out var originElement) && originElement.ValueKind == JsonValueKind.String)
            _origin = (originElement.GetString() ?? string.Empty).TrimEnd('/');
        var configured = root.TryGetProperty("configured", out var configuredElement) && configuredElement.GetBoolean();
        var enabled = root.TryGetProperty("enabled", out var enabledElement) && enabledElement.GetBoolean();
        var release = Text(root, "release");
        var channel = Text(root, "channel");
        var site = Text(root, "site_url") ?? (_origin.Length > 0 ? _origin + "/miga/" : "");
        var update = Text(root, "update_url") ??
                     (_origin.Length > 0 ? _origin + "/update/" + (channel ?? "qa") + "/v2/manifest.json" : "");
        _addressText.Text = site;
        _updateAddressText.Text = update;
        var lines = new List<string>
        {
            !configured ? "Сайт загрузок не настроен на этом VPS." :
            enabled ? (release == null ? "Сайт включён, но выпуск ещё не опубликован." : $"Сайт включён. Опубликована версия {release}, канал {(channel ?? "qa").ToUpperInvariant()}.")
                    : "Сайт отключён. Клиенты не получают обновления с этого адреса.",
        };
        if (release != null && root.TryGetProperty("previous_release", out var previous) && previous.ValueKind == JsonValueKind.String)
            lines.Add($"Предыдущая версия {previous.GetString()} сохранена для ручной установки.");
        if (root.TryGetProperty("installers", out var installers) && installers.ValueKind == JsonValueKind.Array)
        {
            foreach (var installer in installers.EnumerateArray())
                lines.Add($"{(Text(installer, "platform") == "android" ? "Android APK" : "Windows MSI")} {FormatSize(installer.GetProperty("size").GetInt64())}");
        }
        _state.Text = string.Join("\n", lines);
        _enable.IsEnabled = !_busy && configured && !enabled;
        _disable.IsEnabled = !_busy && configured && enabled;
        ShowHttpsFromStatus(root);
        _operation.Foreground = new SolidColorBrush(Color.FromRgb(0x53, 0x61, 0x7B));
        _operation.Text = "Сайт загрузок: " + (enabled ? "включён" : configured ? "отключён" : "не настроен") + ".";
    }

    private void ShowHttpsFromStatus(JsonElement root)
    {
        if (!root.TryGetProperty("https", out var https) || https.ValueKind != JsonValueKind.Object)
        {
            _https.Text = "HTTPS не проверен.";
            return;
        }
        var state = Text(https, "state");
        var notAfter = Text(https, "not_after");
        _https.Text = state switch
        {
            "working" => $"HTTPS работает. Сертификат действителен до {FormatDate(notAfter)}.",
            "expiring" => $"Сертификат истекает в ближайшие дни. Обновите сертификат, иначе сайт перестанет работать.",
            "missing" => "HTTPS не настроен. Без действующего сертификата сайт нельзя включить.",
            "untrusted" => "Сертификат не является доверенным. Клиенты не примут этот сайт.",
            "expired" => "Срок действия сертификата истёк. Сайт недоступен клиентам до обновления сертификата.",
            "no_manifest" => "HTTPS работает, но данные об обновлениях недоступны клиентам.",
            "mismatch" => "Сайт отдаёт не те файлы, что опубликованы. Проверьте HTTPS и повторите.",
            _ => "Не удалось проверить HTTPS. Проверьте сервер и сертификат.",
        };
    }

    private async Task CheckHttpsAsync()
    {
        using var document = await ExecuteMirrorAsync("check-https", ActionTimeout);
        var root = document.RootElement;
        if (root.TryGetProperty("https", out var https)) ShowHttpsFromStatus(root);
        _operation.Text = _https.Text;
    }

    private async Task SyncAsync()
    {
        if (_origin.Length == 0)
            throw new InvalidOperationException("Сначала укажите адрес сайта: он задаётся при установке админ-комплекта или в конфигурации зеркала.");
        using var document = await ExecuteMirrorAsync($"sync --origin {Quote(_origin)} --channel qa --upstream https://45.90.16.221", MergeTimeout);
        var root = document.RootElement;
        if (root.TryGetProperty("up_to_date", out var upToDate) && upToDate.GetBoolean())
        {
            _operation.Text = "Версия на официальном сайте не выше опубликованной. Публикация не требуется.";
            return;
        }
        var release = Text(root, "release");
        _operation.Text = $"Сайт обновлён: версия {release}, канал QA.";
        await RefreshAsync();
    }

    private async Task PublishFromFolderAsync()
    {
        if (_origin.Length == 0)
            throw new InvalidOperationException("Сначала укажите адрес сайта: публикация из папки требует origin.");
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Папка, подготовленная системой подписи MIGA: подписанный набор сайта и файлы MSI/APK.",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;
        var staging = "/var/lib/miga-mirror/staging/" + Guid.NewGuid().ToString("N");
        await _ssh.ExecuteCheckedAsync($"sudo -n mkdir -m 700 -p -- {staging}", ActionTimeout);
        foreach (var file in Directory.EnumerateFiles(dialog.FolderName, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(dialog.FolderName, file).Replace('\\', '/');            var remote = staging + "/" + relative;
            var directory = remote[..remote.LastIndexOf('/')];
            await _ssh.ExecuteCheckedAsync($"sudo -n mkdir -m 700 -p -- {Quote(directory)}", ActionTimeout);
            await _ssh.UploadFileAsync(file, remote);
        }
        _operation.Text = "Проверяем подпись на VPS…";
        using var document = await ExecuteMirrorAsync(
            $"publish --origin {Quote(_origin)} --channel qa --staging {Quote(staging)} --manage-service", MergeTimeout);
        var root = document.RootElement;
        var release = Text(root, "release");
        _operation.Text = $"Опубликовано: {release}. Сайт доступен по адресу {_origin}/miga/.";
        await RefreshAsync();
    }

    private async Task DisableAsync()
    {
        if (!Confirm("Отключить сайт загрузок?",
                "Клиенты, которые берут обновления с этого сайта, получат ответ «данных нет» и смогут вернуться на официальный источник. VPN и служба MIGA продолжат работать. Файлы предыдущих выпусков останутся на сервере.",
                "Отключить")) return;
        using var document = await ExecuteMirrorAsync("disable", ActionTimeout);
        await RefreshAsync();
        _operation.Text = "Сайт отключён. Клиенты не получают обновления с этого адреса.";
    }

    private async Task EnableAsync()
    {
        if (!Confirm("Включить сайт загрузок?",
                "MIGA снова начнёт отдавать текущий подписанный выпуск на этом VPS. VPN и сервер MIGA продолжат работать.",
                "Включить")) return;
        using var document = await ExecuteMirrorAsync("enable", ActionTimeout);
        await RefreshAsync();
        _operation.Text = "Сайт включён.";
    }

    private async Task JournalAsync()
    {
        using var document = await ExecuteMirrorAsync("journal --lines 40", ActionTimeout);
        var lines = document.RootElement.TryGetProperty("lines", out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(item => item.GetString() ?? "").ToList()
            : new List<string>();
        var window = new Window
        {
            Title = "Журнал сайта загрузок",
            Owner = this,
            Width = 720,
            Height = 420,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"),
                Text = lines.Count == 0 ? "Журнал пуст." : string.Join("\n", lines),
                Padding = new Thickness(10, 6, 10, 6),
            },
        };
        window.ShowDialog();
        _operation.Text = "Журнал открыт.";
    }

    private bool Confirm(string title, string message, string accept) =>
        MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string FormatSize(long bytes) =>
        bytes >= 10L * 1024 * 1024 ? $"{bytes / (1024 * 1024)} МБ" : $"{bytes / (1024.0 * 1024.0):0.0} МБ";

    private static string FormatDate(string? value) =>
        DateTimeOffset.TryParse(value, out var date) ? date.ToLocalTime().ToString("d MMMM yyyy") : "неизвестно";
}
