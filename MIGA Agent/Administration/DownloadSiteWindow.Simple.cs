using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MIGA_Agent.Updater;

namespace MIGA_Agent.Views.Dialogs;

internal sealed partial class DownloadSiteWindow
{
    private long? _sequence;
    private bool _setupV2;
    private bool _legacySite;
    private bool _checkResult;
    private readonly Button _open = ActionButton("Открыть сайт");
    private readonly Button _summaryEnable = ActionButton("Включить сайт");
    private readonly Button _saved = ActionButton("Данные сохранены");
    private readonly Button _copyLink = ActionButton("Копировать ссылку");
    private readonly Button _apply = ActionButton("Применить");
    private readonly Button _back = ActionButton("‹ Назад");
    private readonly TextBlock _plan = Paragraph("");
    private readonly TextBlock _planTitle = Paragraph("", 16);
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
    private string? _runtimeError;
    private readonly TextBlock _availabilityText = Paragraph("");
    private readonly TabControl _tabs = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly TabItem _tabSite = new() { Header = "Сайт" };
    private readonly TabItem _tabUpdates = new() { Header = "Обновления" };
    private readonly TabItem _tabOwner = new() { Header = "Доступ владельца" };
    private readonly TabItem _tabAdvanced = new() { Header = "Дополнительно" };

