using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace MIGA_Agent.Updater
{
    public sealed record InstalledProduct(string? ReleaseVersion, string? ProductCode, string Source)
    {
        public bool Known => !string.IsNullOrEmpty(ReleaseVersion);
    }

    /// <summary>Reads the installed release without trusting the GUI assembly version.</summary>
    public static class InstalledRelease
    {
        private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string ClientKey = @"SOFTWARE\MIGA\Client";

        public static InstalledProduct Read(UpdateOptions options)
        {
            if (!string.IsNullOrWhiteSpace(options.InstalledVersionOverride))
                return new InstalledProduct(options.InstalledVersionOverride, null, "override");

            var fromClient = ReadClientReleaseVersion();
            if (fromClient is { Length: > 0 } release)
                return new InstalledProduct(release, ReadProductCodeFromArp(), "HKLM\\SOFTWARE\\MIGA\\Client");

            var arp = ReadArp();
            return arp ?? new InstalledProduct(null, null, "ARP");
        }

        private static string? ReadClientReleaseVersion()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(ClientKey);
                return key?.GetValue("ReleaseVersion") as string;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                UpdateLog.Warn("release version read failed: " + error.Message);
                return null;
            }
        }

        private static InstalledProduct? ReadArp()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var uninstall = baseKey.OpenSubKey(UninstallKey);
                if (uninstall == null) return null;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var entry = uninstall.OpenSubKey(name);
                    if (entry?.GetValue("DisplayName") is not string displayName) continue;
                    if (!string.Equals(displayName, UpdateOptions.MigaProductName, StringComparison.OrdinalIgnoreCase)) continue;
                    var version = entry.GetValue("DisplayVersion") as string;
                    var productCode = name.StartsWith("{", StringComparison.Ordinal) ? name : null;
                    return new InstalledProduct(version, productCode, "ARP");
                }
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                UpdateLog.Warn("ARP read failed: " + error.Message);
            }
            return null;
        }

        private static string? ReadProductCodeFromArp() => ReadArp()?.ProductCode;

        /// <summary>Product version of MIGA.exe, shown only as a small build detail.</summary>
        public static string ExeVersion()
        {
            try
            {
                return Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "неизвестна";
            }
            catch
            {
                return "неизвестна";
            }
        }

        public static int CurrentOsBuild()
        {
            try { return Environment.OSVersion.Version.Build; }
            catch { return 0; }
        }

        public static string? HashFile(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static string? ProductCodeOf(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return Guid.TryParse(raw.Trim('{', '}'), out var guid) ? guid.ToString("B").ToUpperInvariant() : raw.Trim().ToUpperInvariant();
        }

        /// <summary>Only rename operations involving this MIGA installation affect its recovery.</summary>
        public static bool PendingReboot(UpdateOptions options) => PendingRebootState(options) == true;

        internal static bool? PendingRebootState(UpdateOptions options)
        {
            if (options.PendingRebootOverride is { } testOverride) return testOverride;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var session = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager");
                if (session == null) return null;
                var pending = session.GetValue("PendingFileRenameOperations");
                var pending2 = session.GetValue("PendingFileRenameOperations2");
                if (pending is not (null or string[]) || pending2 is not (null or string[])) return null;
                return ContainsMigaRename(pending as string[], options) || ContainsMigaRename(pending2 as string[], options);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                UpdateLog.Warn("pending reboot probe failed: " + error.Message);
            }
            return null;
        }

        internal static bool ContainsMigaRename(string[]? entries, UpdateOptions options)
        {
            if (entries == null) return false;
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.InstallDirectory)) + Path.DirectorySeparatorChar;
            var driver = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", options.DriverFileName);
            foreach (var entry in entries)
            {
                var path = entry.TrimStart('!');
                if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
                else if (path.StartsWith(@"\DosDevices\", StringComparison.OrdinalIgnoreCase)) path = path[12..];
                if (path.StartsWith(directory, StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(driver, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
