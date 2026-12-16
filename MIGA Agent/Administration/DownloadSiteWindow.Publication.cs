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
        var links = SiteLinks.Resolve(root, _origin, _release == null ? _sourceChannel : _publishedChannel, _portal);
        _siteUrl = links.SiteUrl;
        _loginUrl = links.LoginUrl;
        _downloadUrl = links.DownloadUrl;
        _updateUrl = links.UpdateUrl;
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
        _releaseOnly = Flag(root, "release_only_supported");
        _serverCheck = DateTimeOffset.TryParse(Text(root, "checked_at"), out var stamp)
            ? $"Проверка на сервере · {stamp.ToLocalTime():dd.MM.yyyy HH:mm:ss}" +
              (Text(root, "last_error") is { Length: > 0 } code ? " · " + SiteUpdateTexts.Reason(code) : "")
            : null;
        _verified = true;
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

    private async Task<JsonDocument> WithOwnerAsync(string[] command, SiteOwner? owner, TimeSpan timeout)
    {
        _waiting!.Token.ThrowIfCancellationRequested();
        EnsureCurrent();
        var data = owner == null ? JsonSerializer.SerializeToUtf8Bytes(new { }) :
            JsonSerializer.SerializeToUtf8Bytes(new { login = owner.Login, password = owner.Password, owner_request_id = owner.RequestId });
        if (owner != null) _pending = owner;
        try
        {
            var response = _transfer != null
                ? await _transfer.ExecuteAsync(command, owner == null ? null : data, [], timeout, _waiting.Token)
                : JsonDocument.Parse(await Ssh.ExecuteWithInputAsync($"{Module} {SshArguments(command)}", data, timeout, _waiting.Token));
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
        if (!_setupV2) throw new InvalidOperationException("Сначала обновите сайт.");
        using var info = await ExecuteMirrorAsync(["site-owner", "--json"], StatusTimeout);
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
        using var response = await WithOwnerAsync(["site-owner", "--reset", "--json"], owner, ActionTimeout);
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
            using var info = await ExecuteMirrorAsync(["site-owner", "--json"], StatusTimeout);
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
            Title = "Удалить сайт?", Owner = DialogOwner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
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
        using var result = await ExecuteMirrorAsync(["site-remove", "--origin", origin, "--json"], ActionTimeout);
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

    private async Task SaveSourceAsync()
    {
        if (!Compatible || _baseline == null) return;
        var draft = CurrentDraft;
        var source = draft.Folder ? "folder" : "github";
        var channel = (string)_channel.SelectedItem;
        if (!Confirm("Сохранить настройки релизов?", channel + " · " +
            (draft.Folder ? "Из папки, без автопубликации" : "GitHub, автопубликация раз в час"), "Сохранить"))
        {
            _operation.Text = "Изменения не сохранены.";
            return;
        }
        using var response = await ExecuteMirrorAsync(
            ["site-source", "--source", source, "--channel", channel, "--origin", _publishedOrigin, "--json"], ActionTimeout);
        await RefreshAsync();
        if (_sourceChannel != channel || _folderActive != draft.Folder || _githubActive == draft.Folder)
            throw new InvalidDataException("Источник и канал не подтверждены. Проверьте состояние сайта.");
        await OpeningCheckAsync();
        _operation.Text = "Источник и канал сохранены.";
    }

    private async Task ApplySiteSettingsAsync()
    {
        ReadPublicationSource();
        var draft = CurrentDraft;
        var address = _origin;
        var initial = !_configured || _legacySite;
        var channel = (string)_channel.SelectedItem;
        var source = draft.Folder ? "folder" : "github";
        if (!initial && !Compatible)
            throw new InvalidOperationException("Сначала проверьте состояние и обновите модуль сайта.");
        if (!Confirm("Применить настройки сайта?",
            $"{address} · {channel.ToUpperInvariant()} · {(draft.Folder ? "Папка" : "GitHub")}\n" +
            (_legacySite ? "Прежний сайт будет заменён. " : "") +
            "Выпуски сейчас не публикуются. VPN не перезапускается.", "Применить"))
        {
            _operation.Text = "Настройка отменена.";
            return;
        }
        if (initial && !_releaseOnly)
        {
            if (_moduleRevision != null && (!Version.TryParse(_moduleRevision, out var server) || _bundle == null || server >= _bundle))
                throw new InvalidOperationException("Проверьте версию комплекта сайта.");
            await InstallMirrorAsync();
            if (_configured && !_legacySite || !_releaseOnly) throw new InvalidOperationException("Проверьте состояние сайта.");
            _origin = address;
        }
        if (initial || _portal != (draft.Type == 1))
        {
            if (!await ConfigureSiteAsync(draft.Type == 1, channel, _legacySite, source)) return;
        }
        else if (channel != _sourceChannel || draft.Folder != _folderActive)
        {
            using var response = await ExecuteMirrorAsync(
                ["site-source", "--source", source, "--channel", channel, "--origin", address, "--json"], ActionTimeout);
        }
        var before = _baseline;
        _baseline = null;
        try { await RefreshAsync(); }
        catch
        {
            _baseline = before;
            draft.Restore(this);
            throw;
        }
        if (_publishedOrigin != address || _portal != (draft.Type == 1) || _sourceChannel != channel || _folderActive != draft.Folder)
            throw new InvalidDataException("Настройки не подтверждены. Проверьте состояние сайта.");
        if (initial)
        {
            _advanced.Visibility = Visibility.Collapsed;
            _simple.Visibility = Visibility.Visible;
        }
        await OpeningCheckAsync();
        _operation.Text = "Настройки применены.";
    }

    private async Task<bool> WithStagedPairAsync((string Windows, string Android) files, Func<string?, Task<bool>> publish)
    {
        var directory = Path.GetDirectoryName(files.Windows)!;
        var manifest = Path.Combine(directory, $"manifest-{_sourceChannel}.json");
        if (!File.Exists(manifest)) manifest = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifest) || File.GetAttributes(manifest).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Добавьте подписанный manifest.json к MSI и APK.");
        var uploads = new List<(string,string)> { (files.Windows, "MIGA.msi"), (files.Android, "MIGA.apk"), (manifest,"manifest.json") };
        foreach (var patch in Directory.EnumerateFiles(directory, "*.msp"))
        {
            var name = Path.GetFileName(patch);
            if (File.GetAttributes(patch).HasFlag(FileAttributes.ReparsePoint) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                throw new InvalidDataException("Недопустимое имя MSP.");
            uploads.Add((patch, name));
        }
        if (_transfer != null)
        {
            _transferFiles = uploads;
            try { return await publish(null); }
            finally { _transferFiles = null; }
        }
        EnsureCurrent();
        var staging = "/var/lib/miga-mirror/staging/" + Guid.NewGuid().ToString("N");
        var token = _waiting!.Token;
        token.ThrowIfCancellationRequested();
        await Ssh.ExecuteCheckedAsync($"mkdir -m 700 -p -- {staging}", ActionTimeout);
        try
        {
            foreach (var (path, name) in uploads)
            {
                token.ThrowIfCancellationRequested();
                _operation.Text = "Загружаем " + Path.GetFileName(path) + "…";
                EnsureCurrent();
                await Ssh.UploadFileAsync(path, staging + "/" + name);
            }
            token.ThrowIfCancellationRequested();
            _operation.Text = "Проверяем подписи и целостность комплекта…";
            return await publish(staging);
        }
        finally
        {
            var paths = string.Join(" ", uploads.Select(file => Quote(staging + "/" + file.Item2)));
            try { await Ssh.ExecuteCheckedAsync($"rm -f -- {paths} && rmdir -- {staging}", StatusTimeout); }
            catch { /* A disconnected SSH session must not hide the publication result. */ }
        }
    }

}
