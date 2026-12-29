using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Miga.UpdateManifest;

namespace MIGA_Agent.Updater
{
    public enum UpdateSourceKind
    {
        Official,
        Site
    }

    /// <summary>Where the effective source came from: a saved choice, the installer seed or the build default.</summary>
    public enum UpdateSourcePriority
    {
        Default,
        Seed,
        Selected
    }

    /// <summary>
    /// The effective update source. `Origin` is always a canonical https origin without a path;
    /// the manifest is fetched from `ManifestUri` and artifacts resolve on the same origin.
    /// </summary>
    public sealed record UpdateSource(UpdateSourceKind Kind, string Origin, UpdateSourcePriority Priority,
        string Channel, bool SeedSuperseded = false)
    {
        public bool PreferGitHub { get; init; }

        public bool IsOfficial => Kind == UpdateSourceKind.Official;

        public string ManifestPath => $"/update/{Channel}/v2/manifest.json";

        public Uri ManifestUri => new(new Uri(Origin, UriKind.Absolute), ManifestPath);

        public string DisplayHost => new Uri(Origin, UriKind.Absolute).Host;

        /// <summary>"Сайт обновлений" or "Сайт владельца: host" (DESIGNER §3.3).</summary>
        public string DisplayName => IsOfficial ? UpdateTexts.SourceOfficialName : UpdateTexts.SourceOwnerName(DisplayHost);

        public string KindText => Priority switch
        {
            // DESIGNER §6.3: an explicit choice is older than the seed, and the UI says so.
            // P3: the same is true for a seed adopted earlier when a *new* personalization
            // arrives — the saved choice wins and the new installer suggestion is not applied.
            UpdateSourcePriority.Seed when SeedSuperseded => UpdateTexts.SourceKindSavedOverSeed,
            UpdateSourcePriority.Selected when SeedSuperseded => UpdateTexts.SourceKindSavedOverSeed,
            UpdateSourcePriority.Selected when IsOfficial => UpdateTexts.SourceKindSelectedOfficial,
            UpdateSourcePriority.Selected => UpdateTexts.SourceKindSelected,
            UpdateSourcePriority.Seed => UpdateTexts.SourceKindSeed,
            _ => UpdateTexts.SourceKindDefault
        };
    }

    /// <summary>
    /// Canonical origin rules (D1/D3, DESIGNER §6.3): https only, port 443 only, no path,
    /// query, fragment or userinfo, public host only (DNS name or public IP), lower case,
    /// no trailing dot, length limits.
    /// </summary>
    public static class UpdateOrigin
    {
        public const int MaxLength = 320;
        public const int MaxHostLength = 253;

        private static readonly Regex HostPattern =
            new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*$",
                RegexOptions.CultureInvariant);

