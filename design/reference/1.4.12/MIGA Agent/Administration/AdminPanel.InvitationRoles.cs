using System.IO;
using System.Security.Cryptography;
using System.Text;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent;

public partial class AdminPanel
{
    // Legacy invitations carry no role. Cache only a positive discovery for the exact
    // key and client pair. Every operation still requires live authorization.
    private readonly HashSet<string> knownAdministrators = new();
    internal Func<string, Task<bool>>? VerifyLegacyAccess { get; set; }

    private string ProofPath(string fingerprint, string clientId) => Path.Combine(config.FilePath + ".roles",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint + ":" + clientId))));

    private IEnumerable<AdminCardProfile> AdministrativeProfiles => cardProfiles.Where(p =>
        !removedProfileIds.Contains(p.Id) && p.Id == p.Profile.ProfileId &&
        (p.Profile.LocalAdminOnly || p.ClientId.StartsWith("4D4947413137", StringComparison.Ordinal) ||
         knownAdministrators.Contains(ProofPath(p.Fingerprint, p.ClientId))));

    internal bool HasAdministrativeProfile(ServerTabViewModel profile) =>
        AdministrativeProfiles.Any(p => ReferenceEquals(profile, p.Profile));

    private void RememberAdministrator(string path)
    {
        knownAdministrators.Add(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "1");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            dialogs.ShowWarning("Не удалось запомнить результат проверки прав на этом устройстве.");
        }
    }

    private async Task DiscoverAdministrativeProfilesAsync(IReadOnlyList<AdminCardProfile> profiles)
    {
        if (AdminModel is not { } model) return;
        foreach (var profile in profiles)
        {
            if (profile.Profile.LocalAdminOnly || profile.ClientId.StartsWith("4D4947413137", StringComparison.Ordinal) ||
                removedProfileIds.Contains(profile.Id)) continue;
            var path = ProofPath(profile.Fingerprint, profile.ClientId);
            if (knownAdministrators.Contains(path) || File.Exists(path))
            {
                knownAdministrators.Add(path);
                continue;
            }
            try
            {
                if (!profile.Profile.Enabled || !model.AdminLocalServiceRunning() ||
                    !(await model.ReadAdminCardProfileStatusAsync(profile.Id)).AdminReady) continue;
                var request = model.AdminCardRequest(profile);
                var response = await request(Guid.Empty, "client", "capabilities", null);
                if (new ServerAdminChannel("MIGA", "vpn:" + profile.ClientId, profile.Host, response, request).Supports("management"))
                    RememberAdministrator(path);
            }
            catch (Exception error) when (IsChannelUnavailable(error) || error is InvalidOperationException or SshCommandFailure)
            {
                // A transport failure does not prove an administrative role.
            }
        }
    }

    internal async Task<bool> VerifyLegacyInvitationAsync(string value, ProtocolInvitation invitation)
    {
        if (AdminModel is not { } model || !model.DirectAdminAllowed || invitation.ClientId is not { } id ||
            invitation.ServerKeyFingerprint is not { } fingerprint) return false;
        try
        {
            if (VerifyLegacyAccess is { } verify)
            {
                if (!await verify(value)) return false;
            }
            else
            {
                using var session = await model.OpenLegacyInvitationAsync(value, fingerprint, id);
                var request = ServerAdministration.ViaVpn((operation, command) => session.RequestAsync(operation, command, () => !directSessionsDisposed));
                var response = await request(Guid.Empty, "client", "capabilities", null);
                if (!new ServerAdminChannel("MIGA", "vpn:" + id, invitation.Host, response, request).Supports("management")) return false;
            }
            RememberAdministrator(ProofPath(fingerprint, id));
            return true;
        }
        catch (Exception error) when (IsChannelUnavailable(error) || error is InvalidOperationException or SshCommandFailure or ServerAdminOutcomeUnknownException)
        {
            return false;
        }
    }
}
