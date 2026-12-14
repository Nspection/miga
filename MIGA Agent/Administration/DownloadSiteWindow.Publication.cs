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
        if (_pending != null && _portal && _pending.RequestId == Text(root, "owner_request_id"))
            ShowOwner(_pending);
        _verified = true;
    }

    private static SiteOwner NewOwner(string? login = null) => new(
        login ?? "owner-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5)),
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)),
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));

    private void ShowOwner(SiteOwner owner)
    {
        _pending = null;
        _ownerLogin.Text = owner.Login;
        _secret = owner.Password;
        RevealSecret(false);
        _ownerInfo.Visibility = Visibility.Visible;
        Dispatcher.InvokeAsync(() => _ownerInfo.BringIntoView());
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
        if (!Confirm("Сбросить пароль владельца?",
            $"Сайт {_publishedOrigin}. Логин владельца — {login}. Прежний пароль перестанет действовать. Сохраните новый пароль до закрытия окна.",
            "Сбросить пароль"))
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

    private async Task RemoveSiteAsync()
    {
        var origin = _publishedOrigin;
        if (origin.Length == 0) throw new InvalidOperationException("Сначала проверьте адрес сайта.");
        var input = new TextBox();
        var remove = RemovalButton("Удалить сайт");
        remove.IsEnabled = false;
        var cancel = ActionButton("Отмена");
        cancel.IsCancel = cancel.IsDefault = true;
        var dialog = new Window
        {
            Title = "Удалить сайт?", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 480, SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    Paragraph("Загрузки, каталог и обновления станут недоступны. Данные сайта будут архивированы на VPS. VPN продолжит работать."),
                    new Label { Target = input, Content = "Введите адрес для подтверждения" },
                    Paragraph(origin, 15), input, new WrapPanel { Children = { cancel, remove } }
                }
            }
        };
        input.TextChanged += (_, _) => remove.IsEnabled = input.Text.Trim() == origin;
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

    private async Task CheckReleaseAsync()
    {
        if (_githubActive && _enabled)
        {
            var channel = _publishedChannel;
            var address = _publishedOrigin;
            using var sync = await ExecuteMirrorAsync("github --scheduled --json", MergeTimeout);
            await RefreshAsync();
            if (Flag(sync.RootElement, "skipped") || !_githubActive || !_enabled || _release == null ||
                channel != _publishedChannel || address != _publishedOrigin || _release != Text(sync.RootElement, "release"))
                throw new InvalidDataException("Состояние сайта изменилось. Проверьте источник и версию.");
            _operation.Text = Flag(sync.RootElement, "up_to_date")
                ? $"На сайте актуальная версия {_release}."
                : $"Сайт обновлён до версии {_release}. " + _https.Text;
            return;
        }
        var origin = _simple.Visibility == Visibility.Visible ? _origin : SuggestedOrigin(_siteOrigin.Text, "");
        if (origin.Length == 0) throw new InvalidOperationException("Укажите адрес сайта.");
        using var check = await ExecuteMirrorAsync($"github --origin {Quote(origin)} --channel {_channel.SelectedItem} --check-only --json", ActionTimeout);
        var version = Text(check.RootElement, "release") ?? throw new InvalidDataException(MirrorErrors["github_release_missing"]);
        _operation.Text = version == _release ? $"На сайте актуальная версия {version}." :
            $"Доступна версия {version}. Публикация не изменена.";
    }

    private async Task PublishSourceAsync()
    {
        var local = _local.IsChecked == true;
        var pair = local ? _files : null;
        if (local && pair == null) throw new InvalidOperationException("Выберите папку с MSI и APK.");
        ReadPublicationSource();
        var address = _origin;
        var channel = _channel.SelectedItem as string ?? "stable";
        var full = _siteType.SelectedIndex == 1;
        var replaceLegacy = _legacySite || !_setupV2;
        if (!_setupV2)
        {
            await InstallMirrorAsync();
            _siteOrigin.Text = address;
            ReadPublicationSource();
            _channel.SelectedItem = channel;
            _siteType.SelectedIndex = full ? 1 : 0;
            _local.IsChecked = local;
            _automatic.IsChecked = !local;
        }
        async Task PublishAsync(string? staging)
        {
            bool first = !_configured;
            if (_legacySite || _publishedOrigin.Length == 0 || _portal != full || !_configured)
            {
                await ConfigureSiteAsync(full, channel, replaceLegacy && _legacySite, staging);
                await RefreshAsync();
                if (_portal != full || _publishedOrigin != address)
                    throw new InvalidDataException("Сайт не подтверждён. Проверьте состояние.");
                if (first && _configured && _enabled && _release != null && _publishedChannel == channel &&
                    (local ? _folderActive : _githubActive)) return;
            }
            _operation.Text = local ? "Проверяем подписи и публикуем обе сборки…" :
                "Получаем выпуск Nspection/miga на GitHub и проверяем подписи…";
            var folder = staging == null ? "" : $" --folder {Quote(staging)}";
            using var result = await ExecuteMirrorAsync($"github --origin {Quote(address)} --channel {channel}{folder} --json", MergeTimeout);
            await RefreshAsync();
        }

        if (pair is { } files) await WithStagedPairAsync(files, PublishAsync);
        else await PublishAsync(null);
        if (!_configured || !_enabled || _publishedOrigin != address || _release == null || (local ? !_folderActive : !_githubActive) || _publishedChannel != channel)
            throw new InvalidDataException("Публикация не подтверждена. Проверьте состояние сайта и журнал.");
        _files = null;
        _folderDetails.Text = "";
        _operation.Text = $"Опубликована версия {_release}. " + _https.Text;
    }

    private async Task WithStagedPairAsync((string Windows, string Android) files, Func<string, Task> publish)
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
            await publish(staging);
        }
        finally
        {
            try { await _ssh.ExecuteCheckedAsync($"rm -f -- {staging}/MIGA.msi {staging}/MIGA.apk && rmdir -- {staging}", StatusTimeout); }
            catch { /* A disconnected SSH session must not hide the publication result. */ }
        }
    }
}
