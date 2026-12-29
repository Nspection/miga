using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
        DateTimeOffset CheckedAt,
        bool InstalledReleaseRevoked = false)
    {
        internal byte[]? Envelope { get; init; }
        internal string? SourceOrigin { get; init; }
        public UpdateDeliverySource FoundAt { get; init; } = UpdateDeliverySource.Site;
        internal GitHubAsset? GitHubPackage { get; init; }
        internal long SourceGeneration { get; init; } = -1;
    }

    /// <summary>Manifest that passed envelope, signature, canonical, schema, channel and time.</summary>
    public sealed record AuthenticManifest(
        UpdatePayload Payload,
        string ManifestSha256,
        DateTimeOffset CheckedAt,
        IReadOnlyList<string> SignatureKeyIds,
        string Origin);

    /// <summary>
    /// Fail-closed verification pipeline from ARCH-A-SECURITY §6 and ARCH-A-REVOCATION:
    /// Authentic (envelope → signatures → canonical → schema → channel → time) →
    /// RecordRevocation (before any early return) → Policy (sequence/retry → revocation
    /// markers → applicability → artifact URL).
    /// </summary>
    /// <summary>
    /// MIGA-1 clients read payload schema 2 only (D1): the artifact is addressed by an
    /// origin-relative path, so the same signed manifest works on the official host and on
    /// any owner VPS. The downstream installer code keeps the schema-1 shaped view through
    /// <see cref="PayloadAdapter"/>; no trust check is skipped or weakened.
    /// </summary>
    public sealed class UpdateVerifier
    {
        private static readonly Regex VersionPattern = new(@"^[0-9]{1,5}(\.[0-9]{1,5}){2,3}$");
        private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$");

        private readonly UpdateOptions options;
        private readonly IUpdateStateStore store;
        private readonly Func<DateTimeOffset> clock;

        /// <summary>Saved replay/revocation state (read-only use by the source preflight).</summary>
        public IUpdateStateStore Store => store;

        public UpdateOptions ClientOptions => options;

        public UpdateVerifier(UpdateOptions options, IUpdateStateStore store, Func<DateTimeOffset>? clock = null)
        {
            this.options = options;
            this.store = store;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public AuthenticManifest VerifyAuthentic(byte[] manifestBytes, string? sourceOrigin = null)
            => VerifyAuthentic(manifestBytes, sourceOrigin, validateTime: true);

        internal AuthenticManifest VerifyAuthentic(byte[] manifestBytes, string? sourceOrigin, bool validateTime)
        {
            var origin = sourceOrigin ?? options.OfficialOrigin;
            using var trust = TrustStore.LoadKeyring(UpdateOptions.KeyringBytes(options));
            var now = clock();
            try
            {
                return VerifyAuthenticCore(manifestBytes, origin, now, trust, validateTime);
            }
            catch (UpdateManifestException error)
            {
                throw UpdateFailure.FromManifest(error.Code, error.Message);
            }
        }

        private AuthenticManifest VerifyAuthenticCore(byte[] manifestBytes, string origin, DateTimeOffset now,
            TrustStore trust, bool validateTime)
        {
            var envelope = EnvelopeCodec.Parse(manifestBytes);
            var preview = CanonicalJson.ReadPreview(envelope.PayloadBytes);
            // The envelope is always schema 1; the payload must be schema 2 (MIGA-1 clients do
            // not read the legacy v1 payload, not even from the official source).
            if (preview.Schema != PayloadV2Codec.Schema)
                throw new UpdateFailure("UPD_SCHEMA", UpdateTexts.Authenticity,
                    $"payload.schema {preview.Schema} is not {PayloadV2Codec.Schema}");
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

            UpdatePayloadV2 payloadV2;
            try
            {
                payloadV2 = PayloadV2Codec.Parse(canonical);
            }
            catch (UpdateManifestException error)
            {
                throw UpdateFailure.FromManifest(error.Code, error.Message);
            }
            var payload = PayloadAdapter.FromV2(payloadV2, origin);
            if (!string.Equals(payload.Channel, options.Channel, StringComparison.Ordinal))
                throw new UpdateFailure("UPD_CHANNEL", UpdateTexts.Stale,
                    $"manifest channel '{payload.Channel}' does not match build channel '{options.Channel}'");

            var manifestSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
            var authentic = new AuthenticManifest(payload, manifestSha256, now,
                envelope.Signatures.Select(signature => signature.KeyId).ToArray(), origin);
            if (validateTime) VerifyTime(authentic);
            return authentic;
        }

        internal void VerifyTime(AuthenticManifest authentic)
        {
            var payload = authentic.Payload;
            var now = clock();
            var skew = TimeSpan.FromMinutes(10);
            if (now < payload.NotBefore - skew)
                throw new UpdateFailure("UPD_NOT_YET", UpdateTexts.Stale, "manifest is not valid yet");
            if (now > payload.NotAfter + skew)
                throw new UpdateFailure("UPD_EXPIRED", UpdateTexts.Stale, "manifest has expired");
            if (payload.GeneratedAt > now + TimeSpan.FromHours(1))
                throw new UpdateFailure("UPD_NOT_YET", UpdateTexts.Stale, "generated_at is in the future");
        }

        /// <summary>
        /// R1.2/R1.3: authority is decided only from the saved revocation state, before
        /// any state write. A manifest signed by a key that was already revoked is
        /// rejected with zero mutations (no revocation, sequence, key_id, hash or
        /// checked_at change). R1.5: a key that declares itself revoked may publish a
        /// revocation-only manifest, but may never authorize an installation.
        /// </summary>
        private void AuthorityGate(AuthenticManifest authentic, UpdateSequenceState? state)
        {
            var alreadyRevoked = authentic.SignatureKeyIds
                .Distinct(StringComparer.Ordinal)
                .FirstOrDefault(key => (state?.RevokedKeys ?? Array.Empty<string>())
                    .Contains(key, StringComparer.Ordinal));
            if (alreadyRevoked != null)
                throw new UpdateFailure("UPD_KEY_REVOKED", UpdateTexts.RevokedSigningKey,
                    $"signing key '{alreadyRevoked}' is already revoked; manifest refused without state changes");
            var selfRevoked = authentic.SignatureKeyIds
                .Distinct(StringComparer.Ordinal)
                .FirstOrDefault(key => authentic.Payload.RevokedKeys.Contains(key, StringComparer.Ordinal));
            if (selfRevoked != null && OffersInstall(authentic.Payload))
                throw new UpdateFailure("UPD_KEY_REVOKED", UpdateTexts.RevokedSigningKey,
                    $"key '{selfRevoked}' revokes itself but the manifest offers a release; no state was written");
        }

        private static bool OffersInstall(UpdatePayload payload) => payload.Windows is not null;

        internal bool CanSkipHistoricalGitHubSnapshot(AuthenticManifest authentic, UpdateSequenceState saved)
        {
            var payload = authentic.Payload;
            AuthorityGate(authentic, saved);
            return !payload.Revoked &&
                !payload.RevokedReleases.Contains(payload.Windows?.ProductVersion ?? "", StringComparer.Ordinal) &&
                payload.RevocationSequence <= saved.RevocationSequence &&
                !payload.RevokedKeys.Except(saved.RevokedKeys ?? Array.Empty<string>(), StringComparer.Ordinal).Any() &&
                !payload.RevokedReleases.Except(saved.RevokedReleases ?? Array.Empty<string>(), StringComparer.Ordinal).Any();
        }

        internal bool NeedsGitHubSiteReauthorization(AuthenticManifest authentic, UpdateSequenceState saved)
        {
            if (authentic.Payload.RevocationSequence >= saved.RevocationSequence ||
                !CanSkipHistoricalGitHubSnapshot(authentic, saved))
                return false;
            VerifySequence(authentic, saved.Sequence, saved.ManifestSha256);
            return true;
        }

        /// <summary>
        /// R1: persists revocation from an authenticated manifest before applicability and
        /// before <c>revoked:true</c> is answered. It never advances the artifact sequence.
        /// The authority gate runs first and is strictly read-only.
        /// </summary>
        public void RecordRevocation(AuthenticManifest authentic)
        {
            VerifyRevocationAuthority(authentic);
            var payload = authentic.Payload;
            store.RecordRevocation(payload.Channel, payload.RevocationSequence, payload.RevokedKeys,
                payload.RevokedReleases);
            UpdateLog.Info($"revocation saved channel={payload.Channel} seq={payload.RevocationSequence} " +
                           $"keys={payload.RevokedKeys.Count} releases={payload.RevokedReleases.Count}");
        }

        internal void VerifyRevocationAuthority(AuthenticManifest authentic)
        {
            var payload = authentic.Payload;
            var state = store.Read(payload.Channel);
            AuthorityGate(authentic, state);
            if (state != null)
            {
                if (payload.RevocationSequence < state.RevocationSequence)
                    throw new UpdateFailure("UPD_REVOKED", UpdateTexts.Stale,
                        "revocation_sequence is lower than saved");
                foreach (var revoked in state.RevokedKeys ?? Array.Empty<string>())
                {
                    if (!payload.RevokedKeys.Contains(revoked, StringComparer.Ordinal))
                        throw new UpdateFailure("UPD_KEY_REVOKED", UpdateTexts.RevokedSigningKey,
                            $"manifest drops previously revoked key '{revoked}'");
                }
                foreach (var release in state.RevokedReleases ?? Array.Empty<string>())
                {
                    if (!payload.RevokedReleases.Contains(release, StringComparer.Ordinal))
                        throw new UpdateFailure("UPD_REVOKED", UpdateTexts.Stale,
                            $"manifest drops previously revoked release '{release}'");
                }
            }
        }

        internal static void VerifySequence(AuthenticManifest authentic, long sequence, string? manifestSha256)
        {
            // An equal sequence is a retry only for the same signed bytes.
            if (authentic.Payload.Sequence < sequence)
                throw new UpdateFailure("UPD_SEQUENCE", UpdateTexts.Stale,
                    $"sequence {authentic.Payload.Sequence} is below {sequence}");
            if (authentic.Payload.Sequence == sequence &&
                !string.Equals(authentic.ManifestSha256, manifestSha256, StringComparison.Ordinal))
            {
                UpdateLog.Warn($"retry conflict seq={sequence} saved={manifestSha256} " +
                               $"candidate={authentic.ManifestSha256}");
                throw new UpdateFailure("UPD_SEQUENCE_CONFLICT", UpdateTexts.SequenceConflict,
                    $"sequence {sequence} is reused by a different manifest");
            }
        }

        public UpdateCandidate VerifyPolicy(AuthenticManifest authentic, InstalledProduct installed)
        {
            var payload = authentic.Payload;
            var manifestSha256 = authentic.ManifestSha256;
            var state = store.Read(payload.Channel);
            if (state != null) VerifySequence(authentic, state.Sequence, state.ManifestSha256);

            var installedRevoked = !string.IsNullOrEmpty(installed.ReleaseVersion) &&
                                   payload.RevokedReleases.Contains(installed.ReleaseVersion, StringComparer.Ordinal);
            if (payload.Windows == null && installedRevoked)
                throw new UpdateFailure("UPD_REVOKED_INSTALLED", UpdateTexts.InstalledRevoked,
                    "installed release revoked without a Windows replacement");
            if (payload.Windows == null && payload.Revoked)
                throw new UpdateFailure("UPD_REVOKED", UpdateTexts.Paused, "Windows updates paused");
            var windows = payload.Windows ??
                throw new UpdateFailure("UPD_PLATFORM", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    "manifest has no windows block");

            // R2.5: revoked:true is a kill switch and never offers an installation. A
            // kill switch that carries a Windows release is contradictory and is refused
            // after its revocations were saved by RecordRevocation.
            if (payload.Revoked)
                throw new UpdateFailure("UPD_REVOKED", UpdateTexts.ContradictoryRevocation,
                    "revoked:true manifest also offers a Windows release");

            // R2.1: two independent predicates. Installed-revoked is not a refusal
            // reason (R2.3); the offered version is checked separately (R2.2/R2.4).
            var offeredRevoked = payload.RevokedReleases.Contains(windows.ProductVersion, StringComparer.Ordinal);
            if (offeredRevoked)
            {
                var text = installedRevoked ? UpdateTexts.ReleaseRevokedBoth : UpdateTexts.ReleaseRevokedOffered;
                throw new UpdateFailure("UPD_REVOKED_OFFERED", text,
                    $"offered version {windows.ProductVersion} is revoked (installed_revoked={installedRevoked})");
            }

            var osBuild = InstalledRelease.CurrentOsBuild();
            if (osBuild > 0 && osBuild < windows.MinOsBuild)
                throw new UpdateFailure("UPD_APPLICABILITY", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    $"windows build {osBuild} is below min_os_build {windows.MinOsBuild}");

            if (string.IsNullOrEmpty(installed.ReleaseVersion) || !VersionPattern.IsMatch(installed.ReleaseVersion))
                throw new UpdateFailure("UPD_APPLICABILITY", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    "installed release version is unknown");

            var installedVersion = Version.Parse(installed.ReleaseVersion);
            // R2.6: min_supported stays a hard gate, except that a revoked installed
            // release may move forward to a higher trusted fixed release.
            if (!installedRevoked && installedVersion < Version.Parse(windows.MinSupported))
                throw new UpdateFailure("UPD_APPLICABILITY", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    $"installed {installed.ReleaseVersion} is below min_supported {windows.MinSupported}");
            if (installedRevoked && installedVersion >= Version.Parse(windows.ProductVersion))
                throw new UpdateFailure("UPD_REVOKED_INSTALLED", UpdateTexts.InstalledRevoked,
                    "installed release revoked without a newer Windows replacement");
            if (installedVersion >= Version.Parse(windows.ProductVersion))
                throw new UpdateFailure("UPD_DOWNGRADE", UpdateTexts.NoCompatiblePackage(installed.ReleaseVersion),
                    $"manifest version {windows.ProductVersion} is not newer than installed {installed.ReleaseVersion}");

            var artifact = SelectArtifact(windows, installed, options.UseMsp);
            ValidateArtifactUrl(artifact.Url, authentic.Origin);
            return new UpdateCandidate(payload, windows, artifact, manifestSha256, payload.KeyId,
                authentic.CheckedAt, installedRevoked);
        }

        /// <summary>Test/consumer facade: authentic → revocation → policy.</summary>
        public UpdateCandidate Verify(byte[] manifestBytes, InstalledProduct installed, string? sourceOrigin = null)
        {
            var authentic = VerifyAuthentic(manifestBytes, sourceOrigin);
            RecordRevocation(authentic);
            return VerifyPolicy(authentic, installed);
        }

        /// <summary>Artifact acceptance (F-04): sequence advances only after hash and identity.</summary>
        public void Record(UpdateCandidate candidate)
        {
            store.Record(candidate.Payload.Channel, new UpdateSequenceState(
                candidate.Payload.Sequence,
                candidate.Payload.RevocationSequence,
                candidate.SigningKeyId,
                candidate.ManifestSha256,
                candidate.CheckedAt,
                candidate.Payload.RevokedKeys,
                candidate.Payload.RevokedReleases));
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

        private void ValidateArtifactUrl(string value, string sourceOrigin)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0 ||
                uri.PathAndQuery.Length <= 1)
                throw new UpdateFailure("UPD_URL", UpdateTexts.Authenticity, "artifact URL is not a clean https URL");
            // D1: the artifact origin must be the origin the manifest was fetched from. This is
            // what replaces the old fixed host allowlist; the trust anchor stays the signature.
            if (!UpdateOrigin.SameOrigin(value, sourceOrigin))
                throw new UpdateFailure("UPD_URL", UpdateTexts.Authenticity,
                    $"artifact origin '{uri.Host}' is not the manifest origin");
            if (!options.AllowNonStandardHttpsPort && uri.Port != 443)
                throw new UpdateFailure("UPD_URL", UpdateTexts.Authenticity, $"artifact port {uri.Port} is not 443");
        }

        public static bool LooksLikeSha256(string? value) => value != null && Sha256Pattern.IsMatch(value);
    }

    /// <summary>
    /// Adapter from the signed schema-2 payload to the record shape the existing installer
    /// pipeline consumes. Only reading/mapping is done here; validation was already performed
    /// by the schema-2 codec and the verifier.
    /// </summary>
    internal static class PayloadAdapter
    {
        public static UpdatePayload FromV2(UpdatePayloadV2 payload, string origin)
        {
            var originUri = new Uri(origin, UriKind.Absolute);
            WindowsRelease? windows = null;
            if (payload.Windows is { } w)
            {
                MspPatch? msp = null;
                if (w.Msp is { } m)
                {
                    msp = new MspPatch(ArtifactPath.Resolve(originUri.ToString(), m.Path).ToString(), m.Size,
                        m.Sha256, m.BaseProductVersion);
                }
                windows = new WindowsRelease(
                    ProductVersion: w.ProductVersion,
                    Url: ArtifactPath.Resolve(originUri.ToString(), w.Path).ToString(),
                    Size: w.Size,
                    Sha256: w.Sha256,
                    AppSha256: w.AppSha256,
                    ServiceSha256: w.ServiceSha256,
                    WindivertSha256: w.WindivertSha256,
                    MinOsBuild: w.MinOsBuild,
                    MinSupported: w.MinSupported,
                    NotesRu: w.NotesRu,
                    Msp: msp);
            }
            return new UpdatePayload(
                Schema: PayloadV2Codec.Schema,
                Purpose: PayloadV2Codec.Purpose,
                Product: payload.Product,
                Channel: payload.Channel,
                KeyId: payload.KeyId,
                Sequence: payload.Sequence,
                GeneratedAt: payload.GeneratedAt,
                NotBefore: payload.NotBefore,
                NotAfter: payload.NotAfter,
                Revoked: payload.Revoked,
                RevokedReleases: payload.RevokedReleases,
                RevokedKeys: payload.RevokedKeys,
                RevocationSequence: payload.RevocationSequence,
                Windows: windows,
                Android: null);
        }
    }
}
