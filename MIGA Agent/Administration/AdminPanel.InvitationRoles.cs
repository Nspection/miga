using System.IO;
using System.Security.Cryptography;
using System.Text;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent;

public partial class AdminPanel
{
    internal string ProofPath(string fingerprint, string clientId) => ProofPath(config, fingerprint, clientId);

    private static string ProofPath(AdminConfigService config, string fingerprint, string clientId, string? profileCredential = null) =>
        Path.Combine(config.FilePath + ".roles",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint + ":" + clientId +
                (profileCredential == null ? "" : ":" + profileCredential)))));

    private IEnumerable<AdminCardProfile> AdministrativeProfiles => cardProfiles.Where(p =>
        !removedProfileIds.Contains(p.Id) && p.Id == p.Profile.ProfileId &&
        (p.Profile.LocalAdminOnly || p.ClientId.StartsWith("4D4947413137", StringComparison.Ordinal) ||
         HasRememberedAdministrator(config, p.Id, p.Profile.StoredCredentialId, p.Fingerprint, p.ClientId,
             AdminModel?.CanDiscoverLegacyAdministration(p.Id, p.Profile.StoredCredentialId) == true)));

    internal bool IsInvitationUnlinked(ServerTabViewModel profile) =>
        profile.ProfileId is { } id && removedProfileIds.Contains(id);

    internal bool HasAdministrativeProfile(ServerTabViewModel profile) =>
        AdministrativeProfiles.Any(p => ReferenceEquals(profile, p.Profile));

    internal static bool HasRememberedAdministrator(AdminConfigService config, string? profileId, string? credential,
        string? fingerprint, string? clientId, bool allowLegacyProof) =>
        fingerprint != null && clientId != null && LegacyAdministrationProfiles.Key(profileId, credential) is { } key &&
        (File.Exists(ProofPath(config, fingerprint, clientId, key)) ||
            allowLegacyProof && File.Exists(ProofPath(config, fingerprint, clientId)));

    private async Task DiscoverAdministrativeProfilesAsync(IReadOnlyList<AdminCardProfile> profiles)
    {
        if (AdminModel is not { } model) return;
        foreach (var profile in profiles)
        {
            var credential = profile.Profile.StoredCredentialId;
            if (LegacyAdministrationProfiles.Key(profile.Id, credential) is not { } key) continue;
            string path = ProofPath(config, profile.Fingerprint, profile.ClientId, key);
            bool Current() => !removedProfileIds.Contains(profile.Id) &&
                model.CanDiscoverLegacyAdministration(profile.Id, credential) &&
                profile.Profile.StoredCredentialId == credential && model.SavedClientProfiles.Contains(profile.Profile);
            if (!Current() || profile.Profile.LocalAdminOnly ||
                profile.ClientId.StartsWith("4D4947413137", StringComparison.Ordinal) || File.Exists(path)) continue;
            try
            {
                bool Active() => Current() && profile.Profile.Enabled && model.AdminLocalServiceRunning();
                if (!File.Exists(ProofPath(profile.Fingerprint, profile.ClientId)))
                {
                    if (!Active() || await model.ReadAdminCardProfileStatusAsync(profile.Id) is not { State: "ready", AdminReady: true } ||
                        !Active()) continue;
                    var request = model.AdminCardRequest(profile);
                    var response = await request(Guid.Empty, "client", "capabilities", null);
                    if (!Active() || !new ServerAdminChannel("MIGA", "vpn:" + profile.ClientId, profile.Host, response, request)
                            .Supports("management")) continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "1");
            }
            catch (Exception error) when (IsChannelUnavailable(error) || error is IOException or UnauthorizedAccessException or
                InvalidOperationException or SshCommandFailure or ServerAdminOutcomeUnknownException)
            { /* A failed probe does not prove an administrative grant. */ }
        }
    }
}
