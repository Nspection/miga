using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MIGA_Agent.Services;

internal static class DriverInstall
{
    internal const string Busy = "Установщик занят. Дождитесь завершения установки и повторите проверку.";
    internal const string Cancelled = "Установка отменена. Текущий выбор сохранён.";
    private const string Existing = "Обнаружен установленный Windows Packet Filter. MIGA не будет его заменять. Проверьте состояние драйвера.";
    private const string WrongPackage = "Пакет не совпадает с проверенной версией. Установка остановлена. Проверьте обновления MIGA.";
    private const string Network = "Не удалось скачать пакет. Проверьте подключение и повторите попытку.";

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiEnumRelatedProducts(string upgradeCode, int reserved, int index, StringBuilder productCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    private static bool AlreadyPresent()
    {
        using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\NDISRD");
        // Only ERROR_NO_MORE_ITEMS means that no related installation was found.
        return service != null || MsiEnumRelatedProducts("{74C235C7-5053-4EAD-8E9B-8B41131ACEB3}", 0, 0, new(39)) != 259;
    }

    internal static bool Allowed(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Host is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    internal static async Task DownloadAsync(HttpClient client, Stream target, CancellationToken token)
    {
        var uri = new Uri(DriverPackage.Url);
        for (var attempt = 0; attempt < 4 && Allowed(uri); attempt++)
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } redirect)
            {
                uri = new Uri(uri, redirect);
                continue;
            }
            if ((int)response.StatusCode != 200) throw new HttpRequestException();
            if (response.Content.Headers.ContentLength is long len && len != DriverPackage.Size) throw new InvalidDataException();
            using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[32768];
            int total = 0;
            while (true)
            {
                int count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0) break;
                total += count;
                if (total > DriverPackage.Size) throw new InvalidDataException();
                await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (total != DriverPackage.Size) throw new InvalidDataException();
            return;
        }
        throw new HttpRequestException();
    }

    internal static string Result(int code) => code switch
    {
        0 => "",
        1602 => Cancelled,
        1618 => Busy,
        1641 or 3010 => "Windows требует перезагрузки. После неё проверьте драйвер ещё раз.",
        1638 => Existing,
        _ => $"Установка не завершена (код {code}). Проверьте состояние драйвера."
    };

    // Keep the machine-wide mutex on one worker thread through installer exit.
    internal static string Run(CancellationToken cancel, Action<string, bool> status)
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64) return "Поддерживается только Windows x64.";
        try
        {
            using var mutex = new Mutex(false, @"Global\MIGA.WinpkFilter.Install");
            try { if (!mutex.WaitOne(0)) return Busy; }
            catch (AbandonedMutexException) { }
            try { return Install(cancel, status); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (OperationCanceledException) { return cancel.IsCancellationRequested ? Cancelled : Network; }
        catch (InvalidDataException) { return WrongPackage; }
        catch (HttpRequestException) { return Network; }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        { return "Windows не предоставила права администратора. Повторите установку, если хотите продолжить."; }
        catch (Exception) { return "Не удалось выполнить установку. Проверьте состояние драйвера и повторите попытку."; }
    }

    private static string Install(CancellationToken cancel, Action<string, bool> status)
    {
        if (AlreadyPresent()) return Existing;
        // Use the per-user local application directory, not an environment-supplied shared TEMP.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local) || new DriveInfo(local).DriveType != DriveType.Fixed)
            return "Для загрузки нужен локальный каталог приложения.";
        var dir = Path.Combine(local, "MIGA-Driver-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "WinpkFilter.msi");
        try
        {
            // Hold the directory against rename until msiexec exits. Open the directory
            // itself (BACKUP_SEMANTICS | OPEN_REPARSE_POINT), never follow a replacement.
            using var directory = CreateFile(dir, 0, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero);
            if (directory.IsInvalid || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return WrongPackage;
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }))
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                DownloadAsync(client, file, timeout.Token).GetAwaiter().GetResult();
            }
            status("Проверяем пакет и подпись издателя…", true);
            cancel.ThrowIfCancellationRequested();
            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!DriverPackage.Matches(locked)) return WrongPackage;
            if (!DriverPackage.Trusted(path)) return "Подпись издателя не подтверждена. Установка остановлена. Проверьте доступ к сети и повторите попытку.";
            if (AlreadyPresent()) return Existing;
            status("Подтвердите установку в Windows. Дождитесь завершения работы установщика.", false);
            cancel.ThrowIfCancellationRequested();
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory,
                ArgumentList = { "/i", path, "/norestart" }
            }) ?? throw new InvalidOperationException();
            process.WaitForExit();
            return Result(process.ExitCode);
        }
        finally
        {
            try
            {
                if (!File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) File.Delete(path);
                Directory.Delete(dir);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
