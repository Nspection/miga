using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Services;

internal sealed class CatalogBrowserUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

internal static class RuleCatalog
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 2_000_000 };
    internal static string FileName { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MIGA", "rules-source");
    internal const string DefaultSource = "https://45.90.16.221";
    private static Func<string, Task<string>> Document = DirectAsync;
    internal static void UseWebView(Func<string, Task<string>> loader) => Document = loader;
    internal static string Source => ReadSource(FileName, new RegistryUpdateSourceStore());

    // Keep the first portal default across shared MSI upgrades, independently of manual choices.
    internal static string ReadSource(string file, IUpdateSourceStore store)
    {
        var choice = File.Exists(file) ? File.ReadAllText(file) : null;
        var portalFile = file + ".portal";
        string? portal = null;
        try
        {
            if (File.Exists(portalFile) && UpdateOrigin.TryNormalize(File.ReadAllText(portalFile), out var saved, out _))
                portal = saved;
            else if (store.ReadSeed() is { FullPortal: true, Kind: UpdateSourceKind.Site, Origin: { } origin }
                     && UpdateOrigin.TryNormalize(origin, out var seed, out _))
            {
                portal = seed;
                Directory.CreateDirectory(Path.GetDirectoryName(portalFile)!);
                File.WriteAllText(portalFile, seed);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UpdateLog.Warn("Cannot access catalog portal default: " + error.Message);
        }
        return ResolveSource(choice, portal);
    }

    internal static string ResolveSource(string? value, string? portal = null) =>
        string.IsNullOrWhiteSpace(value) ? portal ?? DefaultSource : value.Trim();

    internal static bool Valid(string value) => value.Length <= 1024 && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length == 0;

    internal static RuleList? LocalCopy(IEnumerable<RuleList> lists, string source, long remoteId)
    {
        if (remoteId <= 0) return null;
        var catalog = new Uri(source.TrimEnd('/'));
        return lists.FirstOrDefault(list => list.RemoteId == remoteId && list.Source != null &&
            catalog.Equals(new Uri(list.Source.TrimEnd('/'))));
    }

    internal static string Save(string value)
    {
        if (value != "" && !Valid(value)) throw new InvalidDataException("Введите HTTPS-адрес репозитория без параметров.");
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        var source = value.TrimEnd('/');
        File.WriteAllText(FileName, source);
        return Source;
    }

    internal sealed record Result(long Id, string Name, long Version, string Platform, string Author,
        string[]? Apps, string[]? Domains, string[]? Ips, string? ImportKey = null)
    {
        public string PlatformLabel => Platform == "universal" ? "Универсальный" : "Windows";
        internal bool Compatible => Platform == "windows" || Platform == "universal" && Apps is not { Length: > 0 };

        internal RuleList ToList(string source, string? id = null)
        {
            if (!Compatible) throw new InvalidDataException("Список несовместим с Windows.");
            var list = new RuleList(id ?? Guid.NewGuid().ToString(), Name,
                Normalize(RedirectKind.Process, Apps), Normalize(RedirectKind.Domain, Domains),
                Normalize(RedirectKind.Ip, Ips), source, Id, Version);
            RulePlan.Validate(new() { RuleLists = [list] });
            return list;
        }
    }

    internal static string[] Normalize(RedirectKind kind, string[]? values) =>
        (values ?? throw new InvalidDataException("Отсутствует категория правил."))
        .Select(x => x == null ? throw new InvalidDataException("Пустое правило.") :
            kind == RedirectKind.Process && x.TrimEnd().EndsWith("/children", StringComparison.OrdinalIgnoreCase)
                ? throw new InvalidDataException($"Правило «{x}» использует неподдерживаемое наследование процессов. Список сохранён без изменений.")
                : RoutingRuleInput.Normalize(kind, x) ?? throw new InvalidDataException($"Некорректное правило «{x}»."))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static async Task<Result[]> Load(string source, string query = "", long id = 0, int page = 1, bool importing = false)
    {
        if (!Valid(source)) throw new InvalidDataException("Задайте источник правил в настройках.");
        var receipt = importing && id > 0 ? "&import_key=1" : "";
        var url = $"{source}/api.php?platform=windows&include_universal=1&q={Uri.EscapeDataString(query)}&id={id}&page={page}{receipt}";
        string body;
        try { body = await Document(url); }
        catch (CatalogBrowserUnavailableException) { body = await DirectAsync(url); }
        var value = body.TrimStart();
        if (value.StartsWith('<')) throw new InvalidDataException("Источник вернул HTML вместо каталога. Проверьте компонент WebView2.");
        using var doc = JsonDocument.Parse(value);
        var rows = doc.RootElement.GetProperty("lists").Deserialize<Result[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (rows == null || rows.Length > 20 || rows.Any(r => r == null || r.Id <= 0 || !r.Compatible ||
            string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 100 || r.Version <= 0 || id != 0 && r.Id != id))
            throw new InvalidDataException("Источник вернул некорректный ответ.");
        return rows;
    }

    private static async Task<string> DirectAsync(string url) =>
        Encoding.UTF8.GetString(await Client.GetByteArrayAsync(url));
}
