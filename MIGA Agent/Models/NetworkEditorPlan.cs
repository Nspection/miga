using System.Text.Json;

namespace MIGA_Agent.Models;

public enum PendingChangeSource
{
    Draft,
    PersistedNotApplied
}

/// <summary>
/// A user-facing pending change. It deliberately contains no credential or invitation data.
/// </summary>
public sealed record PendingChange(string Key, string Text, PendingChangeSource Source);

/// <summary>
/// MIGA-32 network projection. Metadata is saved immediately and therefore must never
/// make the network editor dirty. The persisted config schema is not changed: comparison
/// is performed on a normalized in-memory copy.
/// </summary>
public static class NetworkEditorPlan
{
    public static bool NetworkEquals(ClientConfig? left, ClientConfig? right) =>
        string.Equals(NetworkFingerprint(left), NetworkFingerprint(right), StringComparison.Ordinal);

    public static string NetworkFingerprint(ClientConfig? config)
    {
        if (config is null) return "";
        return JsonSerializer.Serialize(NetworkView(config));
    }

    /// <summary>
    /// Produces the declared-network view. Names of profiles and rule lists, logging,
    /// update/package provenance and local-admin markers are metadata.
    /// </summary>
    public static ClientConfig NetworkView(ClientConfig config)
    {
        var copy = JsonSerializer.Deserialize<ClientConfig>(JsonSerializer.Serialize(config))!;
        copy.ConfigVersion = 0;
        copy.LogLevel = "";
        copy.RuleLists = copy.RuleLists.Select(list => list with
        {
            Name = "", Source = null, RemoteId = 0, Version = 0
        }).ToList();
        copy.Servers = copy.Servers.Select(server =>
        {
            server.ConnectionName = "";
            server.PackageImportSources = null;
            server.LocalAdminOnly = false;
            return server;
        }).ToList();
        return copy;
    }

    public static IReadOnlyList<PendingChange> Describe(ClientConfig? persisted, ClientConfig? edited)
    {
        if (persisted is null || edited is null) return [];
        var persistedNames = persisted.Servers.GroupBy(ServerKey).ToDictionary(group => group.Key, group => group.First().ConnectionName);
        var editedNames = edited.Servers.GroupBy(ServerKey).ToDictionary(group => group.Key, group => group.First().ConnectionName);
        persisted = NetworkView(persisted);
        edited = NetworkView(edited);
        var changes = new List<PendingChange>();
        void Add(string key, string text)
        {
            if (!changes.Any(item => item.Key == key))
                changes.Add(new PendingChange(key, text, PendingChangeSource.Draft));
        }

        if (persisted.RoutingMode != edited.RoutingMode)
            Add("routing-mode", $"Режим туннеля: {ModeLabel(persisted.RoutingMode)} → {ModeLabel(edited.RoutingMode)}");
        if (persisted.PrimaryProfileId != edited.PrimaryProfileId)
            Add("primary", $"Основной сервер: {NameFor(persistedNames, persisted.PrimaryProfileId, persisted)} → {NameFor(editedNames, edited.PrimaryProfileId, edited)}");
        if (persisted.FullRoutingProfileId != edited.FullRoutingProfileId)
            Add("full-primary", $"Сервер полного режима: {NameFor(persistedNames, persisted.FullRoutingProfileId, persisted)} → {NameFor(editedNames, edited.FullRoutingProfileId, edited)}");
        if (persisted.DnsResolverEnabled != edited.DnsResolverEnabled)
            Add("dns", $"Встроенный DNS: {OnOff(persisted.DnsResolverEnabled)} → {OnOff(edited.DnsResolverEnabled)}");
        if (persisted.TunnelMaxMss != edited.TunnelMaxMss)
            Add("mss", $"TCP MSS: {persisted.TunnelMaxMss} → {edited.TunnelMaxMss}");
        if (persisted.MaxProtocolVersion != edited.MaxProtocolVersion)
            Add("protocol", $"Версия протокола: {persisted.MaxProtocolVersion} → {edited.MaxProtocolVersion}");
        if (!JsonEquals(persisted.PendingPackageRouting, edited.PendingPackageRouting))
            Add("package-routing", "Маршрут импортированного пакета ожидает применения");
        if (!JsonEquals(persisted.RoutingState, edited.RoutingState))
            Add("routing-state", "Режим правил маршрутизации ожидает применения");
        if (!JsonEquals(persisted.Choices, edited.Choices))
            Add("routing-choices", "Изменены назначения пересекающихся маршрутов");
        if (!JsonEquals(persisted.RuleLists, edited.RuleLists))
            Add("rule-lists", "Состав правил маршрутизации изменён");

        var before = persisted.Servers.ToDictionary(ServerKey, server => server);
        var after = edited.Servers.ToDictionary(ServerKey, server => server);
        foreach (var (key, server) in after)
        {
            var name = editedNames.GetValueOrDefault(key, "");
            var label = string.IsNullOrWhiteSpace(name) ? "VPN-профиль" : $"«{name}»";
            if (!before.TryGetValue(key, out var old))
            {
                if (server.Enabled && !server.RequiresInvitation && !server.HiddenFromRoutes)
                    Add("profile:" + key, $"Добавить VPN-профиль {label} в следующее подключение");
                continue;
            }
            if (old.Enabled != server.Enabled)
                Add("enabled:" + key, $"Профиль {label}: {OnOff(old.Enabled)} → {OnOff(server.Enabled)}");
            if (old.HiddenFromRoutes != server.HiddenFromRoutes)
                Add("visibility:" + key, $"Профиль {label}: видимость в маршрутах изменена");
            if (old.ServerIp != server.ServerIp)
                Add("address:" + key, $"Адрес VPN-сервера: {old.ServerIp} → {server.ServerIp}");
            if (!JsonEquals(old.ControlPorts, server.ControlPorts))
                Add("ports:" + key, $"Порты VPN: {old.ControlPorts.Start}–{old.ControlPorts.End} → {server.ControlPorts.Start}–{server.ControlPorts.End}");
            if (old.Protocol != server.Protocol)
                Add("profile-protocol:" + key, $"Профиль {label}: протокол {old.Protocol} → {server.Protocol}");
            if (old.RequiresInvitation != server.RequiresInvitation || old.CredentialId != server.CredentialId || old.ProfileId != server.ProfileId)
                Add("access:" + key, $"Профиль {label}: доступ подключения ожидает применения");
            if (!RuleSetEquals(old, server))
                Add("rules:" + key, $"Правила маршрутизации профиля {label} изменены");
        }
        foreach (var (key, server) in before)
        {
            if (after.ContainsKey(key)) continue;
            var name = persistedNames.GetValueOrDefault(key, "");
            var label = string.IsNullOrWhiteSpace(name) ? "VPN-профиль" : $"«{name}»";
            Add("remove:" + key, server.Enabled && !server.RequiresInvitation && !server.HiddenFromRoutes
                ? $"Удалить VPN-профиль {label} — он активен и влияет на следующее подключение"
                : $"Удалить VPN-профиль {label} с этого устройства");
        }
        if (changes.Count == 0 && !NetworkEquals(persisted, edited))
            Add("network", "Сетевые настройки изменены");
        return changes;
    }

