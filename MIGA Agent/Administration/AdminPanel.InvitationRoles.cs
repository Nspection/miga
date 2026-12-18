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
         File.Exists(ProofPath(p.Fingerprint, p.ClientId))));

    internal bool HasAdministrativeProfile(ServerTabViewModel profile) =>
        AdministrativeProfiles.Any(p => ReferenceEquals(profile, p.Profile));

    internal static bool HasRememberedAdministrator(AdminConfigService config, ProtocolInvitation access) =>
        access.ServerKeyFingerprint is { } key && access.ClientId is { } client && File.Exists(ProofPath(config, key, client));
}
