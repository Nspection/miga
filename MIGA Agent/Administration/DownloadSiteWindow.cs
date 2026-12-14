using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MIGA_Agent.Updater;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

/// <summary>
/// MIGA-11 §2.6/§2.8 «Сайт загрузок»: a compact summary with an automatic site-update
/// banner and a tabbed full settings area. Publication and disabling never restart the VPN:
/// the mirror module only manages the static site tree and miga-site.service.
/// </summary>
internal sealed partial class DownloadSiteWindow : Window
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
    private readonly TextBlock _mode = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _https = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _operation = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
    // D17: a four-step publication checklist with a percentage, updated while the folder is
    // uploaded and published. «Отменить» stops between files (the previous release stays).
    private readonly TextBlock _checklist = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 4, 0, 0),
    };
    private readonly List<(string Title, string Status, string Detail)> _checklistSteps = new();
    private readonly TextBox _addressText = new() { IsReadOnly = true, Height = 26, Padding = new Thickness(6, 3, 6, 3) };
    private readonly TextBox _updateAddressText = new() { IsReadOnly = true, Height = 26, Padding = new Thickness(6, 3, 6, 3) };
    private readonly Button _refresh = new() { Content = "Проверить состояние", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _checkHttps = new() { Content = "Проверить HTTPS", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _publish = new() { Content = "Опубликовать из папки…", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _disable = new() { Content = "Отключить сайт…", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _enable = new() { Content = "Включить сайт…", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _journal = new() { Content = "Открыть журнал", Padding = new Thickness(12, 5, 12, 5) };
    private readonly Button _cancel = new() { Content = "Отменить", Padding = new Thickness(12, 5, 12, 5), IsEnabled = false, Margin = new Thickness(8, 0, 0, 0) };
    private bool _busy;
    private bool _httpsReady;
    private bool _configured;
    private bool _enabled;
    private bool _cancelRequested;
    private CancellationTokenSource? _waiting;
    private readonly TextBox _siteOrigin = new() { MaxLength = 256, MinWidth = 240 };
    private readonly ComboBox _channel = new() { ItemsSource = new[] { "qa", "stable" }, SelectedIndex = 1, MinWidth = 100 };
    private readonly TextBox _adminPort = new() { Width = 90, MaxLength = 5 };
    private readonly Button _installAdmin = new() { Content = "Установить службу…", Margin = new Thickness(8, 0, 0, 0) };
    private readonly ComboBox _siteType = new() { ItemsSource = new[] { "Лёгкий сайт", "Полный портал с каталогом" }, SelectedIndex = 0 };

    // MIGA-11 §2.1/§2.8: resolved addresses and site update capability from status.
    private string _siteUrl = "";
    private string _loginUrl = "";
    private string _downloadUrl = "";
    private string _updateUrl = "";
    private bool _siteUpdateSupported;
    private string? _moduleRevision;
    private int? _portalSchema;
    private int? _portalSchemaRequired;
    private bool _componentsOutdated;
    private bool _suppressSiteUpdateCheck;
    private SiteUpdateCheck? _siteUpdateCheck;
    private bool _siteUpdateCheckPending;
    private int _siteUpdateCheckGeneration;
    private CancellationTokenSource? _siteUpdateCheckCancellation;
    private bool _closed;

    public DownloadSiteWindow(ISshManager sshManager, string displayName, string host, string? origin)
    {
        _ssh = sshManager;
        _host = host;
        _origin = SuggestedOrigin(origin, host);
        _siteOrigin.Text = _origin;
        Title = $"Сайт загрузок — {displayName} · {host}";
        Width = 640;
        MaxWidth = SystemParameters.WorkArea.Width;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 30;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = BuildLayout();
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            if (!IsVisible || !area.Contains(new Point(Left, Top))) return;
            if (Top + ActualHeight > area.Bottom) Top = Math.Max(area.Top, area.Bottom - ActualHeight);
            if (Left + ActualWidth > area.Right) Left = Math.Max(area.Left, area.Right - ActualWidth);
        };
        Loaded += async (_, _) => await RunAsync("Проверяем состояние сайта…", RefreshAsync);
        Closing += (_, e) =>
        {
            if (!_busy)
            {
                if (_secret != null && !Confirm("Закрыть сайт загрузок?", "После закрытия пароль больше не покажем. Данные владельца сохранены?", "Закрыть"))
                    e.Cancel = true;
                return;
            }
            e.Cancel = true;
            _operation.Text = "Дождитесь завершения операции или отмените ожидание.";
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _pending = null;
            ForgetOwner();
            _siteUpdateCheckCancellation?.Cancel();
            _siteUpdateCheckCancellation?.Dispose();
            _siteUpdateCheckCancellation = null;
        };
    }

    private FrameworkElement BuildLayout()
    {
        var content = new StackPanel { Margin = new Thickness(18) };
        AddHeader(content);
        BuildResult(content);
        BuildSimple(content);
        BuildAdvanced(content);
        var footer = new StackPanel { Margin = new Thickness(18, 4, 18, 12) };
        footer.Children.Add(_operation);
        footer.Children.Add(_checklist);
        var close = new Button
        {
            Content = "Закрыть",
            MinWidth = 100,
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsCancel = true,
            Margin = new Thickness(0, 10, 0, 0),
        };
        // IsCancel already closes this modal window, including on Escape.
        BuildFooter(footer, close);
        _refresh.Click += async (_, _) => await RunAsync("Проверяем состояние сайта…", RefreshAsync);
        _checkHttps.Click += async (_, _) => await RunAsync("Проверяем HTTPS…", CheckHttpsAsync);
        _publish.Click += async (_, _) =>
        {
            if (_local.IsChecked == true)
                await RunAsync("Публикуем из папки…", PublishFromFolderAsync);
            else
                await RunAsync("Публикуем выпуск с GitHub…", PublishGitHubAsync);
        };
        _disable.Click += async (_, _) => await RunAsync("Отключаем сайт…", DisableAsync);
        _enable.Click += async (_, _) => await RunAsync("Включаем сайт…", EnableAsync);
        _journal.Click += async (_, _) => await RunAsync("Читаем журнал…", JournalAsync);
        _installAdmin.Click += async (_, _) => await RunAsync("Устанавливаем службу…", InstallAdminAsync);
        _remove.Click += async (_, _) => await RunAsync("Проверяем адрес сайта…", RemoveSiteAsync);
        _cancel.Click += (_, _) =>
        {
            if (_busy)
            {
                _cancelRequested = true;
                _waiting?.Cancel();
                _operation.Text = "Отменяем ожидание…";
            }
        };
        var layout = new DockPanel();
        layout.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        // Keep the summary/settings accessible and focusable; UpdateControls reflects the state.
        AutomationProperties.SetName(layout, "Сайт загрузок");
        return layout;
    }

    private void AddHeader(StackPanel content)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock
        {
            Text = "Сайт загрузок",
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
        });
        var parts = Title.Split(" — ", 2);
        var subtitle = new TextBlock
        {
            Text = "Сервер " + (parts.Length > 1 ? parts[1] : _host),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0),
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        titles.Children.Add(subtitle);
        header.Children.Add(titles);
        _refresh.Padding = new Thickness(10, 4, 10, 4);
        _refresh.MinHeight = 32;
        _refresh.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetName(_refresh, "Проверить состояние сайта");
        DockPanel.SetDock(_refresh, Dock.Right);
        header.Children.Add(_refresh);
        content.Children.Add(header);
    }

    private const string Module = "module=/usr/local/lib/miga-mirror/current/miga-mirror.py; " +
        "if [ ! -f \"$module\" ]; then module=/usr/local/lib/miga-admin/current/miga-mirror.py; fi; " +
        "/usr/bin/python3 \"$module\"";

    private async Task InstallMirrorAsync()
    {
        if (!ServerBundle.HasArchive)
            throw new InvalidOperationException("В установке MIGA нет комплекта Linux. Установите полный MSI.");
        _operation.Text = "Обновляем модуль сайта без перезапуска VPN…";
        var staging = ServerBundle.NewStaging();
        await _ssh.ExecuteCheckedAsync($"mkdir -m 700 {staging}");
        try
        {
            await ServerBundle.UploadPackageAsync(_ssh, staging);
            _waiting!.Token.ThrowIfCancellationRequested();
            await _ssh.ExecuteCheckedAsync($"cd {staging} && bash install-admin.sh --mirror-only", TimeSpan.FromMinutes(3));
        }
        finally { await _ssh.ExecuteCheckedAsync(ServerBundle.CleanupPackage(staging)); }
        await RefreshAsync();
        if (!_setupV2) throw new InvalidDataException("Комплект Linux не поддерживает новую настройку сайта. Обновите MIGA.");
    }

    private async Task InstallAdminAsync()
    {
        if (!int.TryParse(_adminPort.Text, out var port) || port is < 1024 or > 65535)
            throw new InvalidOperationException("Укажите свободный порт от 1024 до 65535 вне диапазона VPN.");
        if (!Confirm("Установить службу администрирования?",
            $"На {_host} будет установлена или обновлена отдельная служба miga-admin с HTTPS-портом {port}. Для работы с зеркалом через SSH она не требуется.",
            "Установить")) return;
        await ServerBundle.InstallAdminAsync(_ssh, port);
        _operation.Text = $"Служба администрирования установлена, порт {port}.";
    }

    private void ReadPublicationSource()
    {
        var address = _siteOrigin.Text.Trim();
        if (!address.Contains("://")) address = "https://" + address;
        if (!UpdateOrigin.TryNormalize(address, out var origin, out var error))
            throw new InvalidOperationException(error);
        if (_publishedOrigin.Length > 0 && _publishedOrigin != origin)
            throw new InvalidOperationException("Адрес отличается от действующего сайта. Проверьте состояние.");
        _origin = _siteOrigin.Text = origin;
    }

    private void CopyToClipboard(string? text, Button button)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetText(text);
            _operation.Text = "Скопировано.";
        }
        catch (Exception error)
        {
            _operation.Text = "Не удалось скопировать: " + error.Message;
        }
    }

    /// <summary>MIGA-11 §2.1: «Открыть сайт» and the login button use site_url/login_url.</summary>
    private void OpenPage(bool login = false)
    {
        string? url;
        if (login)
        {
            if (!_portal && _ownerInfo.Visibility != Visibility.Visible)
            {
                _operation.Text = "Вход доступен только для полного портала.";
                return;
            }
            url = string.IsNullOrWhiteSpace(_loginUrl)
                ? _origin.Length > 0 ? _origin + "/?p=login" : null
                : _loginUrl;
        }
        else
        {
            url = string.IsNullOrWhiteSpace(_siteUrl)
                ? _origin.Length > 0 ? _origin + "/" : null
                : _siteUrl;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var page) || page.Scheme != "https" ||
            page.UserInfo.Length != 0 ||
            (_origin.Length > 0 && !UpdateOrigin.SameOrigin(page.GetLeftPart(UriPartial.Authority), _origin)))
        {
            _operation.Text = "Адрес страницы ещё не известен: сначала проверьте состояние сайта.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
            _operation.Text = login ? "Форма входа открыта в браузере." : "Страница открыта в браузере.";
        }
        catch (Exception error)
        {
            _operation.Text = "Не удалось открыть страницу: " + error.Message;
        }
    }

    private void ResetChecklist(params string[] titles)
    {
        _checklistSteps.Clear();
        foreach (var title in titles) _checklistSteps.Add((title, "·", ""));
        RenderChecklist();
    }

    private void SetChecklist(int index, string status, string detail = "")
    {
        if (index < 0 || index >= _checklistSteps.Count) return;
        _checklistSteps[index] = (_checklistSteps[index].Title, status, detail);
        RenderChecklist();
    }

    private void RenderChecklist()
    {
        _checklist.Visibility = _checklistSteps.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _checklist.Text = string.Join("\n", _checklistSteps.Select(step =>
            step.Detail.Length == 0 ? $"{step.Status} {step.Title}" : $"{step.Status} {step.Title} — {step.Detail}"));
        AutomationProperties.SetName(_checklist,
            "Чек-лист публикации: " + string.Join(". ", _checklistSteps.Select(step => $"{step.Title} {step.Status}")));
    }

    /// <summary>04-UX §2.3: «Сертификат истекает через 7 дней» with the real days_left value.</summary>
    private static string? ExpiryDays(JsonElement https)
    {
        if (!https.TryGetProperty("days_left", out var value) || value.ValueKind != JsonValueKind.Number) return null;
        var days = value.GetInt32();
        if (days < 0) return null;
        return days switch
        {
            0 => "сегодня",
            1 => "через 1 день",
            >= 2 and <= 4 => $"через {days} дня",
            _ => $"через {days} дней"
        };
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _siteType.IsEnabled = _siteOrigin.IsEnabled = _channel.IsEnabled = _installAdmin.IsEnabled =
            _adminPort.IsEnabled = _automatic.IsEnabled = _local.IsEnabled = _browse.IsEnabled =
            _updateComponents.IsEnabled = !busy;
        _refresh.IsEnabled = _checkHttps.IsEnabled = _journal.IsEnabled = _publish.IsEnabled =
            _toggle.IsEnabled = !busy;
        _cancel.IsEnabled = busy && _waiting != null;
        _saved.IsEnabled = !busy;
        UpdateControls();
    }

    private async Task RunAsync(string caption, Func<Task> action)
    {
        if (_busy) return;
        _cancelRequested = false;
        if (action != InstallAdminAsync) _waiting = new CancellationTokenSource();
        SetBusy(true);
        _operation.Text = caption;
        try
        {
            await action();
            if (_operation.Text == caption) _operation.Text = "Готово.";
        }
        catch (Exception error)
        {
            if (action != CheckReleaseAsync || _githubActive)
            {
                _verified = false;
                _checkResult = _cancelRequested || error is IOException and not SshCommandFailure or TimeoutException or JsonException;
            }
            _operation.Text = _cancelRequested ? "Ожидание отменено. Сервер может продолжить работу. Проверьте состояние перед повтором." :
                error is SshCommandFailure { ServerErrorCode: { } code } && MirrorErrors.TryGetValue(code, out var text)
                    ? text : error is InvalidOperationException or InvalidDataException ? error.Message :
                    "Операция не подтверждена. Проверьте SSH, комплект Linux и журнал сайта.";
        }
        finally
        {
            _waiting?.Dispose();
            _waiting = null;
            SetBusy(false);
        }
    }

    private static readonly Dictionary<string, string> MirrorErrors = new(StringComparer.Ordinal)
    {
        ["signature_invalid"] = "Не удалось подтвердить подпись выпуска. Проверьте источник и канал.",
        ["site_origin_mismatch"] = "Адрес не совпадает с настройками сайта. Проверьте режим и адрес в полной настройке.",
        ["github_channel_conflict"] = "Канал отличается от опубликованного. Проверьте выбранный канал.",
        ["database_backup_failed"] = "Не удалось сохранить базу данных сайта. Удаление прервано.",
        ["portal_state_failed"] = "Изменение сайта отменено: не удалось сохранить состояние или страницу сайта. Проверьте свободное место на диске и журнал VPS.",
        ["invalid_site_domain"] = "Укажите домен сайта в полной настройке. Проверьте поддержку IP-адресов на сервере.",
        ["invalid_owner"] = "Проверьте логин и пароль владельца.",
        ["owner_invalid"] = "Проверьте логин (3–64 символа) и пароль владельца (12–72 байта).",
        ["owner_taken"] = "Этот логин уже занят. Выберите другой.",
        ["owner_access_failed"] = "Не удалось определить единственного активного владельца. Проверьте учётные записи на сайте.",
        ["owner_mismatch"] = "Владелец изменился. Проверьте состояние сайта перед повтором.",
        ["site_not_configured"] = "Полный портал не настроен.",
        ["domain"] = "Убедитесь, что домен указывает на этот VPS и совпадает с адресом сайта.",
        ["ports"] = "Порт 443 или 80 занят другой службой. Проверьте настройки веб-сервера.",
        ["port_80_busy"] = "Порт 80 занят другой службой. Проверьте настройки веб-сервера.",
        ["port_443_busy"] = "Порт 443 занят другой службой. Проверьте настройки веб-сервера.",
        ["nginx_conflict"] = "В nginx уже настроен другой сайт. Проверьте адрес и конфигурацию nginx.",
        ["nginx_tls_invalid"] = "Сертификат nginx не подходит для сайта. Проверьте адрес и срок действия сертификата.",
        ["nginx_reload_failed"] = "Не удалось применить настройки nginx. Проверьте состояние сайта и журнал.",
        ["legacy_confirmation_required"] = "Обнаружен прежний сайт MIGA. Проверьте состояние и подтвердите замену.",
        ["docker_unavailable"] = "Docker недоступен. Проверьте службу Docker или выберите «Только загрузки».",
        ["docker_runtime_invalid"] = "Не удалось проверить окружение Docker для портала. Проверьте состояние контейнеров и журнал сайта.",
        ["docker_database_unavailable"] = "База данных портала в Docker не отвечает. Проверьте состояние контейнеров.",
        ["certificate_exists"] = "Сертификат с таким именем уже существует. Проверьте его настройки перед повтором.",
        ["site_command_failed"] = "Не удалось завершить настройку сайта. Проверьте состояние служб и журнал сайта.",
        ["site_root_required"] = "Для настройки сайта требуется подключение к серверу с правами root.",
        ["site_remove_failed"] = "Не удалось удалить сайт. Проверьте его состояние и наличие архива.",
        ["docker_failed"] = "Не удалось запустить компоненты портала в Docker. Проверьте журнал сайта.",
        ["certbot_ip_unsupported"] = "Certbot на сервере не поддерживает сертификаты для IP-адресов. Укажите домен.",
        ["certbot_renewal_unavailable"] = "Не удалось подтвердить автоматическое продление сертификата. Проверьте расписание Certbot.",
        ["certificate_issue_failed"] = "Не удалось выпустить сертификат. Проверьте адрес и доступность порта 80.",
        ["openssl_verify_ip_unsupported"] = "OpenSSL не поддерживает проверку сертификата по IP. Укажите домен.",
        ["ipv4_not_local"] = "Указанный IP-адрес не найден на сервере. Проверьте адрес сайта.",
        ["os"] = "Операционная система сервера не поддерживает автоматическую установку сайта.",
        ["tls"] = "Не удалось проверить сертификат HTTPS. Проверьте адрес сайта, сертификат и ключ.",
        ["site_probe_failed"] = "Новый сайт не прошёл проверку. Проверьте состояние сайта и журнал.",
        ["foreign_site"] = "На сервере уже работает другая служба сайта. Проверьте её настройки.",
        ["foreign_service"] = "На сервере уже есть одноимённая служба. Проверьте её настройки.",
        ["site_preflight_failed"] = "Состояние сервера изменилось. Повторите проверку адреса, портов и сертификата.",
        ["php"] = "Не удалось подготовить PHP для портала. Проверьте доступность пакетов или выберите «Только загрузки».",
        ["database"] = "Не удалось подготовить базу данных портала. Проверьте журнал сайта.",
        ["github_unavailable"] = "GitHub недоступен. Повторите проверку позже.",
        ["github_release_missing"] = "Подписанный выпуск пока недоступен.",
        ["folder_signature_mismatch"] = "Подпись выпуска не подтверждена. Выберите доверенные MSI и APK одной версии.",
        ["github_timer_failed"] = "Не удалось включить автоматическую проверку. Проверьте состояние сайта и журнал.",
        ["certificate_incomplete"] = "Выпуск сертификата был прерван. Проверьте запись Certbot по имени из .miga-certbot и восстановите эту запись из резервной копии перед повтором.",
        ["not_configured"] = "Сайт загрузок не настроен на этом VPS.",
        ["staging_missing"] = "Папка публикации не найдена на VPS. Повторите выбор папки.",
        ["site_bundle_missing"] = "В папке нет подписанного набора сайта (site-bundle.json). Выберите папку, подготовленную системой подписи MIGA.",
        ["manifest_missing"] = "В папке нет подписанного манифеста обновлений. Выберите папку, подготовленную системой подписи MIGA.",
        ["site_bundle_signature_mismatch"] = "Подпись набора сайта не подтверждена. Публикация не начата.",
        ["site_bundle_origin_mismatch"] = "Набор сайта подписан для другого адреса. Публикация не начата.",
        ["site_bundle_channel_mismatch"] = "Набор сайта выпущен для другого канала. Публикация не начата.",
        ["site_bundle_manifest_hash_mismatch"] = "Манифест в папке не совпадает с подписанным набором сайта.",
        ["site_bundle_sequence_mismatch"] = "Номер выпуска набора сайта не совпадает с манифестом. Публикация не начата.",
        ["sequence_rolled_back"] = "На сайте уже опубликован более новый выпуск. Публикация не начата.",
        ["artifact_hash_mismatch"] = "Файл в папке не совпадает с подписанным манифестом. Публикация не начата.",
        ["artifact_size_mismatch"] = "Размер файла в папке не совпадает с подписанным манифестом. Публикация не начата.",
        ["manifest_expired"] = "Срок действия подписанного манифеста истёк. Подготовьте новый выпуск.",
        ["manifest_not_yet"] = "Подписанный манифест ещё не вступил в силу.",
        ["manifest_channel_mismatch"] = "Манифест выпущен для другого канала.",
        ["mirror_busy"] = "Другая операция с сайтом уже выполняется. Дождитесь её завершения.",
        ["tls_identity_missing"] = "Для сайта нет сертификата и ключа. Загрузите сертификат на VPS и повторите.",
        ["site_service_failed"] = "Не удалось запустить службу сайта. Проверьте журнал VPS.",
        ["site_permissions_invalid"] = "Не удалось подготовить права для службы сайта. Проверьте журнал VPS.",
        ["upstream_unreachable"] = "Официальный сайт обновлений недоступен. Повторите позже.",
        ["upstream_http_error"] = "Официальный сайт вернул ошибку. Повторите позже.",
        ["nothing_to_enable"] = "Включать нечего: на VPS нет опубликованного выпуска.",
        ["site_changed"] = "Состояние сайта изменилось. Проверьте состояние перед повтором.",
    };

    private async Task<bool> ConfigureSiteAsync(bool full, string channel, bool replaceLegacy, string? staging,
        bool publicationConfirmed = false)
    {
        if (!_setupV2) throw new InvalidOperationException("Сначала обновите модуль сайта.");
        _operation.Text = "Проверяем адрес, порты и сертификат…";
        var origin = Quote(_origin!);
        var mode = full ? "full" : "light";
        using var check = await ExecuteMirrorAsync($"site-preflight --mode {mode} --origin {origin} --json", StatusTimeout);
        var status = check.RootElement;
        var checks = status.GetProperty("checks");
        if (!status.GetProperty("ready").GetBoolean())
        {
            if (status.TryGetProperty("errors", out var errors))
                foreach (var item in errors.EnumerateArray())
                    if (MirrorErrors.TryGetValue(item.GetString() ?? "", out var message))
                    {
                        if (item.GetString() is "ports" or "port_80_busy" or "port_443_busy" &&
                            checks.TryGetProperty("listeners", out var listeners) && listeners.ValueKind == JsonValueKind.Object)
                            foreach (var port in new[] { "80", "443" })
                                if (Text(listeners, port) is { Length: > 0 } service) message += $"\nПорт {port} — {service}.";
                        throw new InvalidOperationException(message);
                    }
            throw new InvalidOperationException("Сервер не готов к настройке. Проверьте адрес, порты, сертификат и журнал сайта.");
        }
        bool create = full && status.GetProperty("owner_required").GetBoolean();
        SiteOwner? owner = null;
        if (create)
        {
            // MIGA-11 §2.2: never generate the first owner silently and never use inline fields.
            var dialog = new SiteOwnerDialog(_origin, replaceLegacy ? "Заменить сайт MIGA" : "Создать сайт",
                CheckOwnerAvailabilityAsync)
            { Owner = this };
            if (dialog.ShowDialog() != true)
            {
                _operation.Text = "Создание сайта отменено. Сервер не изменён.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(dialog.ResultLogin) || string.IsNullOrEmpty(dialog.ResultPassword))
                throw new InvalidOperationException("Логин или пароль владельца не указаны.");
            owner = new SiteOwner(dialog.ResultLogin, dialog.ResultPassword, Guid.NewGuid().ToString("N"));
        }
        // MIGA-11 A3: on a new/legacy site (no state origin) site-mode with a channel runs the
        // GitHub/folder publication on the server. Never call it without an explicit confirmation.
        var managed = _configured && !_legacySite && _publishedOrigin.Length > 0;
        if (!managed && !publicationConfirmed &&
            !ConfirmSiteModePublication(_origin, full, channel, staging != null))
        {
            _operation.Text = "Публикация отменена. Сервер не изменён.";
            return false;
        }
        // MIGA-11 A2: the server ignores --channel for an already configured managed site;
        // pass the currently published channel, never the UI selection.
        var siteModeChannel = managed ? _publishedChannel : channel;
        _operation.Text = "Настраиваем HTTPS и сайт…";
        var options = $" --channel {siteModeChannel}" + (replaceLegacy ? " --replace-legacy" : "") +
            (staging == null ? "" : $" --folder {Quote(staging)}");
        using var response = await WithOwnerAsync($"site-mode --origin {origin} --mode {mode}{options} --json", owner, MergeTimeout);
        if (Text(response.RootElement, "mode") != mode)
            throw new InvalidDataException("Режим не подтверждён. Обновите состояние сайта перед повтором.");
        if (owner != null && Flag(response.RootElement, "owner_created")) ShowOwner(owner);
        return true;
    }

    private async Task<OwnerLoginState> CheckOwnerAvailabilityAsync(string login, CancellationToken token)
    {
        // Read-only and secret-free: only the login is checked, the password is never sent here.
        using var document = await ExecuteMirrorAsync(
            $"site-owner-check --origin {Quote(_origin)} --login {Quote(login)} --json", StatusTimeout, token);
        return SiteOwnerRules.ParseAvailability(document.RootElement);
    }

    private async Task<JsonDocument> ExecuteMirrorAsync(string arguments, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        string? first = null;
        // A clean server may not have either copy of the site module yet.
        var command = arguments == "status"
            ? "if [ ! -e /usr/local/lib/miga-mirror/current/miga-mirror.py ] && [ ! -e /usr/local/lib/miga-admin/current/miga-mirror.py ]; then " +
              "printf '%s\\n' '{\"configured\":false,\"enabled\":false}'; exit 0; fi; " + Module + " status"
            : $"{Module} {arguments}";
        var token = cancellationToken != default ? cancellationToken : _waiting?.Token ?? CancellationToken.None;
        var rest = await _ssh.ExecuteCheckedAsync(command, timeout,
            (value, _) => { first = value; return Task.CompletedTask; }, token);
        var output = first + "\n" + rest;
        var line = output.Split('\n').LastOrDefault(part => part.TrimStart().StartsWith('{'));
        if (line == null) throw new InvalidOperationException("Сайт загрузок не ответил. Проверьте установку админ-комплекта MIGA на VPS.");
        var document = JsonDocument.Parse(line);
        if (document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
        {
            var code = document.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
            document.Dispose();
            throw new InvalidOperationException(
                code != null && MirrorErrors.TryGetValue(code, out var mapped)
                    ? mapped
                    : "Не удалось выполнить операцию с сайтом. Проверьте журнал VPS.");
        }
        return document;
    }

    private async Task RefreshAsync()
    {
        using var document = await ExecuteMirrorAsync("status", StatusTimeout);
        var root = document.RootElement;
        if (!root.TryGetProperty("configured", out _) || !root.TryGetProperty("enabled", out _))
            throw new InvalidDataException("Не удалось подтвердить состояние сайта. Обновите комплект Linux.");
        if (Text(root, "origin") is { Length: > 0 } value)
        {
            if (!UpdateOrigin.TryNormalize(value, out var origin, out var error)) throw new InvalidDataException(error);
            _siteOrigin.Text = _origin = origin;
        }

        var configured = root.TryGetProperty("configured", out var configuredElement) && configuredElement.GetBoolean();
        var enabled = root.TryGetProperty("enabled", out var enabledElement) && enabledElement.GetBoolean();
        var release = Text(root, "release");
        var channel = Text(root, "channel");
        _configured = configured;
        _enabled = enabled;
        _publishedChannel = channel is "qa" or "stable" ? channel : "stable";
        _channel.SelectedItem = configured ? _publishedChannel :
            Text(root, "suggested_channel") is "qa" or "stable" ? Text(root, "suggested_channel") :
            Flag(root, "site_setup_v2") ? _publishedChannel : UpdateOptions.BuildChannel;
        _siteType.SelectedIndex = !configured || Text(root, "site_mode") == "full" ? 1 : 0;
        var lines = new List<string>
        {
            !configured ? "Сайт загрузок не настроен на этом VPS." :
            enabled ? (release == null ? "Сайт включён, но выпуск ещё не опубликован." : $"Сайт включён. Опубликована версия {release}, канал {(channel ?? "stable").ToUpperInvariant()}.")
                    : "Сайт отключён. Клиенты не получают обновления с этого адреса.",
        };
        if (release != null && root.TryGetProperty("previous_release", out var previous) && previous.ValueKind == JsonValueKind.String)
            lines.Add($"Предыдущая версия {previous.GetString()} сохранена для ручной установки.");
        if (root.TryGetProperty("service_active", out var serviceActive))
        {
            lines.Add(serviceActive.ValueKind == JsonValueKind.True
                ? "Служба сайта: работает."
                : serviceActive.ValueKind == JsonValueKind.False
                    ? "Служба сайта не запущена. Сайт не отвечает клиентам до её запуска."
                    : "Состояние службы сайта проверяется на VPS.");
        }
        if (root.TryGetProperty("installers", out var installers) && installers.ValueKind == JsonValueKind.Array)
        {
            foreach (var installer in installers.EnumerateArray())
                lines.Add($"{(Text(installer, "platform") == "android" ? "Android APK" : "Windows MSI")} {FormatSize(installer.GetProperty("size").GetInt64())}");
        }
        if (Text(root, "runtime_error") is { Length: > 0 } runtimeError)
            lines.Add(RuntimeErrorText(runtimeError));
        _state.Text = string.Join("\n", lines);
        // D17: publication mode (push = the installer seeds the source, pull = the client enters
        // the address manually); the page and the admin UI tell the same story (04-UX §2.3/§4.1).
        var mode = Text(root, "mode");
        _mode.Text = mode switch
        {
            "push" => "Push: источник обновлений задаёт установщик с этого сайта.",
            "pull" => "Pull: адрес сайта вводится в клиенте вручную.",
            _ => "Режим публикации не определён: проверьте состояние сайта."
        };
        _httpsReady = root.TryGetProperty("https", out var httpsElement) &&
                      httpsElement.ValueKind == JsonValueKind.Object &&
                      (Text(httpsElement, "state") is "working" or "expiring");
        ShowHttpsFromStatus(root);
        _editing = false;
        _checkResult = false;
        _siteUpdateCheck = null;
        _siteUpdateCheckPending = false;
        PresentStatus(root);
        _operation.Text = _legacySite ? "Обнаружен прежний сайт MIGA. Проверьте план замены." :
            enabled ? "Сайт загрузок включён." : configured ? "Сайт загрузок отключён." :
            _setupV2 ? "Проверьте план установки." : "Перед настройкой проверим сервер и обновим модуль сайта.";
        UpdateControls();
        if (!_suppressSiteUpdateCheck) QueueSiteUpdateCheck();
        else UpdateSiteBanner();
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
            "expiring" => ExpiryDays(https) is { } expires
                ? $"Сертификат истекает {expires}. Обновите его, иначе сайт перестанет работать."
                : "Сертификат истекает в ближайшие дни. Обновите его, иначе сайт перестанет работать.",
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
        if (root.TryGetProperty("https", out _)) ShowHttpsFromStatus(root);
        _operation.Text = _https.Text;
    }

    private async Task PublishFromFolderAsync()
    {
        ReadPublicationSource();
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Папка, подготовленная системой подписи MIGA: подписанный набор сайта и файлы MSI/APK.",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;
        // Checklist before uploading: the folder must be the signed publisher output.
        var folder = dialog.FolderName;
        if (!File.Exists(Path.Combine(folder, "site-bundle.json")))
            throw new InvalidOperationException("В папке нет подписанного набора сайта (site-bundle.json). Выберите папку, подготовленную системой подписи MIGA.");
        if (!File.Exists(Path.Combine(folder, "update", (string)_channel.SelectedItem, "v2", "manifest.json")))
            throw new InvalidOperationException("В папке нет подписанного манифеста обновлений. Выберите папку, подготовленную системой подписи MIGA.");
        await EnsureComponentSupportAsync();
        _cancelRequested = false;
        ResetChecklist("Набор сайта найден", "Манифест обновлений найден",
            "Файлы загружены на VPS", "Публикация проверена на VPS");
        SetChecklist(0, "✓");
        SetChecklist(1, "✓");
        var staging = "/var/lib/miga-mirror/staging/" + Guid.NewGuid().ToString("N");
        try
        {
            SetChecklist(2, "⟳", "0 %");
            _operation.Text = "Загружаем файлы на VPS… 0 %";
            await _ssh.ExecuteCheckedAsync($"mkdir -m 700 -p -- {staging}", ActionTimeout);
            var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList();
            var uploaded = 0;
            foreach (var file in files)
            {
                if (_cancelRequested)
                {
                    SetChecklist(2, "!", "отменено");
                    throw new InvalidOperationException("Публикация отменена. Прежний выпуск остался на сайте.");
                }
                _operation.Text = "Загружаем файлы: " + Path.GetFileName(file);
                var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
                var remote = staging + "/" + relative;
                var directory = remote[..remote.LastIndexOf('/')];
                await _ssh.ExecuteCheckedAsync($"mkdir -m 700 -p -- {Quote(directory)}", ActionTimeout);
                await _ssh.UploadFileAsync(file, remote);
                uploaded++;
                var percent = files.Count == 0 ? 100 : uploaded * 100 / files.Count;
                SetChecklist(2, "⟳", $"{percent} %");
                _operation.Text = $"Загружаем файлы на VPS… {percent} %";
            }
            _waiting?.Token.ThrowIfCancellationRequested();
            SetChecklist(2, "✓", $"{files.Count} из {files.Count}");
            _operation.Text = "Проверяем подпись на VPS…";
            SetChecklist(3, "⟳");
            using var document = await ExecuteMirrorAsync(
                $"publish --origin {Quote(_origin)} --channel {_channel.SelectedItem} --staging {Quote(staging)} --manage-service", MergeTimeout);
            var root = document.RootElement;
            var release = Text(root, "release");
            // P2 §5.4: publication and service start are reported separately; a service failure
            // never hides that the release was published.
            var serviceStarted = root.TryGetProperty("service_started", out var started) &&
                                 started.ValueKind == JsonValueKind.True;
            var serviceError = root.TryGetProperty("service", out var service) && service.ValueKind == JsonValueKind.Object
                ? Text(service, "service_error")
                : null;
            SetChecklist(3, "✓", release ?? "версия неизвестна");
            await RefreshAsync();
            _operation.Text = serviceStarted
                ? $"Опубликовано: {release}. Сайт доступен по адресу {(_siteUrl.Length > 0 ? _siteUrl : _origin + "/")}."
                : $"Опубликовано: {release}, но служба сайта не запущена: {serviceError ?? "проверьте журнал VPS"}. Прежний сайт заменён новым выпуском.";
        }
        catch (Exception)
        {
            for (var index = 0; index < _checklistSteps.Count; index++)
            {
                if (_checklistSteps[index].Status == "⟳") SetChecklist(index, "!");
            }
            throw;
        }
    }

    private async Task DisableAsync()
    {
        // 04-UX §2.5: the client-visible consequence first, then the promise that VPN and the
        // MIGA server keep working; «Отмена» is the safe default.
        if (!Confirm("Отключить сайт загрузок?",
                "Загрузки временно станут недоступны. Сайт, публикации, настройки и VPN останутся без изменений. Включить сайт можно здесь же.",
                "Отключить", defaultAccept: false)) return;
        using var document = await ExecuteMirrorAsync("disable", ActionTimeout);
        await RefreshAsync();
        if (!_configured || _enabled) throw new InvalidDataException("Отключение сайта не подтверждено.");
        _operation.Text = "Сайт отключён. Клиенты не получают обновления с этого адреса.";
    }

    private async Task EnableAsync()
    {
        if (!_httpsReady)
        {
            throw new InvalidOperationException("Сначала настройте действующий HTTPS-сертификат: без него сайт нельзя включить.");
        }
        if (!Confirm("Включить сайт загрузок?",
                "Сайт опубликует текущий выпуск и станет доступен по HTTPS. Понадобится root-доступ по SSH.",
                "Включить", defaultAccept: true)) return;
        using var document = await ExecuteMirrorAsync("enable", ActionTimeout);
        await RefreshAsync();
        if (!_configured || !_enabled) throw new InvalidDataException("Включение сайта не подтверждено.");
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

    /// <summary>
    /// DESIGNER §9.6: destructive actions default to «Отмена» (Esc/Enter safe), labels are exact
    /// and never rely on localised MessageBox Yes/No.
    /// </summary>
    private bool Confirm(string title, string message, string accept, bool defaultAccept = false)
    {
        var window = new Window
        {
            Title = title,
            Owner = this,
            Width = 470,
            MaxWidth = SystemParameters.WorkArea.Width,
            SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height - 30,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        window.SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        window.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        var panel = new StackPanel { Margin = new Thickness(20, 20, 20, 0) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(20, 10, 20, 16),
        };
        var accepted = false;
        var acceptButton = new Button
        {
            Content = accept, MinWidth = 120, Padding = new Thickness(12, 5, 12, 5),
            IsDefault = defaultAccept, Margin = new Thickness(0, 0, 8, 0),
        };
        acceptButton.Click += (_, _) => { accepted = true; window.Close(); };
        var cancelButton = new Button
        {
            Content = "Отмена", MinWidth = 100, Padding = new Thickness(12, 5, 12, 5),
            IsCancel = !defaultAccept, IsDefault = !defaultAccept,
        };
        cancelButton.Click += (_, _) => window.Close();
        buttons.Children.Add(acceptButton);
        buttons.Children.Add(cancelButton);
        var layout = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        window.Content = layout;
        window.ShowDialog();
        return accepted;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string FormatSize(long bytes) =>
        bytes >= 10L * 1024 * 1024 ? $"{bytes / (1024 * 1024)} МБ" : $"{bytes / (1024.0 * 1024.0):0.0} МБ";

    private static string FormatDate(string? value) =>
        DateTimeOffset.TryParse(value, out var date) ? date.ToLocalTime().ToString("d MMMM yyyy") : "неизвестно";
}