    public static IReadOnlyList<PendingChange> AsAppliedLag(IReadOnlyList<PendingChange> draft)
    {
        return draft.Select(item => item with
        {
            Key = item.Key,
            Source = PendingChangeSource.PersistedNotApplied,
            Text = item.Text
        }).ToArray();
    }

    private static string ServerKey(ServerEntry server) =>
        !string.IsNullOrEmpty(server.ProfileId) ? "vpn:" + server.ProfileId :
        !string.IsNullOrEmpty(server.SharedId) ? "shared:" + server.SharedId :
        $"endpoint:{server.ServerIp}:{server.ControlPorts.Start}:{server.ControlPorts.End}";

    private static string NameFor(IReadOnlyDictionary<string, string> names, string id, ClientConfig config)
    {
        if (string.IsNullOrWhiteSpace(id)) return "не выбран";
        var server = config.Servers.FirstOrDefault(entry => entry.ProfileId == id);
        if (server is null) return "не выбран";
        var name = names.GetValueOrDefault(ServerKey(server), "");
        return string.IsNullOrWhiteSpace(name) ? server.ServerIp : name;
    }

    private static string ModeLabel(string mode) => mode == "full" ? "Полный" : "Раздельный";
    private static string OnOff(bool value) => value ? "включён" : "выключен";
    private static string OnOff(bool? value) => value == true ? "включён" : "выключен";
    private static bool JsonEquals<T>(T left, T right) =>
        JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    private static bool RuleSetEquals(ServerEntry left, ServerEntry right) =>
        left.Binding.Manual == right.Binding.Manual &&
        left.Binding.Lists.OrderBy(item => item.Key, StringComparer.Ordinal)
            .SequenceEqual(right.Binding.Lists.OrderBy(item => item.Key, StringComparer.Ordinal)) &&
        SetEquals(left.RedirectProcesses, right.RedirectProcesses) &&
        SetEquals(left.RedirectIps, right.RedirectIps) &&
        SetEquals(left.RedirectDomains, right.RedirectDomains);
    private static bool SetEquals(IEnumerable<string> left, IEnumerable<string> right) =>
        left.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(right.OrderBy(value => value, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
}
