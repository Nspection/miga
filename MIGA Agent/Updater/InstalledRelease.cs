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

        /// <summary>Windows reports a pending restart through several independent markers.</summary>
        public static bool PendingReboot()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using (var session = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
                {
                    if (session?.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 }) return true;
                }
                using (var cbs = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
                {
                    if (cbs != null) return true;
                }
                using (var wu = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
                {
                    if (wu != null) return true;
                }
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                UpdateLog.Warn("pending reboot probe failed: " + error.Message);
            }
            return false;
        }
    }
}
