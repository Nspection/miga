using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MIGA_Agent.Updater;

namespace MIGA_Agent.Views.Dialogs;

internal sealed partial class DownloadSiteWindow
{
    private bool _setupV2;
    private bool _legacySite;
    private bool _editing;
    private bool _checkResult;
    private readonly Button _open = ActionButton("Открыть сайт");
    private readonly Button _summaryEnable = ActionButton("Включить сайт");
    private readonly Button _saved = ActionButton("Данные сохранены");
    private readonly Button _copyLink = ActionButton("Копировать ссылку");
    private readonly Button _signInSummary = ActionButton("Войти на сайт");
    private readonly Button _openUpdates = ActionButton("Обновления");
    private readonly Button _openOwner = ActionButton("Доступ владельца");
    private readonly Button _apply = ActionButton("Применить");
    private readonly Button _back = ActionButton("← Сайт загрузок");
    private readonly TextBlock _plan = Paragraph("");
    private readonly TextBlock _planTitle = Paragraph("", 16);
    private readonly TextBlock _moduleNote = Paragraph("");
    private readonly Expander _changes = new() { Header = "Подробнее" };
    private readonly TextBlock _details = Paragraph("");
    private readonly Button _access = ActionButton("Получить доступ");
    private readonly Button _remove = RemovalButton("Удалить сайт…");
    private readonly Button _copyLogin = ActionButton("Копировать логин");
    private readonly Button _copyPassword = ActionButton("Копировать пароль");
    private readonly Button _ownerSignIn = ActionButton("Войти на сайт");
    private readonly Button _copyOwnerAddress = ActionButton("Копировать адрес входа");
    private readonly Button _signIn = ActionButton("Войти на сайт");
    private readonly TextBox _ownerLoginUrl = new() { IsReadOnly = true, MinWidth = 260, Height = 26, Padding = new Thickness(6, 3, 6, 3) };
    private readonly TextBox _downloadUrlText = new() { IsReadOnly = true, MinWidth = 260, Height = 26, Padding = new Thickness(6, 3, 6, 3) };
    private readonly Button _copyDownload = ActionButton("Копировать ссылку на скачивание");
    private readonly Button _copyManifest = ActionButton("Копировать адрес");
    private readonly TextBox _ownerLoginCurrent = new() { IsReadOnly = true, MinWidth = 180, Height = 26, Padding = new Thickness(6, 3, 6, 3), FontFamily = new System.Windows.Media.FontFamily("Consolas") };
    private readonly TextBlock _componentsText = Paragraph("");
    private readonly TextBlock _runtimeErrorText = Paragraph("");
    private string? _runtimeError;
    private readonly Button _updateComponents = ActionButton("Проверить компоненты");
    private readonly TextBlock _availabilityText = Paragraph("");
    private readonly TabControl _tabs = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly TabItem _tabSite = new() { Header = "Сайт" };
    private readonly TabItem _tabUpdates = new() { Header = "Обновления" };
    private readonly TabItem _tabOwner = new() { Header = "Доступ владельца" };
    private readonly TabItem _tabAdvanced = new() { Header = "Дополнительно" };
    private readonly SiteBanner _summaryBanner = new();
    private readonly SiteBanner _updatesBanner = new();

    private static Button RemovalButton(string caption)
    {
        var button = ActionButton(caption);
        button.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
        button.SetResourceReference(BorderBrushProperty, "SystemFillColorCriticalBrush");
        return button;
    }
    private string _publishedOrigin = "";
    private string _publishedChannel = "stable";
    private SiteOwner? _pending;
    private sealed record SiteOwner(string Login, string Password, string RequestId);
    private readonly StackPanel _simple = new();
    private readonly StackPanel _advanced = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _ownerInfo = new() { Visibility = Visibility.Collapsed };
    private readonly WrapPanel _links = new();
    private readonly TextBlock _summary = Paragraph("");
    private readonly TextBlock _publicPage = Paragraph("", 17);
    private readonly TextBlock _updates = Paragraph("");
    private readonly TextBlock _sourceDetails = Paragraph("");
    private readonly TextBlock _folderDetails = Paragraph("");
    private readonly Button _primary = ActionButton("Применить");
    private readonly Button _toggle = ActionButton("Полная настройка…");
    private readonly Button _checkNow = ActionButton("Проверить сейчас");
    private readonly Button _manualCheck = ActionButton("Проверить выпуск без публикации");
    private readonly Button _browse = ActionButton("Выбрать папку…");
    private readonly RadioButton _automatic = new() { Content = "Автоматически (GitHub)", IsChecked = true };
    private readonly RadioButton _local = new() { Content = "Из папки", Margin = new Thickness(18, 0, 0, 0) };
    private readonly TextBox _ownerLogin = new() { IsReadOnly = true, MinWidth = 160 };
    private readonly TextBox _ownerSecret = new() { IsReadOnly = true, MinWidth = 220 };
    private readonly Button _show = ActionButton("Показать");
    private string? _secret;
    private bool _verified;
    private bool _modern;
    private bool _githubActive;
    private bool _folderActive;
    private bool _portal;
    private string? _release;
    private (string Windows, string Android)? _files;

