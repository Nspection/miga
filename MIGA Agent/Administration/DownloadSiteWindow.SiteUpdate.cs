using System.IO;
using System.Text.Json;
using System.Windows;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

internal sealed partial class DownloadSiteWindow
{
    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number)
            ? number
            : null;

    private static string RuntimeErrorText(string code) => code switch
    {
        "restart_failed" =>
            "Компоненты сайта обновлены, но служба сайта не перезапущена (restart_failed): " +
            "возможна старая CSP/скрипт. Проверьте miga-site.service и повторите обновление компонентов.",
        "site_permissions_invalid" =>
            "Компоненты сайта обновлены, но права службы сайта не подготовлены (site_permissions_invalid): " +
            "возможна старая CSP/скрипт. Проверьте права и повторите обновление компонентов.",
        _ =>
            $"Компоненты сайта обновлены, но служба сайта не перезапущена ({code}): " +
            "возможна старая CSP/скрипт. Проверьте miga-site.service и повторите обновление компонентов.",
    };

    private bool _releaseOnly, _comparisonValid, _siteUpdated, _checking;
    private Version? _bundle;
    private string? _serverCheck, _checked, _publishedResult, _siteError, _failure;
    private bool Compatible => _configured && _verified && !_legacySite && !_componentsOutdated && _releaseOnly && _publishedOrigin.Length > 0;
    private Version? Installed => _comparisonValid && Version.TryParse(_moduleRevision, out var v) ? v : null;
    private bool Upgrade => _configured && Installed != null && _bundle != null && Installed < _bundle;
    private SitePublication? Target => _siteUpdateCheck?.State is "update_available" or "not_published"
        && _siteUpdateCheck.Latest is { Release.Length: > 0, ManifestSha256.Length: > 0 } latest ? latest : null;

    private void ClearRelease()
    {
        _siteUpdateCheck = null;
        _checked = _publishedResult = _failure = null;
        _files = null;
        _folderDetails.Text = "";
    }

    private void RenderUpdates()
    {
        var active = Compatible && (_githubActive || _folderActive);
        _independent.Visibility = Show(active && Upgrade && Target != null);
        _saveFirst.Visibility = Show(!active || Dirty);
        _releaseHome.Schedule.Text = _tabSchedule.Text = _folderActive ? "Ручная публикация из папки. Автопубликация отключена."
            : !_enabled ? "Пока сайт отключён, автопубликация не работает."
            : "Сервер проверяет GitHub и публикует новые релизы раз в час. Ручная проверка и публикация не меняют расписание.";
        _releaseHome.Schedule.Visibility = Show(active);
        _tabSchedule.Visibility = Show(active && !Dirty);
        RenderRelease(_releaseHome, active && _enabled);
        _homeUpdates.Visibility = Show(_configured && !_legacySite && (!active || !_enabled));
        _homeUpdatesTitle.Text = !_enabled ? "Сайт отключён" : "Публикация недоступна";
        _homeUpdatesHint.Text = !_enabled ? "Скачивание и автоматические проверки приостановлены."
            : "Проверьте модуль сайта и источник обновлений.";
        RenderRelease(_releaseTab, active && !Dirty);
        RenderSite(_siteHome, false);
        RenderSite(_siteTab, true);
        var schema = !_portal ? "Для лёгкого сайта схема не требуется." : _portalSchema == null ? "Версия схемы неизвестна."
            : $"Схема {_portalSchema}. Версии модуля могут отличаться при одной схеме.";
        var source = _folderActive ? "Папка" : _githubActive ? "GitHub Releases · Nspection/miga" : "не задан";
        _details.Text = _moreText.Text =
            $"Источник релизов · {source}\nПоставка сайта — модуль и портал. На сервере · {Installed?.ToString() ?? "неизвестна"}, " +
            $"в установленном MSI · {_bundle?.ToString() ?? "неизвестна"}.\nСхема определяет совместимость данных. {schema}\n" +
            $"Локальный клиент · {typeof(DownloadSiteWindow).Assembly.GetName().Version?.ToString(3)}. Проверка состояния ничего не публикует." +
            (_serverCheck == null ? "" : "\n" + _serverCheck);
    }

    private void RenderRelease(Banner banner, bool visible)
    {
        banner.Root.Visibility = Show(visible);
        if (!visible) return;
        var target = Target?.Release;
        var channel = _sourceChannel.ToUpperInvariant();
        banner.Probe.Content = _folderActive ? "Загрузить MSI и APK" : "Проверить обновления";
        banner.Probe.Tag = target == null ? "primary" : null;
        banner.Action.Content = $"Опубликовать {target}";
        banner.Action.Visibility = Show(target != null);
        banner.Action.Tag = "primary";
        banner.Stamp.Text = _checked ?? "";
        banner.Stamp.Visibility = Show(_checked != null);
        if (_checking) banner.Set("Info", "Проверка обновлений", _folderActive ? "Проверяем файлы…" : $"Источник · GitHub, канал {channel}");
        else if (_failure != null) banner.Set("Bad", _failure, "Повторите проверку перед публикацией.");
        else if (_publishedResult != null) banner.Set("Ok", $"Опубликован {_publishedResult}", "Windows MSI и Android APK доступны для скачивания.");
        else if (target != null) banner.Set("New", _folderActive ? $"Комплект {target} проверен" : $"В GitHub появился релиз {target} · {channel}",
            (_release == null ? "Первая публикация. " : $"Опубликован {PublishedLabel}. ") + $"Доступен {target} для Windows и Android.");
        else if (_siteUpdateCheck?.State == "up_to_date") banner.Set("Ok", "Обновлений нет", $"Опубликован последний релиз {_release} · {channel}");
        else if (_siteUpdateCheck != null) banner.Set("Info","Выпуск не найден", $"В канале {channel} нет доступной подписанной версии.");
        else if (_folderActive) banner.Set("Info", "Релизы из папки", "Выберите папку с подписанным комплектом MSI и APK.");
        else banner.Set("Info", "Проверьте обновления", "Совместимость подтверждена. Проверьте наличие релиза в GitHub.");
    }

    private void RenderSite(Banner banner, bool full)
    {
        banner.Root.Visibility = Show(_configured);
        if (!_configured) return;
        banner.Action.Visibility = Show(Upgrade);
        banner.Action.Tag = !Compatible || Target == null || full ? "primary" : null;
        banner.Action.Content = "Обновить сайт";
        if (_siteError != null || _runtimeError != null)
            banner.Set("Bad", "Ошибка установки. Повторите попытку.", _siteError ?? RuntimeErrorText(_runtimeError!));
        else if (Upgrade) banner.Set("Info", "Доступно обновление сайта",
            (Compatible ? "" : "Для публикации релизов сначала обновите сайт. ") +
            $"Версия {Installed} → {_bundle}. Релизы не изменятся.");
        else if (Installed == null || _bundle == null || !Compatible)
            banner.Set("Info", Installed == null || _bundle == null ? "Версия сайта неизвестна" : "Проверьте состояние сайта",
                Compatible ? "Совместимость подтверждена. Релизы можно публиковать независимо от версии сайта. Нажмите «Проверить состояние», чтобы уточнить версию."
                    : "Совместимость не подтверждена. Публикация заблокирована. Нажмите «Проверить состояние».");
        else if (Installed > _bundle) banner.Set("Info", "На сервере более новая версия сайта", "Понижение версии отключено.");
        else if (!_folderActive && !_githubActive) banner.Set("Info","Выберите источник", "Откройте «Полная настройка…» → «Обновления».");
        else if (full || _siteUpdated) banner.Set("Ok", _siteUpdated ? "Сайт обновлён" : "Сайт актуален", $"Версия {Installed}. Опубликованные релизы сохранены.");
        else banner.Set("Ok", $"Модуль сайта · {Installed}", "Установлена актуальная версия");
    }

    private async Task OpeningCheckAsync()
    {
        if (_enabled && Compatible && _githubActive) await CheckReleasesAsync(false);
    }

    private async Task UpdateComponentsAsync()
    {
        if (!Upgrade) return;
        var old = _moduleRevision;
        var blocked = !Compatible;
        if (!Confirm($"Обновить сайт до версии {_bundle}?",
            $"{_siteUrl}\n\nМодуль и портал · {old} → {_bundle} из установленного MSI.\n\n" +
            "Настройки, опубликованные MSI и APK останутся без изменений. Служба VPN не перезапускается.", "Обновить"))
        {
            _operation.Text = "Обновление сайта отменено.";
            return;
        }
        _siteError = null;
        try
        {
            await InstallMirrorAsync(old);
            if (Installed != _bundle || _runtimeError != null) throw new InvalidDataException("Не удалось подтвердить обновление сайта.");
            _siteUpdated = true;
            _operation.Text = "";
        }
        catch
        {
            try { await RefreshAsync(); } catch { _comparisonValid = false; }
            _siteError = "Проверьте состояние сайта и журнал операций.";
            throw;
        }
        if (blocked) await OpeningCheckAsync();
    }

    private async Task CheckReleasesAsync(bool publish)
    {
        if (!Compatible || (!_githubActive && !_folderActive)) return;
        var target = Target;
        var previous = _siteUpdateCheck?.Published;
        if (publish && target == null) return;
        _checking = true;
        _failure = _publishedResult = null;
        _operation.Text = "";
        RenderUpdates();
        void Record(string result) => _checked = $"Последняя проверка · {DateTime.Now:HH:mm:ss} · {result}";
        async Task<bool> CheckAsync(string? staging)
        {
            string[] folder = staging == null ? [] : ["--folder", staging];
            string[] options = ["--origin", _publishedOrigin, "--channel", _sourceChannel, "--release-only", .. folder];
            bool fromFolder = staging != null || _transferFiles != null;
            using var check = await ExecuteMirrorAsync(["site-update-check", .. options, "--json"], fromFolder ? MergeTimeout : StatusTimeout);
            var response = SiteUpdateCheck.Parse(check.RootElement);
            if (response.State == "error") throw new InvalidDataException(SiteUpdateTexts.Reason(response.ErrorCode));
            if (response.Channel != _sourceChannel || response.Origin != _publishedOrigin)
                throw new InvalidDataException("Источник изменился. Проверьте состояние сайта.");
            _siteUpdateCheck = response;
            _checking = false;
            // A new source channel has no publication context yet. The previous
            // channel and its signed files are still served until the switch succeeds.
            if (response.Published is { Release.Length: > 0 } published)
            {
                if (published.Channel != null && published.Channel != _sourceChannel)
                    throw new InvalidDataException("Канал выпуска изменился. Проверьте состояние сайта.");
                if (_publishedChannel != _sourceChannel)
                    _updateUrl = $"{_publishedOrigin}/update/{_sourceChannel}/v2/manifest.json";
                _release = published.Release;
                _publishedChannel = _sourceChannel;
            }
            var latest = Target;
            Record(latest != null ? $"Найден релиз {latest.Release}" : response.State == "up_to_date" ? "Обновлений нет" : "Выпуск не найден");
            UpdateControls();
            _operation.Text = "";
            if (!publish || latest == null) return false;
            if (latest != target || previous != response.Published)
            {
                _operation.Text = "За время проверки выпуск изменился. Проверьте версию перед публикацией.";
                return false;
            }
            var version = latest.Release;
            var source = !fromFolder ? "с GitHub" : "из папки";
            if (!Confirm($"Опубликовать релиз {version} {source}?",
                $"{_siteUrl} · {_sourceChannel.ToUpperInvariant()}\n\nWindows MSI и Android APK · {(_release == null ? "" : PublishedLabel + " → ")}{version}\n\n" +
                "MIGA проверит подпись и целостность файлов. При ошибке текущая публикация сохранится.\n\n" +
                "Сайт, локальный клиент и VPN не изменятся.", $"Опубликовать {version}"))
            {
                _operation.Text = "Публикация отменена. Релизы не изменились.";
                return false;
            }
            string[] expected = [];
            if (previous != null)
            {
                if (string.IsNullOrWhiteSpace(previous.Release) || string.IsNullOrWhiteSpace(previous.ManifestSha256)) throw new InvalidDataException("Не подтверждён текущий манифест.");
                expected = ["--expected-release", previous.Release, "--expected-manifest-sha256", previous.ManifestSha256];
            }
            _operation.Text = "Загружаем MSI и APK, проверяем подпись и публикуем релиз…";
            using var result = await ExecuteMirrorAsync(["site-update", .. options, .. expected, "--target-manifest-sha256", latest.ManifestSha256!, "--json"], MergeTimeout);
            await RefreshAsync();
            if (_release != version || _publishedChannel != response.Channel || _sourceChannel != response.Channel)
                throw new InvalidDataException("Проверьте состояние сайта. Версия публикации не подтверждена.");
            ClearRelease();
            _publishedResult = _release;
            Record("Обновлений нет");
            return true;
        }
        try
        {
            if (!_folderActive) await CheckAsync(null);
            else if (_files is { } pair) await WithStagedPairAsync(pair, path => CheckAsync(path));
        }
        catch (Exception e)
        {
            _siteUpdateCheck = null;
            _failure = e switch
            {
                SshCommandFailure failure => SiteUpdateTexts.Reason(failure.ServerErrorCode),
                InvalidDataException or InvalidOperationException => e.Message,
                OperationCanceledException => "Ожидание отменено. Проверьте состояние сайта.",
                _ => "Не удалось проверить выпуск. Проверьте соединение и состояние сайта."
            };
            Record("Ошибка");
            _operation.Text = "";
        }
        finally { _checking = false; }
    }
}
