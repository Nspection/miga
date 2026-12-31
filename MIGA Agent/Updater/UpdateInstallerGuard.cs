using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace MIGA_Agent.Updater;

internal enum InstallerGuardStatus
{
    Idle,
    Active,
    Unavailable
}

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
            try { stream = Open(exists ? FileMode.Open : FileMode.CreateNew); }
            catch (IOException error) when (!exists && (error.HResult & 0xffff) is 80 or 183)
            {
                // A concurrent create may have left a usable guard or an inaccessible path.
                PackageMaintenance.RejectLink(path);
                stream = Open(FileMode.Open);
                exists = true;
            }
        }
        catch (IOException error) when (IsSharingViolation(error))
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

        FileStream Open(FileMode mode) => new(path, mode, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough);
    }

    private static bool IsSharingViolation(IOException error) => (error.HResult & 0xffff) is 32 or 33;

    internal static InstallerGuardStatus Check(UpdateOptions options)
    {
        var path = GuardPath(options);
        try
        {
            PackageMaintenance.RejectLink(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadActive(stream) ? InstallerGuardStatus.Active : InstallerGuardStatus.Idle;
        }
        catch (FileNotFoundException) { return InstallerGuardStatus.Idle; }
        catch (DirectoryNotFoundException) { return InstallerGuardStatus.Idle; }
        catch (IOException error) when (IsSharingViolation(error)) { return InstallerGuardStatus.Active; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UpdateLog.Warn("could not read the installer launch guard: " + error.Message);
            return InstallerGuardStatus.Unavailable;
        }
    }

    internal static bool ReadActive(Stream stream, Func<Process[]>? enumerateInstallers = null)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var line = reader.ReadLine()?.TrimEnd();
        if (line == Idle) return false;
        // Reset an incomplete reservation only when a fresh process snapshot
        // confirms that no Windows Installer process could belong to it.
        var fields = line?.Split(' ');
        if (fields is not { Length: 3 } || fields[2] != "end" ||
            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
            !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            return AnyInstallerRunning(enumerateInstallers ?? (() => Process.GetProcessesByName("msiexec")));
        return UpdateInstaller.InstallerStillRunning(pid, new DateTime(ticks, DateTimeKind.Utc));
    }

    private static bool AnyInstallerRunning(Func<Process[]> enumerateInstallers)
    {
        try
        {
            var installers = enumerateInstallers();
            foreach (var installer in installers) installer.Dispose();
            return installers.Length != 0;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            UpdateLog.Warn("could not confirm the absence of Windows Installer: " + error.Message);
            return true;
        }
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
