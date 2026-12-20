using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Models;

namespace MIGA_Agent.Services;

internal enum InvitationImportSource { MyServers, Administration, Exchange, External, Replacement, LocalIssue }

internal sealed record InvitationImportChoice(string Key, string Caption);

internal sealed record InvitationImportPlan(
    ClientConfigSnapshot Snapshot, ProtocolInvitation Invitation, string Name, bool AddVpn, bool AddAdministration,
    int? RowIndex, bool Replace, bool HasInstalledAccess, IReadOnlyList<InvitationImportChoice> Choices,
    string? Conflict = null, string? ReplaceAdministrationId = null)
{
    internal bool DeferredVpnReplacement => AddVpn && Replace;
    internal bool IsEmpty => !AddVpn && !AddAdministration;
    internal string Effects => $"{AddVpn}:{AddAdministration}:{Replace}:{ReplaceAdministrationId}:" +
        (RowIndex is { } index && Snapshot.Config.Servers[index] is { } row
            ? $"{UserPackageExchange.ExchangeId(row)}:{row.StoredCredentialId}:{row.ConnectionName}" : "");
    internal string ServerLabel => $"{Name}\n{Invitation.Host}:{Invitation.FirstPort}–{Invitation.LastPort}" +
        (Invitation.AccessProtocol is string protocol ? protocol == "awg2" ? " · AmneziaWG 2.0" : " · AmneziaWG 3.1" : "") +
        (Invitation.PinnedPort > 0 ? "\nЧерез зеркало · " + Invitation.Host : "");
    internal string Notice => $"{ServerLabel}\n\n{Consequences}";
    internal string Consequences =>
        (AddVpn ? Replace ? "Подготовить замену VPN-доступа. Новый доступ вступит в силу после команды «Применить изменения».\n" : "Добавить VPN-доступ в «Мои серверы».\n" : "") +
        (AddAdministration ? ReplaceAdministrationId != null || Replace
            ? "Заменить выбранный доступ администратора. Действующий VPN сохранится.\n"
            : "Добавить управление тем же VPS в «Администрирование».\n" : "") +
        (Invitation.RequiresClaim ? "\nОдноразовый доступ привяжется к этому устройству." : "");
}

internal sealed record PendingInvitation(string Id, string Value, string Name, InvitationImportSource Source,
    string? Choice, string? ReplacementId, string Effects, bool Completed = false, string? CredentialId = null, bool SetMirror = false, string? MirrorId = null);

/// <summary>The journal contains a protected invitation and only the details required to resume an agreed import.</summary>
internal sealed class InvitationImportJournal(string configPath)
{
    private string DirectoryPath => Path.Combine(UserStateDirectory.ForConfig(configPath, create: false), "invitation-imports");
    private static readonly byte[] Purpose = "MIGA invitation import v1"u8.ToArray();

    internal static string Id(ProtocolInvitation invitation) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(invitation.ServerKeyFingerprint + ":" + invitation.ClientId)));

    internal static bool SameVpnInvitation(string incoming, string installed)
    {
        var current = ProtocolInvitation.Parse(incoming);
        var previous = ProtocolInvitation.Parse(installed);
        return string.Equals(current.Host, previous.Host, StringComparison.OrdinalIgnoreCase) &&
            current.FirstPort == previous.FirstPort && current.LastPort == previous.LastPort &&
            current.Protocol == previous.Protocol && AdminInvitationClaim.SameCredentials(incoming, installed);
    }

    internal PendingInvitation? Read(string id)
    {
        string path = Path.Combine(DirectoryPath, id + ".bin");
        if (!File.Exists(path)) return null;
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Purpose, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<PendingInvitation>(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal IEnumerable<PendingInvitation> Pending()
    {
        if (!Directory.Exists(DirectoryPath)) yield break;
        foreach (string file in Directory.EnumerateFiles(DirectoryPath, "*.bin"))
            if (Read(Path.GetFileNameWithoutExtension(file)) is { Completed: false } operation)
                yield return operation;
    }

    internal void Save(PendingInvitation operation)
    {
        Directory.CreateDirectory(DirectoryPath);
        string path = Path.Combine(DirectoryPath, operation.Id + ".bin");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(operation);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(ProtectedData.Protect(plain, Purpose, DataProtectionScope.CurrentUser));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            File.Delete(temporary);
        }
    }
}
