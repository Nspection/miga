using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace MIGA_Agent.Views.Dialogs;

internal sealed partial class DownloadSiteWindow
{
    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private void PresentStatus(JsonElement root)
    {
        _setupV2 = Flag(root, "site_setup_v2");
        _legacySite = Flag(root, "legacy_site");
        _modern = Flag(root, "github_supported") || _setupV2;
        _portal = Text(root, "site_mode") == "full";
        _publishedOrigin = string.IsNullOrEmpty(Text(root, "origin")) ? "" : _origin;
        _release = Text(root, "release");
        _siteUpdateSupported = Flag(root, "site_update_supported");
        _moduleRevision = Text(root, "module_revision");
        _portalSchema = Number(root, "portal_schema");
        _portalSchemaRequired = Number(root, "portal_schema_required");
        _runtimeError = Text(root, "runtime_error") is { Length: > 0 } runtimeError ? runtimeError : null;
        var schemaOld = _configured && _portal && (!_portalSchema.HasValue ||
            ((_portalSchemaRequired ?? 0) > 0 && _portalSchema!.Value < _portalSchemaRequired!.Value));
        // Old modules have no site_update_supported and may also lack portal_schema. Show the
        // component-update action for new/legacy sites too, so those operations never get stuck
        // on a missing site-owner-check/site-update command.
        _componentsOutdated = !_siteUpdateSupported || schemaOld;

        // MIGA-11 §2.1: use the server's addresses, falling back to origin + site_mode for old modules.
        var links = SiteLinks.Resolve(root, _origin, _publishedChannel, _portal);
        _siteUrl = links.SiteUrl;
        _loginUrl = links.LoginUrl;
        _downloadUrl = links.DownloadUrl;
        _updateUrl = links.UpdateUrl;
        _addressText.Text = _siteUrl;
        _downloadUrlText.Text = _downloadUrl;
        _updateAddressText.Text = _updateUrl;
        if (_ownerInfo.Visibility == Visibility.Visible)
            _ownerLoginUrl.Text = _loginUrl.Length > 0
                ? _loginUrl
                : _origin.Length > 0 ? _origin + "/?p=login" : "";

        var source = Text(root, "source");
        _githubActive = source == "github";
        _folderActive = source == "folder";
        _local.IsChecked = _folderActive;
        _automatic.IsChecked = !_folderActive;
        var details = !_modern ? LegacyHint : _folderActive ? "Из папки · автоматическая замена выключена." :
            $"GitHub Releases · Nspection/miga · {ChannelLabel(_publishedChannel)}\n" + (_githubActive && _enabled
                ? "Сервер проверяет подписанные выпуски каждый час."
                : "После применения сервер будет проверять подписанные выпуски каждый час.");
        if (_modern && _release != null)
            details += $"\nWindows · MSI  {_release}      Android · APK  {_release}";
        if (DateTimeOffset.TryParse(Text(root, "checked_at"), out var date))
            details += $"\nПоследняя проверка   {date.ToLocalTime():dd.MM.yyyy HH:mm}";
        if (Text(root, "last_error") is { Length: > 0 } code)
            details += "\n" + MirrorErrors.GetValueOrDefault(code, "Проверка не удалась. Откройте журнал сайта.");
        _updates.Text = details;
        UpdateComponentsText();
        _verified = true;
        UpdateSiteBanner();
        if (_pending != null && _portal && _pending.RequestId == Text(root, "owner_request_id"))
            ShowOwner(_pending);
        UpdateControls();
    }

