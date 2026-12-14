using System.Text.Json.Serialization;

namespace MIGA_Agent.Models;

public sealed record RuleList(
    string Id, string Name, string[] Apps, string[] Domains, string[] Ips,
    string? Source = null, long RemoteId = 0, long Version = 0)
{
    // Legacy Windows retained IPv6 without routing it. Activation requires a user edit.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? InactiveIpv6 { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UnassignedEnabled { get; init; }

    [JsonIgnore]
    public int Count => Apps.Length + Domains.Length + Ips.Length;
}

[method: JsonConstructor]
public sealed record RuleBinding(bool Manual, Dictionary<string, bool> Lists)
{
    public RuleBinding() : this(true, new()) { }

    public RuleBinding Snapshot() => new(Manual, new(Lists));
}
