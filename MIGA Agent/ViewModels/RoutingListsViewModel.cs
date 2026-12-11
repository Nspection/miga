using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

/// <summary>
/// Черновик библиотеки списков и её применённая копия. Изменения черновика не трогают
/// config.json до Apply: MainViewModel кладёт их в config.json.draft.json.
/// </summary>
public sealed partial class RoutingListsViewModel : ObservableObject
{
    private RoutingListsDocument? _draft;
    private RoutingListsDocument? _applied;

    internal event Action? Changed;

    /// <summary>Черновик, который уйдёт в config.json при Apply.</summary>
    public RoutingListsDocument? Draft => _draft;

    /// <summary>Библиотека из применённого config.json.</summary>
    public RoutingListsDocument? Applied => _applied;

    public bool IsEnabled => _draft?.Enabled == true;

    public IReadOnlyList<RouteList> Lists => _draft?.Lists ?? (IReadOnlyList<RouteList>)Array.Empty<RouteList>();

    internal bool HasChanges => !RoutingListsCompiler.SameDocument(_draft, _applied);

    internal RoutingListsDocument? PendingDocument() => HasChanges && _draft != null
        ? RoutingListsCompiler.Clone(_draft) : null;

    public RouteList? Find(string id) => RoutingListsCompiler.Find(_draft, id);

    public bool IsPending(string id) => RoutingListsCompiler.IsPending(_draft, _applied, id);

    public IReadOnlyList<ListConflict> ConflictsFor(string id, IReadOnlyList<ServerEntry> rows) =>
        _draft == null ? Array.Empty<ListConflict>() : RoutingListsCompiler.ConflictsFor(_draft, id, rows);

    internal void Accept(RoutingListsDocument? applied)
    {
        _applied = applied == null ? null : RoutingListsCompiler.Clone(applied);
        // A restart must keep the applied library as the editable draft; otherwise the next Apply
        // would write routing_lists: null and silently delete the names and the inactive set.
        if (_draft == null && applied != null) _draft = RoutingListsCompiler.Clone(applied);
        Raise();
    }

    internal void RestoreDraft(RoutingListsDocument? draft)
    {
        _draft = draft == null ? null : RoutingListsCompiler.Clone(draft);
        Raise();
    }

    /// <summary>Удаление профиля: черновик тоже теряет привязку, несохранённые правки остаются.</summary>
    internal void DetachServer(string key)
    {
        if (_draft == null) return;
        RoutingListsCompiler.DetachServer(_draft, key);
        Raise();
    }

    /// <summary>Замена приглашения: переносим ключ и в незаписанном черновике.</summary>
    internal void RemapServer(string oldKey, string newKey)
    {
        if (_draft == null) return;
        RoutingListsCompiler.RemapServer(_draft, oldKey, newKey);
        Raise();
    }

    /// <summary>Включение режима: засевание при первом включении, Ordinary с применённого конфига.</summary>
    internal void Enable(ClientConfig applied)
    {
        // When the mode is already applied, redirect_* contains the compiled union and must not
        // become the inactive ordinary set.
        bool wasEnabled = applied.RoutingLists?.Enabled == true;
        if (_draft == null || !_draft.Seeded) _draft = RoutingListsCompiler.Seed(applied);
        _draft.Enabled = true;
        _draft.Seeded = true;
        if (!wasEnabled)
            _draft.Ordinary = RoutingListsCompiler.SnapshotOrdinary(applied);
        Raise();
    }

    internal void Disable()
    {
        if (_draft == null) return;
        _draft.Enabled = false;
        Raise();
    }

