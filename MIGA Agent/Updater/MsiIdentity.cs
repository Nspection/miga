using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MIGA_Agent.Updater
{
    public sealed record MsiPackageIdentity(
        string ProductName,
        string ProductVersion,
        string ProductCode,
        string ProductLanguage,
        string Manufacturer,
        string UpgradeCode);

    /// <summary>
    /// Reads MSI identity from the Property table with MsiOpenDatabase(MSIDBOPEN_READONLY).
    /// The package is never executed, so a malicious payload cannot run during the check.
    /// </summary>
    public static class MsiIdentity
    {
        private const uint ErrorSuccess = 0;
        private const uint ErrorNoMoreItems = 259;
        private const uint ErrorMoreData = 234;

        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint MsiOpenDatabaseW(string path, IntPtr persist, out IntPtr database);

        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint MsiDatabaseOpenViewW(IntPtr database, string query, out IntPtr view);

        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiViewExecute(IntPtr view, IntPtr record);

        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiViewFetch(IntPtr view, out IntPtr record);

        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint MsiRecordGetStringW(IntPtr record, uint field, StringBuilder value, ref uint length);

        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiCloseHandle(IntPtr handle);

        public static MsiPackageIdentity Read(string path)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full))
                throw new UpdateFailure("UPD_MSI_IDENTITY", UpdateTexts.WrongPackage, $"package '{full}' is missing");
            var result = MsiOpenDatabaseW(full, IntPtr.Zero, out var database);
            if (result != ErrorSuccess)
                throw Identity($"MsiOpenDatabase failed with {result}");
            try
            {
                var properties = ReadProperties(database);
                string Get(string name) => properties.TryGetValue(name, out var value) ? value : "";
                return new MsiPackageIdentity(
                    Get("ProductName"),
                    Get("ProductVersion"),
                    Get("ProductCode"),
                    Get("ProductLanguage"),
                    Get("Manufacturer"),
                    Get("UpgradeCode"));
            }
            finally
            {
                MsiCloseHandle(database);
            }
        }

        private static Dictionary<string, string> ReadProperties(IntPtr database)
        {
            const string query = "SELECT `Property`,`Value` FROM `Property`";
            var result = MsiDatabaseOpenViewW(database, query, out var view);
            if (result != ErrorSuccess) throw Identity($"MsiDatabaseOpenView failed with {result}");
            var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                result = MsiViewExecute(view, IntPtr.Zero);
                if (result != ErrorSuccess) throw Identity($"MsiViewExecute failed with {result}");
                while (true)
                {
                    result = MsiViewFetch(view, out var record);
                    if (result == ErrorNoMoreItems) break;
                    if (result != ErrorSuccess) throw Identity($"MsiViewFetch failed with {result}");
                    try
                    {
                        var name = ReadString(record, 1);
                        var value = ReadString(record, 2);
                        if (!string.IsNullOrEmpty(name)) properties[name] = value;
                    }
                    finally
                    {
                        MsiCloseHandle(record);
                    }
                }
            }
            finally
            {
                MsiCloseHandle(view);
            }
            return properties;
        }

        private static string ReadString(IntPtr record, uint field)
        {
            var length = 256u;
            while (true)
            {
                var buffer = new StringBuilder((int)length);
                var result = MsiRecordGetStringW(record, field, buffer, ref length);
                if (result == ErrorSuccess) return buffer.ToString();
                if (result == ErrorMoreData && length < 64 * 1024) continue;
                throw Identity($"MsiRecordGetString failed with {result}");
            }
        }

        /// <summary>Fail-closed identity check before launching the installer.</summary>
        public static void Validate(MsiPackageIdentity identity, UpdateCandidate candidate, InstalledProduct installed,
            UpdateOptions options)
        {
            if (!string.Equals(identity.ProductName, UpdateOptions.MigaProductName, StringComparison.OrdinalIgnoreCase))
                throw Identity($"ProductName '{identity.ProductName}' is not {UpdateOptions.MigaProductName}");
            if (!string.Equals(identity.ProductVersion, candidate.Windows.ProductVersion, StringComparison.Ordinal))
                throw Identity($"ProductVersion '{identity.ProductVersion}' differs from manifest '{candidate.Windows.ProductVersion}'");
            if (!string.Equals(NormalizeGuid(identity.UpgradeCode), NormalizeGuid(UpdateOptions.MigaUpgradeCode), StringComparison.OrdinalIgnoreCase))
                throw Identity($"UpgradeCode '{identity.UpgradeCode}' differs from {UpdateOptions.MigaUpgradeCode}");
            if (!string.IsNullOrEmpty(identity.ProductLanguage) &&
                !string.Equals(identity.ProductLanguage, UpdateOptions.MigaProductLanguage.ToString(), StringComparison.Ordinal))
                throw Identity($"ProductLanguage '{identity.ProductLanguage}' is not {UpdateOptions.MigaProductLanguage}");
            if (candidate.Artifact.Kind == "msp")
                throw new UpdateFailure("UPD_MSI_IDENTITY", UpdateTexts.WrongPackage, "MSP identity cannot be read as an MSI");
            if (!string.IsNullOrEmpty(identity.ProductCode) && installed.ProductCode is { Length: > 0 } current &&
                string.Equals(NormalizeGuid(identity.ProductCode), NormalizeGuid(current), StringComparison.OrdinalIgnoreCase))
                throw Identity("package ProductCode equals the installed product (maintenance, not an upgrade)");
        }

        private static string NormalizeGuid(string value) => value.Trim().Trim('{', '}').ToUpperInvariant();

        private static UpdateFailure Identity(string detail) =>
            new("UPD_MSI_IDENTITY", UpdateTexts.WrongPackage, detail);
    }
}
