using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace MIGA_Agent.Services;

internal sealed record CaptureSnapshot(long Revision, string Preference, string Actual, string State, string Reason,
    bool Held, bool Ready, bool Captured, bool Sent, bool Applied, bool Delivered)
{
    internal bool Reconciled { get; init; }
}

internal static class CaptureControl
{
    internal const string ResetSwitch = "--restore-windivert";
    private const string Key = @"SOFTWARE\MIGA\Tunnel";
    private const string Value = "CaptureChoice";
    private const string Conflict = "Выбор уже изменён. Проверьте текущее состояние и повторите действие.";

    internal static CaptureSnapshot Offline(string? value, string state)
    {
        var parts = value?.Split(':');
        bool valid = parts is ["1", _, "default" or "windivert" or "winpkfilter", "0" or "1"]
            && (parts[3] == "0" || parts[2] == "winpkfilter")
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rev) && rev > 0;
        return new(valid ? long.Parse(parts![1], CultureInfo.InvariantCulture) : 0,
            valid ? parts![2] : "default", "", state, "", valid && parts![3] == "1", false, false, false, false, false);
    }

    private static CaptureSnapshot Local(string state)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(Key);
        return Offline(key?.GetValue(Value) as string, state);
    }

    internal static async Task<CaptureSnapshot> ReadAsync(bool check = false)
    {
        var state = new LocalServiceManager().GetWindowsServiceStatus();
        if (state != ServiceControllerStatus.Running)
            return Local(state == ServiceControllerStatus.Stopped ? "service" : "unknown");
        try { return await RequestAsync(check ? "check" : "read", 0, "", false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or System.TimeoutException or JsonException or FormatException
            or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException)
        {
            // Retain the local preference and the return action. No live claims without a current response.
            return Local("unknown");
        }
    }

    internal static async Task<CaptureSnapshot> SaveAsync(long revision, string preference, bool held)
    {
        if (preference is not ("default" or "windivert" or "winpkfilter") || (held && preference != "winpkfilter"))
            throw new ArgumentException(nameof(preference));
        if (new LocalServiceManager().GetWindowsServiceStatus() == ServiceControllerStatus.Stopped
            && preference == "windivert")
        {
            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException())
                { UseShellExecute = true, Verb = "runas" };
            start.ArgumentList.Add(ResetSwitch);
            start.ArgumentList.Add(revision.ToString(CultureInfo.InvariantCulture));
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException(Conflict);
            return ConfirmChoice(await ReadAsync(), revision, preference, held);
        }
        return await SaveOnceAsync(() => RequestAsync("save", revision, preference, held),
            () => ReadAsync(), revision, preference, held);
    }

    private static CaptureSnapshot ConfirmChoice(CaptureSnapshot result, long revision, string preference, bool held)
    {
        if (revision < 0 || revision == long.MaxValue || result.Revision != revision + 1
            || result.Preference != preference || result.Held != held)
            throw new IOException(Conflict);
        return result;
    }

    internal static async Task<CaptureSnapshot> SaveOnceAsync(Func<Task<CaptureSnapshot>> save,
        Func<Task<CaptureSnapshot>> read, long revision, string preference, bool held)
    {
        try { return ConfirmChoice(await save(), revision, preference, held); }
        catch (Exception ex) when (ex is OperationCanceledException or System.TimeoutException or IOException)
        {
            // The pipe may time out after the registry commit. Never submit a second command.
            return ConfirmChoice(await read(), revision, preference, held) with { Reconciled = true };
        }
    }

    internal static int ResetOffline(string expected)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
                || !long.TryParse(expected, NumberStyles.None, CultureInfo.InvariantCulture, out long rev)) return 5;
            using var guard = new FileStream(Path.Combine(AppContext.BaseDirectory, "capture-choice.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            if (new LocalServiceManager().GetWindowsServiceStatus() != ServiceControllerStatus.Stopped) return 170;
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(Key, writable: true);
            if (key == null || Offline(key.GetValue(Value) as string, "service").Revision != rev) return 13;
            key.SetValue(Value, FormattableString.Invariant($"1:{checked(rev+1)}:windivert:0"), RegistryValueKind.String);
            return 0;
        }
        catch (Exception) { return 5; }
    }

    private static async Task<CaptureSnapshot> RequestAsync(string action, long revision, string preference, bool held)
    {
        string id = Guid.NewGuid().ToString("N");
        var request = JsonSerializer.Serialize(new {operation = "capture_v1", action, revision, preference, held, id});
        using var doc = await ProfileService.RequestAsync(request, TimeSpan.FromSeconds(4), default, storage: true);
        var r = doc.RootElement;
        if (!r.TryGetProperty("id", out var echo))
        {
            if (action != "save" && r.TryGetProperty("error", out var error) && error.GetString() == "profile_import_failed")
                return Local("legacy");
            throw new IOException("Служба не подтвердила выбор перехвата.");
        }
        if (echo.GetString() != id) throw new IOException(Conflict);
        if (!r.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(r.GetProperty("error").GetString() == "conflict" ? Conflict :
                "Служба не смогла сохранить выбор. Проверьте готовность перехвата.");
        var service = new LocalServiceManager();
        var evidence = ReadEvidence(service);
        var snapshot = ValidateResponse(r, evidence);
        if (snapshot.State == "active")
        {
            string config = Path.Combine(AppContext.BaseDirectory, "config.json");
            if (!await service.HasAppliedConfigurationAsync(config, r.GetProperty("policy").GetString()!)
                || ReadEvidence(service) != evidence)
                throw new IOException(Conflict);
        }
        return snapshot;
    }

    internal sealed record Evidence(uint Pid, string? Boot, string? Operation, string? Status);

    private static Evidence ReadEvidence(LocalServiceManager service)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(Key);
        if (service.GetWindowsServiceStatus() != ServiceControllerStatus.Running)
            throw new IOException(Conflict);
        return new(service.GetWindowsServiceProcessId() ?? 0, key?.GetValue("CaptureBoot") as string,
            key?.GetValue("CaptureOperation") as string, key?.GetValue("Status") as string);
    }

    internal static CaptureSnapshot ValidateResponse(JsonElement response, Evidence evidence)
    {
        uint pid = response.GetProperty("pid").GetUInt32();
        ulong boot = response.GetProperty("boot").GetUInt64();
        ulong generation = response.GetProperty("generation").GetUInt64();
        string? operation = response.GetProperty("operationId").GetString();
        string? policy = response.GetProperty("policy").GetString();
        var snapshot = response.GetProperty("snapshot").Deserialize<CaptureSnapshot>() ?? throw new IOException();
        if (pid == 0 || pid != evidence.Pid || boot == 0 || evidence.Boot != FormattableString.Invariant($"{pid}:{boot}")
            || snapshot.Revision < 0 || snapshot.Preference is not ("default" or "windivert" or "winpkfilter")
            || snapshot.Held && snapshot.Preference != "winpkfilter" || snapshot.Reason == null
            || snapshot.State is not ("active" or "pending" or "off" or "network" or "cleanup" or "lost" or "unknown")
            || snapshot.Actual is not ("" or "windivert" or "winpkfilter")
            || (snapshot.State == "active") != (snapshot.Actual.Length != 0))
            throw new IOException(Conflict);

        if (snapshot.State == "active")
        {
            var tunnel = LocalServiceManager.ParseTunnelStatus(evidence.Status, pid);
            if (generation == 0 || operation != FormattableString.Invariant($"{pid}:{boot}:{generation}")
                || operation != evidence.Operation || policy is not { Length: 64 } || !policy.All(Uri.IsHexDigit)
                || tunnel.State != ServiceControllerStatus.Running || tunnel.Error != 0)
                throw new IOException(Conflict);
        }
        else if (policy != "" || snapshot.Captured || snapshot.Applied || snapshot.Sent || snapshot.Delivered)
            throw new IOException(Conflict);
        return snapshot with { Reconciled = false };
    }
}
