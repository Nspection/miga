using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;

namespace MIGA_Agent.Models;

/// <summary>Durable access/draft boundary for MIGA-32 invitations and VPS operations.</summary>
public sealed record AccessGrant(string TargetProfileId, string CredentialRef, string OperationId, string Invitation, string? AdminBinding = null);

/// <summary>Only fields that alter the VPN/next connection belong in this delta.</summary>
public sealed record NetworkDelta(bool PrimaryChanged = false, bool ActivityChanged = false, bool RulesChanged = false,
    bool DnsChanged = false, bool ProtocolChanged = false, bool PortsChanged = false)
{
    public bool IsEmpty => !(PrimaryChanged || ActivityChanged || RulesChanged || DnsChanged || ProtocolChanged || PortsChanged);
    public IReadOnlyList<string> PendingLabels()
    {
        var result = new List<string>();
        if (PrimaryChanged) result.Add("Основной сервер");
        if (ActivityChanged) result.Add("Активность профиля");
        if (RulesChanged) result.Add("Правила и списки маршрутизации");
        if (DnsChanged) result.Add("DNS-профиль");
        if (ProtocolChanged) result.Add("Протокол VPN");
        if (PortsChanged) result.Add("Порты VPN");
        return result;
    }
}

public sealed record PendingNetworkDelta(NetworkDelta Delta, string ProfileName, bool RequiresReconnect);

public sealed record AccessPlan(string OperationId, IReadOnlyList<AccessGrant> Access, NetworkDelta Network);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AccessJournalState { Prepared, SecretStored, AccessStored, Completed, Failed }

public sealed record AccessJournalEntry(string OperationId, string Fingerprint, string ClientId, string TargetProfileId,
    string CredentialRef, AccessJournalState State, string? Error = null);

/// <summary>Write-ahead journal: operationId/credentialRef survive a crash before a retry.</summary>
public sealed class AccessJournal
{
    private readonly string _path;
    private readonly object _gate = new();
    public AccessJournal(string path) { _path = path; }
    public AccessJournalEntry? Find(string operationId)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return null;
                return JsonSerializer.Deserialize<List<AccessJournalEntry>>(File.ReadAllText(_path))?.FirstOrDefault(e => e.OperationId == operationId);
            }
            catch (IOException) { return null; }
            catch (JsonException) { return null; }
        }
    }
    public IReadOnlyList<AccessJournalEntry> ReadAll()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return [];
                return JsonSerializer.Deserialize<List<AccessJournalEntry>>(File.ReadAllText(_path)) ?? [];
            }
            catch (IOException) { return []; }
            catch (JsonException) { return []; }
            catch (UnauthorizedAccessException) { return []; }
        }
    }
    public void Save(AccessJournalEntry entry)
    {
        lock (_gate)
        {
            List<AccessJournalEntry> entries;
            try
            {
                entries = File.Exists(_path)
                    ? JsonSerializer.Deserialize<List<AccessJournalEntry>>(File.ReadAllText(_path)) ?? []
                    : [];
            }
            catch (JsonException) { entries = []; }
            entries.RemoveAll(e => e.OperationId == entry.OperationId);
            entries.Add(entry);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries));
            File.Move(temp, _path, overwrite: true);
        }
    }
}
