using System;
using System.IO;

namespace MIGA_Agent.Updater;

/// <summary>Display-only provenance. Every cache use still needs current signed authorization.</summary>
internal static class PackageOrigin
{
    private static string PathFor(string package) => package + ".source";

    internal static UpdateDeliverySource Read(string package, string digest)
    {
        var path = PathFor(package);
        try
        {
            PackageMaintenance.RejectLink(path);
            if (!File.Exists(path) || new FileInfo(path).Length > 100) return UpdateDeliverySource.Unknown;
            return File.ReadAllText(path) switch
            {
                var text when text == digest + ":github" => UpdateDeliverySource.GitHub,
                var text when text == digest + ":site" => UpdateDeliverySource.Site,
                _ => UpdateDeliverySource.Unknown
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return UpdateDeliverySource.Unknown;
        }
    }

    internal static void Clear(string package)
    {
        var path = PathFor(package);
        PackageMaintenance.RejectLink(path);
        File.Delete(path);
    }

    internal static void Record(string package, string digest, UpdateDeliverySource source)
    {
        var path = PathFor(package);
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(file);
            writer.Write(digest + (source == UpdateDeliverySource.GitHub ? ":github" : ":site"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UpdateLog.Warn("could not save update package provenance");
        }
    }
}