    private static Button RemovalButton(string caption)
    {
        var button = ActionButton(caption);
        button.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
        button.SetResourceReference(BorderBrushProperty, "SystemFillColorCriticalBrush");
        return button;
    }
    private string _publishedOrigin = "";
    private string _publishedChannel = "stable";
    private string _sourceChannel = "stable";
    private bool DifferentChannel => _release != null && _publishedChannel != _sourceChannel;
    private string PublishedLabel => DifferentChannel ? $"{_release} ({_publishedChannel.ToUpperInvariant()})" : _release ?? "";
    private SiteOwner? _pending;
    private sealed record SiteOwner(string Login, string Password, string RequestId);
    private readonly StackPanel _simple = new();
    private readonly DockPanel _advanced = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(18, 0, 18, 0) };
    private readonly StackPanel _ownerInfo = new() { Visibility = Visibility.Collapsed };
    private readonly WrapPanel _links = new();
    private readonly TextBlock _summary = Paragraph("");
    private readonly TextBlock _publicPage = Paragraph("", 17);
    private readonly TextBlock _sourceDetails = Paragraph("");
    private readonly TextBlock _folderDetails = Paragraph("");
    private readonly Button _toggle = ActionButton("Полная настройка…");
    private readonly ComboBox _releaseSource = new() { ItemsSource = new[] { "Официальный", "С устройства" }, SelectedIndex = 0, MinHeight = 32 };
    private readonly Button _cleanCache = ActionButton("Очистить кэш");
    private readonly Button _uploadFiles = ActionButton("Загрузить MSI и APK");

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
        var hint = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 2, 0, 4) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "SiteMuted");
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
            Child = body, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
            Padding = new Thickness(15), Margin = new Thickness(0, 6, 0, 7)
        };
        border.SetResourceReference(BorderBrushProperty, "SiteOutline");
        border.SetResourceReference(BackgroundProperty, "SiteCard");
        return border;
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private readonly TextBlock _dirty = Paragraph("Есть несохранённые изменения");
    private readonly TextBlock _packages = Paragraph("");
    private readonly TextBlock _independent = Paragraph("Обновления независимы. Порядок любой, рекомендуем сначала опубликовать релиз.");
    private readonly TextBlock _saveFirst = Paragraph("Для публикации нужен настроенный сайт с актуальным модулем и сохранёнными параметрами.");
    private readonly Button _saveSource = ActionButton("Сохранить источник и канал");
    private readonly Button _refreshFull = ActionButton("Проверить состояние");
    private readonly Button _copyLoginUrl = ActionButton("Копировать адрес входа");
    private readonly TextBlock _loginAddress = Paragraph("");
    private readonly TextBlock _noOwner = Paragraph("Сначала настройте сайт.");
    private readonly StackPanel _ownerPanel = new();
    private readonly StackPanel _manifest = new();
    private readonly Expander _more = new() { Header = "Подробнее" };
    private readonly TextBlock _moreText = Paragraph("");
    private readonly Banner _releaseHome = new(true, true);
    private readonly Banner _releaseTab = new(true);
    private readonly Banner _siteHome = new(false, true);
    private readonly Banner _siteTab = new(false);
    private readonly TextBlock _publication = Paragraph("", 18);
    private readonly TextBlock _windowsVersion = Paragraph("");
    private readonly TextBlock _androidVersion = Paragraph("");
    private readonly TextBlock _published = Hint("");
    private readonly TextBlock _siteStatus = Paragraph("");
    private readonly TextBlock _siteMode = Hint("");
    private readonly TextBlock _homeUpdatesTitle = Paragraph("", 18);
    private readonly TextBlock _homeUpdatesHint = Hint("");
    private Border _homeUpdates = null!;
    private Grid _publicationGrid = null!;
    private readonly Button _close = ActionButton("Закрыть");
    private readonly Button _preview = ActionButton("Проверка без изменений");
    private readonly TextBlock _tabSchedule = Hint("");
    private sealed record Draft(string Address, int Channel, int Type, bool Folder)
    {
        internal void Restore(DownloadSiteWindow window)
        {
            window._siteOrigin.Text = Address;
            window._channel.SelectedIndex = Channel;
            window._siteType.SelectedIndex = Type;
            window._releaseSource.SelectedIndex = Folder ? 1 : 0;
        }
    }
    private Draft? _baseline;
    private Draft CurrentDraft => new(_siteOrigin.Text, _channel.SelectedIndex, _siteType.SelectedIndex, _releaseSource.SelectedIndex == 1);
    private bool Dirty => _advanced.Visibility == Visibility.Visible && _baseline != null && CurrentDraft != _baseline;
    private bool CanLeave() => !Dirty || Confirm("Выйти без сохранения?",
        "Изменения адреса, канала или источника будут потеряны.", "Отказаться от изменений");

    private static TextBlock Heading(string value)
    {
        var title = Paragraph(value, 22);
        title.FontWeight = FontWeights.Bold;
        title.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        return title;
    }

    private static void Details(Expander expander, TextBlock text, UIElement? content = null)
    {
        expander.Content = content ?? text;
        expander.SetResourceReference(BackgroundProperty, "SiteCard");
        expander.SetResourceReference(BorderBrushProperty, "SiteOutline");
        expander.BorderThickness = new Thickness(1);
        text.FontSize = 13;
        text.Margin = new Thickness(12,4,12,10);
    }

    private static DockPanel WithActions(UIElement body, UIElement actions)
    {
        DockPanel.SetDock(actions, Dock.Right);
        var row = new DockPanel();
        row.Children.Add(actions);
        row.Children.Add(body);
        return row;
    }

    private static Border PackageRow(string name, TextBlock version)
    {
        version.FontWeight = FontWeights.Bold;
        var row = new Border { BorderThickness = new Thickness(0,1,0,0), Padding = new Thickness(0,5,0,5),
            Child = WithActions(Paragraph(name), version) };
        row.SetResourceReference(BorderBrushProperty, "SiteOutline");
        return row;
    }

    private Grid BuildPublicationGrid()
    {
        var files = Card(_publication, PackageRow("Windows · MSI", _windowsVersion),
            PackageRow("Android · APK", _androidVersion), _published);
        _summaryEnable.Tag = "primary";
        _summaryEnable.HorizontalAlignment = HorizontalAlignment.Left;
        _homeUpdates = Card(_homeUpdatesTitle, _homeUpdatesHint, _summaryEnable);
        var updates = new Grid { Children = { _releaseHome.Root, _homeUpdates } };
        var grid = new Grid { Children = { files, updates } };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.SizeChanged += (_, _) =>
        {
            var wide = grid.ActualWidth >= 680;
            Grid.SetColumnSpan(files, wide ? 1 : 2);
            Grid.SetColumnSpan(updates, wide ? 1 : 2);
            Grid.SetColumn(updates, wide ? 1 : 0);
            Grid.SetRow(updates, wide ? 0 : 1);
            files.Margin = new Thickness(0,6,wide ? 6 : 0,7);
            updates.Margin = new Thickness(wide ? 6 : 0,0,0,0);
        };
        return grid;
    }

    private void BuildSimple(StackPanel content)
    {
        content.Children.Add(_simple);
        _open.Click += (_, _) => OpenPage();
        _summaryEnable.Click += async (_, _) => await RunAsync("Включаем сайт…", EnableAsync);
        _copyLink.Click += (_, _) => CopyToClipboard(_siteUrl, _copyLink);
        _access.Click += async (_, _) => await RunAsync("Ищем владельца сайта…", RecoverOwnerAsync);
        _signIn.Click += (_, _) => OpenPage(login: true);
        _copyLoginUrl.Click += (_, _) => CopyToClipboard(_loginUrl, _copyLoginUrl);
        _refreshFull.Click += async (_, _) => await RunAsync("Проверяем состояние сайта…", RefreshAsync);
        _links.Children.Add(_open);
        _links.Children.Add(_copyLink);
        Details(_more, _moreText);
        var back = ActionButton("‹ Назад");
        foreach (var link in new[] { back, _back })
        {
            link.Background = System.Windows.Media.Brushes.Transparent;
            link.BorderThickness = new Thickness(0);
            link.SetResourceReference(Control.ForegroundProperty, "SiteAccent");
            link.VerticalAlignment = VerticalAlignment.Center;
        }
        back.Click += (_, _) => Close();
        _simple.Children.Add(new DockPanel { Margin = new Thickness(0,10,0,8), Children = {
            back, new StackPanel { Children = { Heading("Сайт загрузок"), Hint(Title + (_ssh != null ? " · SSH · владелец" : " · Администратор")) } } } });
        _siteStatus.FontWeight = FontWeights.Bold;
        _siteMode.Margin = new Thickness(10,4,0,4);
        _publicPage.VerticalAlignment = VerticalAlignment.Center;
        _simple.Children.Add(Card(_planTitle, _plan,
            new WrapPanel { Children = { _siteStatus, _siteMode } }, WithActions(_publicPage, _links)));
        _publicationGrid = BuildPublicationGrid();
        _simple.Children.Add(_publicationGrid);
        _simple.Children.Add(_independent);
        _toggle.VerticalAlignment = VerticalAlignment.Center;
        _simple.Children.Add(Card(WithActions(_siteHome.Root, _toggle)));
        Details(_changes, _details, new StackPanel { Children = { _summary, _packages, _details, _refresh } });
        _refresh.HorizontalAlignment = HorizontalAlignment.Left;
        _simple.Children.Add(_changes);
        _toggle.Click += async (_, _) =>
        {
            if (!_verified && !_configured) await RunAsync("Проверяем состояние сайта…", RefreshAsync);
            else SwitchMode(true, _configured && !Compatible ? 3 : 0);
        };
        foreach (var banner in new[] { _releaseHome, _releaseTab })
        {
            banner.Probe.Click += async (_, _) =>
            {
                if (_busy) return;
                if (_folderActive)
                {
                    await SelectFolderAsync();
                    return;
                }
                await RunAsync("Проверяем обновления…", () => CheckReleasesAsync(false));
            };
            banner.Action.Click += async (_, _) => await RunAsync("Сверяем выпуск…", () => CheckReleasesAsync(true));
        }
        foreach (var banner in new[] { _siteHome, _siteTab })
            banner.Action.Click += async (_, _) => await RunAsync("Проверяем файлы сайта…", UpdateComponentsAsync);
    }

    private void BuildAdvanced()
    {
        static ScrollViewer PageScroll(UIElement page) => new()
        {
            Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        _back.Padding = new Thickness(12, 6, 12, 6);
        _back.Click += (_, _) => SwitchMode(false);
        AutomationProperties.SetName(_back, "Вернуться к сводке");
        DockPanel.SetDock(_back, Dock.Left);
        header.Children.Add(_back);
        header.Children.Add(Heading("Полная настройка"));
        _tabs.SetResourceReference(ForegroundProperty, "SiteText");
        _tabs.FontSize = 14;
        _tabs.FontWeight = FontWeights.SemiBold;
        _tabs.BorderThickness = new Thickness(0);
        _tabs.Background = System.Windows.Media.Brushes.Transparent;
        foreach (var tab in new[] { _tabSite, _tabUpdates, _tabOwner, _tabAdvanced })
        {
            var shell = new FrameworkElementFactory(typeof(Border));
            shell.Name = "SiteTab";
            shell.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            shell.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            shell.SetValue(Border.MarginProperty, new Thickness(2));
            shell.SetValue(Border.PaddingProperty, new Thickness(4, 8, 4, 8));
            shell.SetResourceReference(Border.BorderBrushProperty, "VpsOutlineBrush");
            shell.SetResourceReference(Border.BackgroundProperty, "VpsSurfaceBrush");
            var caption = new FrameworkElementFactory(typeof(ContentPresenter));
            caption.SetValue(ContentPresenter.ContentSourceProperty, "Header");
            caption.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            shell.AppendChild(caption);
            var template = new ControlTemplate(typeof(TabItem)) { VisualTree = shell };
            var selected = new Trigger { Property = TabItem.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("VpsTintBrush"), "SiteTab"));
            selected.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("VpsTabBrush")));
            template.Triggers.Add(selected);
            tab.Template = template;
        }
        _tabs.SizeChanged += (_, _) =>
        {
            var columns = _tabs.ActualWidth >= 600 ? 4 : 2;
            foreach (TabItem item in _tabs.Items)
                item.Width = Math.Max(0, Math.Floor(_tabs.ActualWidth / columns) - 4);
        };
        _advanced.Children.Add(header);

        _dirty.SetResourceReference(TextBlock.ForegroundProperty, "SiteNewIcon");
        _dirty.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetLiveSetting(_dirty, AutomationLiveSetting.Polite);
        _advanced.Children.Add(_dirty);
        AutomationProperties.SetName(_tabs, "Настройки сайта");


        BuildSiteTab();
        BuildUpdatesTab();
        BuildOwnerTab();
        BuildAdvancedTab();
        _tabs.Items.Add(_tabSite);
        _tabs.Items.Add(_tabUpdates);
        _tabs.Items.Add(_tabOwner);
        _tabs.Items.Add(_tabAdvanced);
        foreach (UIElement child in _advanced.Children) DockPanel.SetDock(child, Dock.Top);
        _tabSite.Content = PageScroll(BuildSitePage());
        _tabUpdates.Content = PageScroll(BuildUpdatesPage());
        _tabOwner.Content = PageScroll(BuildOwnerPage());
        _tabAdvanced.Content = PageScroll(BuildAdvancedPage());
        _tabs.SelectionChanged += async (_, args) =>
        {
            if (args.OriginalSource != _tabs) return;
            if (_tabs.SelectedItem == _tabOwner && _portal) await LoadOwnerLoginAsync();
            UpdateControls();
        };
        _advanced.Children.Add(_tabs);
        _siteOrigin.TextChanged += (_, _) => UpdateControls();
        _siteType.SelectionChanged += (_, _) => UpdateControls();
    }

    private void BuildSiteTab()
    {
        _siteOrigin.SetValue(AutomationProperties.NameProperty, "Адрес HTTPS");
        _siteType.SetValue(AutomationProperties.NameProperty, "Тип сайта");
        _downloadUrlText.MinWidth = 260;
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
        _preview.Click += async (_, _) => await RunAsync("Проверяем готовность сайта…", PreviewSiteAsync);
        _siteOrigin.SetResourceReference(BorderBrushProperty, "SiteStroke");
        _siteOrigin.MinHeight = _siteType.MinHeight = 36;
        return new StackPanel { Children = {
            Card(Paragraph("Сайт", 18), new Label { Target = _siteOrigin, Content = "Адрес HTTPS" },
                _siteOrigin, Hint("Укажите домен. Проверим сертификат перед включением."),
                new Label { Target = _siteType, Content = "Режим" }, _siteType,
                Hint("Лёгкий — скачивание файлов. Полный — с кабинетом владельца.")),
            Card(new WrapPanel { Children = { _checkHttps, _refreshFull, _preview } }) } };
    }

    private void BuildUpdatesTab()
    {
        _channel.SelectionChanged += (_, _) => UpdateControls();
        _releaseSource.SelectionChanged += (_, _) => UpdateControls();
        _saveSource.Click += async (_, _) => await RunAsync("Сохраняем настройки релизов…", SaveSourceAsync);
        _copyManifest.Click += (_, _) => CopyToClipboard(_updateUrl, _copyManifest);
        AutomationProperties.SetName(_updateAddressText, "Адрес обновлений");
        AutomationProperties.SetName(_channel, "Канал выпусков");
    }

    private UIElement BuildUpdatesPage()
    {
        AutomationProperties.SetName(_releaseSource, "Источник обновлений");
        _releaseSource.SetResourceReference(BorderBrushProperty, "SiteStroke");
        _channel.SetResourceReference(BorderBrushProperty, "SiteStroke");
        _channel.Margin = new Thickness(0,0,0,7);
        _channel.MinHeight = 32;
        _updateAddressText.Height = 32;
        _updateAddressText.Margin = new Thickness(0,2,0,4);
        _updateAddressText.SetResourceReference(BorderBrushProperty, "SiteStroke");
        _updateAddressText.SetResourceReference(BackgroundProperty, "SiteReadOnly");
        _manifest.Children.Add(new Expander { Header = "Адрес обновлений", Content = Card(_updateAddressText, _copyManifest) });
        _copyManifest.HorizontalAlignment = HorizontalAlignment.Left;
        return new StackPanel { Children = {
            Card(Paragraph("Обновления",18), new Label { Target = _releaseSource, Content = "Источник" }, _releaseSource, _sourceDetails, new Label { Target = _channel, Content = "Канал" }, _channel,
                Hint("Опубликованные файлы сохранятся до следующей публикации.")), _saveFirst, _releaseTab.Root, _tabSchedule, _manifest } };
    }

    private UIElement BuildOwnerPage()
    {
        _ownerPanel.Children.Add(new Label { Target = _ownerLoginCurrent, Content = "Логин владельца" });
        _ownerPanel.Children.Add(_ownerLoginCurrent);
        _ownerPanel.Children.Add(_loginAddress);
        _ownerPanel.Children.Add(Hint("При смене пароля двухфакторная проверка сохранится, остальные сеансы завершатся."));
        _ownerPanel.Children.Add(new WrapPanel { Children = { _copyLoginUrl, _access, _signIn } });
        return new StackPanel { Children = { Card(Paragraph("Доступ владельца",18), _noOwner, _ownerPanel) } };
    }

    private void BuildOwnerTab()
    {
        AutomationProperties.SetName(_ownerLoginCurrent, "Логин владельца");
        AutomationProperties.SetName(_access, "Получить доступ к сайту");
    }

    private void BuildAdvancedTab()
    {
        AutomationProperties.SetName(_state, "Состояние сайта");
        AutomationProperties.SetName(_remove, "Удалить сайт");
    }

    private UIElement BuildAdvancedPage()
    {
        var advanced = new StackPanel();
        _enable.Content = "Включить";
        _disable.Content = "Отключить";
        _cleanCache.Click += async (_, _) =>
        {
            if (!_cleanCache.IsEnabled || !Confirm("Очистить кэш?",
                "Старые выпуски будут удалены. Текущая публикация сохранится.", "Очистить")) return;
            await RunAsync("Очищаем кэш…", async () =>
            {
                using var result = await ExecuteMirrorAsync(["gc", "--json"], ActionTimeout);
                int removed = result.RootElement.GetProperty("removed").GetArrayLength();
                _operation.Text = $"Удалено старых выпусков: {removed}.";
            });
        };
        _uploadFiles.Click += async (_, _) => await SelectFolderAsync();
        advanced.Children.Add(Card(Paragraph("Дополнительно",18),
            new WrapPanel { Children = { _enable, _disable, _cleanCache } }, _uploadFiles,
            Hint("Для ручной публикации выберите «С устройства» на вкладке «Обновления» и сохраните настройки.")));
        _journal.HorizontalAlignment = HorizontalAlignment.Left;
        advanced.Children.Add(Card(Paragraph("Журнал",18), _journal));
        var tools = new StackPanel();
        advanced.Children.Add(new Expander { Header = "Управление сайтом и службой", Content = tools,
            IsExpanded = _configured && !Compatible });
        tools.Children.Add(Card(_availabilityText, _downloadUrlText, _copyDownload, _state, _mode));
        tools.Children.Add(_siteTab.Root);
        tools.Children.Add(_more);

        var dangerBody = new StackPanel();
        dangerBody.Children.Add(Paragraph("Удаление сайта", 16));
        dangerBody.Children.Add(Paragraph("Данные и публикации перенесутся в закрытый архив на VPS. VPN и другие сайты сохранятся."));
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
        danger.SetResourceReference(BackgroundProperty, "SiteCard");
        advanced.Children.Add(danger);
        return advanced;
    }

    private void SwitchMode(bool advanced, int? tab = null)
    {
        if (_busy || !advanced && !CanLeave()) return;
        if (!advanced) _baseline?.Restore(this);
        _simple.Visibility = Show(!advanced);
        _advanced.Visibility = Show(advanced);

        if (advanced) _tabs.SelectedIndex = tab ?? 0;
        _operation.Text = "";
        UpdateControls();
        Dispatcher.InvokeAsync(() => (advanced ? _back : _toggle).Focus());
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

    private void BuildFooter(StackPanel content)
    {
        _cancel.Content = "Прекратить ожидание";
        _close.Click += (_, _) =>
        {
            if (_advanced.Visibility == Visibility.Visible) SwitchMode(false);
            else Close();
        };
        _apply.Tag = _saveSource.Tag = "primary";
        content.Children.Add(new WrapPanel
        {
            Margin = new Thickness(0,8,0,0),
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _cancel, _apply, _saveSource, _close }
        });
        UpdateControls();
    }

    private bool ShouldRefresh => !_verified || _checkResult;

    private void UpdateControls()
    {
        var live = _configured && !_legacySite;
        var advanced = _advanced.Visibility == Visibility.Visible;
        _simple.IsEnabled = _advanced.IsEnabled = !_busy;
        _dirty.Visibility = Show(Dirty);
        _progress.Visibility = Show(_busy);
        _publicPage.Text = _siteUrl;
        _planTitle.Text = _legacySite ? "Обнаружен прежний сайт MIGA" :
            !_verified ? "Проверка состояния сайта" : "Сайт ещё не настроен";
        _plan.Text = _legacySite ? "Откройте полную настройку для замены сайта." :
            !_verified ? "" : "Укажите адрес, чтобы настроить публикацию релизов.";
        _planTitle.Visibility = _plan.Visibility = Show(!live);
        _links.Visibility = _summary.Visibility = _publicPage.Visibility = _packages.Visibility = _changes.Visibility = Show(live);
        _open.IsEnabled = _enabled;
        _summaryEnable.Visibility = Show(!_enabled);
        _summaryEnable.IsEnabled = _httpsReady && _verified;
        _toggle.Visibility = Show(!advanced);
        _publicationGrid.Visibility = _siteStatus.Visibility = _siteMode.Visibility = Show(live);
        _siteStatus.Text = _enabled ? "● Сайт включён" : "● Сайт отключён";
        _siteStatus.SetResourceReference(TextBlock.ForegroundProperty, _enabled ? "SiteOkIcon" : "SiteMuted");
        _siteMode.Text = _portal ? "Полный" : "Лёгкий";
        _publication.Text = _release == null ? "Файлы ещё не опубликованы" : _sequence is long number ? $"Публикация №{number}" : "Публикация";
        _windowsVersion.Text = _androidVersion.Text = _release ?? "—";
        _published.Text = _release == null ? "Добавьте первый комплект." :
            "Канал · " + (_publishedChannel == "stable" ? "Стабильный" : _publishedChannel.ToUpperInvariant());
        _close.Visibility = Show(_hostWindow == null || advanced);
        _enable.Visibility = Show(!_enabled);
        _disable.Visibility = Show(_enabled);
        _preview.IsEnabled = _setupV2;
        if (_tabAdvanced.Content is ScrollViewer tools) tools.IsEnabled = !Dirty;
        var sourceOnly = advanced && !ShouldRefresh && Compatible && Dirty && _baseline is { } original &&
            original.Address == _siteOrigin.Text && original.Type == _siteType.SelectedIndex;
        _apply.Visibility = Show(advanced && !sourceOnly);
        _saveSource.Visibility = Show(sourceOnly);
        _saveSource.Content = "Сохранить настройки";
        _apply.IsEnabled = _close.IsEnabled = !_busy;
        _toggle.Content = !live && !_verified ? "Проверить снова" : live ? "Полная настройка…" : "Настроить сайт";
        _toggle.Tag = live ? null : "primary";
        _apply.Content = ShouldRefresh ? "Проверить снова" : live ? "Сохранить настройки" : "Установить сайт";
        _summary.Text = (_enabled ? "Сайт включён. " : "Сайт отключён. ") +
            (_httpsReady ? "HTTPS работает." : _https.Text) +
            (DifferentChannel
                ? $" Канал {_publishedChannel.ToUpperInvariant()}. Для обновлений выбран {_sourceChannel.ToUpperInvariant()}."
                : $" Канал {_sourceChannel.ToUpperInvariant()}.");
        _packages.Text = _release == null ? "Релизы ещё не опубликованы." : $"Windows · MSI {_release}　 Android · APK {_release}";
        _access.IsEnabled = _remove.IsEnabled = !Dirty && !_busy && _verified && _modern && _publishedOrigin.Length > 0;
        _show.IsEnabled = !_busy && _ownerInfo.Visibility == Visibility.Visible;
        _copyPassword.IsEnabled = !_busy && _secret != null;
        _ownerSignIn.IsEnabled = !_busy && _ownerInfo.Visibility == Visibility.Visible;
        _ownerSignIn.Visibility = _portal || _ownerInfo.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        _cancel.Visibility = Show(_busy && _waiting != null);
        _sourceDetails.Text = _releaseSource.SelectedIndex == 1 ? "Подписанный набор MSI и APK · " + (_files == null ? "папка не выбрана" : _folderDetails.Text)
            : "GitHub Releases · Nspection/miga. Сервер публикует новые релизы каждый час.";
        _manifest.Visibility = Show(live);
        _saveSource.IsEnabled = Compatible && !_busy;
        _ownerPanel.Visibility = Show(_portal && live);
        _noOwner.Visibility = Show(!_portal || !live);
        _noOwner.Text = live ? "Для кабинета владельца сохраните полный режим сайта." : "Сначала настройте сайт.";
        _loginAddress.Text = _loginUrl;
        _downloadUrlText.Text = _downloadUrl;
        _updateAddressText.Text = _updateUrl;
        _availabilityText.Text = !_configured ? "Сайт ещё не настроен."
            : _enabled ? "Сайт включён. Загрузки доступны."
            : "Сайт отключён. Загрузки временно недоступны. Сайт, публикации и настройки сохранены.";
        _disable.IsEnabled = !_busy && _configured && _enabled && !ShouldRefresh;
        _enable.IsEnabled = !_busy && _configured && !_enabled && _httpsReady && !ShouldRefresh;
        _ownerLoginCurrent.IsEnabled = _portal;
        RenderUpdates();
        _cleanCache.IsEnabled = !_busy && Compatible && _configured && !ShouldRefresh && !Dirty;
        _uploadFiles.IsEnabled = _folderActive && _releaseTab.Probe.IsEnabled && !Dirty;
    }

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

    private async Task SelectFolderAsync()
    {
        if (!_folderActive || _busy) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка с MSI, APK и подписанным манифестом" };
        if (dialog.ShowDialog(DialogOwner) == true) await CheckFolderAsync(dialog.FolderName);
    }

    internal async Task CheckFolderAsync(string directory)
    {
        if (!_folderActive || _busy) return;
        if (UseFolder(directory)) await RunAsync("Проверяем комплект…", () => CheckReleasesAsync(false));
    }

    private bool UseFolder(string directory)
    {
        ClearRelease();
        _files = null;
        try
        {
            var pair = FindPackages(directory);
            _files = pair;
            _folderDetails.Text = $"Windows · {Path.GetFileName(pair.Windows)}\nAndroid · {Path.GetFileName(pair.Android)}";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _folderDetails.Text = ex is InvalidDataException ? ex.Message : "Не удалось прочитать папку. Проверьте доступ.";
        }
        UpdateControls();
        if (_files == null) _operation.Text = _folderDetails.Text;
        return _files != null;
    }
}
