using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MIGA_Agent.Models;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Services;

/// <summary>Пересечение двух включённых списков на разных серверах (раздел 4).</summary>
public sealed record ListConflict(
    string ListId, string ListName, string? Server,
    string OtherListId, string OtherName, string? OtherServer,
    int Count, IReadOnlyList<string> Samples, bool Exact)
{
    public string Describe(string? serverName, string? otherServerName)
    {
        string mine = serverName ?? "без сервера";
        string theirs = otherServerName ?? "без сервера";
        return $"На «{mine}» список «{ListName}» пересекается с «{OtherName}» → {theirs}: {Count} общих элементов. " +
            "Один элемент не может идти сразу на два сервера.";
    }

    public string Examples() => string.Join(" · ", Samples);
}

/// <summary>
/// Компилятор библиотеки списков в servers[].redirect_* и проверки пересечений.
/// Живёт в Agent: служба о библиотеке не знает.
/// </summary>
public static class RoutingListsCompiler
{
    public const int MaxLists = 100;
    public const int MaxEntries = ClientConfigCodec.MaxRuleCount;
    public const string OrdinaryImportRequired =
        "Файл содержит правила обычного режима. Включите обычный режим, чтобы импортировать его.";
    public const string ListsExportUnavailable =
        "Экспорт списков пока не поддерживается. Включите обычный режим.";
    private const int NameLength = 80;

    /// <summary>Ключ привязки: строка конфига, а не доступ (MainViewModel.RuleProfileKey).</summary>
    public static string RuleKey(ServerEntry entry) => !string.IsNullOrEmpty(entry.SharedId) ? "shared:" + entry.SharedId :
        !string.IsNullOrEmpty(entry.ProfileId) ? "vpn:" + entry.ProfileId :
        $"placeholder:{entry.ServerIp}:{entry.ControlPorts.Start}:{entry.ControlPorts.End}:{entry.ConnectionName}";

    /// <summary>
    /// "vpn:" + ProfileId. Спецификация называет 32 hex; существующий кодек допускает более широкий
    /// набор символов, поэтому проверяется тот же набор, что и у server.profile_id.
    /// </summary>
    public static bool IsVpnKey(string? value) =>
        value is { Length: > 4 and <= 132 } && value.StartsWith("vpn:", StringComparison.Ordinal) &&
        value[4..].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    /// <summary>
    /// Правила строк: union включённых привязанных списков, восстановление Ordinary при выключении
    /// или отсутствие изменений, пока режим ни разу не включали.
    /// </summary>
    public static void Compile(ClientConfig config, RoutingListsDocument? library, RoutingListsDocument? applied)
    {
        if (library == null) return;
        // Draft files may contain non-canonical values (manual edits, older builds); the compiler is
        // the boundary that normalizes them before validation and union.
        var normalized = Normalize(library);
        Validate(config, normalized);
        if (normalized.Enabled)
        {
            ApplyUnion(config, normalized);
            return;
        }
        if (applied?.Enabled == true) RestoreOrdinary(config, normalized);
    }

    /// <summary>Канонический вид библиотеки: регистр/IDN/CIDR, без точных дублей в списках.</summary>
    public static RoutingListsDocument Normalize(RoutingListsDocument source)
    {
        if (source.Lists == null || source.Ordinary == null) throw Invalid();
        return new RoutingListsDocument
        {
            Version = source.Version,
            Enabled = source.Enabled,
            Seeded = source.Seeded,
            Lists = source.Lists.Select(list => new RouteList
            {
                Id = list.Id,
                Name = list.Name,
                Server = list.Server,
                Enabled = list.Enabled,
                Apps = NormalizeApps(list.Apps).ToList(),
                Ipv4 = NormalizeIps(list.Ipv4).Select(range => range.ToString()).ToList(),
                Ipv6 = list.Ipv6.Select(value => RoutingRuleInput.NormalizeIpv6(value) ?? throw Invalid())
                    .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList(),
                Domains = NormalizeDomains(list.Domains).ToList()
            }).ToList(),
            Ordinary = source.Ordinary.Select(rules => new OrdinaryRules
            {
                Server = rules.Server,
                Apps = rules.Apps.ToList(),
                Ipv4 = rules.Ipv4.ToList(),
                Domains = rules.Domains.ToList()
            }).ToList()
        };
    }

