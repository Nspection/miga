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

    private bool CanCheckSiteUpdate =>
        _verified && _configured && !_legacySite && !_componentsOutdated &&
        _origin.Length > 0 && !_closed;

    private SiteUpdatePresentation CurrentSiteUpdatePresentation()
    {
        if (!_verified) return SiteUpdatePresentation.Hidden;
        if (_componentsOutdated)
            return SiteUpdateTexts.Components(_moduleRevision, _portalSchema, _portalSchemaRequired);
        if (!_configured || _legacySite) return SiteUpdatePresentation.Hidden;
        if (_siteUpdateCheckPending)
            return SiteUpdateTexts.Checking(_release, _publishedChannel);
        if (_siteUpdateCheck != null)
            return SiteUpdateTexts.Describe(_siteUpdateCheck, _release, _publishedChannel, _enabled);
        return SiteUpdatePresentation.Hidden;
    }

    private void UpdateSiteBanner()
    {
        var presentation = CurrentSiteUpdatePresentation();
        _summaryBanner.Apply(presentation);
        _updatesBanner.Apply(presentation);
    }

    private void UpdateComponentsText()
    {
        if (_componentsOutdated)
        {
            _componentsText.Text =
                $"Модуль сайта {_moduleRevision ?? "неизвестно"} · схема портала " +
                $"{_portalSchema?.ToString() ?? "неизвестна"} (нужна {_portalSchemaRequired ?? 7}) · " +
                $"выпуск {_release ?? "не опубликован"}";
            _updateComponents.Content = "Обновить компоненты";
        }
        else
        {
            var schema = _portal
                ? (_portalSchema?.ToString() ?? "неизвестна")
                : "не требуется для лёгкого сайта";
            _componentsText.Text = _configured
                ? $"Модуль сайта {_moduleRevision ?? "неизвестно"} · схема портала {schema} · " +
                  $"выпуск {_release ?? "не опубликован"}"
                : "Сайт ещё не настроен.";
            _updateComponents.Content = "Проверить компоненты";
        }
        if (_runtimeError is { Length: > 0 } runtimeError)
        {
            _runtimeErrorText.Text = RuntimeErrorText(runtimeError);
            _runtimeErrorText.Visibility = Visibility.Visible;
        }
        else
        {
            _runtimeErrorText.Text = "";
            _runtimeErrorText.Visibility = Visibility.Collapsed;
        }
    }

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

    private void QueueSiteUpdateCheck(bool manual = false)
    {
        if (!CanCheckSiteUpdate)
        {
            _siteUpdateCheckPending = false;
            UpdateSiteBanner();
            return;
        }
        _siteUpdateCheckGeneration++;
        var generation = _siteUpdateCheckGeneration;
        _siteUpdateCheckCancellation?.Cancel();
        _siteUpdateCheckCancellation?.Dispose();
        _siteUpdateCheckCancellation = new CancellationTokenSource();
        var token = _siteUpdateCheckCancellation.Token;
        _siteUpdateCheck = null;
        _siteUpdateCheckPending = true;
        if (manual) _operation.Text = "Проверяем доступный выпуск…";
        UpdateSiteBanner();
        UpdateControls();
        _ = RunSiteUpdateCheckAsync(generation, token, manual);
    }

    private async Task RunSiteUpdateCheckAsync(int generation, CancellationToken token, bool manual)
    {
        SiteUpdateCheck result;
        try
        {
            result = await FetchSiteUpdateCheckAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            result = SiteUpdateCheck.Error("check_failed", error.Message);
        }
        if (_closed || generation != _siteUpdateCheckGeneration || token.IsCancellationRequested) return;
        _siteUpdateCheckPending = false;
        _siteUpdateCheck = result;
        UpdateSiteBanner();
        UpdateControls();
        if (manual)
        {
            var presentation = CurrentSiteUpdatePresentation();
            _operation.Text = presentation.Kind == SiteBannerKind.Hidden
                ? "Проверка завершена."
                : presentation.Title;
        }
    }

    private async Task<SiteUpdateCheck> FetchSiteUpdateCheckAsync(CancellationToken token)
    {
        var command = $"site-update-check --origin {Quote(_origin)} --channel {Quote(_publishedChannel)} --json";
        try
        {
            using var document = await ExecuteMirrorAsync(command, StatusTimeout, token);
            return SiteUpdateCheck.Parse(document.RootElement);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SshCommandFailure failure)
        {
            return SiteUpdateCheck.Error(failure.ServerErrorCode ?? "check_failed");
        }
        catch (InvalidOperationException error)
        {
            return SiteUpdateCheck.Error("check_failed", error.Message);
        }
        catch (Exception error) when (error is IOException or JsonException or TimeoutException or InvalidDataException)
        {
            return SiteUpdateCheck.Error("check_failed", error.Message);
        }
    }

    private async Task RunBannerActionAsync(SiteUpdatePresentation presentation)
    {
        if (_busy) return;
        switch (presentation.Action)
        {
            case SiteBannerAction.RetryCheck:
                QueueSiteUpdateCheck(manual: true);
                break;
            case SiteBannerAction.UpdateSite:
                await RunAsync("Обновляем сайт…", UpdateSiteAsync);
                break;
            case SiteBannerAction.UpdateComponents:
                await RunAsync("Обновляем компоненты сайта…", UpdateComponentsAsync);
                break;
        }
    }

    private async Task UpdateComponentsAsync()
    {
        if (!Confirm("Обновить компоненты сайта?",
                "MIGA обновит модуль сайта и портал до схемы 7. Пользователи, 2FA, списки, статистика импортов, адрес, канал и настройки сохранятся. " +
                "Владелец и пароль не изменятся, повторный диалог владельца не появится.\n\n" +
                "VPN не перезапустится. Сначала создаётся резервная копия базы; при ошибке миграции она восстанавливается.",
                "Обновить компоненты", defaultAccept: false)) return;
        var origin = _origin;
        var full = _portal;
        var channel = _publishedChannel;
        var configured = _configured;
        _suppressSiteUpdateCheck = true;
        try
        {
            await InstallMirrorAsync();
            if (configured && !_legacySite && _publishedOrigin.Length > 0 && origin.Length > 0)
            {
                var mode = full ? "full" : "light";
                _operation.Text = "Применяем настройки сайта и мигрируем портал…";
                using var response = await WithOwnerAsync(
                    $"site-mode --origin {Quote(origin)} --mode {mode} --channel {channel} --json",
                    null, MergeTimeout);
                if (Text(response.RootElement, "mode") != mode)
                    throw new InvalidDataException(
                        "Режим не подтверждён. Обновите состояние сайта перед повтором.");
            }
        }
        finally
        {
            _suppressSiteUpdateCheck = false;
        }
        await RefreshAsync();
        _operation.Text = "Компоненты сайта обновлены.";
    }

    private async Task UpdateSiteAsync()
    {
        if (_componentsOutdated)
        {
            await UpdateComponentsAsync();
            return;
        }
        var check = _siteUpdateCheck;
        if (check == null || check.State is not ("update_available" or "not_published") ||
            string.IsNullOrWhiteSpace(check.Latest?.Release))
        {
            QueueSiteUpdateCheck(manual: true);
            return;
        }
        var origin = _origin;
        var channel = check.Channel is "qa" or "stable" ? check.Channel : _publishedChannel;
        var latest = check.Latest!.Release!;
        var latestChannel = check.Latest.Channel ?? channel;
        var published = check.Published?.Release ?? _release;
        var expectedManifest = check.Published?.ManifestSha256 ?? "";
        var type = _portal ? "Полный портал" : "Лёгкий сайт";
        var current = string.IsNullOrWhiteSpace(published) ? "нет публикации" : published;
        var message =
            "MIGA проверит подпись и целостность выпуска, загрузит и опубликует его на сайте. " +
            "Это действие выполняется только после вашего подтверждения.\n\n" +
            (!_enabled ? "Сайт отключён: обновление сохранит отключённое состояние.\n\n" : "") +
            $"Адрес сайта: {origin}/\nТип сайта: {type}\nКанал: {channel}\n" +
            $"Версия: {current} → {latest} ({latestChannel})\n\n" +
            "Ошибка сохранит текущую публикацию. Адрес, тип, канал, настройки и VPN не изменятся.";
        if (!Confirm("Обновить сайт?", message, "Обновить сайт", defaultAccept: false)) return;
        ResetChecklist("Проверяем подписанный выпуск", "Проверяем подпись и SHA-256 файлов",
            "Загружаем и публикуем на VPS", "Проверяем страницу и ссылки на MSI/APK");
        SetChecklist(0, "⟳");
        _operation.Text = $"Проверяем подписанный выпуск {latest}…";
        try
        {
            var expected = string.IsNullOrWhiteSpace(published)
                ? ""
                : $" --expected-release {Quote(published)} --expected-manifest-sha256 {Quote(expectedManifest)}";
            if (check.Latest.SupportsTargetHash)
            {
                if (string.IsNullOrWhiteSpace(check.Latest.ManifestSha256))
                    throw new InvalidDataException("Не получена контрольная сумма выпуска");
                expected += $" --target-manifest-sha256 {Quote(check.Latest.ManifestSha256)}";
            }
            var upToDate = false;
            var release = latest;
            using (var document = await ExecuteMirrorAsync(
                       $"site-update --origin {Quote(origin)} --channel {Quote(channel)}{expected} --json",
                       MergeTimeout))
            {
                var root = document.RootElement;
                upToDate = Flag(root, "up_to_date");
                release = Text(root, "release") ?? latest;
            }
            SetChecklist(0, "✓");
            SetChecklist(1, "✓");
            SetChecklist(2, "✓");
            SetChecklist(3, "✓");
            try { await RefreshAsync(); }
            catch (Exception)
            {
                // The server confirmed the publication; a failed status refresh must not turn it into an error.
            }
            _operation.Text = upToDate
                ? $"Сайт уже актуален: опубликована {release}."
                : $"Сайт обновлён до {release}.";
        }
        catch (Exception error)
        {
            for (var index = 0; index < _checklistSteps.Count; index++)
                if (_checklistSteps[index].Status == "⟳") SetChecklist(index, "!");
            var reason = error switch
            {
                SshCommandFailure { ServerErrorCode: { } code } => SiteUpdateTexts.Reason(code),
                InvalidDataException or InvalidOperationException => error.Message,
                OperationCanceledException => "операция отменена",
                _ => SiteUpdateTexts.Reason(null),
            };
            var errorText = $"Не удалось обновить сайт: {reason}. Проверьте состояние сайта и журнал перед повтором.";
            try { await RefreshAsync(); }
            catch (Exception) { /* Keep the original update error. */ }
            throw new InvalidOperationException(errorText);
        }
    }
}
