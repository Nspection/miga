using System.Text.Json;
using MIGA_Agent.Updater;

namespace MIGA_Agent.Views.Dialogs;

/// <summary>
/// MIGA-11 §2.1: addresses reported by the mirror module's status. New servers send
/// site_url/login_url/download_url; old modules omit them and the addresses are derived
/// from site_mode and origin. update_url keeps its previous meaning.
/// </summary>
internal sealed record SiteLinks(string SiteUrl, string LoginUrl, string DownloadUrl, string UpdateUrl, bool FullPortal)
{
    internal static SiteLinks Resolve(JsonElement root, string origin, string? channel, bool fallbackFullPortal)
    {
        var full = Text(root, "site_mode") switch
        {
            "full" => true,
            "light" => false,
            _ => fallbackFullPortal,
        };
        var baseOrigin = origin;
        if (Text(root, "origin") is { Length: > 0 } reported &&
            UpdateOrigin.TryNormalize(reported, out var normalized, out _))
            baseOrigin = normalized;

        // Old modules (before MIGA-11) always report site_url = origin + "/miga/", even for a
        // full portal. Only trust site_url for a full portal when the module also reports the
        // new address fields; otherwise derive the real portal root from origin + site_mode.
        var hasNewAddressFields = root.TryGetProperty("login_url", out _) ||
                                  root.TryGetProperty("download_url", out _);
        var reportedSite = Text(root, "site_url");
        var site = full && !hasNewAddressFields ? null : reportedSite;
        if (string.IsNullOrWhiteSpace(site) && baseOrigin.Length > 0)
            site = full ? baseOrigin + "/" : baseOrigin + "/miga/";

        var login = Text(root, "login_url");
        if (!full)
            login = "";
        else if (string.IsNullOrWhiteSpace(login) && baseOrigin.Length > 0)
            login = baseOrigin + "/?p=login";

        var download = Text(root, "download_url");
        if (string.IsNullOrWhiteSpace(download) && baseOrigin.Length > 0)
            download = full ? baseOrigin + "/?p=download" : baseOrigin + "/miga/";

        var update = Text(root, "update_url");
        if (string.IsNullOrWhiteSpace(update) && baseOrigin.Length > 0)
            update = baseOrigin + "/update/" + (channel is "qa" or "stable" ? channel : "stable") +
                     "/v2/manifest.json";

        return new SiteLinks(site ?? "", login ?? "", download ?? "", update ?? "", full);
    }

    internal static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

internal sealed record SitePublication(string? Release, string? Channel, long? Sequence, string? ManifestSha256,
    bool SupportsTargetHash = false);

/// <summary>
/// MIGA-11 §2.8: parsed response of the read-only <c>site-update-check</c> command and the
/// explicit <c>site-update</c> command. Errors are a distinct state and are never treated as
/// "up to date".
/// </summary>
internal sealed record SiteUpdateCheck(
    string State,
    SitePublication? Published,
    SitePublication? Latest,
    string? ErrorCode,
    string? Detail,
    string? Origin,
    string? Channel)
{
    internal static SiteUpdateCheck Error(string? code, string? detail = null) =>
        new("error", null, null, code ?? "check_failed", detail, null, null);

    internal static SiteUpdateCheck Parse(JsonElement root)
    {
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            return Error(SiteLinks.Text(root, "error"), SiteLinks.Text(root, "detail"));
        var state = SiteLinks.Text(root, "state");
        if (state is not ("update_available" or "up_to_date" or "not_published" or "no_release"))
            return Error(SiteLinks.Text(root, "error") ?? "invalid_response", SiteLinks.Text(root, "detail"));
        return new SiteUpdateCheck(
            state,
            ReadPublication(root, "published"),
            ReadPublication(root, "latest"),
            null,
            null,
            SiteLinks.Text(root, "origin"),
            SiteLinks.Text(root, "channel"));
    }

    private static SitePublication? ReadPublication(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        long? sequence = value.TryGetProperty("sequence", out var sequenceElement) &&
                         sequenceElement.TryGetInt64(out var number)
            ? number
            : null;
        var publication = new SitePublication(
            SiteLinks.Text(value, "release"),
            SiteLinks.Text(value, "channel"),
            sequence,
            SiteLinks.Text(value, "manifest_sha256"),
            value.TryGetProperty("supports_target_hash", out var support) && support.ValueKind == JsonValueKind.True);
        return publication.Release == null && publication.Channel == null &&
               publication.ManifestSha256 == null
            ? null
            : publication;
    }
}

internal enum SiteBannerKind
{
    Hidden,
    Neutral,
    Checking,
    Warning,
    Error,
    Success,
}

internal enum SiteBannerAction
{
    None,
    RetryCheck,
    UpdateSite,
    UpdateComponents,
}

internal sealed record SiteUpdatePresentation(
    SiteBannerKind Kind,
    string Title,
    string Text,
    SiteBannerAction Action = SiteBannerAction.None,
    string? ActionText = null,
    string? ActionSub = null)
{
    internal static readonly SiteUpdatePresentation Hidden = new(SiteBannerKind.Hidden, "", "");
}

internal static class SiteUpdateTexts
{
    internal static string Reason(string? code) => code switch
    {
        "github_unavailable" => "GitHub недоступен",
        "github_release_missing" => "подписанный выпуск не найден в GitHub",
        "signature_invalid" => "подпись выпуска не подтверждена",
        "manifest_expired" => "срок действия подписанного манифеста истёк",
        "manifest_not_yet" => "подписанный манифест ещё не вступил в силу",
        "manifest_channel_mismatch" => "манифест выпущен для другого канала",
        "github_channel_conflict" => "канал отличается от опубликованного",
        "not_configured" => "сайт загрузок не настроен",
        "site_not_configured" => "полный портал не настроен",
        "mirror_busy" => "другая операция с сайтом уже выполняется",
        "site_changed" => "состояние сайта изменилось",
        "portal_state_failed" => "не удалось сохранить состояние или страницу сайта (проверьте свободное место на диске и журнал VPS)",
        "owner_mismatch" => "владелец сайта изменился",
        "owner_invalid" => "некорректный логин или пароль владельца",
        "owner_taken" => "логин владельца уже занят",
        "owner_access_failed" => "не удалось определить владельца сайта",
        "site_root_required" => "нужен доступ root к серверу",
        "artifact_hash_mismatch" => "файл не совпадает с подписанным манифестом",
        "artifact_size_mismatch" => "размер файла не совпадает с подписанным манифестом",
        "site_bundle_signature_mismatch" => "подпись набора сайта не подтверждена",
        "site_bundle_origin_mismatch" => "набор сайта подписан для другого адреса",
        "site_bundle_channel_mismatch" => "набор сайта выпущен для другого канала",
        "site_bundle_manifest_hash_mismatch" => "манифест не совпадает с подписанным набором сайта",
        "site_bundle_sequence_mismatch" => "номер выпуска не совпадает с манифестом",
        "sequence_rolled_back" => "на сайте уже опубликован более новый выпуск",
        "upstream_unreachable" => "официальный сайт обновлений недоступен",
        "upstream_http_error" => "официальный сайт вернул ошибку",
        "staging_missing" => "папка публикации не найдена на VPS",
        _ => "проверка не удалась",
    };