    /// <summary>Схема, лимиты, привязки; пересечения — только при Enabled == true.</summary>
    public static void Validate(ClientConfig config, RoutingListsDocument? library)
    {
        if (library == null) return;
        if (library.Version != 1 || library.Lists == null || library.Ordinary == null) throw Invalid();
        if (library.Lists.Count > MaxLists || library.Ordinary.Count > 1000) throw Invalid();
        if (library.Lists.Select(list => list.Id).Distinct(StringComparer.Ordinal).Count() != library.Lists.Count)
            throw Invalid();
        foreach (var list in library.Lists) ValidateList(list);
        foreach (var rules in library.Ordinary)
        {
            if (string.IsNullOrWhiteSpace(rules.Server) || rules.Server.Length > 512) throw Invalid();
            ValidateRules(rules.Apps, rules.Ipv4, rules.Domains);
        }
        if (config.Servers.Where(server => !string.IsNullOrEmpty(server.ProfileId))
            .GroupBy(server => server.ProfileId, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new InvalidDataException("Один VPN-доступ используется в нескольких подключениях. Удалите дубликаты.");
        if (!library.Enabled) return;
        var conflicts = Conflicts(library, config.Servers);
        if (conflicts.Count > 0)
            throw new InvalidDataException(conflicts[0].Describe(ServerName(config, conflicts[0].Server),
                ServerName(config, conflicts[0].OtherServer)));
        foreach (var server in config.Servers)
        {
            if (server.RedirectProcesses.Count > MaxEntries)
                throw new InvalidDataException(TooMany(server, "Приложения"));
            if (server.RedirectIps.Count > MaxEntries)
                throw new InvalidDataException(TooMany(server, "Адреса"));
            if (server.RedirectDomains.Count > MaxEntries)
                throw new InvalidDataException(TooMany(server, "Домены"));
        }
    }

    /// <summary>
    /// Один список на сохранённый сервер; пустые серверы дают выключенные списки. Состав
    /// нормализуется (регистр, IDN, CIDR→диапазон); Ordinary хранит применённые правила как есть,
    /// чтобы выключение восстановило документ без потерь.
    /// </summary>
    public static RoutingListsDocument Seed(ClientConfig config)
    {
        var dropped = new List<string>();
        var lists = config.Servers
            .Where(server => !string.IsNullOrEmpty(server.ProfileId) && !server.RequiresInvitation)
            .Select(server =>
            {
                var apps = SeedApps(server.RedirectProcesses, dropped);
                var ips = SeedIps(server.RedirectIps, dropped);
                var domains = SeedDomains(server.RedirectDomains, dropped);
                return new RouteList
                {
                    Id = UserPackageCodec.StableId("miga-list/seed/vpn:" + server.ProfileId),
                    Name = Name(server),
                    Server = "vpn:" + server.ProfileId,
                    Enabled = apps.Length > 0 || ips.Count > 0 || domains.Length > 0,
                    Apps = apps.ToList(),
                    Ipv4 = ips,
                    Ipv6 = new List<string>(),
                    Domains = domains.ToList()
                };
            })
            .OrderBy(list => list.Id, StringComparer.Ordinal)
            .ToList();
        if (dropped.Count > 0) throw new InvalidDataException(DroppedRules(dropped));
        return new RoutingListsDocument
        {
            Version = 1,
            Enabled = true,
            Seeded = true,
            Lists = lists,
            Ordinary = SnapshotOrdinary(config)
        };
    }

    /// <summary>Правила строк в неактивный набор (источник — применённый config.json).</summary>
    public static List<OrdinaryRules> SnapshotOrdinary(ClientConfig config) =>
        config.Servers
            .Where(server => server.RedirectProcesses.Count > 0 || server.RedirectIps.Count > 0 || server.RedirectDomains.Count > 0)
            .Select(server => new OrdinaryRules
            {
                Server = RuleKey(server),
                Apps = server.RedirectProcesses.ToList(),
                Ipv4 = server.RedirectIps.ToList(),
                Domains = server.RedirectDomains.ToList()
            })
            .ToList();

    public static IReadOnlyList<ListConflict> Conflicts(RoutingListsDocument library, IReadOnlyList<ServerEntry> rows)
    {
        var map = ListRows(rows);
        var eligible = library.Lists
            .Where(list => list.Enabled && list.Server != null && map.ContainsKey(list.Server))
            .ToArray();
        var result = new List<ListConflict>();
        for (int index = 0; index < eligible.Length; index++)
        {
            for (int other = index + 1; other < eligible.Length; other++)
            {
                if (eligible[index].Server == eligible[other].Server) continue;
                var conflict = Conflict(eligible[index], eligible[other]);
                if (conflict != null) result.Add(conflict);
            }
        }
        return result;
    }

    public static IReadOnlyList<ListConflict> ConflictsFor(RoutingListsDocument library, string listId, IReadOnlyList<ServerEntry> rows)
    {
        var map = ListRows(rows);
        var subject = library.Lists.FirstOrDefault(list => list.Id == listId);
        if (subject == null || !subject.Enabled || subject.Server == null || !map.ContainsKey(subject.Server))
            return Array.Empty<ListConflict>();
        return library.Lists
            .Where(other => other.Id != subject.Id && other.Enabled && other.Server != null &&
                other.Server != subject.Server && map.ContainsKey(other.Server))
            .Select(other => Conflict(subject, other))
            .Where(conflict => conflict != null)
            .Select(conflict => conflict!)
            .ToArray();
    }

    /// <summary>Удаление профиля: привязка снимается, правила строки в Ordinary удаляются.</summary>
    public static void DetachServer(RoutingListsDocument? library, ServerEntry server)
    {
        if (library == null) return;
        string key = RuleKey(server);
        string? vpn = server.ProfileId is { Length: > 0 } id ? "vpn:" + id : null;
        if (vpn != null)
            foreach (var list in library.Lists)
                if (list.Server == vpn) list.Server = null;
        library.Ordinary.RemoveAll(rules => rules.Server == key || rules.Server == vpn);
    }

    // A shared identity supersedes the VPN key only for ordinary rules. Older drafts
    // may still use the VPN key. Never overwrite an existing shared snapshot.
    internal static void BindOrdinaryToSharedIds(RoutingListsDocument? library, IReadOnlyList<ServerEntry> servers)
    {
        if (library == null || library.Ordinary.Count == 0) return;
        var rows = ListRows(servers);
        var keys = library.Ordinary.Select(rules => rules.Server).ToHashSet(StringComparer.Ordinal);
        foreach (var rules in library.Ordinary)
        {
            if (!rows.TryGetValue(rules.Server, out var row) || row.SharedId == null) continue;
            string key = RuleKey(row);
            if (!keys.Contains(key)) rules.Server = key;
        }
    }

    /// <summary>Замена приглашения: ключ привязки переносится в списках и в Ordinary.</summary>
    public static void RemapServer(RoutingListsDocument library, string oldKey, string newKey)
    {
        foreach (var list in library.Lists)
            if (list.Server == oldKey) list.Server = newKey;
        foreach (var rules in library.Ordinary)
            if (rules.Server == oldKey) rules.Server = newKey;
    }

    public static RouteList? Find(RoutingListsDocument? library, string id) =>
        library?.Lists.FirstOrDefault(list => list.Id == id);

    /// <summary>Списки равны по имени, привязке, включённости и составу (без учёта порядка).</summary>
    public static bool SameList(RouteList? left, RouteList? right)
    {
        if (left == null || right == null) return left == right;
        return left.Id == right.Id && left.Name == right.Name && left.Server == right.Server &&
            left.Enabled == right.Enabled && SameRules(left, right);
    }

    public static bool IsPending(RoutingListsDocument? draft, RoutingListsDocument? applied, string listId)
    {
        var intended = Find(draft, listId);
        if (intended == null) return false;
        return !SameList(intended, Find(applied, listId));
    }

    /// <summary>Что список добавляет в маршрутизацию: пусто, пока он выключен или без сервера.</summary>
    public static RouteList Contribution(RouteList list) => new()
    {
        Id = list.Id,
        Name = list.Name,
        Server = list.Server,
        Enabled = list.Enabled && list.Server != null,
        Apps = list.Enabled && list.Server != null ? NormalizeApps(list.Apps).ToList() : new List<string>(),
        Ipv4 = list.Enabled && list.Server != null ? NormalizeIps(list.Ipv4).Select(range => range.ToString()).ToList() : new List<string>(),
        Ipv6 = new List<string>(),
        Domains = list.Enabled && list.Server != null ? NormalizeDomains(list.Domains).ToList() : new List<string>()
    };

    public static bool SameDocument(RoutingListsDocument? left, RoutingListsDocument? right)
    {
        if (left == null || right == null) return left == right;
        if (left.Version != right.Version || left.Enabled != right.Enabled || left.Seeded != right.Seeded ||
            left.Lists.Count != right.Lists.Count || left.Ordinary.Count != right.Ordinary.Count) return false;
        for (int index = 0; index < left.Lists.Count; index++)
            if (!SameList(left.Lists[index], right.Lists[index])) return false;
        for (int index = 0; index < left.Ordinary.Count; index++)
        {
            var a = left.Ordinary[index];
            var b = right.Ordinary[index];
            if (a.Server != b.Server || !SameValues(a.Apps, b.Apps, StringComparer.OrdinalIgnoreCase) ||
                !SameValues(a.Ipv4, b.Ipv4, StringComparer.Ordinal) || !SameValues(a.Domains, b.Domains, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    public static RoutingListsDocument Clone(RoutingListsDocument source) => new()
    {
        Version = source.Version,
        Enabled = source.Enabled,
        Seeded = source.Seeded,
        Lists = source.Lists.Select(list => new RouteList
        {
            Id = list.Id, Name = list.Name, Server = list.Server, Enabled = list.Enabled,
            Apps = list.Apps.ToList(), Ipv4 = list.Ipv4.ToList(), Ipv6 = list.Ipv6.ToList(), Domains = list.Domains.ToList()
        }).ToList(),
        Ordinary = source.Ordinary.Select(rules => new OrdinaryRules
        {
            Server = rules.Server, Apps = rules.Apps.ToList(), Ipv4 = rules.Ipv4.ToList(), Domains = rules.Domains.ToList()
        }).ToList()
    };

    private static void ApplyUnion(ClientConfig config, RoutingListsDocument library)
    {
        var rows = ListRows(config.Servers);
        var apps = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var ips = new Dictionary<string, Dictionary<Ipv4Range, string>>(StringComparer.Ordinal);
        var domains = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var appOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ipOwners = new Dictionary<Ipv4Range, string>();
        var domainOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var server in config.Servers)
        {
            string key = RuleKey(server);
            apps[key] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ips[key] = new Dictionary<Ipv4Range, string>();
            domains[key] = new HashSet<string>(StringComparer.Ordinal);
        }
        foreach (var list in library.Lists.OrderBy(list => list.Id, StringComparer.Ordinal))
        {
            if (!list.Enabled || list.Server == null || !rows.TryGetValue(list.Server, out var row)) continue;
            string key = RuleKey(row);
            foreach (string app in NormalizeApps(list.Apps))
            {
                if (appOwners.TryGetValue(app, out string? owner) && owner != key)
                    throw new InvalidDataException($"Приложение «{app}» уже идёт через другой сервер.");
                appOwners[app] = key;
                apps[key].Add(app);
            }
            foreach (var range in NormalizeIps(list.Ipv4))
            {
                if (ipOwners.TryGetValue(range, out string? owner) && owner != key)
                    throw new InvalidDataException($"Адрес «{range}» уже идёт через другой сервер.");
                ipOwners[range] = key;
                ips[key][range] = range.ToString();
            }
            foreach (string domain in NormalizeDomains(list.Domains))
            {
                if (domainOwners.TryGetValue(domain, out string? owner) && owner != key)
                    throw new InvalidDataException($"Домен «{domain}» уже идёт через другой сервер.");
                domainOwners[domain] = key;
                domains[key].Add(domain);
            }
        }
        foreach (var server in config.Servers)
        {
            string key = RuleKey(server);
            server.RedirectProcesses = apps[key].OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToList();
            server.RedirectIps = ips[key].OrderBy(pair => pair.Key.First).Select(pair => pair.Value).ToList();
            server.RedirectDomains = domains[key].OrderBy(value => value, StringComparer.Ordinal).ToList();
            if (server.RedirectProcesses.Count > MaxEntries) throw new InvalidDataException(TooMany(server, "Приложения"));
            if (server.RedirectIps.Count > MaxEntries) throw new InvalidDataException(TooMany(server, "Адреса"));
            if (server.RedirectDomains.Count > MaxEntries) throw new InvalidDataException(TooMany(server, "Домены"));
        }
    }

    private static void RestoreOrdinary(ClientConfig config, RoutingListsDocument library)
    {
        BindOrdinaryToSharedIds(library, config.Servers);
        var rows = RowsByKey(config);
        foreach (var server in config.Servers)
        {
            server.RedirectProcesses.Clear();
            server.RedirectIps.Clear();
            server.RedirectDomains.Clear();
        }
        foreach (var rules in library.Ordinary)
        {
            if (!rows.TryGetValue(rules.Server, out var row)) continue;
            // Restore exactly what the applied config had, including non-public ranges.
            row.RedirectProcesses = rules.Apps.ToList();
            row.RedirectIps = rules.Ipv4.ToList();
            row.RedirectDomains = rules.Domains.ToList();
        }
    }

    public static string EntryLimitMessage(ServerEntry row, string kind) => TooMany(row, kind);

    private static ListConflict? Conflict(RouteList subject, RouteList other)
    {
        var otherApps = new HashSet<string>(other.Apps.Select(CanonProcess), StringComparer.OrdinalIgnoreCase);
        var appHits = subject.Apps.Select(CanonProcess).Where(otherApps.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToList();

        var subjectRanges = ParseRanges(subject.Ipv4);
        var otherRanges = ParseRanges(other.Ipv4);
        var ipHits = new SortedSet<int>();
        for (int left = 0, right = 0; left < subjectRanges.Count && right < otherRanges.Count;)
        {
            if (subjectRanges[left].Range.Overlaps(otherRanges[right].Range))
            {
                ipHits.Add(left);
                if (subjectRanges[left].Range.Last < otherRanges[right].Range.Last) left++;
                else right++;
            }
            else if (subjectRanges[left].Range.First < otherRanges[right].Range.First) left++;
            else right++;
        }
        bool exactIps = ipHits.All(index => otherRanges.Any(item => item.Range == subjectRanges[index].Range));
        var ipSamples = ipHits.Select(index => subjectRanges[index].Range.ToString()).Distinct().Take(3).ToList();

        var otherDomains = other.Domains.Select(CanonDomain).ToList();
        var index2 = new DomainIndex(otherDomains);
        var otherPatterns = new HashSet<string>(otherDomains, StringComparer.Ordinal);
        var domainHits = subject.Domains.Select(CanonDomain).Where(pattern => index2.Conflicts(pattern))
            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList();
        bool exactDomains = domainHits.All(pattern => !pattern.StartsWith("*.", StringComparison.Ordinal) && otherPatterns.Contains(pattern));

        int count = appHits.Count + ipHits.Count + domainHits.Count;
        if (count == 0) return null;
        var samples = new List<string>();
        samples.AddRange(appHits.Take(3));
        if (samples.Count < 3) samples.AddRange(ipSamples.Take(3 - samples.Count));
        if (samples.Count < 3) samples.AddRange(domainHits.Take(3 - samples.Count));
        return new ListConflict(subject.Id, subject.Name, subject.Server, other.Id, other.Name, other.Server,
            count, samples, exactIps && exactDomains);
    }

    private static void ValidateList(RouteList list)
    {
        if (!UserPackageCodec.CanonicalId(list.Id)) throw Invalid();
        if (string.IsNullOrWhiteSpace(list.Name) || list.Name.Length > NameLength || list.Name.Any(char.IsControl))
            throw Invalid();
        if (list.Server != null && !IsVpnKey(list.Server)) throw Invalid();
        ValidateRules(list.Apps, list.Ipv4, list.Domains);
        foreach (string value in list.Apps)
            if (CanonProcess(value) != value) throw Invalid();
        foreach (string value in list.Ipv4)
        {
            if (!Ipv4Range.TryParse(value, out var range) || range.ToString() != value) throw Invalid();
        }
        foreach (string value in list.Domains)
            if (CanonDomain(value) != value) throw Invalid();
        if (list.Ipv6.Count > MaxEntries || list.Ipv6.Any(string.IsNullOrWhiteSpace)) throw Invalid();
        foreach (string value in list.Ipv6)
            if (RoutingRuleInput.NormalizeIpv6(value) != value) throw Invalid();
    }

    private static void ValidateRules(List<string> apps, List<string> ipv4, List<string> domains)
    {
        if (apps == null || ipv4 == null || domains == null) throw Invalid();
        if (apps.Count > MaxEntries || ipv4.Count > MaxEntries || domains.Count > MaxEntries) throw Invalid();
        if (apps.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 255) ||
            domains.Any(string.IsNullOrWhiteSpace)) throw Invalid();
        foreach (string value in apps)
            if (RoutingRuleInput.Normalize(RedirectKind.Process, value) == null) throw Invalid();
        foreach (string value in ipv4)
        {
            // Ordinary rules and lists keep any syntactically valid range; the portable package
            // format enforces public addresses separately in UserPackageCodec.
            if (!Ipv4Range.TryParse(value, out _)) throw Invalid();
        }
        foreach (string value in domains)
            if (UserPackageCodec.Domain(value) == null) throw Invalid();
    }

    private static List<(Ipv4Range Range, string Text)> ParseRanges(IEnumerable<string> values) =>
        values.Select(value => (Range: Ipv4Range.TryParse(value, out var range) ? range : default, Text: value))
            .Where(item => Ipv4Range.TryParse(item.Text, out _))
            .OrderBy(item => item.Range.First).ToList();

    /// <summary>Нормализованное представление для сравнения шлюзов и черновика.</summary>
    private static string CanonProcess(string value) =>
        RoutingRuleInput.Normalize(RedirectKind.Process, value) ?? value.Trim().ToLowerInvariant();

    private static string CanonDomain(string value) =>
        UserPackageCodec.Domain(value) ?? value.Trim().TrimEnd('.').ToLowerInvariant();

    private static string[] SeedApps(IEnumerable<string> values, List<string> dropped) =>
        values.Select(value => RoutingRuleInput.Normalize(RedirectKind.Process, value) ?? Dropped(dropped, value))
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();

    private static List<string> SeedIps(IEnumerable<string> values, List<string> dropped) =>
        values.Select(value => Ipv4Range.TryParse(value, out var range) ? range.ToString() : Dropped(dropped, value))
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList();

    private static string[] SeedDomains(IEnumerable<string> values, List<string> dropped) =>
        values.Select(value => UserPackageCodec.Domain(value) ?? Dropped(dropped, value))
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();

    private static string Dropped(List<string> dropped, string value)
    {
        if (!dropped.Contains(value, StringComparer.Ordinal)) dropped.Add(value);
        return string.Empty;
    }

    private static string DroppedRules(List<string> dropped)
    {
        string examples = string.Join(" · ", dropped.Take(3).Select(value => $"«{value}»"));
        string tail = dropped.Count > 3 ? $" и ещё {dropped.Count - 3}" : "";
        return $"Нельзя перенести в списки правила: {examples}{tail}. Исправьте их в обычном режиме.";
    }

    private static string[] NormalizeApps(IEnumerable<string> values) =>
        values.Select(value => RoutingRuleInput.Normalize(RedirectKind.Process, value) ?? throw Invalid())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();

    private static List<Ipv4Range> NormalizeIps(IEnumerable<string> values) =>
        values.Select(value => Ipv4Range.TryParse(value, out var range) ? range : throw Invalid())
            .Distinct().OrderBy(range => range.First).ToList();

    private static string[] NormalizeDomains(IEnumerable<string> values) =>
        values.Select(value => UserPackageCodec.Domain(value) ?? throw Invalid())
            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();

    private static Dictionary<string, ServerEntry> RowsByKey(ClientConfig config) => RowsByKey(config.Servers);

    /// <summary>Привязка списка — всегда "vpn:" + ProfileId; SharedId на ключ не влияет.</summary>
    private static Dictionary<string, ServerEntry> ListRows(IReadOnlyList<ServerEntry> rows)
    {
        var map = new Dictionary<string, ServerEntry>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (!string.IsNullOrEmpty(row.ProfileId)) map["vpn:" + row.ProfileId] = row;
        return map;
    }

    private static Dictionary<string, ServerEntry> RowsByKey(IReadOnlyList<ServerEntry> rows)
    {
        var map = new Dictionary<string, ServerEntry>(StringComparer.Ordinal);
        foreach (var row in rows) map[RuleKey(row)] = row;
        return map;
    }

    private static string? ServerName(ClientConfig config, string? key) =>
        key == null ? null : ListRows(config.Servers).TryGetValue(key, out var row) ? Name(row) : null;

    private static string Name(ServerEntry row)
    {
        string name = string.IsNullOrWhiteSpace(row.ConnectionName) ? row.ServerIp : row.ConnectionName.Trim();
        return name.Length <= NameLength ? name : name[..NameLength];
    }

    private static string TooMany(ServerEntry row, string kind) =>
        $"На сервере «{Name(row)}» больше 10 000 правил типа «{kind}». Сократите списки.";

    private static bool SameRules(RouteList left, RouteList right) =>
        SameValues(left.Apps.Select(CanonProcess).ToList(), right.Apps.Select(CanonProcess).ToList(), StringComparer.OrdinalIgnoreCase) &&
        SameValues(left.Ipv6, right.Ipv6, StringComparer.Ordinal) &&
        SameValues(left.Domains.Select(CanonDomain).ToList(), right.Domains.Select(CanonDomain).ToList(), StringComparer.Ordinal) &&
        left.Ipv4.Select(value => Ipv4Range.TryParse(value, out var range) ? range : default).OrderBy(range => range.First)
            .SequenceEqual(right.Ipv4.Select(value => Ipv4Range.TryParse(value, out var range) ? range : default).OrderBy(range => range.First));

    private static bool SameValues(IReadOnlyList<string> left, IReadOnlyList<string> right, StringComparer comparer) =>
        left.Count == right.Count && new HashSet<string>(left, comparer).SetEquals(right);

    private sealed class DomainIndex
    {
        private readonly HashSet<string> _exact = new(StringComparer.Ordinal);
        private readonly HashSet<string> _wild = new(StringComparer.Ordinal);
        private readonly HashSet<string> _underWild = new(StringComparer.Ordinal);

        internal DomainIndex(IEnumerable<string> patterns)
        {
            foreach (string pattern in patterns)
            {
                if (pattern.StartsWith("*.", StringComparison.Ordinal))
                {
                    string suffix = pattern[2..];
                    _wild.Add(suffix);
                    AddAncestors(suffix);
                }
                else
                {
                    _exact.Add(pattern);
                    AddAncestors(pattern);
                }
            }
        }

        internal bool Conflicts(string pattern)
        {
            bool wildcard = pattern.StartsWith("*.", StringComparison.Ordinal);
            string name = wildcard ? pattern[2..] : pattern;
            if (_exact.Contains(name) || _wild.Contains(name)) return true;
            int dot = name.IndexOf('.');
            while (dot >= 0)
            {
                if (_wild.Contains(name[(dot + 1)..])) return true;
                dot = name.IndexOf('.', dot + 1);
            }
            return wildcard && _underWild.Contains(name);
        }

        private void AddAncestors(string domain)
        {
            int dot = domain.IndexOf('.');
            while (dot >= 0)
            {
                _underWild.Add(domain[(dot + 1)..]);
                dot = domain.IndexOf('.', dot + 1);
            }
        }
    }

    private static InvalidDataException Invalid() =>
        new("Некорректная или неподдерживаемая конфигурация. Исходные настройки сохранены.");
}
