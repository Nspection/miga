using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace MIGA_Agent.Services;

internal static class MirrorTransport
{
    internal static readonly string[] Modes = ["auto", "miga", "https", "tls"];
    internal const string CheckResult = "Серверы не подтвердили результат. Проверьте эту операцию перед повтором.";
    internal const string PartialResult = "Пока подтвердил только один сервер. Проверьте результат, когда оба будут доступны.";
    internal const string KeepEntry = "Адрес входа, протокол устройства, QR-код и профиль Keenetic сохранятся.";

    internal static string Label(string? mode) => mode switch
    {
        "auto" => "Автоматически",
        "miga" => "MIGA 3.0",
        "https" => "HTTPS (MASQUE)",
        "https_h3" => "HTTPS (MASQUE) · H3",
        "https_h2" => "HTTPS (MASQUE) · H2",
        "tls" => "TLS 1.3",
        _ => "—"
    };

    internal static string? ReadString(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static bool Flag(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.True;

    private static double? ReadNumber(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) &&
        double.IsFinite(number) && number >= 0 ? number : null;

    internal sealed record Capabilities(string[] Managed, bool Automatic, bool Upgrade);

    internal static async Task<Capabilities?> DiscoverAsync(ServerAdminRequest channel, string? id = null)
    {
        JsonElement reply;
        try
        {
            reply = await channel(Guid.Empty, "access", "transport_capabilities",
                id == null ? null : new Dictionary<string, object?> { ["id"] = id });
        }
        catch (SshCommandFailure error) when (error.ServerErrorCode == "unknown_operation")
        {
            return null;
        }
        RequireV2(reply);
        if (!reply.TryGetProperty("managed_modes", out var modes) || modes.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException();
        return new(modes.EnumerateArray().Select(item => item.GetString() ?? "").ToArray(),
            Flag(reply, "automatic_intent"), Flag(reply, "legacy_upgrade"));
    }

    internal sealed record IssuancePlan(string Mode, bool TargetV2, bool MirrorV2, bool Managed);

    internal static IssuancePlan Plan(string mode, Capabilities? target, Capabilities? mirror)
    {
        if (target?.Managed.Contains(mode) == true && mirror?.Managed.Contains(mode) == true)
            return new(mode, true, true, true);
        if (mode == "auto" && target?.Automatic != true && mirror?.Automatic != true)
            throw new ServerAdminAccessException("На этих версиях серверов доступен только TLS 1.3. Для продолжения выберите его.");
        if (mode == "https")
            throw new ServerAdminAccessException("На обоих серверах должен быть настроен HTTPS для этого маршрута.");
        if (mode == "miga")
            throw new ServerAdminAccessException("Один из серверов не подтвердил MIGA 3.0 для этого маршрута. Проверьте настройки или выберите другой режим.");
        if (mode is not ("auto" or "tls")) throw new InvalidDataException();
        if (mode == "tls" && (target == null || mirror == null)) return new(mode, false, false, false);
        return new(mode, target != null, mirror != null, false);
    }

    internal static async Task<JsonElement> CallAsync(ServerAdminRequest channel, Guid requestId, string action,
        Dictionary<string, object?> fields)
    {
        fields = new(fields) { ["version"] = 2, ["action"] = action };
        var reply = await channel(requestId, "access", "transport_v2", fields);
        RequireV2(reply);
        return reply;
    }

    internal static async Task<JsonElement> ReadAsync(ServerAdminRequest channel, string action, string id,
        Guid? operation = null, bool recover = false)
    {
        var fields = new Dictionary<string, object?> { ["id"] = id };
        if (operation is { } key) fields["request"] = key.ToString("N");
        if (recover) fields["recover"] = true;
        var result = await CallAsync(channel, Guid.Empty, action, fields);
        if (ReadString(result, "id") != id ||
            operation != null && ReadString(result, "phase") != "unknown" &&
            ReadString(result, "request_id") != operation.Value.ToString("N"))
            throw new InvalidDataException();
        return result;
    }

    internal static Dictionary<string, object?> Parameters(JsonElement row) =>
        row.Deserialize<Dictionary<string, object?>>() ?? throw new InvalidDataException();

    internal static void RequireV2(JsonElement row)
    {
        if (ReadNumber(row, "version") != 2) throw new InvalidDataException("Сервер вернул неподдерживаемый ответ о маршруте.");
    }

    internal static bool ConfirmedIssue(JsonElement value, Guid commit) =>
        ReadString(value, "phase") == "peer_issued" && ReadString(value, "request_id") == commit.ToString("N");

    internal static bool MutationRejected(string? code) => code is "permission_denied" or "access_not_found" or
        "access_unavailable" or "transport_unavailable" or "transport_profile_unavailable" or
        "transport_compatibility_unknown" or "transport_version_unsupported" or "transport_revision_conflict" or
        "revision_conflict" or "transport_change_pending" or "request_conflict";

    internal static string? Reason(string? code) => code switch
    {
        "transport_unavailable" => "Выбранный протокол недоступен для этой пары серверов.",
        "transport_profile_unavailable" => "На серверах не настроен профиль для этого маршрута.",
        "transport_compatibility_unknown" => "Серверы не подтвердили совместимость маршрута.",
        "transport_change_pending" => "Серверы ещё согласуют изменение или проверяют новый путь.",
        "policy_denied" or "permission_denied" or "policy_mismatch" => "Доступ к маршруту не подтверждён.",
        "trust_failed" or "refused" => "Серверы не подтвердили подлинность соединения.",
        "legacy_tls" => "Маршрут работает по совместимому TLS 1.3.",
        "https_not_configured" => "HTTPS для этого маршрута пока не настроен.",
        "working_size_failed" => "Передача пакетов рабочего размера не подтверждена.",
        "probe_timeout" or "unreachable" or "network" => "Серверы не получили ответы на пробы.",
        "connection_failed" => "Не удалось установить связь между серверами.",
        "barrier" or "mode_changed" => "Серверы проверяют восстановление связи.",
        "clock_changed" => "Серверы повторно проверяют связь после изменения системного времени.",
        "vpn_paused" => "Передача VPN приостановлена. Разрешённые команды управления доступны.",
        _ => null
    };

    internal sealed record Detail(JsonElement Data, long Observed)
    {
        internal string Mode => ReadString(Data, "mode") is { } mode && Modes.Contains(mode) ? mode : "unknown";
        internal ulong Revision => Data.GetProperty("revision").GetUInt64();
        internal bool Managed => Flag(Data, "managed");
        internal bool Pending => Flag(Data, "pending");
        internal string? Upgrade => ReadString(Data, "upgrade_phase");
        internal string? Path => ReadString(Data, "path");
        internal double Elapsed => Stopwatch.GetElapsedTime(Observed).TotalMilliseconds;

        internal string[] Diagnostics(bool blocked, bool paused)
        {
            paused |= Flag(Data, "paused") || ReadString(Data, "reason") == "vpn_paused";
            var reason = ReadString(Data, "reason");
            blocked |= ReadString(Data, "state") == "blocked" || reason is "policy_denied" or "policy_mismatch" or "trust_failed";
            var path = blocked || paused || Elapsed > 5000 ? null : Path;
            var state = ReadString(Data, "state");
            if (reason is null or "no_data" && path == null && Data.TryGetProperty("failures", out var failures))
                reason = ReadString(failures, "control") ?? ReadString(failures, Mode) ??
                    (Mode is "auto" or "https" ? ReadString(failures, "https_h2") ?? ReadString(failures, "https_h3") : null) ??
                    (Mode == "auto" ? ReadString(failures, "tls") ?? ReadString(failures, "miga") : null) ?? reason;
            string status = blocked ? "Доступ закрыт" : paused ? "VPN на паузе" : Elapsed > 5000 ? "Нет данных" : state switch
            {
                "ready" when path != null => "Подключено",
                "fallback" when path != null => "Работа на резерве",
                "connecting" => "Подключение",
                "recovering" => "Восстановление",
                "offline" => "Нет связи",
                _ when Pending && path == null => "Подключение",
                _ when reason is "barrier" or "mode_changed" or "clock_changed" => "Восстановление",
                _ when reason is "probe_timeout" or "working_size_failed" or "unreachable" or "connection_failed" or "network" => "Нет связи",
                _ => "Нет данных"
            };
            string latency = "—", loss = "—", measurements = "Нет свежих данных";
            if (path != null && Data.TryGetProperty("measurements", out var items) &&
                items.ValueKind == JsonValueKind.Object && items.TryGetProperty(path, out var values) &&
                ReadNumber(values, "age_ms") is { } age && ReadNumber(values, "samples") is { } samples &&
                ReadNumber(values, "window_seconds") is { } window)
            {
                age += Elapsed;
                if (age <= 3000)
                {
                    if (ReadNumber(values, "p50_ms") is { } p50) latency = $"{p50:0.#} мс";
                    if (ReadNumber(values, "loss") is >= 0 and <= 1 and { } fraction) loss = $"{fraction * 100:0.#} %";
                    measurements = $"{age / 1000:0.#} с назад · проб {samples:0} за {window:0} с";
                }
                else measurements = "Измерения устарели";
            }
            else if (Elapsed > 5000) measurements = "Измерения устарели";
            string transition = "—";
            if (ReadNumber(Data, "transition_time") is > 0 and <= 253402300799 and { } seconds)
                transition = DateTimeOffset.FromUnixTimeSeconds((long)seconds).ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
            string? message = blocked ? Reason(reason) ?? Reason("policy_denied") : paused ? Reason("vpn_paused") :
                Elapsed > 5000 ? "Сервер давно не присылал сведения." : Reason(reason);
            message ??= path switch
            {
                "https_h2" => "H3 недоступен. HTTPS работает через H2.",
                "https_h3" when state == "fallback" => "Не удалось связаться по MIGA 3.0.",
                "tls" when state == "fallback" => "MIGA 3.0 и HTTPS недоступны.",
                _ => null
            };
            if (ReadString(Data, "https_reason") == "https_not_configured" && !blocked && !paused)
                message = string.Join(" ", new[] { message, Reason("https_not_configured") }.Where(text => text != null));
            return [status, Label(Mode), Label(path), latency, loss, measurements, transition, message ?? "—"];
        }
    }
}
