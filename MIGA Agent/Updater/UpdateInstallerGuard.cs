using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace MIGA_Agent.Updater;

/// <summary>Serializes launches and preserves an installer identity independently of state.json.</summary>
internal sealed class UpdateInstallerGuard : IDisposable
{
    private const string Idle = "idle";
    private const string Starting = "starting";
    private readonly FileStream stream;
    private bool clearOnDispose;

    private UpdateInstallerGuard(FileStream stream) => this.stream = stream;

    private static string GuardPath(UpdateOptions options) =>
        Path.Combine(Path.GetDirectoryName(UpdateMarkerStore.PathFor(options))!, "installer-launch.guard");

    internal static UpdateInstallerGuard? Acquire(UpdateOptions options)
    {
        var path = GuardPath(options);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        PackageMaintenance.RejectLink(path);
        var exists = File.Exists(path);
        FileStream stream;
        try
        {
            stream = new FileStream(path, exists ? FileMode.Open : FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 or 80 or 183)
        {
            return null;
        }

        var guard = new UpdateInstallerGuard(stream);
        try
        {
            if (!exists || !ReadActive(stream))
            {
                guard.clearOnDispose = true;
                return guard;
            }
            guard.Dispose();
            return null;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    internal static bool IsActive(UpdateOptions options)
    {
        var path = GuardPath(options);
        try
        {
            PackageMaintenance.RejectLink(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return ReadActive(stream);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UpdateLog.Warn("could not read the installer launch guard: " + error.Message);
            return true;
        }
    }

    private static bool ReadActive(FileStream stream)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var line = reader.ReadLine()?.TrimEnd();
        if (line == Idle) return false;
        // An incomplete write cannot prove it is safe to launch a second installer.
        var fields = line?.Split(' ');
        if (fields is not { Length: 3 } || fields[2] != "end" ||
            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
            !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return true;
        return UpdateInstaller.InstallerStillRunning(pid, new DateTime(ticks, DateTimeKind.Utc));
    }

    internal void Reserve() => Write(Starting);

    internal void SetInstaller(Process process) =>
        Write(FormattableString.Invariant($"{process.Id} {process.StartTime.ToUniversalTime().Ticks} end"));

    internal void Keep() => clearOnDispose = false;

    private void Write(string value)
    {
        stream.Position = 0;
        // Fixed length overwrites leave an invalid record on a partial write.
        stream.Write(Encoding.ASCII.GetBytes(value.PadRight(48) + "\n"));
        stream.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        try
        {
            if (clearOnDispose) Write(Idle);
        }
        catch (IOException error)
        {
            UpdateLog.Warn("could not clear the installer launch guard: " + error.Message);
        }
        finally { stream.Dispose(); }
    }
}