    private static SiteOwner NewOwner(string? login = null) => new(
        login ?? SiteOwnerRules.GenerateLogin(),
        SiteOwnerRules.GeneratePassword(),
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));

    private void ShowOwner(SiteOwner owner)
    {
        _pending = null;
        _ownerLogin.Text = owner.Login;
        _secret = owner.Password;
        _ownerLoginUrl.Text = _loginUrl.Length > 0
            ? _loginUrl
            : _origin.Length > 0 ? _origin + "/?p=login" : "";
        RevealSecret(false);
        _ownerInfo.Visibility = Visibility.Visible;
        UpdateControls();
        Dispatcher.InvokeAsync(() =>
        {
            _ownerInfo.BringIntoView();
            _show.Focus();
        });
    }

    private async Task<JsonDocument> WithOwnerAsync(string command, SiteOwner? owner, TimeSpan timeout)
    {
        _waiting!.Token.ThrowIfCancellationRequested();
        var data = owner == null ? JsonSerializer.SerializeToUtf8Bytes(new { }) :
            JsonSerializer.SerializeToUtf8Bytes(new { login = owner.Login, password = owner.Password, owner_request_id = owner.RequestId });
        if (owner != null) _pending = owner;
        try
        {
            var result = await _ssh.ExecuteWithInputAsync($"{Module} {command}", data, timeout, _waiting.Token);
            var response = JsonDocument.Parse(result);
            if (Flag(response.RootElement, "ok")) return response;
            var code = Text(response.RootElement, "error");
            response.Dispose();
            // An explicit server rejection is not an unconfirmed request: never show the
            // password for a failed owner creation/reset later.
            _pending = null;
            if (code != null && MirrorErrors.TryGetValue(code, out var message)) throw new InvalidDataException(message);
            throw new InvalidDataException("Изменение сайта не подтверждено. Проверьте состояние.");
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private async Task RecoverOwnerAsync()
    {
        if (!_setupV2) await InstallMirrorAsync();
        using var info = await ExecuteMirrorAsync("site-owner --json", StatusTimeout);
        var login = Text(info.RootElement, "login");
        if (string.IsNullOrWhiteSpace(login)) throw new InvalidDataException("Владелец не найден.");
        _ownerLoginCurrent.Text = login;
        if (!Confirm("Получить доступ к сайту?",
            $"MIGA задаст новый пароль владельцу {login}. Старый пароль перестанет работать, двухфакторная проверка сохранится, остальные сеансы завершатся.\n" +
            $"Адрес входа: {(_loginUrl.Length > 0 ? _loginUrl : _origin + "/?p=login")}\nПосле подтверждения MIGA покажет новый пароль один раз.",
            "Получить доступ"))
        {
            _operation.Text = "Пароль не изменён.";
            return;
        }
        var owner = NewOwner(login);
        using var response = await WithOwnerAsync("site-owner --reset --json", owner, ActionTimeout);
        if (!Flag(response.RootElement, "owner_reset") || Text(response.RootElement, "login") != login)
            throw new InvalidDataException("Сброс пароля не подтверждён. Проверьте состояние сайта.");
        ShowOwner(owner);
        _operation.Text = "Пароль владельца изменён.";
    }

    private async Task LoadOwnerLoginAsync()
    {
        if (_busy || !_portal || !_configured || !_setupV2) return;
        try
        {
            using var info = await ExecuteMirrorAsync("site-owner --json", StatusTimeout);
            if (Text(info.RootElement, "login") is { Length: > 0 } login) _ownerLoginCurrent.Text = login;
        }
        catch (Exception)
        {
            // Showing the owner tab must not break the rest of the settings.
        }
    }

    private async Task RemoveSiteAsync()
    {
        var origin = _publishedOrigin;
        if (origin.Length == 0) throw new InvalidOperationException("Сначала проверьте адрес сайта.");
        var siteAddress = _siteUrl.Length > 0
            ? _siteUrl
            : _portal && origin.Length > 0 ? origin + "/" : origin + "/miga/";
        var input = new TextBox();
        var remove = RemovalButton("Удалить сайт");
        remove.IsEnabled = false;
        var cancel = ActionButton("Отмена");
        cancel.IsCancel = cancel.IsDefault = true;
        var dialogPanel = new StackPanel
        {
            Margin = new Thickness(20, 20, 20, 0),
            Children =
            {
                Paragraph("Сайт, службы публикации и каталог будут сняты с публикации. Данные перенесутся в закрытый архив на VPS. VPN продолжит работать."),
                new Label { Target = input, Content = "Для подтверждения введите адрес сайта:" },
                Paragraph(siteAddress, 15), input
            }
        };
        var dialogButtons = new WrapPanel { Margin = new Thickness(20, 10, 20, 16), HorizontalAlignment = HorizontalAlignment.Right };
        dialogButtons.Children.Add(cancel);
        dialogButtons.Children.Add(remove);
        var dialogLayout = new DockPanel();
        DockPanel.SetDock(dialogButtons, Dock.Bottom);
        dialogLayout.Children.Add(dialogButtons);
        dialogLayout.Children.Add(new ScrollViewer
        {
            Content = dialogPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        var dialog = new Window
        {
            Title = "Удалить сайт?", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 480, MaxWidth = SystemParameters.WorkArea.Width, SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height - 30, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Content = dialogLayout
        };
        dialog.SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        string Normalize(string value) => value.Trim().TrimEnd('/');
        input.TextChanged += (_, _) =>
            remove.IsEnabled = Normalize(input.Text) == Normalize(siteAddress) && Normalize(input.Text).Length > 0;
        remove.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) { _operation.Text = "Удаление отменено."; return; }
        using var result = await ExecuteMirrorAsync($"site-remove --origin {Quote(origin)} --json", ActionTimeout);
        if (Text(result.RootElement, "archive") is not { Length: > 0 } archive)
            throw new InvalidDataException("Создание архива не подтверждено. Проверьте состояние сайта.");
        _pending = null;
        ForgetOwner();
        _origin = _siteOrigin.Text = SuggestedOrigin(null, _host);
        _publishedOrigin = "";
        try { await RefreshAsync(); }
        finally { _state.Text = $"Архив сайта на VPS — {archive}\n" + _state.Text; }
        _operation.Text = $"Сайт снят с публикации. Архив на VPS — {archive}";
    }

    /// <summary>
    /// MIGA-11 §2.6/§2.8: «Проверить выпуск без публикации» is read-only. Only the explicit
    /// «Обновить сайт» confirmation (site-update) may publish a new release.
    /// </summary>
    private async Task CheckReleaseAsync()
    {
        var origin = _configured ? _origin : SuggestedOrigin(_siteOrigin.Text, "");
        if (origin.Length == 0) throw new InvalidOperationException("Укажите адрес сайта.");
        using var check = await ExecuteMirrorAsync(
            $"github --origin {Quote(origin)} --channel {Quote(_channel.SelectedItem as string ?? "stable")} --check-only --json",
            ActionTimeout);
        var version = Text(check.RootElement, "release") ?? throw new InvalidDataException(MirrorErrors["github_release_missing"]);
        _operation.Text = version == _release
            ? $"На сайте актуальная версия {version}."
            : $"Доступна версия {version}. Публикация не изменена.";
    }

    /// <summary>
    /// MIGA-11 N1: an old mirror module lacks site-update-support fields. Update the module
    /// (and for an existing configured site apply site-mode so the portal/runtime and schema
    /// catch up) before an apply or publication. Light and full sites take the same path.
    /// </summary>
    private async Task EnsureComponentSupportAsync()
    {
        if (_setupV2 && _siteUpdateSupported && !_componentsOutdated) return;
        var address = _origin;
        var selectedChannel = _channel.SelectedItem as string ?? _publishedChannel;
        var selectedFull = _siteType.SelectedIndex == 1;
        var local = _local.IsChecked == true;
        var configured = _configured;
        var publishedFull = _portal;
        var publishedChannel = _publishedChannel;
        await InstallMirrorAsync();
        _siteOrigin.Text = address;
        ReadPublicationSource();
        if (selectedChannel is "qa" or "stable") _channel.SelectedItem = selectedChannel;
        _siteType.SelectedIndex = selectedFull ? 1 : 0;
        _local.IsChecked = local;
        _automatic.IsChecked = !local;
        if (configured && !_legacySite && _publishedOrigin.Length > 0 && address.Length > 0)
        {
            // Apply the currently published site settings (not pending UI edits) so the
            // component update never bypasses the normal owner/preflight apply path.
            var mode = publishedFull ? "full" : "light";
            _operation.Text = "Применяем настройки сайта и обновляем компоненты…";
            using var response = await WithOwnerAsync(
                $"site-mode --origin {Quote(address)} --mode {mode} --channel {publishedChannel} --json",
                null, MergeTimeout);
            if (Text(response.RootElement, "mode") != mode)
                throw new InvalidDataException("Режим не подтверждён. Обновите состояние сайта перед повтором.");
            await RefreshAsync();
            _siteOrigin.Text = address;
            ReadPublicationSource();
            if (selectedChannel is "qa" or "stable") _channel.SelectedItem = selectedChannel;
            _siteType.SelectedIndex = selectedFull ? 1 : 0;
            _local.IsChecked = local;
            _automatic.IsChecked = !local;
        }
    }

    /// <summary>
    /// MIGA-11 A3: site-mode on a new/legacy site with a channel publishes the signed release
    /// on the server. Callers must confirm this publication before invoking site-mode.
    /// </summary>
    private bool ConfirmSiteModePublication(string? origin, bool full, string channel, bool folderSource)
    {
        var site = string.IsNullOrWhiteSpace(origin) ? "указанный адрес" : origin.TrimEnd('/') + "/";
        var type = full ? "Полный портал" : "Лёгкий сайт";
        var source = folderSource
            ? "подписанный выпуск из папки (MSI и APK)"
            : "подписанный выпуск GitHub Releases";
        var explanation = folderSource
            ? "Для нового или заменяемого сайта применение настроек с папкой запускает публикацию из папки на сервере (site-mode с --folder)."
            : "Для нового или заменяемого сайта применение настроек (site-mode с каналом) запускает публикацию GitHub-выпуска на сервере.";
        return Confirm("Опубликовать выпуск при настройке сайта?",
            $"MIGA настроит сайт {site} ({type}) и опубликует {source} для канала {channel}.\n\n" +
            explanation + " Это действие выполняется только после вашего подтверждения.\n\n" +
            "Ошибка сохранит текущую публикацию. Адрес, тип, канал, настройки и VPN не изменятся.",
            "Опубликовать", defaultAccept: false);
    }

    /// <summary>
    /// MIGA-11 A2/A3: «Применить» on the «Сайт» tab applies address/type only. The channel is
    /// never applied here: for a configured managed site the server ignores site-mode --channel,
    /// so the UI explains where to change it. For a new/legacy site site-mode with a channel
    /// publishes, therefore ConfigureSiteAsync requires an explicit publication confirmation.
    /// </summary>
    private async Task ApplySiteSettingsAsync()
    {
        ReadPublicationSource();
        var address = _origin;
        var requestedChannel = _channel.SelectedItem as string ?? "stable";
        var full = _siteType.SelectedIndex == 1;
        var replaceLegacy = _legacySite || !_setupV2;
        var local = _local.IsChecked == true;
        var pair = local ? _files : null;
        var managedBefore = _configured && !_legacySite && _publishedOrigin.Length > 0;
        if (!managedBefore && local && pair == null)
        {
            _operation.Text = "Выберите папку с MSI и APK в разделе «Обновления».";
            return;
        }
        await EnsureComponentSupportAsync();
        var managed = _configured && !_legacySite && _publishedOrigin.Length > 0;
        var channelChanged = requestedChannel != _publishedChannel;
        // On an already configured managed site the channel is not part of Apply.
        var needsApply = _legacySite || !_configured || _publishedOrigin.Length == 0 ||
            _portal != full || _origin != address;
        if (!needsApply)
        {
            if (channelChanged)
            {
                _channel.SelectedItem = _publishedChannel;
                _operation.Text = "Настройки сайта применены. Канал не изменён: смена канала выполняется публикацией выпуска или переключением источника на вкладке «Обновления».";
            }
            else
            {
                _operation.Text = "Настройки сайта применены. Публикация не выполнялась.";
            }
            return;
        }
        var siteModeChannel = managed ? _publishedChannel : requestedChannel;
        async Task<bool> ApplyCoreAsync(string? staging)
        {
            if (!await ConfigureSiteAsync(full, siteModeChannel, replaceLegacy && _legacySite, staging)) return false;
            await RefreshAsync();
            if (_portal != full || _publishedOrigin != address)
                throw new InvalidDataException("Сайт не подтверждён. Проверьте состояние.");
            if (managed)
            {
                _operation.Text = channelChanged
                    ? "Настройки сайта применены. Канал не изменён: смена канала выполняется публикацией выпуска или переключением источника на вкладке «Обновления»."
                    : "Настройки сайта применены. Публикация не выполнялась.";
            }
            else
            {
                if (local && staging != null)
                {
                    // MIGA-11 R5: a successful folder Apply consumes the selected pair just like
                    // PublishSourceAsync; the next Apply must not reuse the already published files.
                    _files = null;
                    _folderDetails.Text = "";
                }
                _operation.Text = _release != null
                    ? (local && staging != null
                        ? $"Сайт настроен, выпуск {_release} опубликован из папки."
                        : $"Сайт настроен, выпуск {_release} опубликован.")
                    : (local
                        ? "Сайт настроен. Проверьте публикацию из папки на вкладке «Обновления»."
                        : "Сайт настроен. Проверьте выпуск на вкладке «Обновления».");
            }
            return true;
        }
        if (!managed && local && pair is { } files)
            await WithStagedPairAsync(files, ApplyCoreAsync);
        else
            await ApplyCoreAsync(null);
    }

    /// <summary>
    /// MIGA-11 B2/N5: explicit «Опубликовать с GitHub…» button on the «Обновления» tab. A
    /// confirmation naming the address, type and channel is mandatory before publishing.
    /// </summary>
    private async Task PublishGitHubAsync()
    {
        ReadPublicationSource();
        var address = _origin;
        var channel = _channel.SelectedItem as string ?? "stable";
        var type = _siteType.SelectedIndex == 1 ? "Полный портал" : "Лёгкий сайт";
        var siteAddress = _siteUrl.Length > 0 ? _siteUrl : address + "/";
        if (!Confirm("Опубликовать выпуск с GitHub?",
                "MIGA проверит подпись и целостность последнего подписанного выпуска GitHub, загрузит и опубликует его на сайте.\n\n" +
                $"Адрес сайта: {siteAddress}\nТип сайта: {type}\nКанал: {channel}\n\n" +
                "Ошибка сохранит текущую публикацию. Адрес, тип, канал, настройки и VPN не изменятся.",
                "Опубликовать", defaultAccept: false))
        {
            _operation.Text = "Публикация отменена.";
            return;
        }
        await PublishSourceAsync(githubConfirmed: true);
    }

    private async Task PublishSourceAsync(bool githubConfirmed = false)
    {
        var local = _local.IsChecked == true;
        var pair = local ? _files : null;
        if (local && pair == null) throw new InvalidOperationException("Выберите папку с MSI и APK.");
        ReadPublicationSource();
        var address = _origin;
        var channel = _channel.SelectedItem as string ?? "stable";
        var full = _siteType.SelectedIndex == 1;
        var replaceLegacy = _legacySite || !_setupV2;
        await EnsureComponentSupportAsync();
        var publicationConfirmed = githubConfirmed;

        async Task<bool> PublishAsync(string? staging)
        {
            if (_legacySite || _publishedOrigin.Length == 0 || _portal != full || !_configured)
            {
                var managed = _configured && !_legacySite && _publishedOrigin.Length > 0;
                if (!managed && !publicationConfirmed)
                {
                    // The confirmation must precede ConfigureSiteAsync because its site-mode
                    // call may publish on a new/legacy site.
                    if (!ConfirmSiteModePublication(address, full, channel, local))
                    {
                        _operation.Text = "Публикация отменена. Сервер не изменён.";
                        return false;
                    }
                    publicationConfirmed = true;
                }
                if (!await ConfigureSiteAsync(full, channel, replaceLegacy && _legacySite, staging,
                        publicationConfirmed: true))
                    return false;
                await RefreshAsync();
                if (_portal != full || _publishedOrigin != address)
                    throw new InvalidDataException("Сайт не подтверждён. Проверьте состояние.");
            }
            if (!publicationConfirmed)
            {
                if (local)
                {
                    if (!Confirm("Опубликовать выпуск из папки?",
                            $"MIGA проверит подпись и опубликует подготовленный выпуск из папки (MSI и APK) на {address}/.\n\n" +
                            $"Канал: {channel}\n\n" +
                            "Ошибка сохранит текущую публикацию. Адрес, тип, канал, настройки и VPN не изменятся.",
                            "Опубликовать", defaultAccept: false))
                    {
                        _operation.Text = "Публикация отменена.";
                        return false;
                    }
                }
                else
                {
                    // Any other path that reaches GitHub publication (for example «Создать/Заменить
                    // сайт MIGA» in the summary) still needs an explicit publication confirmation.
                    var confirmType = _portal ? "Полный портал" : "Лёгкий сайт";
                    var confirmAddress = _siteUrl.Length > 0 ? _siteUrl : address + "/";
                    if (!Confirm("Опубликовать выпуск с GitHub?",
                            "MIGA проверит подпись и целостность последнего подписанного выпуска GitHub, загрузит и опубликует его на сайте.\n\n" +
                            $"Адрес сайта: {confirmAddress}\nТип сайта: {confirmType}\nКанал: {channel}\n\n" +
                            "Ошибка сохранит текущую публикацию. Адрес, тип, канал, настройки и VPN не изменятся.",
                            "Опубликовать", defaultAccept: false))
                    {
                        _operation.Text = "Публикация отменена.";
                        return false;
                    }
                }
                publicationConfirmed = true;
            }
            _operation.Text = local ? "Проверяем подписи и публикуем обе сборки…" :
                "Получаем выпуск Nspection/miga на GitHub и проверяем подписи…";
            var folder = staging == null ? "" : $" --folder {Quote(staging)}";
            using var result = await ExecuteMirrorAsync($"github --origin {Quote(address)} --channel {channel}{folder} --json", MergeTimeout);
            await RefreshAsync();
            return true;
        }

        var proceed = pair is { } files
            ? await WithStagedPairAsync(files, PublishAsync)
            : await PublishAsync(null);
        if (!proceed) return;
        if (!_configured || !_enabled || _publishedOrigin != address || _release == null ||
            (local ? !_folderActive : !_githubActive) || _publishedChannel != channel)
            throw new InvalidDataException("Публикация не подтверждена. Проверьте состояние сайта и журнал.");
        _files = null;
        _folderDetails.Text = "";
        _operation.Text = $"Опубликована версия {_release}. " + _https.Text;
    }

    private async Task<bool> WithStagedPairAsync((string Windows, string Android) files, Func<string, Task<bool>> publish)
    {
        var staging = "/var/lib/miga-mirror/staging/" + Guid.NewGuid().ToString("N");
        var token = _waiting!.Token;
        token.ThrowIfCancellationRequested();
        await _ssh.ExecuteCheckedAsync($"mkdir -m 700 -p -- {staging}", ActionTimeout);
        try
        {
            foreach (var (path, name) in new[] { (files.Windows, "MIGA.msi"), (files.Android, "MIGA.apk") })
            {
                token.ThrowIfCancellationRequested();
                _operation.Text = "Загружаем " + Path.GetFileName(path) + "…";
                await _ssh.UploadFileAsync(path, staging + "/" + name);
            }
            token.ThrowIfCancellationRequested();
            _operation.Text = "Проверяем подписи и публикуем обе сборки…";
            return await publish(staging);
        }
        finally
        {
            try { await _ssh.ExecuteCheckedAsync($"rm -f -- {staging}/MIGA.msi {staging}/MIGA.apk && rmdir -- {staging}", StatusTimeout); }
            catch { /* A disconnected SSH session must not hide the publication result. */ }
        }
    }

}