        /// <summary>Normalizes user input; on failure returns false and the exact UI text (DESIGNER §6.3).</summary>
        public static bool TryNormalize(string? input, out string origin, out string error)
        {
            origin = string.Empty;
            error = string.Empty;
            var text = (input ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                error = UpdateTexts.OriginEmpty;
                return false;
            }
            if (text.Length > MaxLength)
            {
                error = UpdateTexts.OriginTooLong;
                return false;
            }
            if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                error = UpdateTexts.OriginHttpNotAllowed;
                return false;
            }
            if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                error = UpdateTexts.OriginSchemeRequired;
                return false;
            }
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            {
                error = UpdateTexts.OriginMalformed;
                return false;
            }
            if (uri.UserInfo.Length != 0)
            {
                error = UpdateTexts.OriginUserInfo;
                return false;
            }
            if (uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath is not ("" or "/"))
            {
                error = UpdateTexts.OriginPathNotAllowed;
                return false;
            }
            if (uri.Port != 443)
            {
                error = UpdateTexts.OriginPort;
                return false;
            }
            var host = uri.Host.TrimEnd('.').ToLowerInvariant();
            if (host.Length == 0 || host.Length > MaxHostLength)
            {
                error = UpdateTexts.OriginTooLong;
                return false;
            }
            if (IPAddress.TryParse(host, out var address))
            {
                if (!IsPublicAddress(address))
                {
                    error = UpdateTexts.OriginLocal;
                    return false;
                }
            }
            else
            {
                if (host is "localhost" || host.EndsWith(".local", StringComparison.Ordinal) ||
                    host.EndsWith(".localhost", StringComparison.Ordinal) || !HostPattern.IsMatch(host))
                {
                    error = UpdateTexts.OriginLocal;
                    return false;
                }
                if (!host.Contains('.', StringComparison.Ordinal))
                {
                    error = UpdateTexts.OriginLocal;
                    return false;
                }
            }
            origin = "https://" + host;
            return true;
        }

        public static bool IsPublicAddress(IPAddress address)
        {
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var bytes = address.GetAddressBytes();
                if (bytes[0] is 0 or 10 or 127) return false;
                if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return false;
                if (bytes[0] == 192 && bytes[1] == 168) return false;
                if (bytes[0] == 169 && bytes[1] == 254) return false;
                if (bytes[0] >= 224) return false;
                return true;
            }
            if (IPAddress.IsLoopback(address)) return false;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
            return true;
        }

        /// <summary>True when the two origins are the same site (used by the same-origin artifact check).</summary>
        public static bool SameOrigin(string left, string right) =>
            Uri.TryCreate(left, UriKind.Absolute, out var a) && Uri.TryCreate(right, UriKind.Absolute, out var b) &&
            string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;
    }

    public interface IUpdateSourceStore
    {
        /// <summary>Saved explicit choice; null means "no choice" (the seed or the default applies).</summary>
        UpdateSourceChoice? ReadSelection();

        UpdateSourceChoice? ReadSeed();

        void SaveSite(string origin);

        bool? ReadGitHubChoice(string origin) => null;

        void SaveGitHubChoice(string origin, bool enabled) =>
            throw new InvalidOperationException("This store cannot save an update policy.");

        void SaveOfficial();

        /// <summary>
        /// MIGA-1 B7: persists the currently effective installer seed as an explicit choice so
        /// a later MSI major upgrade (which removes the seed component) cannot silently reset
        /// the owner site to the official channel. Called once, when a seed is first used.
        /// </summary>
        void SaveAdoptedSeed(string origin);
    }

    /// <summary>A stored source value. `Kind` is official or site; `Origin` is empty for official.</summary>
    public sealed record UpdateSourceChoice(UpdateSourceKind Kind, string? Origin, DateTimeOffset SetAt,
        string Source = "", bool FullPortal = false);

    /// <summary>
    /// The GUI saves user choices in HKCU and falls back to the existing machine selection and seed.
    /// A missing or unreadable key means "no choice" and never blocks MIGA from starting.
    /// </summary>
    internal sealed class UserUpdateSourceStore(RegistryUpdateSourceStore machine, RegistryUpdateSourceStore user)
        : IUpdateSourceStore
    {
        internal UserUpdateSourceStore() : this(new(), new(hive: RegistryHive.CurrentUser)) { }

        public UpdateSourceChoice? ReadSelection() => user.ReadSelection() ?? machine.ReadSelection();
        public UpdateSourceChoice? ReadSeed() => machine.ReadSeed();
        public void SaveOfficial() => user.SaveOfficial();
        public bool? ReadGitHubChoice(string origin) => user.ReadGitHubChoice(origin);
        public void SaveGitHubChoice(string origin, bool enabled) => user.SaveGitHubChoice(origin, enabled);
        public void SaveSite(string origin) => user.SaveSite(origin);
        public void SaveAdoptedSeed(string origin) => user.SaveAdoptedSeed(origin);
    }

    public sealed class RegistryUpdateSourceStore : IUpdateSourceStore
    {
        public const string SelectionKeyPath = @"SOFTWARE\MIGA\Client\UpdateSource";
        public const string SeedKeyPath = @"SOFTWARE\MIGA\Client\UpdateSourceSeed";

        private readonly string selectionKeyPath;
        private readonly string seedKeyPath;
        private readonly RegistryHive hive;

        /// <summary>
        /// Machine defaults and user choices have separate hives. The tests use CurrentUser with a unique
        /// subkey so the real registry-reading path is covered without touching HKLM.
        /// </summary>
        public RegistryUpdateSourceStore(string selectionKeyPath = SelectionKeyPath, string seedKeyPath = SeedKeyPath,
            RegistryHive hive = RegistryHive.LocalMachine)
        {
            this.selectionKeyPath = selectionKeyPath;
            this.seedKeyPath = seedKeyPath;
            this.hive = hive;
        }

        public UpdateSourceChoice? ReadSelection() => Read(selectionKeyPath, isSeed: false);

        public UpdateSourceChoice? ReadSeed() => Read(seedKeyPath, isSeed: true);

        public void SaveSite(string origin)
        {
            if (!UpdateOrigin.TryNormalize(origin, out var normalized, out var error))
                throw new ArgumentException(error, nameof(origin));
            Write(selectionKeyPath, UpdateSourceKind.Site, normalized, "user");
        }

        public void SaveOfficial() => Write(selectionKeyPath, UpdateSourceKind.Official, null, "user");

        public void SaveAdoptedSeed(string origin)
        {
            if (!UpdateOrigin.TryNormalize(origin, out var normalized, out var error))
                throw new ArgumentException(error, nameof(origin));
            Write(selectionKeyPath, UpdateSourceKind.Site, normalized, "installer-adopted");
        }

        public bool? ReadGitHubChoice(string origin)
        {
            if (hive != RegistryHive.CurrentUser) return null;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = baseKey.OpenSubKey(selectionKeyPath + @"\GitHub");
                return key?.GetValue(origin) switch { 1 => true, 0 => false, _ => null };
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                UpdateLog.Warn("update policy registry read failed");
                return null;
            }
        }

        public void SaveGitHubChoice(string origin, bool enabled)
        {
            if (hive != RegistryHive.CurrentUser || !UpdateOrigin.TryNormalize(origin, out var normalized, out _))
                throw new InvalidOperationException("Invalid user update policy.");
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.CreateSubKey(selectionKeyPath + @"\GitHub", writable: true)
                            ?? throw new InvalidOperationException("Could not save user update policy.");
            key.SetValue(normalized, enabled ? 1 : 0, RegistryValueKind.DWord);
        }

        private UpdateSourceChoice? Read(string path, bool isSeed)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = baseKey.OpenSubKey(path);
                if (key == null) return null;
                var kindText = key.GetValue("Kind") as string;
                var originText = key.GetValue("Origin") as string;
                UpdateSourceKind kind;
                if (string.Equals(kindText, "site", StringComparison.OrdinalIgnoreCase))
                {
                    kind = UpdateSourceKind.Site;
                }
                else if (kindText == null && isSeed)
                {
                    // Backward compatibility with a seed written by an older package: a seed
                    // record always means "site" when it carries a valid origin; only an
                    // explicit saved choice may be official without an origin.
                    kind = UpdateOrigin.TryNormalize(originText, out _, out _)
                        ? UpdateSourceKind.Site
                        : UpdateSourceKind.Official;
                    if (kind == UpdateSourceKind.Site)
                        UpdateLog.Warn("update source seed has no Kind; treating a valid Origin as a site seed");
                }
                else if (kindText == null)
                {
                    // Saving a GitHub preference can create the parent key before a site is selected.
                    return null;
                }
                else
                {
                    kind = UpdateSourceKind.Official;
                }
                if (kind == UpdateSourceKind.Site)
                {
                    if (!UpdateOrigin.TryNormalize(originText, out var normalized, out var error))
                    {
                        UpdateLog.Warn($"stored update source is not valid ({error}); ignoring it");
                        return null;
                    }
                    originText = normalized;
                }
                else
                {
                    originText = null;
                }
                var setAtText = key.GetValue("SetAt") as string;
                var setAt = DateTimeOffset.TryParse(setAtText, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var parsed) ? parsed : DateTimeOffset.MinValue;
                var source = key.GetValue("Source") as string ?? string.Empty;
                var fullPortal = isSeed && key.GetValue("FullPortal") is "1";
                return new UpdateSourceChoice(kind, originText, setAt, source, fullPortal);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                UpdateLog.Warn("update source registry read failed: " + error.Message);
                return null;
            }
        }

        private void Write(string path, UpdateSourceKind kind, string? origin, string source)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.CreateSubKey(path, writable: true)
                            ?? throw new InvalidOperationException($"cannot create {hive}\\{path}");
            key.SetValue("Kind", kind == UpdateSourceKind.Site ? "site" : "official", RegistryValueKind.String);
            if (origin == null) key.DeleteValue("Origin", throwOnMissingValue: false);
            else key.SetValue("Origin", origin, RegistryValueKind.String);
            key.SetValue("SetAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                RegistryValueKind.String);
            key.SetValue("Source", source, RegistryValueKind.String);
        }
    }

    /// <summary>Test seam: the same semantics without touching the registry.</summary>
    public sealed class InMemoryUpdateSourceStore : IUpdateSourceStore
    {
        private UpdateSourceChoice? selection;
        private UpdateSourceChoice? seed;
        private readonly System.Collections.Generic.Dictionary<string, bool> githubChoices = new(StringComparer.Ordinal);

        public bool? ReadGitHubChoice(string origin) =>
            githubChoices.TryGetValue(origin, out var enabled) ? enabled : null;

        public void SaveGitHubChoice(string origin, bool enabled)
        {
            if (!UpdateOrigin.TryNormalize(origin, out var normalized, out var error))
                throw new ArgumentException(error, nameof(origin));
            githubChoices[normalized] = enabled;
        }

        public InMemoryUpdateSourceStore(string? selectionOrigin = null, string? seedOrigin = null,
            bool? preferGitHubOnOfficial = null)
        {
            if (preferGitHubOnOfficial.HasValue)
                SaveGitHubChoice(UpdateOptions.DefaultOfficialOrigin, preferGitHubOnOfficial.Value);
            if (selectionOrigin != null) SaveSite(selectionOrigin);
            if (seedOrigin != null) SaveSeed(seedOrigin);
        }

        public void SaveSeed(string origin) => seed = new UpdateSourceChoice(UpdateSourceKind.Site, origin,
            DateTimeOffset.UtcNow, "installer");

        public UpdateSourceChoice? ReadSelection() => selection;

        public UpdateSourceChoice? ReadSeed() => seed;

        public void SaveSite(string origin)
        {
            if (!UpdateOrigin.TryNormalize(origin, out var normalized, out var error))
                throw new ArgumentException(error, nameof(origin));
            selection = new UpdateSourceChoice(UpdateSourceKind.Site, normalized, DateTimeOffset.UtcNow, "user");
        }

        public void SaveOfficial() =>
            selection = new UpdateSourceChoice(UpdateSourceKind.Official, null, DateTimeOffset.UtcNow, "user");

        public void SaveAdoptedSeed(string origin)
        {
            if (!UpdateOrigin.TryNormalize(origin, out var normalized, out var error))
                throw new ArgumentException(error, nameof(origin));
            selection = new UpdateSourceChoice(UpdateSourceKind.Site, normalized, DateTimeOffset.UtcNow,
                "installer-adopted");
        }
    }

    /// <summary>Priority: saved choice &gt; installer seed &gt; official build origin (D3).</summary>
    public static class UpdateSourceResolver
    {
        public static UpdateSource Resolve(IUpdateSourceStore store, UpdateOptions options)
        {
            var source = ResolveSite(store, options);
            return source with
            {
                PreferGitHub = store.ReadGitHubChoice(source.Origin) ??
                    UpdateOrigin.SameOrigin(source.Origin, UpdateOptions.DefaultOfficialOrigin)
            };
        }

        private static UpdateSource ResolveSite(IUpdateSourceStore store, UpdateOptions options)
        {
            var selection = store.ReadSelection();
            var seed = store.ReadSeed();
            var seedSite = seed is { Kind: UpdateSourceKind.Site, Origin: { } seedOriginValue } ? seedOriginValue : null;
            if (selection is { Kind: UpdateSourceKind.Site, Origin: { } origin })
            {
                // B7: a seed adopted before an MSI upgrade is stored as a choice but keeps the
                // seed semantics (text «задан установщиком») and never counts as superseding
                // itself.
                var adopted = string.Equals(selection.Source, "installer-adopted", StringComparison.Ordinal);
                return new UpdateSource(UpdateSourceKind.Site, origin,
                    adopted ? UpdateSourcePriority.Seed : UpdateSourcePriority.Selected, options.Channel,
                    SeedSuperseded: seedSite != null &&
                                    !string.Equals(seedSite, origin, StringComparison.Ordinal));
            }
            if (selection is { Kind: UpdateSourceKind.Official })
                return new UpdateSource(UpdateSourceKind.Official, options.OfficialOrigin, UpdateSourcePriority.Selected,
                    options.Channel, SeedSuperseded: seedSite != null);

            if (seedSite != null)
                return new UpdateSource(UpdateSourceKind.Site, seedSite, UpdateSourcePriority.Seed, options.Channel);

            return new UpdateSource(UpdateSourceKind.Official, options.OfficialOrigin, UpdateSourcePriority.Default,
                options.Channel);
        }
    }
}
