using System;
using System.IO;
using System.ServiceProcess;
using System.Text;
using Miga.UpdateManifest;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// Client update configuration. Defaults are the Stage 1 production values;
    /// tests override roots/URLs and inject an HTTP handler.
    /// </summary>
    public sealed class UpdateOptions
    {
#if MIGA_STABLE_UPDATES
        public const string BuildChannel = "stable";
#else
        public const string BuildChannel = "qa";
#endif

        /// <summary>Official build origin (D1). The official v1 manifest path is untouched.</summary>
        public const string DefaultOfficialOrigin = "https://45.90.16.221";

        public const string MigaUpgradeCode = "{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}";
        public const string MigaProductName = "M.I.G.A.";
        public const int MigaProductLanguage = 1049;

        public string Channel { get; init; } = BuildChannel;

        /// <summary>
        /// Compile-time gate for test seams. Environment overrides are NOT read by a release
        /// build: the source can only be changed through the stored choice or the installer seed.
        /// </summary>
        public static bool EnvironmentOverridesEnabled =>
#if DEBUG
            true;
#else
            false;
#endif

        /// <summary>Official origin used when neither a stored choice nor a valid seed exists.</summary>
        public string OfficialOrigin { get; init; } = EnvironmentOverridesEnabled
            ? NormalizedOverride(Environment.GetEnvironmentVariable("MIGA_UPDATE_OFFICIAL_ORIGIN")) ?? DefaultOfficialOrigin
            : DefaultOfficialOrigin;

        /// <summary>Manifest path for schema 2: fixed, independent of the hosting site (D1).</summary>
        public string ManifestPath => $"/update/{Channel}/v2/manifest.json";

        public string LastCheckPath => Path.Combine(UpdatesRoot, "last-check.json");

        private static string? NormalizedOverride(string? value) =>
            UpdateOrigin.TryNormalize(value, out var normalized, out _) ? normalized : null;

        public string UpdatesRoot { get; init; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MIGA", "updates");

        /// <summary>
        /// Per-user reminder mark for the in-app update card. It is deliberately outside the
        /// channel UpdatesRoot and outside last-check.json / trusted update state.
        /// </summary>
        public string LastShownPath { get; init; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MIGA", "update-notification", "last-shown.json");

        public string BackupRoot { get; init; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MIGA", "backup");

        /// <summary>R4.1: recovery lives outside INSTALLFOLDER, under ProgramData.</summary>
        public string RecoveryRoot { get; init; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MIGA", "recovery");

        /// <summary>Recovery host executable; never MIGA.exe from the install directory.</summary>
        public string RecoveryHostPath { get; init; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

        /// <summary>
        /// Recovery process launch through validated readiness. The MSI custom action starts
        /// its separate 120-second GUI wait after signaling, leaving time for preparation
        /// before launch and for GUI shutdown after readiness.
        /// </summary>
        public TimeSpan RecoveryReadyTimeout { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>Test seam: current 32-bit tick count used to detect a completed reboot.</summary>
        public long? CurrentTickOverride { get; init; }

        /// <summary>Test seam: current boot time used to detect a completed reboot.</summary>
        public DateTimeOffset? CurrentBootTimeOverride { get; init; }

        public string InstallDirectory { get; init; } =
            (AppContext.BaseDirectory ?? "").TrimEnd(Path.DirectorySeparatorChar);

        public string ExecutableName { get; init; } = "MIGA.exe";

        public string ServiceExecutableName { get; init; } = "miga_client.exe";

        public string DriverFileName { get; init; } = "WinDivert64.sys";

        public string ServiceName { get; init; } = "MigaClient";

        public string DriverServiceName { get; init; } = "WinDivert";

        public TimeSpan FetchTimeout { get; init; } = TimeSpan.FromSeconds(20);

        public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(120);

        /// <summary>
        /// A live msiexec without the CA handshake for this long is treated as waiting for
        /// another installation (installer mutex) and reported as busy, not as a GUI timeout.
        /// </summary>
        public TimeSpan BusyTimeout { get; init; } = TimeSpan.FromSeconds(45);

        public TimeSpan ServiceStopTimeout { get; init; } = TimeSpan.FromSeconds(30);

        public long MaxManifestBytes { get; init; } = 96 * 1024;

        public long MaxPackageBytes { get; init; } = 250L * 1024 * 1024;

        /// <summary>Test seam: skip ACL hardening only for a temporary test directory.</summary>
        public bool HardenDownloadStaging { get; init; } = true;

        /// <summary>Only enabled for local test servers; production verifies TLS on 443.</summary>
        public bool AllowNonStandardHttpsPort { get; init; } =
            EnvironmentOverridesEnabled && Environment.GetEnvironmentVariable("MIGA_UPDATE_ALLOW_LOCAL") == "1";

        /// <summary>Embedded trust store. Replace the development keys before a release build.</summary>
        public string TrustKeyringJson { get; init; } = UpdateTrust.DefaultKeyringJson;

        /// <summary>Test seam: pretend this release version is installed.</summary>
        public string? InstalledVersionOverride { get; init; }

        /// <summary>Test seam: override the pending-reboot probe.</summary>
        public bool? PendingRebootOverride { get; init; }
        internal Func<bool?, bool>? TunnelReadinessOverride { get; init; }
        internal Func<(ServiceControllerStatus? Status, ServiceStartMode? StartupMode, bool? AutoConnect, bool ConfirmedOff)>?
            RestartServiceStateOverride { get; init; }

        /// <summary>MSP is a pilot: disabled by default, full MSI is the supported path.</summary>
        public bool UseMsp { get; init; }

        /// <summary>Optional log path; defaults to %ProgramData%\MIGA\updates\updater.log.</summary>
        public string Name { get; init; } = "MIGA updater";

        public bool UserCache { get; init; }
        public static UpdateOptions CreateDefault() => new()
        {
            UserCache = true,
            UpdatesRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MIGA", "updates", BuildChannel),
            HardenDownloadStaging = false
        };

        public string LogPath => Path.Combine(UpdatesRoot, "updater.log");

        internal static byte[] KeyringBytes(UpdateOptions options) => Encoding.UTF8.GetBytes(options.TrustKeyringJson);
    }

    /// <summary>
    /// Development ECDSA P-256 trust anchors. Private keys live outside git
    /// (Build/update-dev-keys) and are never shipped. A production build must
    /// provision the offline keys from ARCH-A-SECURITY В§5 and replace this JSON.
    /// </summary>
    public static class UpdateTrust
    {
        public const string DefaultKeyringJson = """
        {
          "schema": 1,
          "keys": [
            {
              "key_id": "miga-upd-2026a",
              "alg": "ES256-DER",
              "public_key_spki": "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEoY/KEGh9oFtBQGJjbDXGBnKICu/r9Cd6SrDiI6KJ2esSXHjC7wA0pKhHjGATGY/dnPoXWB2QT2UEOoDB4UK/Tg==",
              "spki_sha256": "c2f6bad3bc70de167766c05e68bb50a8b626069e9b06bf782e6e259776b7357a",
              "valid_from": "2026-01-01T00:00:00Z",
              "valid_to": "2031-01-01T00:00:00Z"
            },
            {
              "key_id": "miga-upd-2026b",
              "alg": "ES256-DER",
              "public_key_spki": "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAESr7dFyx5JVbsK9eVpHU4scB9MR4JkfV3m0Tz5F7Vg5tZFz7affHSnv9xcTUGgF08AXgLNJT0ZlIWB5KKNNJmPw==",
              "spki_sha256": "251c8989b20daf4b2abd1ab80fb731b6de72818232b31c23510facad0366374b",
              "valid_from": "2026-01-01T00:00:00Z",
              "valid_to": "2031-01-01T00:00:00Z"
            }
          ]
        }
        """;
    }
}
