using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MIGA_Agent.Models;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Services;

internal sealed class RulePlan
{
    internal List<string> Warnings { get; } = [];
    internal List<ServerEntry> Routes { get; } = [];
    private const int Limit = ClientConfigCodec.MaxRuleCount;
    private const int MaxIpOverlapSources = 250_000;

    internal string? CompilationError { get; private set; }
    internal ServerEntry BlockedRoutes { get; } = new();
    internal bool HasBlocks => BlockedRoutes.RedirectProcesses.Count + BlockedRoutes.RedirectDomains.Count + BlockedRoutes.RedirectIps.Count > 0;
    internal bool HasSafeRoutes => CompilationError == null && UnsafeWarnings.Count == 0;

    internal static void Validate(ClientConfig config)
    {
        var ids = new HashSet<string>();
        var enabled = new HashSet<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in config.RuleLists)
        {
            if (list?.Name != null && !names.Add(list.Name.Trim()))
                throw new InvalidDataException($"Повторяется название списка «{list.Name}». Переименуйте один из списков.");
            if (list?.InactiveIpv6 is { } inactive && (inactive.Length > Limit ||
                inactive.Any(value => value == null || RoutingRuleInput.NormalizeIpv6(value) != value)))
                throw new InvalidDataException($"Некорректные сохранённые IPv6 в списке «{list.Name}».");
            if (list?.Apps != null && list.Domains != null && list.Ips != null &&
                (list.Apps.Length > Limit || list.Domains.Length > Limit || list.Ips.Length > Limit))
                throw new InvalidDataException($"В списке «{list.Name}» больше {Limit} правил в категории.");
            if (list == null || !Guid.TryParseExact(list.Id, "D", out _) || !ids.Add(list.Id) ||
                ids.Count > 1000 || string.IsNullOrWhiteSpace(list.Name) || list.Name.Length > 100 ||
                list.Apps == null || list.Domains == null || list.Ips == null ||
                list.Source != null && (list.RemoteId <= 0 || list.Version <= 0 || !RuleCatalog.Valid(list.Source)) ||
                !Valid(list.Apps, RedirectKind.Process) || !Valid(list.Domains, RedirectKind.Domain) ||
                !Valid(list.Ips, RedirectKind.Ip)) throw new InvalidDataException("Некорректный список правил.");
        }
        foreach (var server in config.Servers)
        {
            if (server?.Binding?.Lists == null || server.Binding.Lists.Any(pair => !ids.Contains(pair.Key) ||
                pair.Value && server.Enabled && !enabled.Add(pair.Key)))
                throw new InvalidDataException("Проверьте назначения списков. Список может быть активен только на одном включённом сервере.");
        }