    internal static SiteUpdatePresentation Checking(string? published, string channel)
    {
        var state = published is { Length: > 0 }
            ? $"Опубликована {published} (канал {channel})."
            : "На сайте пока нет опубликованного выпуска.";
        return new SiteUpdatePresentation(
            SiteBannerKind.Checking,
            "Проверяем доступный выпуск…",
            state + " Основные действия доступны.");
    }

    internal static SiteUpdatePresentation Components(
        string? moduleRevision,
        int? portalSchema,
        int? portalSchemaRequired)
    {
        var module = string.IsNullOrWhiteSpace(moduleRevision) ? "неизвестно" : moduleRevision;
        var schema = portalSchema?.ToString() ?? "неизвестна";
        var required = portalSchemaRequired?.ToString() ?? "7";
        return new SiteUpdatePresentation(
            SiteBannerKind.Warning,
            "Компоненты сайта устарели",
            $"Модуль сайта {module}, схема портала {schema}, нужна {required}. " +
            "Обновление сохранит пользователей, 2FA, списки и настройки; VPN не перезапустится.",
            SiteBannerAction.UpdateComponents,
            "Обновить компоненты сайта");
    }

    internal static SiteUpdatePresentation Describe(
        SiteUpdateCheck check,
        string? publishedFallback,
        string channel,
        bool enabled)
    {
        var published = check.Published?.Release ?? publishedFallback;
        var publishedChannel = check.Published?.Channel ?? check.Channel ?? channel;
        var latest = check.Latest?.Release;
        var latestChannel = check.Latest?.Channel ?? check.Channel ?? channel;
        var disabledWarning = enabled
            ? ""
            : " Сайт отключён: обновление сохранит отключённое состояние.";
        switch (check.State)
        {
            case "update_available":
            {
                var shown = string.IsNullOrWhiteSpace(published) ? "—" : published;
                var available = string.IsNullOrWhiteSpace(latest) ? "неизвестна" : latest;
                return new SiteUpdatePresentation(
                    SiteBannerKind.Warning,
                    $"Сайт устарел: опубликована {shown}, доступна {available}",
                    $"Канал {latestChannel}. Текущая публикация сохранится, если обновление не удастся." +
                    disabledWarning,
                    SiteBannerAction.UpdateSite,
                    "Обновить сайт",
                    $"{available} · канал {latestChannel}");
            }
            case "up_to_date":
            {
                var shown = string.IsNullOrWhiteSpace(published) ? "неизвестно" : published;
                return new SiteUpdatePresentation(
                    SiteBannerKind.Success,
                    $"Сайт актуален: опубликована {shown} (канал {publishedChannel}).",
                    "Обновлений нет.");
            }
            case "not_published":
            {
                var title = string.IsNullOrWhiteSpace(latest)
                    ? "На сайте ещё нет опубликованного выпуска."
                    : $"На сайте ещё нет опубликованного выпуска. Доступна {latest}.";
                var hasLatest = !string.IsNullOrWhiteSpace(latest);
                return new SiteUpdatePresentation(
                    SiteBannerKind.Neutral,
                    title,
                    "Опубликуйте подписанный выпуск — ссылки на MSI и APK появятся автоматически." +
                    disabledWarning,
                    hasLatest ? SiteBannerAction.UpdateSite : SiteBannerAction.None,
                    hasLatest ? "Обновить сайт" : null,
                    hasLatest ? $"{latest} · канал {latestChannel}" : null);
            }
            case "no_release":
                return new SiteUpdatePresentation(
                    SiteBannerKind.Neutral,
                    $"Доступного выпуска нет для канала {latestChannel}.",
                    "Подписанный выпуск не найден. Текущая публикация не изменена." +
                    disabledWarning);
            default:
            {
                var reason = Reason(check.ErrorCode);
                var publication = string.IsNullOrWhiteSpace(published)
                    ? "Текущая публикация не изменена."
                    : $"Текущая публикация {published} не изменена.";
                return new SiteUpdatePresentation(
                    SiteBannerKind.Error,
                    $"Не удалось проверить обновления сайта: {reason}",
                    publication,
                    SiteBannerAction.RetryCheck,
                    "Повторить проверку");
            }
        }
    }
}