    internal static string SuggestedOrigin(string? origin, string host)
    {
        foreach (var candidate in new[] { origin, host })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var value = candidate.Trim();
            if (!value.Contains("://")) value = "https://" + value;
            if (UpdateOrigin.TryNormalize(value, out var normalized, out _)) return normalized;
        }
        return "";
    }

    private static TextBlock Paragraph(string value, double size = 14) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, FontSize = size,
        FontWeight = size > 14 ? FontWeights.SemiBold : FontWeights.Normal,
        Margin = new Thickness(0, 3, 0, 5)
    };

    private static TextBlock Hint(string value)
    {
        var hint = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 2, 0, 4) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return hint;
    }

    private static Button ActionButton(string caption) => new()
    {
        Content = caption, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 4, 8, 4)
    };

    private static Border Card(params UIElement[] elements)
    {
        var body = new StackPanel();
        foreach (var element in elements) body.Children.Add(element);
        var border = new Border
        {
            Child = body, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Padding = new Thickness(14), Margin = new Thickness(0, 8, 0, 6)
        };
        border.SetResourceReference(BorderBrushProperty, "DividerStrokeColorDefaultBrush");
        border.SetResourceReference(BackgroundProperty, "ControlFillColorDefaultBrush");
        return border;
    }

    private void BuildSimple(StackPanel content)
    {
        content.Children.Add(_simple);
        _open.Click += (_, _) => OpenPage();
        _summaryEnable.Click += async (_, _) => await RunAsync("Включаем сайт…", EnableAsync);
        _copyLink.Click += (_, _) => CopyToClipboard(_siteUrl, _copyLink);
        _signInSummary.Click += (_, _) => OpenPage(login: true);
        _openUpdates.Click += (_, _) => SwitchMode(true, 1);
        _openOwner.Click += (_, _) => SwitchMode(true, 2);
        _access.Click += async (_, _) => await RunAsync("Ищем владельца сайта…", RecoverOwnerAsync);
        _signIn.Click += (_, _) => OpenPage(login: true);
        _summaryBanner.ActionButton.Click += async (_, _) => await RunBannerActionAsync(_summaryBanner.Presentation);
        _updatesBanner.ActionButton.Click += async (_, _) => await RunBannerActionAsync(_updatesBanner.Presentation);

        _links.Children.Add(_open);
        _links.Children.Add(_summaryEnable);
        _links.Children.Add(_copyLink);
        _links.Children.Add(_signInSummary);
        _links.Children.Add(_openUpdates);
        _links.Children.Add(_openOwner);
        _links.Visibility = Visibility.Collapsed;
        _changes.Content = _details;
        _simple.Children.Add(Card(_planTitle, _plan, _publicPage, _summary, _links, _moduleNote));
        _simple.Children.Add(_summaryBanner.Root);
        _simple.Children.Add(_changes);

        _toggle.Click += (_, _) => SwitchMode(_advanced.Visibility != Visibility.Visible);
        _primary.Click += async (_, _) =>
        {
            if (_busy || !_primary.IsEnabled || _primary.Visibility != Visibility.Visible) return;
            if (ShouldRefresh) await RunAsync("Проверяем состояние сайта…", RefreshAsync);
            else await RunAsync("Проверяем адрес и порты…", () => PublishSourceAsync());
        };
    }

    private void BuildAdvanced(StackPanel content)
    {
        content.Children.Add(_advanced);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        _back.Padding = new Thickness(8, 4, 8, 4);
        _back.Click += (_, _) => SwitchMode(false);
        AutomationProperties.SetName(_back, "Вернуться к сводке");
        DockPanel.SetDock(_back, Dock.Left);
        header.Children.Add(_back);
        header.Children.Add(new TextBlock
        {
            Text = "Полная настройка",
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        _advanced.Children.Add(header);
        _advanced.Children.Add(Hint("Изменения применяются только после подтверждения. VPN и служба MIGA не перезапускаются."));

        BuildSiteTab();
        BuildUpdatesTab();
        BuildOwnerTab();
        BuildAdvancedTab();
        _tabs.Items.Add(_tabSite);
        _tabs.Items.Add(_tabUpdates);
        _tabs.Items.Add(_tabOwner);
        _tabs.Items.Add(_tabAdvanced);
        _tabSite.Content = BuildSitePage();
        _tabUpdates.Content = BuildUpdatesPage();
        _tabOwner.Content = BuildOwnerPage();
        _tabAdvanced.Content = BuildAdvancedPage();
        _tabs.SelectionChanged += async (_, _) =>
        {
            if (_tabs.SelectedItem == _tabOwner && _portal) await LoadOwnerLoginAsync();
            UpdateControls();
        };
        _advanced.Children.Add(_tabs);
        _updateComponents.Click += async (_, _) =>
        {
            if (_busy) return;
            if (_componentsOutdated) await RunAsync("Обновляем компоненты сайта…", UpdateComponentsAsync);
            else await RunAsync("Проверяем состояние сайта…", RefreshAsync);
        };
    }

    private void BuildSiteTab()
    {
        _siteOrigin.SetValue(AutomationProperties.NameProperty, "Адрес HTTPS");
        _siteType.SetValue(AutomationProperties.NameProperty, "Тип сайта");
        _addressText.MinWidth = 260;
        _downloadUrlText.MinWidth = 260;
        AutomationProperties.SetName(_addressText, "Адрес сайта");
        AutomationProperties.SetName(_downloadUrlText, "Ссылка для скачивания");
        _copyDownload.Click += (_, _) => CopyToClipboard(_downloadUrl, _copyDownload);
        _apply.Click += async (_, _) =>
        {
            if (_busy || !_apply.IsEnabled) return;
            if (ShouldRefresh) await RunAsync("Проверяем состояние сайта…", RefreshAsync);
            else await RunAsync("Применяем настройки сайта…", ApplySiteSettingsAsync);
        };
        AutomationProperties.SetName(_apply, "Применить настройки сайта");
        AutomationProperties.SetName(_checkHttps, "Проверить HTTPS");
    }

    private UIElement BuildSitePage()
    {
        var site = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var addressPanel = new StackPanel();
        addressPanel.Children.Add(Paragraph("Адрес сайта", 16));
        addressPanel.Children.Add(new Label { Content = "_Адрес HTTPS", Target = _siteOrigin, Padding = new Thickness(0, 0, 0, 2) });
        addressPanel.Children.Add(_siteOrigin);
        addressPanel.Children.Add(Hint("Только адрес сайта без пути, параметров и пароля. Например https://45.90.16.221."));
        addressPanel.Children.Add(new Label { Content = "_Тип сайта", Target = _siteType, Padding = new Thickness(0, 10, 0, 2) });
        addressPanel.Children.Add(_siteType);
        site.Children.Add(Card(addressPanel));

        var linksPanel = new StackPanel();
        linksPanel.Children.Add(Paragraph("Адреса сайта", 16));
        linksPanel.Children.Add(new Label { Content = "Адрес страницы", Target = _addressText, Padding = new Thickness(0, 0, 0, 2) });
        linksPanel.Children.Add(_addressText);
        linksPanel.Children.Add(new Label { Content = "Ссылка для скачивания", Target = _downloadUrlText, Padding = new Thickness(0, 8, 0, 2) });
        var downloadRow = new WrapPanel();
        downloadRow.Children.Add(_downloadUrlText);
        downloadRow.Children.Add(_copyDownload);
        linksPanel.Children.Add(downloadRow);
        linksPanel.Children.Add(Hint("Для полного портала адрес сайта — корень портала, вход — форма входа портала. Для лёгкого сайта — /miga/."));
        site.Children.Add(Card(linksPanel));

        var httpsPanel = new StackPanel();
        httpsPanel.Children.Add(Paragraph("HTTPS", 16));
        httpsPanel.Children.Add(_https);
        var httpsButtons = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        httpsButtons.Children.Add(_checkHttps);
        httpsButtons.Children.Add(_apply);
        httpsPanel.Children.Add(httpsButtons);
        site.Children.Add(Card(httpsPanel));
        site.Children.Add(Hint("Применение проверяет адрес, порты 80 и 443 и сертификат. VPN не перезапускается, настройки подключения не изменяются."));
        return site;
    }

    private void BuildUpdatesTab()
    {
        _channel.SelectionChanged += (_, _) =>
        {
            _channel.ToolTip = ChannelLabel(_channel.SelectedItem as string);
            UpdateControls();
        };
        _channel.ToolTip = ChannelLabel(_channel.SelectedItem as string);
        _automatic.Checked += (_, _) => UpdateControls();
        _local.Checked += (_, _) => UpdateControls();
        _browse.Click += (_, _) => SelectFolder();
        _checkNow.Click += (_, _) =>
        {
            if (!_busy && _checkNow.IsEnabled) QueueSiteUpdateCheck(manual: true);
        };
        _manualCheck.Click += async (_, _) => await RunAsync("Проверяем GitHub и подписи пакетов…", CheckReleaseAsync);
        _copyManifest.Click += (_, _) => CopyToClipboard(_updateUrl, _copyManifest);
        AutomationProperties.SetName(_channel, "Канал выпусков");
        AutomationProperties.SetName(_checkNow, "Проверить доступный выпуск");
    }

    private UIElement BuildUpdatesPage()
    {
        var updates = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var channelPanel = new StackPanel();
        channelPanel.Children.Add(Paragraph("Канал выпусков", 16));
        channelPanel.Children.Add(new Label { Content = "_Канал", Target = _channel, Padding = new Thickness(0, 0, 0, 2) });
        channelPanel.Children.Add(_channel);
        updates.Children.Add(Card(channelPanel));

        var sourcePanel = new StackPanel();
        sourcePanel.Children.Add(Paragraph("Источник обновлений", 16));
        sourcePanel.Children.Add(new WrapPanel { Children = { _automatic, _local } });
        sourcePanel.Children.Add(_sourceDetails);
        sourcePanel.Children.Add(_folderDetails);
        var sourceButtons = new WrapPanel();
        sourceButtons.Children.Add(_browse);
        sourceButtons.Children.Add(_checkNow);
        sourceButtons.Children.Add(_manualCheck);
        sourceButtons.Children.Add(_publish);
        sourcePanel.Children.Add(sourceButtons);
        sourcePanel.Children.Add(_updates);
        updates.Children.Add(Card(sourcePanel));
        updates.Children.Add(_updatesBanner.Root);

        var updateAddressPanel = new StackPanel();
        updateAddressPanel.Children.Add(Paragraph("Адрес обновлений", 16));
        updateAddressPanel.Children.Add(_updateAddressText);
        updateAddressPanel.Children.Add(_copyManifest);
        updates.Children.Add(Card(updateAddressPanel));
        updates.Children.Add(Hint("Автопроверка запускается сама при входе в окно. «Обновить сайт» публикует подписанный выпуск только после подтверждения и проверки подписи; ошибка сохраняет текущую публикацию."));
        return updates;
    }

    private UIElement BuildOwnerPage()
    {
        var owner = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var panel = new StackPanel();
        panel.Children.Add(Paragraph("Доступ владельца", 16));
        panel.Children.Add(new Label { Content = "Логин владельца", Target = _ownerLoginCurrent, Padding = new Thickness(0, 0, 0, 2) });
        panel.Children.Add(_ownerLoginCurrent);
        panel.Children.Add(Paragraph("«Получить доступ» задаёт новый пароль владельцу. Старый пароль перестанет работать. Двухфакторная проверка сохранится, остальные сеансы завершатся."));
        var buttons = new WrapPanel();
        buttons.Children.Add(_access);
        buttons.Children.Add(_signIn);
        panel.Children.Add(buttons);
        panel.Children.Add(Hint("Пароль не хранится в приложении, не пишется в журнал, трекер и команды. После смены MIGA покажет новый пароль один раз."));
        owner.Children.Add(Card(panel));
        return owner;
    }

    private void BuildOwnerTab()
    {
        AutomationProperties.SetName(_ownerLoginCurrent, "Логин владельца");
        AutomationProperties.SetName(_access, "Получить доступ к сайту");
    }

    private void BuildAdvancedTab()
    {
        AutomationProperties.SetName(_state, "Состояние сайта");
        AutomationProperties.SetName(_updateComponents, "Обновить компоненты сайта");
        AutomationProperties.SetName(_remove, "Удалить сайт");
    }

    private UIElement BuildAdvancedPage()
    {
        var advanced = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var components = new StackPanel();
        components.Children.Add(Paragraph("Компоненты сайта", 16));
        components.Children.Add(_componentsText);
        _runtimeErrorText.Visibility = Visibility.Collapsed;
        _runtimeErrorText.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
        AutomationProperties.SetName(_runtimeErrorText, "Ошибка окружения сайта");
        components.Children.Add(_runtimeErrorText);
        var componentButtons = new WrapPanel();
        componentButtons.Children.Add(_updateComponents);
        components.Children.Add(componentButtons);
        advanced.Children.Add(Card(components));

        var state = new StackPanel();
        state.Children.Add(Paragraph("Состояние сайта", 16));
        state.Children.Add(_state);
        state.Children.Add(Paragraph("Режим публикации", 14));
        state.Children.Add(_mode);
        advanced.Children.Add(Card(state));

        var admin = new StackPanel();
        admin.Children.Add(Paragraph("Служба администрирования", 16));
        var adminRow = new WrapPanel();
        adminRow.Children.Add(new Label { Content = "_HTTPS-порт управления", Target = _adminPort, VerticalAlignment = VerticalAlignment.Center });
        adminRow.Children.Add(_adminPort);
        adminRow.Children.Add(_installAdmin);
        admin.Children.Add(adminRow);
        admin.Children.Add(Hint("Отдельная служба miga-admin с HTTPS-портом. Для работы зеркала через SSH она не требуется."));
        advanced.Children.Add(Card(admin));

        var journal = new StackPanel();
        journal.Children.Add(Paragraph("Журнал", 16));
        journal.Children.Add(_journal);
        advanced.Children.Add(Card(journal));

        var availability = new StackPanel();
        availability.Children.Add(Paragraph("Доступность сайта", 16));
        availability.Children.Add(_availabilityText);
        var availabilityButtons = new WrapPanel();
        availabilityButtons.Children.Add(_enable);
        availabilityButtons.Children.Add(_disable);
        availability.Children.Add(availabilityButtons);
        advanced.Children.Add(Card(availability));

        var dangerBody = new StackPanel();
        dangerBody.Children.Add(Paragraph("Удаление сайта", 16));
        dangerBody.Children.Add(Paragraph("Сайт, службы публикации и каталог будут сняты с публикации. Данные перенесутся в закрытый архив на VPS, путь будет показан. VPN продолжит работать."));
        dangerBody.Children.Add(_remove);
        var danger = new Border
        {
            Child = dangerBody,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 8, 0, 6),
        };
        danger.SetResourceReference(BorderBrushProperty, "SystemFillColorCriticalBrush");
        danger.SetResourceReference(BackgroundProperty, "ControlFillColorDefaultBrush");
        advanced.Children.Add(danger);
        return advanced;
    }

    private void SwitchMode(bool advanced, int? tab = null)
    {
        _simple.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;
        _advanced.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        Width = advanced ? 760 : 640;
        _toggle.Content = advanced ? "К сводке" : "Полная настройка…";
        if (advanced && tab is { } index) _tabs.SelectedIndex = index;
        if (!advanced)
        {
            _editing = _verified && (!_configured || !_setupV2 || _siteOrigin.Text.Trim() != _publishedOrigin ||
                _channel.SelectedItem as string != _publishedChannel || (_siteType.SelectedIndex == 1) != _portal ||
                (_local.IsChecked == true) != _folderActive || _files != null);
            _checklist.Visibility = Visibility.Collapsed;
        }
        UpdateControls();
        Dispatcher.InvokeAsync(() =>
        {
            Control target = advanced
                ? _tabs.SelectedItem == _tabUpdates ? _checkNow
                    : _tabs.SelectedItem == _tabOwner ? _access
                    : _tabs.SelectedItem == _tabAdvanced ? _updateComponents
                    : _siteOrigin
                : _primary.IsVisible ? _primary : _open;
            if (tab is null) target = advanced ? _siteOrigin : _primary.IsVisible ? _primary : _open;
            target.BringIntoView();
            target.Focus();
        });
    }

    private void BuildResult(StackPanel content)
    {
        AutomationProperties.SetName(_ownerLogin, "Логин владельца");
        AutomationProperties.SetName(_ownerSecret, "Пароль владельца");
        AutomationProperties.SetName(_ownerLoginUrl, "Адрес входа владельца");
        _copyOwnerAddress.Click += (_, _) => CopyToClipboard(_ownerLoginUrl.Text, _copyOwnerAddress);
        _copyLogin.Click += (_, _) => CopyToClipboard(_ownerLogin.Text, _copyLogin);
        _copyPassword.Click += (_, _) => CopyToClipboard(_secret, _copyPassword);
        _show.Click += (_, _) => RevealSecret(_show.Content as string == "Показать");
        _ownerSignIn.Click += (_, _) => OpenPage(login: true);
        _saved.Click += (_, _) => ForgetOwner();
        var addressRow = new WrapPanel();
        addressRow.Children.Add(_ownerLoginUrl);
        addressRow.Children.Add(_copyOwnerAddress);
        var loginRow = new WrapPanel();
        loginRow.Children.Add(_ownerLogin);
        loginRow.Children.Add(_copyLogin);
        var passwordRow = new WrapPanel();
        passwordRow.Children.Add(_ownerSecret);
        passwordRow.Children.Add(_show);
        passwordRow.Children.Add(_copyPassword);
        var buttons = new WrapPanel();
        buttons.Children.Add(_saved);
        buttons.Children.Add(_ownerSignIn);
        _ownerInfo.Children.Add(Card(
            Paragraph("Владелец сайта", 16),
            Paragraph("Сохраните данные сейчас. После закрытия пароль больше не покажем."),
            new Label { Content = "Адрес входа", Target = _ownerLoginUrl },
            addressRow,
            new Label { Content = "Логин", Target = _ownerLogin },
            loginRow,
            new Label { Content = "Пароль", Target = _ownerSecret },
            passwordRow,
            buttons));
        content.Children.Add(_ownerInfo);
    }

    private void RevealSecret(bool reveal)
    {
        _ownerSecret.Text = reveal ? _secret ?? "" : "••••••••••••••••";
        _show.Content = reveal ? "Скрыть" : "Показать";
        AutomationProperties.SetName(_show, reveal ? "Скрыть пароль" : "Показать пароль");
    }

    private void ForgetOwner()
    {
        _secret = null;
        _ownerLogin.Clear();
        _ownerSecret.Clear();
        _ownerLoginUrl.Clear();
        _ownerInfo.Visibility = Visibility.Collapsed;
        UpdateControls();
    }

    private void BuildFooter(StackPanel content, Button close)
    {
        _cancel.Content = "Прекратить ожидание";
        _primary.FontWeight = FontWeights.SemiBold;
        var emphasis = new Trigger { Property = IsEnabledProperty, Value = true };
        emphasis.Setters.Add(new Setter(TemplateProperty, new DynamicResourceExtension("PrimaryActionTemplate")));
        emphasis.Setters.Add(new Setter(BackgroundProperty, new DynamicResourceExtension("MigaPrimaryActionBrush")));
        emphasis.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension("MigaPrimaryTextBrush")));
        var style = new Style(typeof(Button), TryFindResource(typeof(Button)) as Style);
        style.Triggers.Add(emphasis);
        _primary.Style = style;
        _primary.MinWidth = 125;
        close.Margin = new Thickness(0, 4, 0, 4);
        AutomationProperties.SetName(_toggle, "Полная настройка или возврат к сводке");
        AutomationProperties.SetName(_primary, "Основное действие сайта");
        AutomationProperties.SetName(close, "Закрыть окно сайта загрузок");
        content.Children.Add(new WrapPanel
        {
            Margin = new Thickness(0, 10, 0, 0),
            Children = { _toggle, _primary, _cancel, close }
        });
        UpdateControls();
    }

    private static string ChannelLabel(string? channel) =>
        channel == "qa" ? "Тестовый выпуск (qa)" : "Стабильный выпуск (stable)";

    private bool ShouldRefresh => !_verified || _checkResult;

    private void UpdateControls()
    {
        var local = _local.IsChecked == true;
        var full = _siteType.SelectedIndex == 1;
        var live = _configured && !_editing && !_legacySite && (_release != null || !_enabled);
        var replace = _legacySite || _configured || _publishedOrigin.Length > 0;
        var address = SuggestedOrigin(_siteOrigin.Text, "");
        var ready = !_busy && !ShouldRefresh && _secret == null;

        _publicPage.Text = live
            ? (_addressText.Text.Length > 0 ? _addressText.Text : address)
            : address.Length > 0 ? address : "Укажите домен в полной настройке";
        _links.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        _planTitle.Visibility = _plan.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        _open.Visibility = live && _enabled ? Visibility.Visible : Visibility.Collapsed;
        _summaryEnable.Visibility = live && !_enabled ? Visibility.Visible : Visibility.Collapsed;
        _open.IsEnabled = !_busy && live && _enabled;
        _summaryEnable.IsEnabled = !_busy && !ShouldRefresh && live && !_enabled && _httpsReady;
        _copyLink.IsEnabled = !_busy && live && _addressText.Text.Length > 0;
        _signInSummary.Visibility = live && _portal ? Visibility.Visible : Visibility.Collapsed;
        _signInSummary.IsEnabled = !_busy && live && _portal;
        _openUpdates.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        _openUpdates.IsEnabled = !_busy && live;
        _openOwner.Visibility = live && _portal ? Visibility.Visible : Visibility.Collapsed;
        _openOwner.IsEnabled = !_busy && live && _portal;
        _access.IsEnabled = _remove.IsEnabled = ready && _modern && _publishedOrigin.Length > 0;
        _toggle.IsEnabled = !_busy;
        _apply.IsEnabled = !_busy && (ShouldRefresh || address.Length > 0);
        _apply.Content = ShouldRefresh ? "Проверить снова" : "Применить";
        _primary.Visibility = _simple.Visibility == Visibility.Visible && (ShouldRefresh || !live) && _secret == null
            ? Visibility.Visible : Visibility.Collapsed;
        _primary.Content = _checkResult ? "Проверить результат" : !_verified ? "Проверить снова" :
            !_setupV2 && !replace ? "Настроить или заменить сайт MIGA" : replace ? "Заменить сайт MIGA" : "Создать сайт";
        _primary.IsEnabled = !_busy && (ShouldRefresh || address.Length > 0 && (!local || _files != null));
        _saved.IsEnabled = !_busy;
        _show.IsEnabled = !_busy && _ownerInfo.Visibility == Visibility.Visible;
        _copyPassword.IsEnabled = !_busy && _secret != null;
        _ownerSignIn.IsEnabled = !_busy && _ownerInfo.Visibility == Visibility.Visible;
        _ownerSignIn.Visibility = _portal || _ownerInfo.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        _cancel.Visibility = _busy && _waiting != null ? Visibility.Visible : Visibility.Collapsed;
        const string removalNotice = "После успешной проверки удалим прежнюю страницу и пакеты MIGA. VPN продолжит работать.";
        _summary.Text = !_verified ? "Проверьте состояние сайта." : live
            ? (!_enabled ? "Сайт отключён. Загрузки временно недоступны." : "Сайт включён. " + _https.Text)
            : !_setupV2 && !replace ? "Если на этом адресе уже есть сайт MIGA, заменим его. " + removalNotice
            : replace ? "На этом адресе уже есть сайт MIGA. " + removalNotice
            : "Настроим HTTPS, установим компоненты и загрузим приложения.";
        if (live)
            _summary.Text = (_enabled ? "Сайт включён. " : "Сайт отключён. Загрузки временно недоступны. ") +
                (_release != null
                    ? $"Опубликована версия {_release}, канал {_publishedChannel.ToUpperInvariant()}. "
                    : "Выпуск ещё не опубликован. ") + _https.Text;
        _moduleNote.Text = LegacyHint;
        _moduleNote.Visibility = _verified && !_setupV2 ? Visibility.Visible : Visibility.Collapsed;
        _planTitle.Text = live ? "Обновления" : _legacySite ? "На этом адресе уже есть сайт MIGA" : "Сайт ещё не настроен";
        _plan.Text = local
            ? (_files == null ? "В полной настройке выберите папку с MSI и APK." : _folderDetails.Text)
            : $"{ChannelLabel(_channel.SelectedItem as string)} · GitHub · Nspection/miga\nWindows и Android · Обновления каждый час";
        if (full && !_portal) _plan.Text += "\nПосле установки покажем логин и пароль владельца.";
        _details.Text = live || _configured
            ? "Сайт обновляется автоматически каждый час из подписанного выпуска выбранного канала. Обновление сайта не перезапускает VPN и не меняет настройки подключения.\n" +
              "Пароль владельца в приложении не хранится и не пишется в журнал, трекер и команды. Служба администрирования, журнал и удаление — в «Полной настройке» → «Дополнительно»."
            : "Проверим порты 80 и 443 и сертификат. При выпуске сертификата вы принимаете условия Let's Encrypt (https://letsencrypt.org/repository/)." +
              (full ? " Для портала установим PHP и базу данных." : "");
        _updates.Visibility = _verified && _configured ? Visibility.Visible : Visibility.Collapsed;
        _checkNow.Visibility = _configured && !_legacySite && !_componentsOutdated ? Visibility.Visible : Visibility.Collapsed;
        _manualCheck.Visibility = _configured && !_legacySite ? Visibility.Visible : Visibility.Collapsed;
        _publish.Visibility = _configured && !_legacySite ? Visibility.Visible : Visibility.Collapsed;
        _publish.Content = local ? "Опубликовать из папки…" : "Опубликовать с GitHub…";
        _checkNow.IsEnabled = !_busy && !ShouldRefresh && _modern && _configured && !_legacySite && !_componentsOutdated;
        _manualCheck.IsEnabled = !_busy && !ShouldRefresh && _modern && _configured && !_legacySite && !_componentsOutdated;
        _publish.IsEnabled = !_busy && !ShouldRefresh && _modern && _configured && !_legacySite;
        _browse.Visibility = _folderDetails.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        _browse.IsEnabled = !_busy;
        _automatic.IsEnabled = _local.IsEnabled = !_busy;
        _checkNow.ToolTip = "Проверить доступный подписанный выпуск без публикации";
        _manualCheck.ToolTip = "Проверить выпуск GitHub без публикации";
        _publish.ToolTip = local
            ? "Опубликовать подписанный выпуск из выбранной папки"
            : "Опубликовать подписанный выпуск GitHub после подтверждения";
        _sourceDetails.Text = local
            ? "Выберите папку с одним MSI для Windows и одним APK для Android. После публикации автоматическая замена отключится."
            : "GitHub Releases · Nspection/miga. Выбор сохранится при возврате. Публикация начнётся после подтверждения.";
        _tabOwner.Visibility = _portal ? Visibility.Visible : Visibility.Collapsed;
        if (!_portal && _tabs.SelectedItem == _tabOwner) _tabs.SelectedIndex = 0;
        _addressText.Text = _siteUrl;
        _downloadUrlText.Text = _downloadUrl;
        _updateAddressText.Text = _updateUrl;
        _availabilityText.Text = !_configured ? "Сайт ещё не настроен."
            : _enabled ? "Сайт включён. Загрузки доступны."
            : "Сайт отключён. Загрузки временно недоступны. Сайт, публикации и настройки сохранены.";
        _disable.IsEnabled = !_busy && _configured && _enabled && !ShouldRefresh;
        _enable.IsEnabled = !_busy && _configured && !_enabled && _httpsReady && !ShouldRefresh;
        _ownerLoginCurrent.IsEnabled = _portal;
        UpdateComponentsText();
        _summaryBanner.SetActionEnabled(!_busy);
        _updatesBanner.SetActionEnabled(!_busy);
    }

    private const string LegacyHint = "При применении MIGA автоматически обновит модуль сайта. VPN не перезапустится.";

    internal static (string Windows, string Android) FindPackages(string folder)
    {
        var files = Directory.EnumerateFiles(folder)
            .Where(file => Path.GetExtension(file).ToLowerInvariant() is ".msi" or ".apk")
            .Where(file => (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0).ToList();
        string Package(string extension, string name)
        {
            var matches = files.Where(f => string.Equals(Path.GetExtension(f), extension, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length == 0) throw new InvalidDataException($"Не найден {name}.");
            if (matches.Length > 1) throw new InvalidDataException("Оставьте в папке один MSI и один APK.");
            if (new FileInfo(matches[0]).Length == 0) throw new InvalidDataException($"Пустой файл {name}.");
            return matches[0];
        }
        return (Package(".msi", "MSI для Windows"), Package(".apk", "APK для Android"));
    }

    private void SelectFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка с MSI и APK" };
        if (dialog.ShowDialog(this) != true) return;
        _files = null;
        try
        {
            var pair = FindPackages(dialog.FolderName);
            _files = pair;
            _folderDetails.Text = $"Windows · {Path.GetFileName(pair.Windows)}\nAndroid · {Path.GetFileName(pair.Android)}";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _folderDetails.Text = ex is InvalidDataException ? ex.Message : "Не удалось прочитать папку. Проверьте доступ.";
        }
        UpdateControls();
    }
}
