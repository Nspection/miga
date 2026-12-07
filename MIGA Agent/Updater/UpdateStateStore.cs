using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Miga.UpdateManifest;

namespace MIGA_Agent.Updater
{
    public sealed record UpdateSequenceState(
        long Sequence,
        long RevocationSequence,
        string KeyId,
        string ManifestSha256,
        DateTimeOffset CheckedAt,
        IReadOnlyList<string>? RevokedKeys = null,
        IReadOnlyList<string>? RevokedReleases = null);

    public interface IUpdateStateStore
    {
        UpdateSequenceState? Read(string channel);

        void Record(string channel, UpdateSequenceState state);

        /// <summary>R1: revocation is recorded independently of artifact acceptance (sequence).</summary>
        void RecordRevocation(string channel, long revocationSequence,
            IReadOnlyList<string> revokedKeys, IReadOnlyList<string> revokedReleases);
    }

    /// <summary>
    /// Replay/expiry state under %ProgramData%\MIGA\updates (ARCH-A-SECURITY Р В Р’В Р Р†Р вЂљРІвЂћСћР В РІР‚в„ўР вЂ™Р’В§9):
    /// an ACL-protected JSON file, a DPAPI+HMAC witness and an optional HKLM mirror.
    /// The maximum of all readable sources wins; a damaged witness is rebuilt.
    /// </summary>
    public sealed class FileUpdateStateStore : IUpdateStateStore
    {
        private const string StateFileName = "sequence.json";
        private const string WitnessFileName = "sequence.witness";
        private const string KeyFileName = "sequence.key";
        private const string RegistryPath = @"SOFTWARE\MIGA\Client\Update";

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MIGA-update-state-v1");
        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private readonly string root;
        private readonly bool hardenAcl;
        private readonly bool useDpapi;
        private readonly bool useRegistry;
        private readonly object gate = new();

        public FileUpdateStateStore(UpdateOptions options, bool hardenAcl = true, bool useDpapi = true, bool useRegistry = true)
        {
            root = options.UpdatesRoot;
            this.hardenAcl = hardenAcl;
            this.useDpapi = useDpapi;
            this.useRegistry = useRegistry;
            EnsureDirectory();
        }

        public string StatePath => Path.Combine(root, StateFileName);

        public UpdateSequenceState? Read(string channel)
        {
            lock (gate)
            {
                var sources = new List<UpdateSequenceState>();
                var file = ReadJson(StatePath);
                if (file != null) sources.Add(file);
                var witness = ReadWitness();
                if (witness != null) sources.Add(witness);
                var registry = ReadRegistry(channel);
                if (registry != null) sources.Add(registry);
                if (sources.Count == 0) return null;
                var best = sources.OrderByDescending(state => state.Sequence)
                    .ThenByDescending(state => state.RevocationSequence).First();
                if (sources.Any(state => state.Sequence != best.Sequence))
                    UpdateLog.Warn($"UPD_STATE_DIVERGENCE channels={channel} sequences={string.Join(",", sources.Select(state => state.Sequence))}");
                return best;
            }
        }

        public void Record(string channel, UpdateSequenceState state)
        {
            lock (gate)
            {
                var current = Read(channel);
                if (current != null)
                {
                    var mergedKeys = Merge(current.RevokedKeys, state.RevokedKeys);
                    var mergedReleases = Merge(current.RevokedReleases, state.RevokedReleases);
                    state = state with { RevokedKeys = mergedKeys, RevokedReleases = mergedReleases };
                    if (state.Sequence < current.Sequence)
                        throw new UpdateFailure("UPD_STATE", UpdateTexts.StateDivergence,
                            $"sequence must not decrease: {state.Sequence} < {current.Sequence}");
                    if (state.Sequence == current.Sequence &&
                        !string.Equals(state.ManifestSha256, current.ManifestSha256, StringComparison.Ordinal))
                        throw new UpdateFailure("UPD_STATE", UpdateTexts.StateDivergence,
                            $"sequence {state.Sequence} is already bound to a different manifest");
                    if (state.RevocationSequence < current.RevocationSequence)
                        throw new UpdateFailure("UPD_STATE", UpdateTexts.StateDivergence,
                            $"revocation_sequence must not decrease: {state.RevocationSequence} < {current.RevocationSequence}");
                }
                WriteState(channel, state);
            }
        }

