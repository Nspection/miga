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
        if (Warnings.Count != 0)
            throw new InvalidDataException("Разрешите пересечения маршрутов перед применением. " + string.Join(Environment.NewLine, Warnings.Take(5)));
    }

    internal static bool ListsEnabled(ClientConfig config, ServerEntry server) =>
        config.RoutingState?.Enabled ?? (config.RuleLists.Count > 0 || !server.Binding.Manual);

    internal static RulePlan Create(ClientConfig config, bool checkPaused = false)
    {
        var plan = new RulePlan();
        var apps = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var domains = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var bounds = new SortedDictionary<BigInteger, List<(int Server, int Delta)>>();
        var byId = config.RuleLists.ToDictionary(l => l.Id);
        for (int i = 0; i < config.Servers.Count; i++)
        {
            var server = config.Servers[i];
            plan.Routes.Add(new());
            if (!server.Enabled || server.HiddenFromRoutes || server.RequiresInvitation) continue;
            if (!checkPaused && config.RoutingMode == "full") continue;
            bool lists = ListsEnabled(config, server);
            if (!lists || server.Binding.Manual) Add(server.RedirectProcesses, server.RedirectDomains, server.RedirectIps);
            if (!lists) continue;
            foreach (var (id, active) in server.Binding.Lists)
                if (active && byId.TryGetValue(id, out var list)) Add(list.Apps, list.Domains, list.Ips);

            void Add(IEnumerable<string> processes, IEnumerable<string> names, IEnumerable<string> ips)
            {
                foreach (var app in processes) Owners(apps, app).Add(i);
                foreach (var domain in names) Owners(domains, domain).Add(i);
                foreach (var ip in ips)
                {
                    var (first, last) = Range(ip);
                    if (!bounds.TryGetValue(first, out var start)) bounds[first] = start = [];
                    if (!bounds.TryGetValue(last + 1, out var end)) bounds[last + 1] = end = [];
                    start.Add((i, 1));
                    end.Add((i, -1));
                }
            }
        }
        foreach (var (app, owners) in apps)
            if (owners.Count == 1) plan.Routes[owners.First()].RedirectProcesses.Add(app);
            else Warn(app, owners);
        foreach (var (domain, owners) in domains)
        {
            var covered = new HashSet<int>();
            var matches = new HashSet<int>(owners);
            foreach (var suffix in Wildcards(domain))
                if (domains.TryGetValue(suffix, out var also))
                {
                    matches.UnionWith(also);
                    if (!suffix.Equals(domain, StringComparison.OrdinalIgnoreCase)) covered.UnionWith(also);
                }
            foreach (var i in owners)
                if (!covered.Contains(i)) plan.Routes[i].RedirectDomains.Add(domain);
            if (matches.Count > 1) Warn(domain, matches);
        }
        var current = new Dictionary<int, int>();
        BigInteger previous = 0, runStart = 0;
        int lastOwner = -1;
        foreach (var (point, changes) in bounds)
        {
            int owner = current.Count == 1 ? current.Keys.First() : -1;
            if (lastOwner != owner)
            {
                if (lastOwner >= 0) plan.Routes[lastOwner].RedirectIps.Add(Interval(runStart, previous));
                runStart = previous;
                lastOwner = owner;
            }
            if (current.Count > 1) Warn(Interval(previous, point), current.Keys);
            foreach (var (server, delta) in changes)
            {
                current[server] = current.GetValueOrDefault(server) + delta;
                if (current[server] == 0) current.Remove(server);
            }
            previous = point;
        }
        if (lastOwner >= 0) plan.Routes[lastOwner].RedirectIps.Add(Interval(runStart, previous));
        return plan;

        static string Interval(BigInteger start, BigInteger end) =>
            start == end - 1 ? Address(start) : $"{Address(start)}-{Address(end - 1)}";

        static HashSet<int> Owners(Dictionary<string, HashSet<int>> map, string value) =>
            map.TryGetValue(value, out var found) ? found : map[value] = [];

        void Warn(string value, IEnumerable<int> owners)
        {
            if (plan.Warnings.Count < 100) plan.Warnings.Add(value + " — " + string.Join(", ", owners.Select(i =>
                string.IsNullOrEmpty(config.Servers[i].ConnectionName) ? $"Сервер {i+1}" : config.Servers[i].ConnectionName)));
            else if (plan.Warnings.Count == 100) plan.Warnings.Add("Есть и другие пересечения.");
        }
    }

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
