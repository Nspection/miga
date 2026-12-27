using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Serialization;

namespace MIGA_Agent.Models
{
    /// <summary>
    /// Корневая структура клиентского конфига: log_level, tunnel_max_mss и список серверов.
    /// </summary>
    public class ClientConfig
    {
        [JsonPropertyName("config_version")]
        public int ConfigVersion { get; set; } = 2;

        [JsonPropertyName("log_level")]
        public string LogLevel { get; set; } = "none";

        [JsonPropertyName("max_protocol_version")]
        public string MaxProtocolVersion { get; set; } = "auto";

        [JsonPropertyName("tunnel_max_mss")]
        public int TunnelMaxMss { get; set; } = 1400;

        [JsonPropertyName("dns_resolver_enabled")]
        public bool DnsResolverEnabled { get; set; } = true;

        [JsonPropertyName("routing_mode")]
        public string RoutingMode { get; set; } = "split";

        [JsonPropertyName("full_routing_profile_id")]
        public string FullRoutingProfileId { get; set; } = "";

        [JsonPropertyName("primary_profile_id")]
        public string PrimaryProfileId { get; set; } = "";

        [JsonPropertyName("pending_package_routing")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PackageRoutingPreference? PendingPackageRouting { get; set; }

        [JsonPropertyName("nspection_routing")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RoutingState? RoutingState { get; set; }

        [JsonPropertyName("routing_choices")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RoutingChoices? Choices { get; set; }

        [JsonIgnore]
        internal IReadOnlyList<WorkingRoute>? WorkingRoutes { get; set; }

        [JsonIgnore]
        internal List<string>? WorkingDomainBlocks { get; set; }

        // Input only. The migration consumes this document before any save.
        [JsonPropertyName("routing_lists")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RoutingListsDocument? RoutingLists { get; set; }

        [JsonPropertyName("keep_split_after_last_profile")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool KeepSplitAfterLastProfile { get; set; }

        [JsonPropertyName("rule_lists")]
        public List<RuleList> RuleLists { get; set; } = [];

        [JsonPropertyName("servers")]
        public List<ServerEntry> Servers { get; set; } = new List<ServerEntry>();
    }

    public sealed record RoutingState(int Version, bool Enabled, bool Seeded);

    public sealed record RoutingChoices(int Version, RoutingChoice[] Items, bool RetainWorkingRoutes = false);

    public sealed record RoutingChoice(bool Lists, string Category, string Area, string Sources, string Profile);

    internal sealed record WorkingRoute(string Target, string[] Apps, string[] Domains, string[] Ips);

    public sealed class PackageRoutingPreference
    {
        [JsonPropertyName("primary")]
        public string Primary { get; set; } = "";
        [JsonPropertyName("split")]
        public bool Split { get; set; }
    }
}