        public void RecordRevocation(string channel, long revocationSequence,
            IReadOnlyList<string> revokedKeys, IReadOnlyList<string> revokedReleases)
        {
            lock (gate)
            {
                var current = Read(channel);
                if (current != null && revocationSequence < current.RevocationSequence)
                    throw new UpdateFailure("UPD_STATE", UpdateTexts.StateDivergence,
                        $"revocation_sequence must not decrease: {revocationSequence} < {current.RevocationSequence}");
                // R1.3: a revocation write must not advance or roll back the artifact sequence.
                var state = new UpdateSequenceState(
                    current?.Sequence ?? 0,
                    Math.Max(revocationSequence, current?.RevocationSequence ?? 0),
                    current?.KeyId ?? string.Empty,
                    current?.ManifestSha256 ?? string.Empty,
                    current?.CheckedAt ?? DateTimeOffset.UtcNow,
                    Merge(current?.RevokedKeys, revokedKeys),
                    Merge(current?.RevokedReleases, revokedReleases));
                WriteState(channel, state);
            }
        }

        private static List<string> Merge(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
            (left ?? Array.Empty<string>())
            .Concat(right ?? Array.Empty<string>())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();

        private void WriteState(string channel, UpdateSequenceState state)
        {
            var document = new StateDocument
            {
                Schema = 1,
                Channels = new Dictionary<string, ChannelState>(StringComparer.Ordinal)
                {
                    [channel] = ChannelState.From(state)
                }
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
            WriteAtomic(StatePath, bytes);
            WriteWitness(bytes);
            if (useRegistry) WriteRegistry(channel, state);
        }

        private UpdateSequenceState? ReadJson(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var document = JsonSerializer.Deserialize<StateDocument>(File.ReadAllBytes(path), Json);
                var channel = document?.Channels?.Values.FirstOrDefault();
                return channel?.ToState();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                UpdateLog.Warn("state read failed: " + error.Message);
                return null;
            }
        }

        private UpdateSequenceState? ReadWitness()
        {
            if (!useDpapi) return null;
            try
            {
                var path = Path.Combine(root, WitnessFileName);
                if (!File.Exists(path)) return null;
                var keyPath = Path.Combine(root, KeyFileName);
                if (!File.Exists(keyPath)) return null;
                var key = Dpapi.Unprotect(File.ReadAllBytes(keyPath), Entropy);
                if (key is not { Length: 32 }) return null;
                var envelope = JsonSerializer.Deserialize<WitnessDocument>(Dpapi.Unprotect(File.ReadAllBytes(path), Entropy));
                if (envelope?.State is null || envelope.Hmac is null) return null;
                var bytes = Convert.FromBase64String(envelope.State);
                var expected = Convert.ToHexString(HMACSHA256.HashData(key, bytes)).ToLowerInvariant();
                if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected),
                        Encoding.ASCII.GetBytes(envelope.Hmac.ToLowerInvariant())))
                {
                    UpdateLog.Warn("state witness HMAC mismatch");
                    return null;
                }
                var document = JsonSerializer.Deserialize<StateDocument>(bytes, Json);
                return document?.Channels?.Values.FirstOrDefault()?.ToState();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                or FormatException or CryptographicException or InvalidOperationException)
            {
                UpdateLog.Warn("state witness read failed: " + error.Message);
                return null;
            }
        }

        private void WriteWitness(byte[] stateBytes)
        {
            if (!useDpapi) return;
            try
            {
                var keyPath = Path.Combine(root, KeyFileName);
                byte[] key;
                if (File.Exists(keyPath))
                {
                    key = Dpapi.Unprotect(File.ReadAllBytes(keyPath), Entropy);
                }
                else
                {
                    key = RandomNumberGenerator.GetBytes(32);
                    WriteAtomic(keyPath, Dpapi.Protect(key, Entropy));
                }
                var envelope = new WitnessDocument
                {
                    Schema = 1,
                    State = Convert.ToBase64String(stateBytes),
                    Hmac = Convert.ToHexString(HMACSHA256.HashData(key, stateBytes)).ToLowerInvariant()
                };
                WriteAtomic(Path.Combine(root, WitnessFileName),
                    Dpapi.Protect(JsonSerializer.SerializeToUtf8Bytes(envelope, Json), Entropy));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
                or InvalidOperationException or PlatformNotSupportedException)
            {
                UpdateLog.Warn("state witness write failed: " + error.Message);
            }
        }

        private UpdateSequenceState? ReadRegistry(string channel)
        {
            if (!useRegistry) return null;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(RegistryPath);
                if (key?.GetValue("Channel") is not string savedChannel ||
                    !string.Equals(savedChannel, channel, StringComparison.Ordinal)) return null;
                var sequence = key.GetValue("Sequence") is long value ? value : 0;
                if (sequence <= 0) return null;
                var revocation = key.GetValue("RevocationSequence") is long rev ? rev : 0;
                var keyId = key.GetValue("KeyId") as string ?? "";
                var manifest = key.GetValue("ManifestSha256") as string ?? "";
                var checkedAt = key.GetValue("CheckedAt") as string;
                var revoked = (key.GetValue("RevokedKeys") as string ?? "")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var revokedReleases = (key.GetValue("RevokedReleases") as string ?? "")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return new UpdateSequenceState(sequence, revocation, keyId, manifest,
                    DateTimeOffset.TryParse(checkedAt, out var parsed) ? parsed : DateTimeOffset.UtcNow, revoked, revokedReleases);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                UpdateLog.Warn("registry sequence read failed: " + error.Message);
                return null;
            }
        }

        private void WriteRegistry(string channel, UpdateSequenceState state)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.CreateSubKey(RegistryPath);
                if (key == null) return;
                key.SetValue("Channel", channel, RegistryValueKind.String);
                key.SetValue("Sequence", state.Sequence, RegistryValueKind.QWord);
                key.SetValue("RevocationSequence", state.RevocationSequence, RegistryValueKind.QWord);
                key.SetValue("RevokedKeys", string.Join('\n', state.RevokedKeys ?? new List<string>()), RegistryValueKind.String);
                key.SetValue("RevokedReleases", string.Join('\n', state.RevokedReleases ?? new List<string>()), RegistryValueKind.String);
                key.SetValue("KeyId", state.KeyId, RegistryValueKind.String);
                key.SetValue("ManifestSha256", state.ManifestSha256, RegistryValueKind.String);
                key.SetValue("CheckedAt", state.CheckedAt.ToUniversalTime().ToString("O"), RegistryValueKind.String);
                HardenKey(key);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                // A non-elevated developer run has no HKLM write access; the file witness still protects the state.
                UpdateLog.Warn("registry sequence write failed: " + error.Message);
            }
        }

        private static void HardenKey(RegistryKey key)
        {
            try
            {
                var security = key.GetAccessControl();
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
                security.AddAccessRule(new RegistryAccessRule(system, RegistryRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new RegistryAccessRule(admins, RegistryRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new RegistryAccessRule(users, RegistryRights.ReadKey,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                key.SetAccessControl(security);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
            {
                UpdateLog.Warn("registry ACL hardening failed: " + error.Message);
            }
        }

        private void EnsureDirectory()
        {
            try
            {
                Directory.CreateDirectory(root);
                if (hardenAcl) TrustedDirectory.Ensure(root);
                else TrustedDirectory.EnsurePathShape(root);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                throw new UpdateFailure("UPD_IO", UpdateTexts.StateDivergence,
                    "cannot create update state directory: " + error.Message, error);
            }
        }

        private static void HardenDirectory(string path)
        {
            try
            {
                var info = new DirectoryInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new UpdateFailure("UPD_IO", UpdateTexts.StateDivergence,
                        "update state directory is a reparse point");
                var security = info.GetAccessControl();
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
                // F-07: do not inherit a pre-created permissive directory; require
                // an explicit SYSTEM/Administrators owner and drop inherited writers.
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.SetOwner(admins);
                foreach (FileSystemAccessRule existing in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
                    security.RemoveAccessRule(existing);
                security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
            {
                throw new UpdateFailure("UPD_DIR_UNTRUSTED", UpdateTexts.DirectoryUntrusted,
                    "update directory ACL cannot be verified: " + error.Message, error);
            }
        }

        public static class TrustedDirectory
        {
            public static void Ensure(string path)
            {
                EnsurePathShape(path);
                HardenDirectory(path);
                var info = new DirectoryInfo(path);
                var security = info.GetAccessControl();
                var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                if (owner == null || (!owner.Equals(system) && !owner.Equals(admins)))
                    throw new UpdateFailure("UPD_DIR_UNTRUSTED", UpdateTexts.DirectoryUntrusted,
                        "update directory owner is not SYSTEM/Administrators");
                var untrustedWriter = FindUntrustedWriter(security);
                if (untrustedWriter != null)
                    throw new UpdateFailure("UPD_DIR_UNTRUSTED", UpdateTexts.DirectoryUntrusted,
                        $"update directory grants write to {untrustedWriter.Value}");
                var probe = Path.Combine(path, ".miga-write-probe-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        stream.WriteByte(0x4d);
                }
                finally
                {
                    try { File.Delete(probe); } catch (IOException) { }
                }
            }

            public static void EnsurePathShape(string path)
            {
                var full = Path.GetFullPath(path);
                var current = full;
                while (!string.IsNullOrEmpty(current))
                {
                    if (Directory.Exists(current) &&
                        (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new UpdateFailure("UPD_DIR_UNTRUSTED", UpdateTexts.DirectoryUntrusted,
                            "update directory path contains a reparse point");
                    var parent = Directory.GetParent(current)?.FullName;
                    if (parent == null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
                    current = parent;
                }
            }

            /// <summary>
            /// R3/A5: `ReadAndExecute` contains no write/delete/ACL/owner bits and must pass.
            /// FullControl/Modify must never be used as masks: their read/execute bits would
            /// make a read-only Users ACE look like a writer.
            /// </summary>
            internal static bool GrantsUntrustedWrite(FileSystemRights rights)
            {
                const FileSystemRights writeMask =
                    FileSystemRights.WriteData |
                    FileSystemRights.AppendData |
                    FileSystemRights.WriteExtendedAttributes |
                    FileSystemRights.WriteAttributes |
                    FileSystemRights.DeleteSubdirectoriesAndFiles |
                    FileSystemRights.Delete |
                    FileSystemRights.ChangePermissions |
                    FileSystemRights.TakeOwnership;
                return (rights & writeMask) != 0;
            }

            /// <summary>Returns the first non-SYSTEM/Administrators/TrustedInstaller
            /// principal with write/delete/ACL/owner rights, or null.</summary>
            internal static SecurityIdentifier? FindUntrustedWriter(FileSystemSecurity security)
            {
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var trustedInstaller = new SecurityIdentifier(
                    "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
                foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    if (rule.AccessControlType != AccessControlType.Allow) continue;
                    if (rule.IdentityReference is not SecurityIdentifier identity) continue;
                    if (identity.Equals(system) || identity.Equals(admins) || identity.Equals(trustedInstaller)) continue;
                    if (GrantsUntrustedWrite(rule.FileSystemRights)) return identity;
                }
                return null;
            }
        }

        private static void WriteAtomic(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }

        private sealed class StateDocument
        {
            [JsonPropertyName("schema")] public int Schema { get; set; }
            [JsonPropertyName("channels")] public Dictionary<string, ChannelState>? Channels { get; set; }
        }

        private sealed class ChannelState
        {
            [JsonPropertyName("sequence")] public long Sequence { get; set; }
            [JsonPropertyName("revocation_sequence")] public long RevocationSequence { get; set; }
            [JsonPropertyName("revoked_keys")] public List<string>? RevokedKeys { get; set; }
            [JsonPropertyName("revoked_releases")] public List<string>? RevokedReleases { get; set; }
            [JsonPropertyName("key_id")] public string? KeyId { get; set; }
            [JsonPropertyName("manifest_sha256")] public string? ManifestSha256 { get; set; }
            [JsonPropertyName("checked_at")] public string? CheckedAt { get; set; }

            public static ChannelState From(UpdateSequenceState state) => new()
            {
                Sequence = state.Sequence,
                RevocationSequence = state.RevocationSequence,
                RevokedKeys = state.RevokedKeys?.Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList(),
                RevokedReleases = state.RevokedReleases?.Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList(),
                KeyId = state.KeyId,
                ManifestSha256 = state.ManifestSha256,
                CheckedAt = state.CheckedAt.ToUniversalTime().ToString("O")
            };

            public UpdateSequenceState ToState() => new(
                Sequence,
                RevocationSequence,
                KeyId ?? "",
                ManifestSha256 ?? "",
                DateTimeOffset.TryParse(CheckedAt, out var parsed) ? parsed : DateTimeOffset.UtcNow,
                RevokedKeys ?? new List<string>(),
                RevokedReleases ?? new List<string>());
        }

        private sealed class WitnessDocument
        {
            [JsonPropertyName("schema")] public int Schema { get; set; }
            [JsonPropertyName("state")] public string? State { get; set; }
            [JsonPropertyName("hmac")] public string? Hmac { get; set; }
        }
    }

    /// <summary>DPAPI (LocalMachine) wrapper implemented over crypt32 to avoid an extra package.</summary>
    internal static class Dpapi
    {
        private const int CryptProtectLocalMachine = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        public static byte[] Protect(byte[] data, byte[] entropy)
        {
            var input = ToBlob(data);
            var entropyBlob = ToBlob(entropy);
            try
            {
                if (!CryptProtectData(ref input, "MIGA update state", ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                        CryptProtectLocalMachine, out var output))
                    throw new CryptographicException(Marshal.GetLastWin32Error());
                try { return FromBlob(output); }
                finally { if (output.Data != IntPtr.Zero) LocalFree(output.Data); }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
                Marshal.FreeHGlobal(entropyBlob.Data);
            }
        }

        public static byte[] Unprotect(byte[] data, byte[] entropy)
        {
            var input = ToBlob(data);
            var entropyBlob = ToBlob(entropy);
            try
            {
                if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, 0,
                        out var output))
                    throw new CryptographicException(Marshal.GetLastWin32Error());
                try { return FromBlob(output); }
                finally { if (output.Data != IntPtr.Zero) LocalFree(output.Data); }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
                Marshal.FreeHGlobal(entropyBlob.Data);
            }
        }

        private static DataBlob ToBlob(byte[] data)
        {
            var blob = new DataBlob { Size = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
            Marshal.Copy(data, 0, blob.Data, data.Length);
            return blob;
        }

        private static byte[] FromBlob(DataBlob blob)
        {
            var bytes = new byte[blob.Size];
            Marshal.Copy(blob.Data, bytes, 0, blob.Size);
            return bytes;
        }
    }
}