        static bool Valid(IEnumerable<string> values, RedirectKind kind) =>
            values.All(value => value != null && RoutingRuleInput.Normalize(kind, value) == value);
    }

    internal static byte[] Encode(ClientConfig config, JsonSerializerOptions options, string[]? legacyAdministrationProfiles = null)
    {
        var plan = Create(config);
        plan.EnsureUnambiguous();
        var json = JsonSerializer.SerializeToNode(config, options)!;
        bool versionedPolicy = plan.RequiresPolicy || config.Choices != null;
        json["config_version"] = versionedPolicy ? 3 : 2;
        if (versionedPolicy) json["routing_policy_version"] = plan.HasBlocks ? 2 : 1;
        if (plan.HasBlocks)
        {
            var blocked = plan.BlockedRoutes;
            if (new[] { blocked.RedirectProcesses, blocked.RedirectDomains, blocked.RedirectIps }.Any(rows => rows.Count > Limit))
                throw new InvalidDataException("Слишком много заблокированных участков. Сократите исходные правила.");
            json["blocked_routes"] = JsonSerializer.SerializeToNode(new
            {
                redirect_processes = blocked.RedirectProcesses,
                redirect_domains = blocked.RedirectDomains,
                redirect_ips = blocked.RedirectIps
            });
        }
        if (legacyAdministrationProfiles != null)
            json["legacy_administration_profiles"] = JsonSerializer.SerializeToNode(legacyAdministrationProfiles);
        for (int i = 0; i < config.Servers.Count; i++)
        {
            var server = json["servers"]![i]!;
            var effective = plan.Routes[i];
            var manual = new JsonObject();
            Set("redirect_processes", effective.RedirectProcesses);
            Set("redirect_domains", effective.RedirectDomains);
            Set("redirect_ips", effective.RedirectIps);
            server["manual_rules"] = manual;

            void Set(string key, List<string> values)
            {
                if (values.Count > Limit) throw new InvalidDataException("Слишком много правил у сервера.");
                manual[key] = server[key]!.DeepClone();
                server[key] = JsonSerializer.SerializeToNode(values);
            }
        }
        return JsonSerializer.SerializeToUtf8Bytes(json, options);
    }

    internal void EnsureUnambiguous()
    {
        if (CompilationError != null) throw new InvalidDataException(CompilationError);
        if (UnsafeWarnings.Count != 0)
            throw new InvalidDataException("Для этих участков нет прежнего безопасного маршрута. Выберите сервер. " +
                string.Join(Environment.NewLine, UnsafeWarnings.Take(5)));
    }

    internal static bool ListsEnabled(ClientConfig config, ServerEntry server) =>
        config.RoutingState?.Enabled ?? (config.RuleLists.Count > 0 || !server.Binding.Manual);

    internal sealed record Origin(int Server, string Label, string Value, string Fingerprint);
    internal sealed record Conflict(bool Lists, string Category, string Area, string Stamp,
        Origin[] Origins, int[] Candidates, string? Selected, bool Stale)
    {
        internal string Key => ChoiceKey(Lists, Category, Area);
        internal RoutingChoice Choose(string profile) => new(Lists, Category, Area, Stamp, profile);
    }

    internal List<Conflict> Conflicts { get; } = [];
    internal sealed record Fallback(string Area, int? Server, bool AlreadyBlocked = false);
    internal List<string> UnsafeWarnings { get; } = [];
    internal bool RequiresPolicy { get; private set; }

    internal static string Target(ServerEntry server) => Digest(new[]
    {
        server.ProfileId ?? "", server.StoredCredentialId ?? "", server.ServerIp.ToLowerInvariant(),
        server.AccessProtocol ?? ""
    });

    private static string Digest<T>(T value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static string ChoiceKey(bool lists, string category, string area) => $"{lists}/{category}/{area}";

    // Preview the outcomes for unassigned areas using the same compiler as Apply.
    internal static Dictionary<string, List<Fallback>> DescribeOverlapFallbacks(ClientConfig snapshot, RulePlan? applied = null)
    {
        var fallbacks = new Dictionary<string, List<Fallback>>();
        var preview = Create(snapshot, checkPaused: true, fallbacks: fallbacks);
        if (applied?.HasBlocks != true) return fallbacks;

        var blocked = applied.BlockedRoutes;
        var apps = blocked.RedirectProcesses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var domains = applied.Routes.SelectMany(route => route.RedirectDomains)
            .ToDictionary(domain => domain, _ => false, StringComparer.OrdinalIgnoreCase);
        foreach (var domain in blocked.RedirectDomains) domains[domain] = true;
        var ips = blocked.RedirectIps.Select(Range).Order().ToArray();
        foreach (var row in preview.Conflicts)
        {
            if (!fallbacks.TryGetValue(row.Key, out var areas)) continue;
            fallbacks[row.Key] = areas.SelectMany(area => area.Server != null ? [area] : MarkBlocks(row.Category, area)).ToList();
        }
        return fallbacks;

        IEnumerable<Fallback> MarkBlocks(string category, Fallback area)
        {
            if (category == "app")
            {
                yield return area with { AlreadyBlocked = apps.Contains(area.Area) };
                yield break;
            }
            if (category == "domain")
            {
                var rule = domains.ContainsKey(area.Area) ? area.Area : Wildcards(area.Area).FirstOrDefault(domains.ContainsKey);
                yield return area with { AlreadyBlocked = rule != null && domains[rule] };
                yield break;
            }

            var (cursor, last) = Range(area.Area);
            var end = last + 1;
            int left = 0, right = ips.Length;
            while (left < right)
            {
                int mid = left + (right - left) / 2;
                if (ips[mid].Last < cursor) left = mid + 1;
                else right = mid;
            }
            for (int i = left; i < ips.Length && ips[i].First < end; i++)
            {
                var (first, stop) = ips[i];
                if (cursor < first) yield return new(Interval(cursor, first), null);
                var next = BigInteger.Min(stop + 1, end);
                yield return new(Interval(BigInteger.Max(cursor, first), next), null, AlreadyBlocked: true);
                cursor = next;
            }
            if (cursor < end) yield return new(Interval(cursor, end), null);
        }
    }

    internal static RulePlan Create(ClientConfig config, bool checkPaused = false) => Create(config, checkPaused, null);

    private static RulePlan Create(ClientConfig config, bool checkPaused, Dictionary<string, List<Fallback>>? fallbacks)
    {
        var plan = new RulePlan();
        var apps = new Dictionary<string, List<Origin>>(StringComparer.OrdinalIgnoreCase);
        var domains = new Dictionary<string, List<Origin>>(StringComparer.OrdinalIgnoreCase);
        var bounds = new SortedDictionary<BigInteger, List<(Origin Source, bool Starts)>>();
        var byId = config.RuleLists.ToDictionary(list => list.Id);
        bool listsMode = config.RoutingState?.Enabled ?? config.RuleLists.Count > 0;
        var choices = (fallbacks == null ? config.Choices?.Items ?? [] : [])
            .ToDictionary(choice => ChoiceKey(choice.Lists, choice.Category, choice.Area));
        var liveTargets = new Dictionary<string, int>(StringComparer.Ordinal);
        var targetIds = new string[config.Servers.Count];
        var targetOwners = new int[config.Servers.Count];
        for (int i = 0; i < config.Servers.Count; i++)
        {
            var server = config.Servers[i];
            plan.Routes.Add(new());
            if (!server.Enabled || server.HiddenFromRoutes || server.RequiresInvitation) continue;
            if (!checkPaused && config.RoutingMode == "full") continue;
            var target = targetIds[i] = Target(server);
            liveTargets.TryAdd(target, i);
            targetOwners[i] = server.ProfileId == null ? i : liveTargets[target];
            bool lists = ListsEnabled(config, server);
            if (!lists || server.Binding.Manual)
                Add(server.RedirectProcesses, server.RedirectDomains, server.RedirectIps, "Обычные правила", "manual");
            if (!lists) continue;
            foreach (var (id, active) in server.Binding.Lists)
                if (active && byId.TryGetValue(id, out var list))
                    Add(list.Apps, list.Domains, list.Ips, list.Name,
                        JsonSerializer.Serialize(new { list.Id, list.Source, list.RemoteId }));

            void Add(IEnumerable<string> processes, IEnumerable<string> names, IEnumerable<string> ips, string label, string source)
            {
                string sourceStamp = Digest(new[] { target, source });
                Origin From(string value) => new(i, label, value, sourceStamp + "/" + value);
                foreach (var app in processes)
                {
                    var value = app.Trim().ToLowerInvariant();
                    AddOrigin(apps, value, From(value));
                }
                foreach (var domain in names)
                {
                    var value = domain.Trim().TrimEnd('.').ToLowerInvariant();
                    AddOrigin(domains, value, From(value));
                }
                foreach (var ip in ips)
                {
                    var (first, last) = Range(ip);
                    var origin = From(Interval(first, last + 1));
                    if (!bounds.TryGetValue(first, out var start)) bounds[first] = start = [];
                    if (!bounds.TryGetValue(last + 1, out var end)) bounds[last + 1] = end = [];
                    start.Add((origin, true));
                    end.Add((origin, false));
                }
            }
        }

        // Count source-to-interval relationships without materializing a copy of the
        // active set on every boundary. Nested ranges owned by one target need no rows.
        var ipOwners = new Dictionary<int, int>();
        int activeSources = 0;
        long visitedSources = 0;
        foreach (var changes in bounds.Values)
        {
            if (ipOwners.Count > 1)
            {
                visitedSources += activeSources;
                if (visitedSources > MaxIpOverlapSources)
                {
                    plan.CompilationError = "Слишком много вложенных или перекрывающихся IP-диапазонов на разных серверах. " +
                        "Сократите или объедините диапазоны в исходных правилах.";
                    return plan;
                }
            }
            foreach (var (source, starts) in changes)
            {
                int delta = starts ? 1 : -1;
                activeSources += delta;
                UpdateIpOwner(targetOwners[source.Server], delta);
            }
        }

        var oldApps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var oldDomains = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var oldIps = new List<(BigInteger First, BigInteger Last, int Owner)>();
        bool canBlock = fallbacks != null || config.Choices?.RetainWorkingRoutes == true;
        if (canBlock && config.WorkingRoutes != null)
            foreach (var old in config.WorkingRoutes)
            {
                if (!liveTargets.TryGetValue(old.Target, out int i)) continue;
                foreach (var app in old.Apps) oldApps.TryAdd(app, i);
                foreach (var domain in old.Domains) oldDomains.TryAdd(domain, i);
                foreach (var ip in old.Ips)
                {
                    var range = Range(ip);
                    oldIps.Add((range.First, range.Last, i));
                }
            }
        oldIps.Sort();
        const int block = -2;
        if (canBlock && config.WorkingDomainBlocks != null)
            foreach (var domain in config.WorkingDomainBlocks) oldDomains[domain] = block;

        foreach (var (app, sources) in apps.OrderBy(row => row.Key, StringComparer.Ordinal))
        {
            int owner = sources.Count == 1 ? sources[0].Server : Select("app", app, sources);
            if (owner < 0)
            {
                if (!oldApps.TryGetValue(app, out owner))
                {
                    Describe("app", app, app, block);
                    if (canBlock) plan.BlockedRoutes.RedirectProcesses.Add(app);
                    else plan.UnsafeWarnings.Add(app);
                    continue;
                }
                Describe("app", app, app, owner);
            }
            plan.Routes[owner].RedirectProcesses.Add(app);
        }

        var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var domain in domains.Keys)
            if (Parent(domain, domains) is { } parent)
            {
                if (!children.TryGetValue(parent, out var items)) children[parent] = items = [];
                items.Add(domain);
            }
        var nodeOwners = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var domain in domains.Keys)
        {
            var sources = domains[domain].Concat(Wildcards(domain).Where(mask => mask != domain)
                .SelectMany(mask => domains.TryGetValue(mask, out var rows) ? rows : []));
            nodeOwners[domain] = Select("domain", domain, sources, children.GetValueOrDefault(domain));
        }
        var emitted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var domain in domains.Keys.Union(oldDomains.Keys, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(name => name.Count(c => c == '.') - (name.StartsWith("*.") ? 1 : 0)).ThenByDescending(name => name.StartsWith("*."))
                     .ThenBy(name => name, StringComparer.Ordinal))
        {
            string? source = nodeOwners.ContainsKey(domain) ? domain : Parent(domain, nodeOwners);
            if (source == null) continue;
            int owner = nodeOwners[source];
            if (owner < 0)
            {
                var prior = oldDomains.ContainsKey(domain) ? domain : Parent(domain, oldDomains);
                if (prior == null)
                {
                    if (!canBlock)
                    {
                        plan.UnsafeWarnings.Add(domain);
                        continue;
                    }
                    owner = block;
                }
                else owner = oldDomains[prior];
                Describe("domain", source, domain, owner);
            }
            var broader = Parent(domain, emitted);
            if (broader != null && emitted[broader] == owner) continue;
            plan.RequiresPolicy |= broader != null;
            emitted[domain] = owner;
            (owner == block ? plan.BlockedRoutes : plan.Routes[owner]).RedirectDomains.Add(domain);
        }

        var current = new Dictionary<Origin, int>();
        BigInteger previous = 0, runStart = 0, runEnd = 0;
        int lastOwner = -1;
        int priorIndex = 0;
        foreach (var (point, changes) in bounds)
        {
            if (current.Count > 0)
            {
                string category = previous > uint.MaxValue ? "ipv6" : "ipv4";
                string? area = ipOwners.Count == 1 ? null : Interval(previous, point);
                int owner = area == null ? ipOwners.Keys.First() : Select(category, area, current.Keys);
                if (owner >= 0) EmitIp(previous, point, owner);
                else
                {
                    var cursor = previous;
                    while (cursor < point)
                    {
                        while (priorIndex < oldIps.Count && oldIps[priorIndex].Last < cursor) priorIndex++;
                        if (priorIndex == oldIps.Count || oldIps[priorIndex].First > cursor)
                        {
                            var gapEnd = priorIndex == oldIps.Count ? point : BigInteger.Min(point, oldIps[priorIndex].First);
                            if (fallbacks != null) Describe(category, area!, Interval(cursor, gapEnd), block);
                            if (canBlock) EmitIp(cursor, gapEnd, block);
                            else plan.UnsafeWarnings.Add(Interval(cursor, gapEnd));
                            cursor = gapEnd;
                            continue;
                        }
                        var old = oldIps[priorIndex];
                        var end = BigInteger.Min(point, old.Last + 1);
                        if (fallbacks != null) Describe(category, area!, Interval(cursor, end), old.Owner);
                        EmitIp(cursor, end, old.Owner);
                        cursor = end;
                    }
                }
            }
            foreach (var (source, starts) in changes)
            {
                int delta = starts ? 1 : -1;
                UpdateIpOwner(targetOwners[source.Server], delta);
                int count = current.GetValueOrDefault(source) + delta;
                if (count == 0) current.Remove(source);
                else current[source] = count;
            }
            previous = point;
        }
        if (lastOwner != -1) (lastOwner == block ? plan.BlockedRoutes : plan.Routes[lastOwner]).RedirectIps.Add(Interval(runStart, runEnd));
        return plan;

        void Describe(string category, string conflict, string area, int owner)
        {
            if (fallbacks == null) return;
            string key = ChoiceKey(listsMode, category, conflict);
            if (!fallbacks.TryGetValue(key, out var areas)) fallbacks[key] = areas = [];
            areas.Add(new(area, owner == block ? null : owner));
        }

        void UpdateIpOwner(int owner, int delta)
        {
            int count = ipOwners.GetValueOrDefault(owner) + delta;
            if (count == 0) ipOwners.Remove(owner);
            else ipOwners[owner] = count;
        }

        void EmitIp(BigInteger start, BigInteger end, int owner)
        {
            if (lastOwner != owner || start != runEnd || (runStart > uint.MaxValue) != (start > uint.MaxValue))
            {
                if (lastOwner != -1) (lastOwner == block ? plan.BlockedRoutes : plan.Routes[lastOwner]).RedirectIps.Add(Interval(runStart, runEnd));
                lastOwner = owner;
                runStart = start;
            }
            runEnd = end;
        }

        int Select(string category, string value, IEnumerable<Origin> matched, List<string>? exclusions = null)
        {
            var origins = matched.Distinct().ToArray();
            if (origins.Length == 1) return origins[0].Server;
            var candidates = origins.Select(o => o.Server).Distinct()
                .DistinctBy(index => config.Servers[index].ProfileId == null ? $"anonymous/{index}" : targetIds[index])
                .Order().ToArray();
            if (candidates.Length == 1) return candidates[0];
            var stamp = Digest(new
            {
                Origins = origins.Select(o => o.Fingerprint).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                Exclusions = exclusions?.Order(StringComparer.Ordinal).ToArray() ?? []
            });
            var choice = choices.GetValueOrDefault(ChoiceKey(listsMode, category, value));
            var matching = choice?.Sources == stamp
                ? candidates.Where(index => config.Servers[index].ProfileId == choice.Profile).Take(2).ToArray() : [];
            int selected = matching.Length == 1 ? matching[0] : -1;
            plan.Conflicts.Add(new(listsMode, category, value, stamp, origins, candidates,
                selected < 0 ? null : choice!.Profile, choice != null && selected < 0));
            if (selected >= 0) return selected;
            if (plan.Warnings.Count < 100)
                plan.Warnings.Add(value + " — " + string.Join(", ", candidates.Select(i =>
                    string.IsNullOrEmpty(config.Servers[i].ConnectionName) ? $"Сервер {i + 1}" : config.Servers[i].ConnectionName)));
            else if (plan.Warnings.Count == 100) plan.Warnings.Add("Есть и другие пересечения.");
            return -1;
        }

        static void AddOrigin(Dictionary<string, List<Origin>> map, string value, Origin source)
        {
            if (!map.TryGetValue(value, out var rows)) map[value] = rows = [];
            rows.Add(source);
        }

        static string? Parent<T>(string name, Dictionary<string, T> map) =>
            Wildcards(name).FirstOrDefault(mask => mask != name && map.ContainsKey(mask));
    }

    private static string Interval(BigInteger start, BigInteger end) =>
        start == end - 1 ? Address(start) : $"{Address(start)}-{Address(end - 1)}";

    private static string Address(BigInteger ip) => ip > uint.MaxValue ? Ipv6Range.Format(ip) : $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}";

    private static (BigInteger First, BigInteger Last) Range(string value)
    {
        if (Ipv6Range.TryParse(value, out var range)) return (range.First, range.Last);
        var parts = value.Split('-');
        if (!ClientConfigCodec.TryReadIpv4(parts[0], out var first) ||
            !ClientConfigCodec.TryReadIpv4(parts[^1], out var last) || first > last)
            throw new InvalidDataException("Некорректный диапазон IP.");
        return (first, last);
    }

    private static IEnumerable<string> Wildcards(string name)
    {
        var suffix = name.StartsWith("*.") ? name[2..] : name;
        while (suffix.IndexOf('.') is int dot && dot > 0)
        {
            yield return "*." + suffix;
            suffix = suffix[(dot + 1)..];
        }
    }

    // Identify original rules for the confirmation preview. Never treat a warning's
    // abbreviated address or a matching subdomain as the rule to remove.
    internal static RuleList WithoutOverlaps(RuleList current, IEnumerable<ServerEntry> peers)
    {
        var apps = peers.SelectMany(p => p.RedirectProcesses).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var domains = peers.SelectMany(p => p.RedirectDomains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var masks = domains.SelectMany(Wildcards).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var occupied = new List<(BigInteger First, BigInteger Last)>();
        foreach (var range in peers.SelectMany(p => p.RedirectIps).Select(Range).Order())
        {
            if (occupied.Count == 0 || range.First > occupied[^1].Last + 1) occupied.Add(range);
            else occupied[^1] = (occupied[^1].First, BigInteger.Max(occupied[^1].Last, range.Last));
        }

        var remaining = new List<string>();
        foreach (var ip in current.Ips)
        {
            var (first, last) = Range(ip);
            int lo = 0, hi = occupied.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (occupied[mid].Last < first) lo = mid + 1;
                else hi = mid;
            }
            if (lo == occupied.Count || occupied[lo].First > last) { remaining.Add(ip); continue; }
            for (int i = lo; i < occupied.Count && occupied[i].First <= last; i++)
            {
                if (first < occupied[i].First) Keep(first, occupied[i].First - 1);
                first = occupied[i].Last + 1;
            }
            if (first <= last) Keep(first, last);
        }

        void Keep(BigInteger start, BigInteger end)
        {
            if (remaining.Count >= Limit)
                throw new InvalidDataException("После разделения диапазонов слишком много правил. Измените диапазоны вручную.");
            remaining.Add(start == end ? Address(start) : $"{Address(start)}-{Address(end)}");
        }

        return current with
        {
            Apps = current.Apps.Where(a => !apps.Contains(a)).ToArray(),
            Domains = current.Domains.Where(d => !domains.Contains(d) && !masks.Contains(d) && !Wildcards(d).Any(domains.Contains)).ToArray(),
            Ips = remaining.ToArray()
        };
    }

    internal static string? Overlap(RuleList a, RuleList b)
    {
        var same = a.Apps.Intersect(b.Apps, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (same != null) return same;
        var left = a.Domains.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var right = b.Domains.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var d in left)
            if (right.Contains(d) || Wildcards(d).Any(right.Contains)) return d;
        foreach (var d in right)
            if (Wildcards(d).Any(left.Contains)) return d;
        var x = a.Ips.Select(Range).Order().ToArray();
        var y = b.Ips.Select(Range).Order().ToArray();
        for (int i = 0, j = 0; i < x.Length && j < y.Length;)
        {
            if (x[i].Last < y[j].First) i++;
            else if (y[j].Last < x[i].First) j++;
            else return Address(BigInteger.Max(x[i].First, y[j].First));
        }
        return null;
    }
}
