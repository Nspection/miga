using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MIGA_Agent.Models
{
    /// <summary>
    /// Корневой объект routing_lists: библиотека именованных списков рядом со скомпилированными
    /// правилами servers[].redirect_*. Отсутствует, пока режим списков ни разу не включали.
    /// </summary>
    public class RoutingListsDocument
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        [JsonPropertyName("seeded")]
        public bool Seeded { get; set; }

        [JsonPropertyName("lists")]
        public List<RouteList> Lists { get; set; } = new();

        [JsonPropertyName("ordinary")]
        public List<OrdinaryRules> Ordinary { get; set; } = new();
    }

    /// <summary>Один именованный список. Server — ключ привязки "vpn:" + ProfileId.</summary>
    public class RouteList
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("server")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Server { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        [JsonPropertyName("apps")]
        public List<string> Apps { get; set; } = new();

        [JsonPropertyName("ipv4")]
        public List<string> Ipv4 { get; set; } = new();

        [JsonPropertyName("ipv6")]
        public List<string> Ipv6 { get; set; } = new();

        [JsonPropertyName("domains")]
        public List<string> Domains { get; set; } = new();
    }

    /// <summary>Неактивный набор: правила строки, снятые при включении режима списков.</summary>
    public class OrdinaryRules
    {
        [JsonPropertyName("server")]
        public string Server { get; set; } = string.Empty;

        [JsonPropertyName("apps")]
        public List<string> Apps { get; set; } = new();

        [JsonPropertyName("ipv4")]
        public List<string> Ipv4 { get; set; } = new();

        [JsonPropertyName("domains")]
        public List<string> Domains { get; set; } = new();
    }
}
