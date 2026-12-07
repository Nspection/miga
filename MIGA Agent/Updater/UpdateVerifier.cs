using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Miga.UpdateManifest;

namespace MIGA_Agent.Updater
{
    public sealed record UpdateArtifact(string Kind, string Url, long Size, string Sha256, string? BaseVersion);

    public sealed record UpdateCandidate(
        UpdatePayload Payload,
        WindowsRelease Windows,
        UpdateArtifact Artifact,
        string ManifestSha256,
        string SigningKeyId,
        DateTimeOffset CheckedAt);

    /// <summary>
    /// Fail-closed verification pipeline from ARCH-A-SECURITY §6 for the Windows client:
    /// envelope → bounded payload → all signatures → canonical bytes → closed schema
    /// → channel → sequence → time → revocation → applicability → artifact URL.
    /// </summary>
    public sealed class UpdateVerifier
    {
        private static readonly Regex VersionPattern = new(@"^[0-9]{1,5}(\.[0-9]{1,5}){2,3}$");
        private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$");

        private readonly UpdateOptions options;
        private readonly IUpdateStateStore store;
        private readonly Func<DateTimeOffset> clock;

        public UpdateVerifier(UpdateOptions options, IUpdateStateStore store, Func<DateTimeOffset>? clock = null)
        {
            this.options = options;
            this.store = store;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public UpdateCandidate Verify(byte[] manifestBytes, InstalledProduct installed)
        {
            using var trust = TrustStore.LoadKeyring(UpdateOptions.KeyringBytes(options));
            var now = clock();

            var envelope = EnvelopeCodec.Parse(manifestBytes);
            var preview = CanonicalJson.ReadPreview(envelope.PayloadBytes);
            if (preview.Schema != envelope.Schema)
                throw new UpdateFailure("UPD_ENVELOPE", UpdateTexts.Authenticity, "envelope.schema differs from payload.schema");
            if (!envelope.Signatures.Any(signature => string.Equals(signature.KeyId, preview.KeyId, StringComparison.Ordinal)))
                throw new UpdateFailure("UPD_ENVELOPE", UpdateTexts.Authenticity, "no signature matches payload.key_id");

            var signatureCheck = SignatureVerifier.VerifyAll(envelope.PayloadBytes, envelope.Signatures, trust, now);
            if (!signatureCheck.Ok) throw UpdateFailure.FromManifest(signatureCheck.Code, signatureCheck.Detail);

            byte[] canonical;
            try
            {
                canonical = CanonicalJson.Canonicalize(envelope.PayloadBytes);
            }
            catch (UpdateManifestException error)
            {
                throw UpdateFailure.FromManifest(error.Code, error.Message);
            }
            if (!canonical.AsSpan().SequenceEqual(envelope.PayloadBytes))
                throw new UpdateFailure("UPD_CANONICAL", UpdateTexts.Authenticity, "payload is not canonical");

            var payload = PayloadCodec.Parse(canonical);

            if (!string.Equals(payload.Channel, options.Channel, StringComparison.Ordinal))
                throw new UpdateFailure("UPD_CHANNEL", UpdateTexts.Stale,
                    $"manifest channel '{payload.Channel}' does not match build channel '{options.Channel}'");

            var state = store.Read(payload.Channel);
            if (state != null && payload.Sequence <= state.Sequence)
                throw new UpdateFailure("UPD_SEQUENCE", UpdateTexts.Stale,
                    $"sequence {payload.Sequence} is not newer than saved {state.Sequence}");

            var skew = TimeSpan.FromMinutes(10);
            if (now < payload.NotBefore - skew)
                throw new UpdateFailure("UPD_NOT_YET", UpdateTexts.Stale, "manifest is not valid yet");
            if (now > payload.NotAfter + skew)
                throw new UpdateFailure("UPD_EXPIRED", UpdateTexts.Stale, "manifest has expired");
            if (payload.GeneratedAt > now + TimeSpan.FromHours(1))
                throw new UpdateFailure("UPD_NOT_YET", UpdateTexts.Stale, "generated_at is in the future");

            if (payload.Revoked)
                throw new UpdateFailure("UPD_REVOKED", UpdateTexts.Stale, "manifest is revoked");
            if (!string.IsNullOrEmpty(installed.ReleaseVersion) &&
                payload.RevokedReleases.Contains(installed.ReleaseVersion, StringComparer.Ordinal))
                throw new UpdateFailure("UPD_REVOKED", UpdateTexts.Stale, "the installed release is revoked");
            if (envelope.Signatures.Any(signature => payload.RevokedKeys.Contains(signature.KeyId, StringComparer.Ordinal)))
                throw new UpdateFailure("UPD_KEY_REVOKED", UpdateTexts.Stale, "a signing key is revoked");
            if (state != null)
            {
                if (payload.RevocationSequence < state.RevocationSequence)
                    throw new UpdateFailure("UPD_REVOKED", UpdateTexts.Stale,
                        "revocation_sequence is lower than saved");
                foreach (var revoked in state.RevokedKeys ?? Array.Empty<string>())
                {
                    if (!payload.RevokedKeys.Contains(revoked, StringComparer.Ordinal))
                        throw new UpdateFailure("UPD_KEY_REVOKED", UpdateTexts.Stale,
                            $"manifest drops previously revoked key '{revoked}'");
                }
            }

            var windows = payload.Windows ??
                throw new UpdateFailure("UPD_PLATFORM", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    "manifest has no windows block");

            var osBuild = InstalledRelease.CurrentOsBuild();
            if (osBuild > 0 && osBuild < windows.MinOsBuild)
                throw new UpdateFailure("UPD_APPLICABILITY", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    $"windows build {osBuild} is below min_os_build {windows.MinOsBuild}");

            if (string.IsNullOrEmpty(installed.ReleaseVersion) || !VersionPattern.IsMatch(installed.ReleaseVersion))
                throw new UpdateFailure("UPD_APPLICABILITY", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    "installed release version is unknown");

            var installedVersion = Version.Parse(installed.ReleaseVersion);
            if (installedVersion < Version.Parse(windows.MinSupported))
                throw new UpdateFailure("UPD_APPLICABILITY", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    $"installed {installed.ReleaseVersion} is below min_supported {windows.MinSupported}");
            if (installedVersion >= Version.Parse(windows.ProductVersion))
                throw new UpdateFailure("UPD_DOWNGRADE", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    $"manifest version {windows.ProductVersion} is not newer than installed {installed.ReleaseVersion}");

            var artifact = SelectArtifact(windows, installed, options.UseMsp);
            ValidateArtifactUrl(artifact.Url);

            var manifestSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
            return new UpdateCandidate(payload, windows, artifact, manifestSha256, payload.KeyId, now);
        }

        public void Record(UpdateCandidate candidate)
        {
            store.Record(candidate.Payload.Channel, new UpdateSequenceState(
                candidate.Payload.Sequence,
                candidate.Payload.RevocationSequence,
                candidate.SigningKeyId,
                candidate.ManifestSha256,
                candidate.CheckedAt,
                candidate.Payload.RevokedKeys));
        }

        public void VerifyDownloadedArtifact(UpdateCandidate candidate, string path)
        {
            if (!File.Exists(path))
                throw new UpdateFailure("UPD_SIZE", UpdateTexts.Corrupt, "downloaded artifact is missing");
            var result = PackageHash.Verify(path, candidate.Artifact.Size, candidate.Artifact.Sha256);
            if (result.Code != UpdateErrorCode.None)
                throw UpdateFailure.FromManifest(result.Code, result.Detail);
        }

        private static UpdateArtifact SelectArtifact(WindowsRelease windows, InstalledProduct installed, bool useMsp)
        {
            if (useMsp && windows.Msp is { } msp &&
                string.Equals(installed.ReleaseVersion, msp.BaseProductVersion, StringComparison.Ordinal))
                return new UpdateArtifact("msp", msp.Url, msp.Size, msp.Sha256, msp.BaseProductVersion);
            return new UpdateArtifact("msi", windows.Url, windows.Size, windows.Sha256, null);
        }

        private void ValidateArtifactUrl(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.PathAndQuery.Length <= 1)
                throw new UpdateFailure("UPD_URL", UpdateTexts.Authenticity, "artifact URL is not a clean https URL");
            if (!options.AllowedHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
                throw new UpdateFailure("UPD_URL", UpdateTexts.Authenticity, $"artifact host '{uri.Host}' is not allowlisted");
            if (!options.AllowNonStandardHttpsPort && uri.Port != 443)
                throw new UpdateFailure("UPD_URL", UpdateTexts.Authenticity, $"artifact port {uri.Port} is not 443");
        }

        public static bool LooksLikeSha256(string? value) => value != null && Sha256Pattern.IsMatch(value);
    }
}
