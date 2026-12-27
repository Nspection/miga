using System.IO;
using System.Net;
using System.Numerics;
using System.Text.Json;
using MIGA_Agent.Models;

namespace MIGA_Agent.Services;

internal readonly record struct Ipv6Range(BigInteger First, BigInteger Last)
{
    internal static bool TryParse(string text, out Ipv6Range range)
    {
        range = default;
        var parts = text.Split(['/', '-'], StringSplitOptions.TrimEntries);
        if (parts.Length > 2 || !Read(parts[0], out var first)) return false;
        var last = first;
        if (text.Contains('/'))
        {
            if (parts[1].Length is < 1 or > 3 || !parts[1].All(char.IsAsciiDigit) ||
                !int.TryParse(parts[1], out var bits) || bits is < 3 or > 128) return false;
            first = first >> (128 - bits) << (128 - bits);
            last = first + (BigInteger.One << (128 - bits)) - 1;
        }
        else if (parts.Length == 2 && (!Read(parts[1], out last) || last < first)) return false;
        range = new(first, last);
        return true;
    }

    private static bool Read(string value, out BigInteger address)
    {
        address = 0;
        if (value.Contains('%') || value.Contains('[') || !IPAddress.TryParse(value, out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return false;
        address = new BigInteger(ip.GetAddressBytes(), true, true);
        return (address >> 125) == 1;
    }

    internal static string Format(BigInteger address) => new IPAddress(address.ToByteArray(true, true)).ToString();
    public override string ToString() => First == Last ? Format(First) : $"{Format(First)}-{Format(Last)}";
}

public static class ClientConfigCodec
{
    internal const int MaxRuleCount = 10000;

    public static ClientConfig Decode(string json, out bool migrated) => Decode(json, out migrated, out _);

    internal static ClientConfig Decode(string json, out bool migrated, out string[]? legacyAdministrationProfiles)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        CheckObject(root);
        bool hasVersion = root.TryGetProperty("config_version", out var configVersion);
        bool hasLegacyVersion = root.TryGetProperty("protocol", out var protocol);
        int version = hasVersion ? ReadVersion(configVersion) : hasLegacyVersion ? ReadVersion(protocol) : 1;
        if (hasVersion && hasLegacyVersion && version != ReadVersion(protocol)) throw Invalid();
        int routingPolicy = 0;
        if (version == 3 && (!root.TryGetProperty("routing_policy_version", out var policy) ||
            policy.ValueKind != JsonValueKind.Number || !policy.TryGetInt32(out routingPolicy) || routingPolicy is not (1 or 2))) throw Invalid();
        migrated = hasLegacyVersion || !hasVersion || version == 1;
        var config = new ClientConfig
        {
            MaxProtocolVersion = ReadString(root, "max_protocol_version", "auto"),
            LogLevel = ReadString(root, "log_level", "none"),
            DnsResolverEnabled = ReadBoolean(root, "dns_resolver_enabled", true),
            RoutingMode = ReadString(root, "routing_mode", "split"),
            FullRoutingProfileId = ReadString(root, "full_routing_profile_id", ""),
            PrimaryProfileId = ReadString(root, "primary_profile_id", ""),
            TunnelMaxMss = root.TryGetProperty("tunnel_max_mss", out var mss) && mss.ValueKind == JsonValueKind.Number && mss.TryGetInt32(out var value)
                ? value : root.TryGetProperty("tunnel_max_mss", out _) ? throw Invalid() : 1400
        };
        if (root.TryGetProperty("routing_choices", out var choices))
            config.Choices = choices.Deserialize<RoutingChoices>() ?? throw Invalid();
        bool hasBlocks = root.TryGetProperty("blocked_routes", out var blocked);
        if (hasBlocks != (routingPolicy == 2)) throw Invalid();
        if (hasBlocks)
        {
            Fields(blocked, ["redirect_processes", "redirect_domains", "redirect_ips"]);
            config.WorkingDomainBlocks = ReadRules(blocked, "redirect_domains");
            if (config.Choices?.RetainWorkingRoutes != true || config.RoutingMode != "split" ||
                ReadRules(blocked, "redirect_processes").Count + ReadRules(blocked, "redirect_domains").Count +
                ReadRules(blocked, "redirect_ips").Count == 0) throw Invalid();
        }
        if (root.TryGetProperty("pending_package_routing", out var routing))
        {
            CheckObject(routing);
            config.PendingPackageRouting = new() { Primary = ReadString(routing, "primary", ""), Split = ReadBoolean(routing, "split", true) };
        }
        config.KeepSplitAfterLastProfile = ReadBoolean(root, "keep_split_after_last_profile", false);
        legacyAdministrationProfiles = root.TryGetProperty("legacy_administration_profiles", out var legacyProfiles)
            ? LegacyAdministrationProfiles.Parse(legacyProfiles) : null;
        if (root.TryGetProperty("routing_lists", out var library))
            config.RoutingLists = ReadRoutingLists(library);
        if (root.TryGetProperty("servers", out var servers))
        {
            if (servers.ValueKind != JsonValueKind.Array || servers.GetArrayLength() > 1000) throw Invalid();
            bool useLegacyLimit = !root.TryGetProperty("max_protocol_version", out _);
            var working = new List<WorkingRoute>();
            foreach (var server in servers.EnumerateArray())
            {
                var row = ReadServer(server, version);
                config.Servers.Add(row);
                if (row.Enabled && !row.HiddenFromRoutes && !row.RequiresInvitation && config.RoutingMode == "split")
                {
                    var ips = ReadRules(server, "redirect_ips");
                    if (ips.Any(rule => !IsValidIpRule(rule))) throw Invalid();
                    working.Add(new(RulePlan.Target(row), ReadRules(server, "redirect_processes").ToArray(),
                        ReadRules(server, "redirect_domains").ToArray(), ips.ToArray()));
                }
                if (!server.TryGetProperty("transport", out _)) continue;
                string mode = ReadString(server, "transport", "auto");
                if (mode == "mirror" && config.Servers[^1].MirrorProfileId != null) continue;
                if (mode is not ("auto" or "v2" or "3.0")) throw Invalid();
                if (useLegacyLimit && mode == "v2") config.MaxProtocolVersion = "2.1";
                migrated = true;
            }
            config.WorkingRoutes = working;
        }
        else if (version == 1) config.Servers.Add(ReadServer(root, version));
        else throw Invalid();
        if (root.TryGetProperty("rule_lists", out var lists))
        {
            if (lists.ValueKind != JsonValueKind.Array || lists.GetArrayLength() > 1000) throw Invalid();
            foreach (var list in lists.EnumerateArray()) CheckObject(list);
            config.RuleLists = lists.Deserialize<List<RuleList>>() ?? throw Invalid();
        }
        else if (config.Servers.Count != 0) migrated = true;
        if (root.TryGetProperty("nspection_routing", out var state))
        {
            Fields(state, ["Version", "Enabled", "Seeded"]);
            config.RoutingState = state.Deserialize<RoutingState>() ?? throw Invalid();
            if (config.RoutingState.Version != 1 || config.RoutingLists != null || !root.TryGetProperty("rule_lists", out _))
                throw Invalid();
        }
        if (config.RoutingLists != null)
        {
            if (config.RuleLists.Count != 0 || config.Servers.Any(s => s.Binding.Lists.Count != 0 || !s.Binding.Manual))
                throw new InvalidDataException("Найдены две библиотеки правил. Выберите исходную конфигурацию.");
            MigrateLibrary(config);
            migrated = true;
        }
        else if (config.RoutingState == null && (config.RuleLists.Count > 0 || config.Servers.Any(s => !s.Binding.Manual)))
            config.RoutingState = new(1, true, true);
        migrated |= AssignMissingInvitationProfileIds(config);
        Validate(config);
        return config;
    }

    internal static bool AssignMissingInvitationProfileIds(ClientConfig config)
    {
        bool assigned = false;
        var usedSharedIds = config.Servers.Select(profile => profile.SharedId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < config.Servers.Count; i++)
        {
            var profile = config.Servers[i];
            if (!profile.RequiresInvitation || profile.SharedId != null) continue;
            string existingExchangeId = UserPackageCodec.StableEndpointId(
                profile.ServerIp, profile.ControlPorts.Start, profile.ControlPorts.End);
            string id = existingExchangeId;
            for (int suffix = 0; !usedSharedIds.Add(id); suffix++)
                id = UserPackageCodec.StableId($"migrated-profile/{existingExchangeId}/{i}/{suffix}");
            profile.SharedId = id;
            assigned = true;
        }
        return assigned;
    }

    internal static void MigrateLibrary(ClientConfig config)
    {
        if (config.RoutingLists is not { } library) return;
        RoutingListsCompiler.Validate(config, library);
        RoutingListsCompiler.BindOrdinaryToSharedIds(library, config.Servers);
        if (library.Ordinary.GroupBy(row => row.Server).Any(group => group.Count() != 1) ||
            library.Ordinary.Any(row => config.Servers.Count(s => RoutingListsCompiler.RuleKey(s) == row.Server) != 1))
            throw new InvalidDataException("Нет однозначной привязки обычных правил к серверу.");

        var original = RulePlan.Create(config, checkPaused: true);
        if (library.Enabled)
        {
            // Only ordinary is manual. The top-level redirect arrays are the old compiled plan.
            var ordinary = RoutingListsCompiler.Clone(library);
            ordinary.Enabled = false;
            RoutingListsCompiler.Compile(config, ordinary, library);
        }
        foreach (var server in config.Servers) server.Binding = new(false, new());
        foreach (var row in library.Lists)
        {
            var server = row.Server == null ? null : config.Servers.SingleOrDefault(s =>
                s.ProfileId != null && "vpn:" + s.ProfileId == row.Server);
            if (server == null && row.Server != null)
                throw new InvalidDataException($"У списка «{row.Name}» отсутствует сервер.");
            if (server != null) server.Binding.Lists.Add(row.Id, row.Enabled);
            config.RuleLists.Add(new(row.Id, row.Name, [.. row.Apps], [.. row.Domains], [.. row.Ipv4])
            {
                InactiveIpv6 = row.Ipv6.Count == 0 ? null : [.. row.Ipv6],
                UnassignedEnabled = server == null ? row.Enabled : null
            });
        }
        config.RoutingState = new(1, library.Enabled, library.Seeded);
        config.RoutingLists = null;
        RulePlan.Validate(config);
        var next = RulePlan.Create(config, checkPaused: true);
        // Keep a legacy conflict editable. The working configuration and its original
        // bytes stay on disk until the user confirms a safe plan.
        if (!next.HasSafeRoutes) return;
        original.EnsureUnambiguous();
        for (int i = 0; i < next.Routes.Count; i++)
        {
            var a = original.Routes[i];
            var b = next.Routes[i];
            if (!Equal(a.RedirectProcesses, b.RedirectProcesses) || !Equal(a.RedirectDomains, b.RedirectDomains)
                || !Equal(a.RedirectIps, b.RedirectIps))
                throw new InvalidDataException($"После переноса меняются маршруты сервера «{config.Servers[i].ConnectionName}». Исходный файл сохранён.");
        }
        static bool Equal(List<string> a, List<string> b) => a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);
    }

    private static ServerEntry ReadServer(JsonElement element, int version)
    {
        CheckObject(element);
        bool legacy = version == 1;
        bool hasProtocol = element.TryGetProperty("protocol", out var protocol);
        if (legacy ? hasProtocol && ReadVersion(protocol) != 1 : !hasProtocol) throw Invalid();
        var transport = legacy ? ServerProtocol.Auto : protocol.Deserialize<ServerProtocol>();
        bool pending = legacy;
        if (!legacy)
        {
            if (element.TryGetProperty("encryption", out _) || element.TryGetProperty("server_ports", out _)) throw Invalid();
            pending = ReadBoolean(element, "requires_invitation", false);
        }
        else
        {
            if (element.TryGetProperty("profile_id", out _) || element.TryGetProperty("credential_id", out _) ||
                element.TryGetProperty("requires_invitation", out _)) throw Invalid();
            if (!element.TryGetProperty("server_ports", out var ports) || ports.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("encryption", out var encryption) || encryption.ValueKind != JsonValueKind.Object) throw Invalid();
        }
        string? mirrorId = element.TryGetProperty("mirror_profile_id", out _) ? ReadString(element, "mirror_profile_id", "") : null;
        if (mirrorId != null && (legacy || ReadString(element, "transport", "") != "mirror")) throw Invalid();
        var result = new ServerEntry
        {
            Protocol = transport,
            PinnedPort = element.TryGetProperty("pinned_port", out var pinned) ? pinned.GetInt32() : 0,
            AccessProtocol = element.TryGetProperty("access_protocol", out _) ? ReadString(element, "access_protocol", "") : null,
            Enabled = ReadBoolean(element, "enabled", true),
            HiddenFromRoutes = !legacy && ReadBoolean(element, "hidden_from_routes", false),
            LocalAdminOnly = !legacy && ReadBoolean(element, "local_admin_only", false),
            MirrorProfileId = mirrorId,
            AdminMirrorProfileId = element.TryGetProperty("admin_mirror_profile_id", out _) ?
                ReadString(element,"admin_mirror_profile_id","") : null,
            ServerIp = ReadString(element, "server_ip", ""),
            ConnectionName = ReadString(element, "connection_name", ""),
            ProfileId = legacy || !element.TryGetProperty("profile_id", out _) ? null : ReadString(element, "profile_id", ""),
            CredentialId = !legacy && element.TryGetProperty("credential_id", out _) ? ReadString(element, "credential_id", "") : null,
            RequiresInvitation = pending,
            SharedId = !legacy && element.TryGetProperty("shared_id", out _) ? ReadString(element, "shared_id", "") : null,
            PackageImportSources = !legacy && element.TryGetProperty("package_import_sources", out _)
                ? ReadRules(element, "package_import_sources") : null,
            RedirectProcesses = ReadRules(element, "redirect_processes"),
            RedirectIps = ReadRules(element, "redirect_ips"),
            RedirectDomains = ReadRules(element, "redirect_domains")
        };
        if (element.TryGetProperty("rule_binding", out var binding))
        {
            Fields(binding, ["Manual", "Lists"]);
            CheckObject(binding.GetProperty("Lists"));
            result.Binding = binding.Deserialize<RuleBinding>() ?? throw Invalid();
        }
        if (element.TryGetProperty("manual_rules", out var manual))
        {
            Fields(manual, ["redirect_processes", "redirect_domains", "redirect_ips"]);
            result.RedirectProcesses = ReadRules(manual, "redirect_processes");
            result.RedirectDomains = ReadRules(manual, "redirect_domains");
            result.RedirectIps = ReadRules(manual, "redirect_ips");
        }
        if (!legacy && element.TryGetProperty("control_ports", out var control))
            result.ControlPorts = JsonSerializer.Deserialize<PortRange>(control.GetRawText()) ?? throw Invalid();
        return result;
    }

    public static void Validate(ClientConfig config)
    {
        if (config.RoutingLists != null) RoutingListsCompiler.Validate(config, config.RoutingLists);
        if (config.ConfigVersion != 2 || config.LogLevel is not ("none" or "error" or "warning" or "info" or "debug") ||
            config.MaxProtocolVersion is not ("auto" or "2.0" or "2.1" or "3.0") ||
            config.TunnelMaxMss is < 1 or > 65535 || config.Servers == null || config.Servers.Count > 1000) throw Invalid();
        if (config.RoutingMode is not ("split" or "full") || config.FullRoutingProfileId == null ||
            (config.RoutingMode == "split" && config.FullRoutingProfileId.Length != 0)) throw Invalid();
        RulePlan.Validate(config);
        if (config.Choices is { } choices && (choices.Version != 1 || choices.Items == null ||
            choices.Items.Length > 100000 ||
            choices.Items.Any(choice => choice?.Area is not { Length: > 0 and <= 512 } ||
                choice.Category is not ("app" or "domain" or "ipv4" or "ipv6") ||
                choice.Profile is not { Length: > 0 and <= 128 } ||
                choice.Sources is not { Length: 64 } || !choice.Sources.All(char.IsAsciiHexDigitUpper)) ||
            choices.Items.DistinctBy(choice => (choice.Lists, choice.Category, choice.Area)).Count() != choices.Items.Length))
            throw Invalid();
        var sharedIds = new HashSet<string>(StringComparer.Ordinal);
        var importSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var server in config.Servers)
        {
            if (server == null || !ProtocolCatalog.Current.Supports(server.Protocol) ||
                string.IsNullOrWhiteSpace(server.ServerIp) ||
                server.ServerIp.Length > 253 || server.ConnectionName == null || server.ControlPorts == null ||
                server.ControlPorts.Start is < 1 or > 65535 || server.ControlPorts.End < server.ControlPorts.Start ||
                server.ControlPorts.End > 65535) throw Invalid();
            if (server.HiddenFromRoutes && server.Enabled) throw Invalid();
            if (server.PinnedPort is < 0 or > 65535 || server.AccessProtocol is not (null or "awg2" or "awg31") ||
                server.FixedTransport && (server.MirrorProfileId != null || server.AdminMirrorProfileId != null)) throw Invalid();
            foreach (var mirror in new[] { server.MirrorProfileId, server.AdminMirrorProfileId }.OfType<string>())
            {
                if (mirror.Length is 0 or > 128 || mirror.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') ||
                    mirror == server.ProfileId || server.RequiresInvitation) throw Invalid();
                // Keep an orphan reference visible so the owner can repair it, never revert to direct.
                var matches = config.Servers.Where(s => s?.ProfileId == mirror).Take(2).ToArray();
                if (matches.Length > 1 || matches.Length == 1 && (matches[0].FixedTransport || matches[0].MirrorProfileId != null ||
                    string.Equals(matches[0].ServerIp, server.ServerIp, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Нельзя выбрать сам сервер или цепочку зеркал.");
            }
            if (server.SharedId is { } sharedId && (!Guid.TryParseExact(sharedId, "D", out var uuid) ||
                uuid.ToString("D") != sharedId || !sharedIds.Add(sharedId))) throw Invalid();
            if (server.PackageImportSources is { } sources && (sources.Count > MaxRuleCount ||
                sources.Any(id => !Guid.TryParseExact(id, "D", out var sourceId) || sourceId.ToString("D") != id || !importSources.Add(id)))) throw Invalid();
            if (server.RequiresInvitation)
            {
                if (!string.IsNullOrEmpty(server.ProfileId) || server.CredentialId != null || server.MirrorProfileId != null) throw Invalid();
            }
            else if (string.IsNullOrEmpty(server.ProfileId) || server.ProfileId.Length > 128 ||
                server.ProfileId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) throw Invalid();
            if (server.CredentialId is { } credential &&
                (credential.Length != 32 || credential.Any(c => !char.IsAsciiHexDigitLower(c)))) throw Invalid();
            if (server.RedirectIps != null && server.RedirectIps.Any(value => value == null || !IsValidIpRule(value)))
                throw new InvalidDataException("Укажите адрес IPv4 или IPv6 либо диапазон одного семейства от меньшего адреса к большему.");
            foreach (var rules in new[] { server.RedirectProcesses, server.RedirectIps, server.RedirectDomains })
                if (rules == null || rules.Count > MaxRuleCount || rules.Any(string.IsNullOrWhiteSpace)) throw Invalid();
        }
        if (config.PendingPackageRouting is { } pending && !sharedIds.Contains(pending.Primary)) throw Invalid();
        if (config.PrimaryProfileId == null || (config.PrimaryProfileId.Length > 0 &&
            !config.Servers.Any(server => server.Enabled && !server.RequiresInvitation && server.ProfileId == config.PrimaryProfileId))) throw Invalid();
        if (config.RoutingMode == "full" && (config.FullRoutingProfileId.Length == 0 ||
            config.Servers.Any(server => server.Enabled && server.RequiresInvitation) ||
            config.Servers.Count(server => server.Enabled && server.ProfileId == config.FullRoutingProfileId) != 1)) throw Invalid();
    }

    public static bool IsValidIpRule(string value)
    {
        if (value.Contains(':')) return Ipv6Range.TryParse(value, out _);
        var endpoints = value.Split('-');
        if (endpoints.Length is < 1 or > 2 || !TryReadIpv4(endpoints[0], out uint first)) return false;
        return endpoints.Length == 1 || TryReadIpv4(endpoints[1], out uint last) && first <= last;
    }

    internal static bool TryReadIpv4(string value, out uint address)
    {
        address = 0;
        var octets = value.Split('.');
        if (octets.Length != 4) return false;
        foreach (string octet in octets)
        {
            if (octet.Length is < 1 or > 3 || octet.Length > 1 && octet[0] == '0' ||
                octet.Any(c => c is < '0' or > '9') || !byte.TryParse(octet, out byte number)) return false;
            address = (address << 8) | number;
        }
        return true;
    }

    private static RoutingListsDocument ReadRoutingLists(JsonElement element)
    {
        Fields(element, new[] { "version", "enabled", "seeded", "lists", "ordinary" });
        int version = Integer(element, "version");
        if (version != 1 || !TryBoolean(element, "enabled", out bool enabled) || !TryBoolean(element, "seeded", out bool seeded))
            throw Invalid();
        var lists = new List<RouteList>();
        var listArray = element.GetProperty("lists");
        if (listArray.ValueKind != JsonValueKind.Array || listArray.GetArrayLength() > RoutingListsCompiler.MaxLists) throw Invalid();
        foreach (var row in listArray.EnumerateArray())
        {
            Fields(row, new[] { "id", "name", "enabled", "apps", "ipv4", "ipv6", "domains" }, "server");
            if (!TryBoolean(row, "enabled", out bool listEnabled)) throw Invalid();
            lists.Add(new RouteList
            {
                Id = Text(row, "id"),
                Name = Text(row, "name"),
                Server = row.TryGetProperty("server", out var server) && server.ValueKind != JsonValueKind.Null
                    ? server.ValueKind == JsonValueKind.String ? server.GetString() : throw Invalid()
                    : null,
                Enabled = listEnabled,
                Apps = ReadListRules(row, "apps"),
                Ipv4 = ReadListRules(row, "ipv4"),
                Ipv6 = ReadListRules(row, "ipv6"),
                Domains = ReadListRules(row, "domains")
            });
        }
        var ordinary = new List<OrdinaryRules>();
        var ordinaryArray = element.GetProperty("ordinary");
        if (ordinaryArray.ValueKind != JsonValueKind.Array || ordinaryArray.GetArrayLength() > 1000) throw Invalid();
        foreach (var row in ordinaryArray.EnumerateArray())
        {
            Fields(row, new[] { "server", "apps", "ipv4", "domains" });
            ordinary.Add(new OrdinaryRules
            {
                Server = Text(row, "server"),
                Apps = ReadListRules(row, "apps"),
                Ipv4 = ReadListRules(row, "ipv4"),
                Domains = ReadListRules(row, "domains")
            });
        }
        return new RoutingListsDocument
        {
            Version = version,
            Enabled = enabled,
            Seeded = seeded,
            Lists = lists,
            Ordinary = ordinary
        };
    }

    private static bool TryBoolean(JsonElement element, string name, out bool value)
    {
        value = false;
        if (!element.TryGetProperty(name, out var property) ||
            property.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = property.GetBoolean();
        return true;
    }

    private static int Integer(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number : throw Invalid();

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw Invalid();

    /// <summary>Строгая схема служебного объекта: неизвестные и повторные поля отвергаются.</summary>
    private static void Fields(JsonElement element, string[] required, string? optional = null)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if ((!required.Contains(property.Name) && property.Name != optional) || !seen.Add(property.Name)) throw Invalid();
        if (!required.All(seen.Contains)) throw Invalid();
    }

    private static List<string> ReadListRules(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) throw Invalid();
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxRuleCount) throw Invalid();
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Invalid()).ToList();
    }

    private static int ReadVersion(JsonElement element) => element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) && value is 1 or 2 or 3 ? value : throw Invalid();

    private static bool ReadBoolean(JsonElement element, string name, bool fallback) =>
        !element.TryGetProperty(name, out var value) ? fallback :
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Invalid();

    private static string ReadString(JsonElement element, string name, string fallback) =>
        !element.TryGetProperty(name, out var value) ? fallback : value.ValueKind == JsonValueKind.String ? value.GetString()! : throw Invalid();

    private static List<string> ReadRules(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return new();
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxRuleCount) throw Invalid();
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Invalid()).ToList();
    }

    private static void CheckObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject()) if (!names.Add(property.Name)) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Некорректная или неподдерживаемая конфигурация. Исходные настройки сохранены.");
}
