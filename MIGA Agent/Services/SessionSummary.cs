using System.Text.Json;

namespace MIGA_Agent.Services;

internal static class SessionSummary
{
    internal static string Format(JsonElement status)
    {
        int? Count(string key) => status.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int number) && number >= 0 ? number : null;
        string Label(int? count) => count?.ToString() ?? "Нет данных";
        var own = Count("own");
        var transit = Count("transit");
        var total = Count("total");
        if (own == null || transit == null || own + transit != total) total = null;
        return $"Собственные {Label(own)} · Транзитные {Label(transit)} · Всего {Label(total)} / {Label(Count("max_sessions"))}" +
            (total == null ? " · Сервер не подтвердил статистику" : "");
    }
}
