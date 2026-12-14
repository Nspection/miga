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
    private readonly Button _power = ActionButton("Отключить");
    private readonly Button _saved = ActionButton("Данные сохранены");
    private readonly StackPanel _management = new();
    private readonly StackPanel _ownerActions = new();
    private readonly TextBlock _plan = Paragraph("");
    private readonly TextBlock _planTitle = Paragraph("", 16);
    private readonly TextBlock _moduleNote = Paragraph("");
    private readonly Expander _changes = new() { Header = "Что изменится на сервере" };
    private readonly TextBlock _details = Paragraph("");
    private readonly Button _access = ActionButton("Получить доступ");
    private readonly Button _remove = RemovalButton("Удалить сайт…");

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
    private readonly Button _checkNow = ActionButton("Обновить");
    private readonly Button _manualCheck = ActionButton("Проверить сейчас");
    private readonly Button _changeSource = ActionButton("Изменить источник…");
    private readonly Button _browse = ActionButton("Выбрать папку…");
    private readonly RadioButton _automatic = new() { Content = "Автоматически", IsChecked = true };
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
        _simple.Children.Add(Paragraph("Сайт загрузок", 22));
        _simple.Children.Add(Paragraph(Title.Split(" — ", 2)[1]));
        var copy = ActionButton("Копировать ссылку");
        _open.Click += (_, _) => OpenPage();
        copy.Click += (_, _) => CopyToClipboard(_addressText.Text, copy);
        _links.Children.Add(_open);
        _links.Children.Add(copy);
        _access.Click += async (_, _) => await RunAsync("Ищем владельца сайта…", RecoverOwnerAsync);

        _links.Visibility = Visibility.Collapsed;
        _simple.Children.Add(Card(Paragraph("Адрес сайта"), _publicPage, _summary, _links));
        _changes.Content = _details;
        _simple.Children.Add(_moduleNote);
        _simple.Children.Add(Card(_planTitle, _plan, _updates, new WrapPanel { Children = { _checkNow, _changeSource } }));
        _simple.Children.Add(_changes);
        _changeSource.Click += (_, _) => SwitchMode(true, true);
        _power.Click += async (_, _) =>
        {
            if (_enabled) await RunAsync("Отключаем сайт…", DisableAsync);
            else await RunAsync("Включаем сайт…", EnableAsync);
        };
        _ownerActions.Children.Add(Card(Paragraph("Доступ владельца", 16), Paragraph("Здесь можно сменить пароль владельца."), _access));
        _management.Children.Add(_ownerActions);
        _management.Children.Add(Card(Paragraph("Управление сайтом", 16), Paragraph("Работа VPN не изменится."),
            new WrapPanel { Children = { _power, _remove } }));
        _simple.Children.Add(_management);
        _toggle.Click += (_, _) => SwitchMode(_advanced.Visibility != Visibility.Visible);
        _primary.Click += async (_, _) =>
        {
            if (_busy || !_primary.IsEnabled || _primary.Visibility != Visibility.Visible) return;
            if (ShouldRefresh) await RunAsync("Проверяем состояние сайта…", RefreshAsync);
            else await RunAsync("Проверяем адрес и порты…", PublishSourceAsync);
        };
    }

    private void SwitchMode(bool advanced, bool focusSource = false)
    {
        _simple.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;
        _advanced.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        Width = advanced ? 700 : 590;
        _toggle.Content = advanced ? "К плану установки" : "Полная настройка";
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
            Control target = focusSource ? _automatic : advanced ? _siteOrigin : _primary;
            target.BringIntoView();
            target.Focus();
        });
    }

    private void BuildSources(StackPanel panel)
    {
        _channel.SelectionChanged += (_, _) => _channel.ToolTip = ChannelLabel(_channel.SelectedItem as string);
        _channel.ToolTip = ChannelLabel(_channel.SelectedItem as string);
        _automatic.Checked += (_, _) => UpdateControls();
        _local.Checked += (_, _) => UpdateControls();
        _browse.Click += (_, _) => SelectFolder();
        foreach (var button in new[] { _checkNow, _manualCheck })
            button.Click += async (_, _) => await RunAsync("Проверяем GitHub и подписи пакетов…", CheckReleaseAsync);
        panel.Children.Add(Card(Paragraph("Источник обновлений", 16),
            new WrapPanel { Children = { _automatic, _local } }, _sourceDetails,
            _folderDetails, new WrapPanel { Children = { _browse, _manualCheck } }));
    }

    private void BuildResult(StackPanel content)
    {
        var copyLogin = ActionButton("Копировать логин");
        var copyPassword = ActionButton("Копировать пароль");
        var signIn = ActionButton("Войти на сайт");
        AutomationProperties.SetName(_ownerLogin, "Логин владельца");
        AutomationProperties.SetName(_ownerSecret, "Пароль владельца");
        copyLogin.Click += (_, _) => CopyToClipboard(_ownerLogin.Text, copyLogin);
        copyPassword.Click += (_, _) => CopyToClipboard(_secret, copyPassword);
        _show.Click += (_, _) => RevealSecret(_show.Content as string == "Показать");
        signIn.Click += (_, _) => OpenPage(login: true);
        _saved.Click += (_, _) => ForgetOwner();
        _ownerInfo.Children.Add(Card(Paragraph("Владелец сайта", 16),
            new WrapPanel { Children = { _ownerLogin, copyLogin } },
            new WrapPanel { Children = { _ownerSecret, _show, copyPassword } },
            Paragraph("Сохраните данные сейчас. После закрытия пароль больше не покажем."), new WrapPanel { Children = { signIn, _saved } }));
        content.Children.Add(_ownerInfo);
        Closed += (_, _) => { _pending = null; ForgetOwner(); };
    }

    private void RevealSecret(bool reveal)
    {
        _ownerSecret.Text = reveal ? _secret : "••••••••••••••••";
        _show.Content = reveal ? "Скрыть" : "Показать";
    }

    private void ForgetOwner()
    {
        _secret = null;
        _ownerLogin.Clear();
        _ownerSecret.Clear();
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
        _publicPage.Text = live ? _addressText.Text : address.Length > 0 ? address : "Укажите домен в полной настройке";
        _links.Visibility = _management.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        _ownerActions.Visibility = _portal ? Visibility.Visible : Visibility.Collapsed;
        _access.ToolTip = _setupV2 ? null : LegacyHint;
        _open.IsEnabled = !_busy && _enabled;
        _access.IsEnabled = _remove.IsEnabled = ready && _modern && _publishedOrigin.Length > 0;
        _power.Content = _enabled ? "Отключить" : "Включить";
        _power.IsEnabled = ready && (_enabled || _httpsReady);
        _toggle.IsEnabled = _changeSource.IsEnabled = !_busy;
        _saved.IsEnabled = !_busy;
        _cancel.Visibility = _busy && _waiting != null ? Visibility.Visible : Visibility.Collapsed;
        _primary.Visibility = _simple.Visibility == Visibility.Visible && (ShouldRefresh || !live) && _secret == null
            ? Visibility.Visible : Visibility.Collapsed;
        _primary.Content = _checkResult ? "Проверить результат" : !_verified ? "Проверить снова" :
            !_setupV2 && !replace ? "Настроить или заменить сайт MIGA" : replace ? "Заменить сайт MIGA" : "Создать сайт";
        _primary.IsEnabled = !_busy && (ShouldRefresh || address.Length > 0 && (!local || _files != null));
        const string removalNotice = "После успешной проверки удалим прежнюю страницу и пакеты MIGA. VPN продолжит работать.";
        _summary.Text = !_verified ? "Проверьте состояние сайта." : live
            ? (!_enabled ? "Сайт отключён. Загрузки временно недоступны." : "Сайт включён. " + _https.Text)
            : !_setupV2 && !replace ? "Если на этом адресе уже есть сайт MIGA, заменим его. " + removalNotice
            : replace ? "На этом адресе уже есть сайт MIGA. " + removalNotice
            : "Настроим HTTPS, установим компоненты и загрузим приложения.";
        _moduleNote.Text = LegacyHint;
        _moduleNote.Visibility = _verified && !_setupV2 ? Visibility.Visible : Visibility.Collapsed;
        _planTitle.Text = live ? "Обновления" : full ? "Портал с каталогом правил" : "Только загрузки";
        _plan.Text = local ? (_files == null ? "В полной настройке выберите папку с MSI и APK." : _folderDetails.Text) : $"{ChannelLabel(_channel.SelectedItem as string)} · GitHub · Nspection/miga\nWindows и Android · Обновления каждый час";
        if (full && !_portal) _plan.Text += "\nПосле установки покажем логин и пароль владельца.";
        _plan.Visibility = _changes.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        _details.Text = "Проверим порты 80 и 443 и сертификат. При выпуске сертификата вы принимаете условия Let's Encrypt (https://letsencrypt.org/repository/)." +
            (full ? " Для портала установим PHP и базу данных." : "");
        _updates.Visibility = _changeSource.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        _manualCheck.ToolTip = _checkNow.ToolTip = _githubActive && _enabled ? "Проверить и опубликовать новый выпуск действующего канала" : "Проверить без публикации";
        _checkNow.Visibility = !live || _folderActive ? Visibility.Collapsed : Visibility.Visible;
        _manualCheck.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        _checkNow.IsEnabled = _manualCheck.IsEnabled = ready && _modern && !_folderActive;
        _browse.Visibility = _folderDetails.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        _automatic.IsEnabled = _local.IsEnabled = _browse.IsEnabled = !_busy;
        _sourceDetails.Text = local
            ? "Выберите папку с одним MSI для Windows и одним APK для Android. После публикации автоматическая замена отключится."
            : "GitHub Releases · Nspection/miga. Выбор сохранится при возврате. Публикация начнётся после подтверждения.";
    }

    private const string LegacyHint = "При применении MIGA автоматически обновит модуль сайта. VPN не перезапустится.";

    internal static (string Windows, string Android) FindPackages(string folder)
    {
        var files = Directory.EnumerateFiles(folder).Where(file => Path.GetExtension(file).ToLowerInvariant() is ".msi" or ".apk").Where(file => (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0).ToList();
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
