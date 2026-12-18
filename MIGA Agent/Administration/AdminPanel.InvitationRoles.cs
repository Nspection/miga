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

    private static string ProofPath(AdminConfigService config, string fingerprint, string clientId) =>
        Path.Combine(config.FilePath + ".roles",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint + ":" + clientId))));

    private IEnumerable<AdminCardProfile> AdministrativeProfiles => cardProfiles.Where(p =>
        !removedProfileIds.Contains(p.Id) && p.Id == p.Profile.ProfileId &&
        (p.Profile.LocalAdminOnly || p.ClientId.StartsWith("4D4947413137", StringComparison.Ordinal) ||
         AdminModel?.CanDiscoverLegacyAdministration(p.Id, p.Profile.StoredCredentialId) == true &&
         File.Exists(ProofPath(p.Fingerprint, p.ClientId))));

    internal bool HasAdministrativeProfile(ServerTabViewModel profile) =>
        AdministrativeProfiles.Any(p => ReferenceEquals(profile, p.Profile));

    internal static bool HasRememberedAdministrator(AdminConfigService config, ProtocolInvitation access) =>
        access.ServerKeyFingerprint is { } key && access.ClientId is { } client && File.Exists(ProofPath(config, key, client));

    private async Task DiscoverAdministrativeProfilesAsync(IReadOnlyList<AdminCardProfile> profiles)
    {
        if (AdminModel is not { } model || !model.AdminLocalServiceRunning()) return;
        foreach (var profile in profiles)
        {
            var credential = profile.Profile.StoredCredentialId;
            string path = ProofPath(profile.Fingerprint, profile.ClientId);
            bool Current() => !removedProfileIds.Contains(profile.Id) &&
                model.CanDiscoverLegacyAdministration(profile.Id, credential) &&
                profile.Profile.StoredCredentialId == credential && profile.Profile.Enabled &&
                model.SavedClientProfiles.Contains(profile.Profile) && model.AdminLocalServiceRunning();
            if (!Current() || profile.Profile.LocalAdminOnly ||
                profile.ClientId.StartsWith("4D4947413137", StringComparison.Ordinal) || File.Exists(path)) continue;
            try
            {
                if (await model.ReadAdminCardProfileStatusAsync(profile.Id) is not { State: "ready", AdminReady: true } ||
                    !Current()) continue;
                var request = model.AdminCardRequest(profile);
                var response = await request(Guid.Empty, "client", "capabilities", null);
                if (!Current() || !new ServerAdminChannel("MIGA", "vpn:" + profile.ClientId, profile.Host, response, request)
                        .Supports("management")) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "1");
            }
            catch (Exception error) when (IsChannelUnavailable(error) || error is IOException or UnauthorizedAccessException or
                InvalidOperationException or SshCommandFailure or ServerAdminOutcomeUnknownException)
            { /* A failed probe does not prove an administrative grant. */ }
        }
    }
}