    /// <summary>
    /// Пока режим выключается, обычный редактор — источник истины: его строки записываются в
    /// неактивный набор, чтобы Apply не подменил правки пользователя снимком до включения списков.
    /// Keys and order of the applied <c>ordinary</c> stay stable: existing records are replaced in
    /// place, records of servers that are no longer present are kept, new servers are appended.
    /// </summary>
    internal void SyncOrdinary(IReadOnlyList<ServerEntry> rows)
    {
        if (_draft is not { Enabled: false } draft) return;
        var fresh = new List<(string Key, OrdinaryRules Rules)>();
        var byKey = new Dictionary<string, OrdinaryRules>(StringComparer.Ordinal);
        var rowKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            string key = RoutingListsCompiler.RuleKey(row);
            rowKeys.Add(key);
            if (row.RedirectProcesses.Count == 0 && row.RedirectIps.Count == 0 && row.RedirectDomains.Count == 0)
                continue;
            var rules = new OrdinaryRules
            {
                Server = key,
                Apps = row.RedirectProcesses.ToList(),
                Ipv4 = row.RedirectIps.ToList(),
                Domains = row.RedirectDomains.ToList()
            };
            fresh.Add((rules.Server, rules));
            byKey[rules.Server] = rules;
        }
        var result = new List<OrdinaryRules>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rules in draft.Ordinary)
        {
            if (byKey.TryGetValue(rules.Server, out var current))
            {
                result.Add(current);
                used.Add(rules.Server);
            }
            else if (!rowKeys.Contains(rules.Server))
            {
                // Сохранённая запись сервера, которого сейчас нет среди строк: не теряем её.
                result.Add(rules);
            }
        }
        foreach (var (key, rules) in fresh)
            if (!used.Contains(key)) result.Add(rules);
        if (result.Count == draft.Ordinary.Count && result.Zip(draft.Ordinary).All(pair => SameOrdinary(pair.First, pair.Second)))
            return;
        draft.Ordinary = result;
    }

    private static bool SameOrdinary(OrdinaryRules left, OrdinaryRules right) =>
        left.Server == right.Server &&
        left.Apps.Count == right.Apps.Count && new HashSet<string>(left.Apps, StringComparer.OrdinalIgnoreCase).SetEquals(right.Apps) &&
        left.Ipv4.Count == right.Ipv4.Count && new HashSet<string>(left.Ipv4, StringComparer.Ordinal).SetEquals(right.Ipv4) &&
        left.Domains.Count == right.Domains.Count && new HashSet<string>(left.Domains, StringComparer.Ordinal).SetEquals(right.Domains);

    /// <summary>Шлюз 1: включение проверяет пересечения. Возвращает конфликты, блокирующие операцию.</summary>
    public IReadOnlyList<ListConflict> SetListEnabled(string id, bool enabled, IReadOnlyList<ServerEntry> rows)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        if (!enabled)
        {
            list.Enabled = false;
            Raise();
            return Array.Empty<ListConflict>();
        }
        var probe = CopyOf(list);
        probe.Enabled = true;
        var conflicts = ConflictsForValue(probe, rows);
        if (conflicts.Count > 0) return conflicts;
        list.Enabled = true;
        Raise();
        return Array.Empty<ListConflict>();
    }

    /// <summary>Шлюз 2: смена сервера включённого списка.</summary>
    public IReadOnlyList<ListConflict> SetListServer(string id, string? serverKey, IReadOnlyList<ServerEntry> rows)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        string? previous = list.Server;
        list.Server = serverKey;
        if (!list.Enabled) { Raise(); return Array.Empty<ListConflict>(); }
        var conflicts = ConflictsFor(id, rows);
        if (conflicts.Count == 0) { Raise(); return conflicts; }
        list.Server = previous;
        return conflicts;
    }

    /// <summary>Шлюз 3: сохранение состава включённого списка.</summary>
    public IReadOnlyList<ListConflict> SaveEntries(string id, RedirectKind kind, IEnumerable<string> values,
        IReadOnlyList<ServerEntry> rows, bool skipConflicting = false)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        var additions = Normalize(kind, values);
        if (additions.Length == 0) return Array.Empty<ListConflict>();
        if (list.Enabled && list.Server != null)
        {
            var probe = new RouteList
            {
                Id = list.Id, Name = list.Name, Server = list.Server, Enabled = true,
                Apps = kind == RedirectKind.Process ? additions.ToList() : new List<string>(),
                Ipv4 = kind == RedirectKind.Ip ? additions.ToList() : new List<string>(),
                Domains = kind == RedirectKind.Domain ? additions.ToList() : new List<string>()
            };
            var conflicts = ConflictsForValue(probe, rows);
            if (conflicts.Count > 0)
            {
                if (!skipConflicting) return conflicts;
                foreach (var conflict in conflicts)
                {
                    var other = Find(conflict.OtherListId);
                    if (other == null) continue;
                    additions = additions.Where(value => !Exact(kind, value, other)).ToArray();
                }
                probe.Apps = kind == RedirectKind.Process ? additions.ToList() : new List<string>();
                probe.Ipv4 = kind == RedirectKind.Ip ? additions.ToList() : new List<string>();
                probe.Domains = kind == RedirectKind.Domain ? additions.ToList() : new List<string>();
                var remaining = ConflictsForValue(probe, rows);
                if (remaining.Count > 0) return remaining;
            }
        }
        var target = kind switch
        {
            RedirectKind.Process => list.Apps,
            RedirectKind.Ip => list.Ipv4,
            _ => list.Domains
        };
        if (MergedCount(kind, target, additions) > RoutingListsCompiler.MaxEntries)
            throw EntryLimit(list, rows, KindLabel(kind));
        foreach (string value in additions)
            if (!target.Contains(value, StringComparer.OrdinalIgnoreCase)) target.Add(value);
        Raise();
        return Array.Empty<ListConflict>();
    }

    public sealed record HostComposition(IReadOnlyList<string> Ipv4, IReadOnlyList<string> Ipv6,
        IReadOnlyList<string> Domains);

    internal static HostComposition ParseHosts(IEnumerable<string> hosts)
    {
        var ipv4 = new List<string>();
        var ipv6 = new List<string>();
        var domains = new List<string>();
        foreach (string host in hosts)
        {
            string value = host.Trim();
            if (value.Length == 0) continue;
            if (value.Contains(':'))
            {
                string? parsed = RoutingRuleInput.NormalizeIpv6(value);
                if (parsed == null) throw new InvalidDataException("неверный формат IPv6");
                ipv6.Add(parsed);
            }
            else if (Ipv4Range.TryParse(value, out var range))
            {
                ipv4.Add(range.ToString());
            }
            else domains.Add(UserPackageCodec.Domain(value) ?? throw new InvalidDataException("неверный формат домена"));
        }
        return new HostComposition(
            ipv4.Distinct().OrderBy(value => Ipv4Range.TryParse(value, out var range) ? range.First : 0).ToArray(),
            ipv6.Distinct().OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            domains.Distinct().OrderBy(value => value, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Atomic edit: normalize, replace one value, deduplicate, conflict-check, then publish once.</summary>
    public IReadOnlyList<ListConflict> ReplaceEntry(string id, RedirectKind kind, string oldValue, string newValue,
        IReadOnlyList<ServerEntry> rows, bool skipConflicting = false)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        string oldNormalized = Normalize(kind, new[] { oldValue }).FirstOrDefault() ?? oldValue;
        string? newNormalized = Normalize(kind, new[] { newValue }).FirstOrDefault();
        if (newNormalized == null || newNormalized == oldNormalized) return Array.Empty<ListConflict>();
        var candidate = CopyOf(list);
        switch (kind)
        {
            case RedirectKind.Process:
                candidate.Apps.RemoveAll(value => string.Equals(value, oldNormalized, StringComparison.OrdinalIgnoreCase));
                if (!candidate.Apps.Contains(newNormalized, StringComparer.OrdinalIgnoreCase)) candidate.Apps.Add(newNormalized);
                break;
            case RedirectKind.Ip:
                candidate.Ipv4.RemoveAll(value =>
                    Ipv4Range.TryParse(value, out var range) && Ipv4Range.TryParse(oldNormalized, out var oldRange) && range == oldRange);
                if (Ipv4Range.TryParse(newNormalized, out var newRange) && !candidate.Ipv4.Any(value =>
                        Ipv4Range.TryParse(value, out var range) && range == newRange)) candidate.Ipv4.Add(newRange.ToString());
                break;
            case RedirectKind.Domain:
                candidate.Domains.RemoveAll(value => string.Equals(value, oldNormalized, StringComparison.Ordinal));
                if (!candidate.Domains.Contains(newNormalized, StringComparer.Ordinal)) candidate.Domains.Add(newNormalized);
                break;
        }
        var conflicts = list.Enabled && list.Server != null ? ConflictsForValue(candidate, rows) : Array.Empty<ListConflict>();
        if (candidate.Apps.Count > RoutingListsCompiler.MaxEntries ||
            candidate.Ipv4.Count > RoutingListsCompiler.MaxEntries ||
            candidate.Ipv6.Count > RoutingListsCompiler.MaxEntries ||
            candidate.Domains.Count > RoutingListsCompiler.MaxEntries)
            throw EntryLimit(list, rows, kind switch
            {
                RedirectKind.Process => "Приложения",
                RedirectKind.Ip => "Адреса",
                _ => "Домены",
            });
        if (conflicts.Count > 0) return skipConflicting ? Array.Empty<ListConflict>() : conflicts;
        list.Apps = candidate.Apps;
        list.Ipv4 = candidate.Ipv4;
        list.Domains = candidate.Domains;
        Raise();
        return Array.Empty<ListConflict>();
    }

    /// <summary>Замена состава (A11/W12): адреса и домены одной многострочной формы.</summary>
    public IReadOnlyList<ListConflict> ReplaceHosts(string id, IEnumerable<string> hosts, IReadOnlyList<ServerEntry> rows,
        bool skipConflicting = false)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        var parsed = ParseHosts(hosts);
        var ipv4 = parsed.Ipv4.ToList();
        var ipv6 = parsed.Ipv6.ToList();
        var domains = parsed.Domains.ToList();
        var previous = (list.Ipv4, list.Ipv6, list.Domains);
        if (ipv4.Distinct().Count() > RoutingListsCompiler.MaxEntries) throw EntryLimit(list, rows, "Адреса");
        if (ipv6.Distinct().Count() > RoutingListsCompiler.MaxEntries) throw EntryLimit(list, rows, "Адреса");
        if (domains.Distinct().Count() > RoutingListsCompiler.MaxEntries) throw EntryLimit(list, rows, "Домены");
        list.Ipv4 = ipv4.Distinct().OrderBy(value => Ipv4Range.TryParse(value, out var range) ? range.First : 0).ToList();
        list.Ipv6 = ipv6.Distinct().OrderBy(value => value, StringComparer.Ordinal).ToList();
        list.Domains = domains.Distinct().OrderBy(value => value, StringComparer.Ordinal).ToList();
        if (list.Enabled && list.Server != null)
        {
            var probe = new RouteList { Id = list.Id, Name = list.Name, Server = list.Server, Enabled = true,
                Ipv4 = list.Ipv4, Domains = list.Domains };
            var conflicts = ConflictsForValue(probe, rows);
            if (conflicts.Count > 0 && skipConflicting)
            {
                foreach (var conflict in conflicts)
                {
                    var other = Find(conflict.OtherListId);
                    if (other == null) continue;
                    var otherIps = other.Ipv4.Select(value => Ipv4Range.TryParse(value, out var range) ? range : default).ToHashSet();
                    list.Ipv4.RemoveAll(value => Ipv4Range.TryParse(value, out var range) && otherIps.Contains(range));
                    list.Domains.RemoveAll(value => other.Domains.Contains(value, StringComparer.Ordinal));
                }
                probe = new RouteList { Id = list.Id, Name = list.Name, Server = list.Server, Enabled = true,
                    Ipv4 = list.Ipv4, Domains = list.Domains };
                conflicts = ConflictsForValue(probe, rows);
            }
            if (conflicts.Count > 0)
            {
                list.Ipv4 = previous.Ipv4; list.Ipv6 = previous.Ipv6; list.Domains = previous.Domains;
                return conflicts;
            }
        }
        Raise();
        return Array.Empty<ListConflict>();
    }

    public void RemoveEntries(string id, RedirectKind kind, IEnumerable<string> values)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        var keys = new HashSet<string>(values.Select(value => Normalize(kind, new[] { value }).FirstOrDefault() ?? value),
            StringComparer.OrdinalIgnoreCase);
        switch (kind)
        {
            case RedirectKind.Process:
                list.Apps.RemoveAll(value => keys.Contains(value));
                break;
            case RedirectKind.Ip:
                var ranges = values.Select(value => Ipv4Range.TryParse(value, out var range) ? range : default).ToHashSet();
                list.Ipv4.RemoveAll(value => Ipv4Range.TryParse(value, out var range) && ranges.Contains(range));
                break;
            default:
                var patterns = new HashSet<string>(values.Select(value => UserPackageCodec.Domain(value) ?? value), StringComparer.Ordinal);
                list.Domains.RemoveAll(value => patterns.Contains(value));
                break;
        }
        Raise();
    }

    /// <summary>IPv6 is not routed on Windows, but an imported rule must stay visible and removable.</summary>
    public void RemoveIpv6(string id, IEnumerable<string> values)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        var valuesSet = values.ToHashSet(StringComparer.Ordinal);
        list.Ipv6.RemoveAll(valuesSet.Contains);
        Raise();
    }

    public void ReplaceIpv6(string id, string oldValue, string newValue)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        string normalized = RoutingRuleInput.NormalizeIpv6(newValue) ?? throw new InvalidDataException("Неверный формат IPv6.");
        int index = list.Ipv6.FindIndex(value => string.Equals(value, oldValue, StringComparison.Ordinal));
        if (index < 0) return;
        list.Ipv6[index] = normalized;
        list.Ipv6 = list.Ipv6.Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList();
        Raise();
    }

    /// <summary>W6 «Удалить все» must not silently clear the other tabs.</summary>
    public void ClearEntries(string id, RedirectKind kind)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        switch (kind)
        {
            case RedirectKind.Process: list.Apps.Clear(); break;
            case RedirectKind.Ip: list.Ipv4.Clear(); list.Ipv6.Clear(); break;
            default: list.Domains.Clear(); break;
        }
        Raise();
    }

    public void Clear(string id)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        list.Apps.Clear(); list.Ipv4.Clear(); list.Ipv6.Clear(); list.Domains.Clear();
        Raise();
    }

    public RouteList Create(string name) => Add(name);

    public RouteList CreateList(string name) => Add(name);

    private RouteList Add(string name)
    {
        if (_draft == null) throw new InvalidOperationException("Режим списков выключен");
        string? valid = ValidName(name);
        if (valid == null) throw new InvalidOperationException("Введите название списка (до 80 символов)");
        if (_draft.Lists.Count >= RoutingListsCompiler.MaxLists)
            throw new InvalidOperationException("Списков может быть не больше 100.");
        var list = new RouteList { Id = Guid.NewGuid().ToString("D"), Name = valid };
        _draft.Lists.Add(list);
        Raise();
        return list;
    }

    public void Rename(string id, string name)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        list.Name = ValidName(name) ?? throw new InvalidOperationException("Введите название списка (до 80 символов)");
        Raise();
    }

    public void Delete(string id)
    {
        if (_draft == null) return;
        _draft.Lists.RemoveAll(list => list.Id == id);
        Raise();
    }

    // Каждое разрешение — одно изменение черновика (одна запись в draft.json) и повторная
    // проверка; если остались другие пересечения, список остаётся выключенным.

    public enum ServerFixKind { DisableOther, RemoveCommon, MoveServer }

    public sealed record ServerFix(ServerFixKind Kind, string OtherId);

    /// <summary>One transaction: move to target, apply all accumulated fixes, verify, then publish once.</summary>
    public IReadOnlyList<ListConflict> ResolveServerChange(string id, string? target,
        IReadOnlyList<ServerFix> fixes, IReadOnlyList<ServerEntry> rows)
    {
        if (_draft == null) return Array.Empty<ListConflict>();
        var clone = RoutingListsCompiler.Clone(_draft);
        var list = clone.Lists.FirstOrDefault(item => item.Id == id) ??
            throw new InvalidOperationException("Список не найден");
        list.Server = target;
        foreach (var fix in fixes)
        {
            var other = clone.Lists.FirstOrDefault(item => item.Id == fix.OtherId) ??
                throw new InvalidOperationException("Список не найден");
            switch (fix.Kind)
            {
                case ServerFixKind.DisableOther:
                    other.Enabled = false;
                    break;
                case ServerFixKind.MoveServer:
                    list.Server = other.Server;
                    break;
                case ServerFixKind.RemoveCommon:
                    var otherApps = new HashSet<string>(other.Apps, StringComparer.OrdinalIgnoreCase);
                    var otherRanges = other.Ipv4.Select(value => Ipv4Range.TryParse(value, out var range) ? range : default).ToHashSet();
                    var otherDomains = new HashSet<string>(other.Domains, StringComparer.Ordinal);
                    list.Apps.RemoveAll(otherApps.Contains);
                    list.Ipv4.RemoveAll(value => Ipv4Range.TryParse(value, out var range) && otherRanges.Contains(range));
                    list.Domains.RemoveAll(otherDomains.Contains);
                    break;
            }
        }
        list.Enabled = true;
        var remaining = RoutingListsCompiler.ConflictsFor(clone, id, rows);
        if (remaining.Count > 0) return remaining;
        _draft = clone;
        Raise();
        return Array.Empty<ListConflict>();
    }

    /// <summary>Разрешение «Выключить «X»» из A7/W7.</summary>
    public IReadOnlyList<ListConflict> DisableOther(string id, string otherId, IReadOnlyList<ServerEntry> rows)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        var other = Find(otherId) ?? throw new InvalidOperationException("Список не найден");
        other.Enabled = false;
        var probe = CopyOf(list);
        probe.Enabled = true;
        var remaining = ConflictsForValue(probe, rows);
        if (remaining.Count == 0) list.Enabled = true;
        Raise();
        return remaining;
    }

    /// <summary>Разрешение «Сменить сервер»: привязка к серверу другого списка и включение.</summary>
    public IReadOnlyList<ListConflict> MoveToServer(string id, string otherId, IReadOnlyList<ServerEntry> rows)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        var other = Find(otherId) ?? throw new InvalidOperationException("Список не найден");
        list.Server = other.Server;
        var probe = CopyOf(list);
        probe.Enabled = true;
        var remaining = ConflictsForValue(probe, rows);
        if (remaining.Count == 0) list.Enabled = true;
        Raise();
        return remaining;
    }

    /// <summary>Разрешение «Убрать общие элементы»: вычитает точные совпадения другого списка.</summary>
    public IReadOnlyList<ListConflict> RemoveCommon(string id, string otherId, IReadOnlyList<ServerEntry> rows)
    {
        var list = Find(id) ?? throw new InvalidOperationException("Список не найден");
        var other = Find(otherId) ?? throw new InvalidOperationException("Список не найден");
        var otherApps = new HashSet<string>(other.Apps, StringComparer.OrdinalIgnoreCase);
        var otherRanges = other.Ipv4.Select(value => Ipv4Range.TryParse(value, out var range) ? range : default).ToHashSet();
        var otherDomains = new HashSet<string>(other.Domains, StringComparer.Ordinal);
        list.Apps.RemoveAll(otherApps.Contains);
        list.Ipv4.RemoveAll(value => Ipv4Range.TryParse(value, out var range) && otherRanges.Contains(range));
        list.Domains.RemoveAll(otherDomains.Contains);
        var probe = CopyOf(list);
        probe.Enabled = true;
        var remaining = ConflictsForValue(probe, rows);
        if (remaining.Count == 0) list.Enabled = true;
        Raise();
        return remaining;
    }

    private IReadOnlyList<ListConflict> ConflictsForValue(RouteList probe, IReadOnlyList<ServerEntry> rows)
    {
        if (_draft == null) return Array.Empty<ListConflict>();
        var library = RoutingListsCompiler.Clone(_draft);
        library.Enabled = true;
        library.Lists = library.Lists.Select(list => list.Id == probe.Id ? probe : list).ToList();
        return RoutingListsCompiler.ConflictsFor(library, probe.Id, rows);
    }

    private static RouteList CopyOf(RouteList list) => new()
    {
        Id = list.Id, Name = list.Name, Server = list.Server, Enabled = list.Enabled,
        Apps = list.Apps.ToList(), Ipv4 = list.Ipv4.ToList(), Ipv6 = list.Ipv6.ToList(), Domains = list.Domains.ToList()
    };

    private static int MergedCount(RedirectKind kind, IEnumerable<string> target, IEnumerable<string> additions) => kind switch
    {
        RedirectKind.Process => target.Concat(additions).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
        RedirectKind.Ip => target.Concat(additions)
            .Select(value => Ipv4Range.TryParse(value, out var range) ? range : default).Distinct().Count(),
        _ => target.Concat(additions).Distinct(StringComparer.Ordinal).Count()
    };

    private static string KindLabel(RedirectKind kind) => kind switch
    {
        RedirectKind.Process => "Приложения",
        RedirectKind.Ip => "Адреса",
        _ => "Домены"
    };

    private static InvalidDataException EntryLimit(RouteList list, IReadOnlyList<ServerEntry> rows, string kind)
    {
        var row = list.Server == null ? null : rows.FirstOrDefault(candidate =>
            !string.IsNullOrEmpty(candidate.ProfileId) && "vpn:" + candidate.ProfileId == list.Server);
        string message = row != null
            ? RoutingListsCompiler.EntryLimitMessage(row, kind)
            : $"В списке «{list.Name}» больше 10 000 правил типа «{kind}». Сократите список.";
        return new InvalidDataException(message);
    }

    private static bool Exact(RedirectKind kind, string value, RouteList other) => kind switch
    {
        RedirectKind.Process => other.Apps.Contains(value, StringComparer.OrdinalIgnoreCase),
        RedirectKind.Ip => other.Ipv4.Any(candidate =>
            Ipv4Range.TryParse(candidate, out var left) && Ipv4Range.TryParse(value, out var right) && left == right),
        _ => other.Domains.Contains(value, StringComparer.Ordinal)
    };

    private static string[] Normalize(RedirectKind kind, IEnumerable<string> values) => kind switch
    {
        RedirectKind.Process => values.Select(value => RoutingRuleInput.Normalize(RedirectKind.Process, value)
            ?? throw new InvalidDataException($"Недопустимое имя процесса: {value}"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        RedirectKind.Ip => values.Select(value => Ipv4Range.TryParse(value, out var range)
            ? range.ToString() : throw new InvalidDataException($"Недопустимый адрес: {value}"))
            .Distinct().ToArray(),
        _ => values.Select(value => UserPackageCodec.Domain(value)
            ?? throw new InvalidDataException($"Недопустимый домен: {value}"))
            .Distinct(StringComparer.Ordinal).ToArray()
    };

    private static string? ValidName(string value)
    {
        string name = value.Trim();
        return name.Length is > 0 and <= 80 && !name.Any(char.IsControl) ? name : null;
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(Draft));
        OnPropertyChanged(nameof(Lists));
        OnPropertyChanged(nameof(IsEnabled));
        Changed?.Invoke();
    }
}
