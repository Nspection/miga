using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views;

public sealed class ExeAvatar : Border
{
    internal record AppInfo(string Name, string Title, int Index, ImageSource? Image = null);

    internal record Catalog(string[] Running, string[] Installed,
        IReadOnlyDictionary<string, AppInfo>? Details = null)
    {
        internal AppInfo Describe(string name) => Details?.GetValueOrDefault(name) ?? new(name, Display(name), name[0]);
    }
    private static readonly ConcurrentDictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, ImageSource> Images = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, int> Processes = new(StringComparer.OrdinalIgnoreCase);
    private static Task<Catalog>? loading;

    private static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
    internal static string Display(string name) => Names.TryGetValue(name, out var title) ? title :
        name.Length > 4 ? char.ToUpperInvariant(name[0]) + name[1..^4] : name;

    public ExeAvatar()
    {
        Width = Height = 30;
        Margin = new Thickness(0, 0, 8, 0);
        CornerRadius = new CornerRadius(15);
        DataContextChanged += (_, _) => Render();
        Loaded += (_, _) => Render();
    }

    internal static Task<Catalog> Load()
    {
        if (loading == null || loading.IsCompleted && DateTime.UtcNow >= refresh)
        {
            refresh = DateTime.UtcNow.AddSeconds(10);
            loading = Task.Run(Read);
        }
        return loading;
    }
    private static DateTime refresh;

    internal static IEnumerable<string> Register(IEnumerable<string> files)
    {
        foreach (string file in files)
        {
            if (RoutingRuleInput.Normalize(RedirectKind.Process, Path.GetFileName(file)) is not { } name) continue;
            Paths[name] = file;
            Names[name] = Path.GetFileNameWithoutExtension(file);
            yield return name;
        }
    }

    private static Catalog Read()
    {
        HashSet<string> running = new(), installed = new();
        try
        {
            foreach (var process in Process.GetProcesses())
            using (process)
            {
                try
                {
                    if (process.Id is 0 or 4 ||
                        RoutingRuleInput.Normalize(RedirectKind.Process, process.ProcessName + ".exe") is not { } name) continue;
                    running.Add(name);
                    Processes[name] = process.Id;
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var keys = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths");
                if (keys == null) continue;
                foreach (var key in keys.GetSubKeyNames())
                {
                    if (RoutingRuleInput.Normalize(RedirectKind.Process, key) is not { } name) continue;
                    installed.Add(name);
                    using var entry = keys.OpenSubKey(key);
                    if (entry?.GetValue(null) is string path) Paths.TryAdd(name, path.Trim('"'));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return new([.. running], [.. installed]);
    }

    // Reading MainModule can stall on protected or busy processes. Resolve it after the
    // picker is usable, and verify the process identity in case Windows recycled its ID.
    private static string? ResolvePath(string name)
    {
        if (Paths.TryGetValue(name, out var known)) return known;
        if (!Processes.TryGetValue(name, out var id)) return null;
        try
        {
            using var process = Process.GetProcessById(id);
            if (process.MainModule?.FileName is { } file && Path.GetFileName(file).Equals(name, StringComparison.OrdinalIgnoreCase))
                return Paths.GetOrAdd(name, file);
        }
        catch (Exception e) when (e is Win32Exception or ArgumentException or InvalidOperationException or NotSupportedException) { }
        return null;
    }

    internal static Catalog WithTitles(Catalog catalog)
    {
        Dictionary<string, AppInfo> details = new(StringComparer.OrdinalIgnoreCase);
        foreach (var name in catalog.Running.Union(catalog.Installed, StringComparer.OrdinalIgnoreCase))
        {
            details[name] = new(name, Display(name), details.Count);
            if (ResolvePath(name) is not { } file) continue;
            try
            {
                if (LocalFile(file) && FileVersionInfo.GetVersionInfo(file).FileDescription?.Trim() is { Length: > 0 and < 128 } title)
                    details[name] = details[name] with { Title = title };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException) { }
        }
        return catalog with { Details = details };
    }

    private static SolidColorBrush Tone(int hue, double light)
    {
        byte Channel(int n)
        {
            double k = (n + hue / 30.0) % 12;
            double a = .65 * Math.Min(light, 1 - light);
            return (byte)Math.Round(255 * (light - a * Math.Clamp(Math.Min(k - 3, 9 - k), -1, 1)));
        }
        return new SolidColorBrush(Color.FromRgb(Channel(0), Channel(8), Channel(4)));
    }

    private async void Render()
    {
        var info = DataContext as AppInfo;
        var name = info?.Name ?? DataContext as string;
        if (name == null || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        Visibility = Visibility.Visible;
        if (info != null)
        {
            Width = Height = 34;
            Margin = new Thickness(0, 0, 12, 0);
            CornerRadius = new CornerRadius(10);
            int hue = (info.Index * 71 + 210) % 360;
            Background = Tone(hue, .91);
            Child = new TextBlock { Text = info.Title[..1].ToUpperInvariant(), Foreground = Tone(hue, .31),
                FontSize = 17, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center };
        }
        else
        {
            Background = (StringComparer.OrdinalIgnoreCase.GetHashCode(name) & 3) switch
            {
                0 => Brushes.SlateBlue, 1 => Brushes.Teal, 2 => Brushes.SteelBlue, _ => Brushes.IndianRed
            };
            Child = new TextBlock { Text = name[..1].ToUpperInvariant(), Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        }
        if (!IsLoaded) return;
        if (info?.Image is { } known)
        {
            Background = Brushes.Transparent;
            Child = new Image { Source = known };
            return;
        }
        if (info == null) await Load();
        if (!Paths.TryGetValue(name, out var path))
        {
            path = await Task.Run(() => ResolvePath(name));
            if (path == null) return;
        }
        if (!Images.TryGetValue(path, out var image))
        {
            image = await Task.Run(() => Extract(path));
            if (image == null) return;
            if (Images.Count < 512) Images[path] = image;
        }
        if (DataContext != (object?)info && DataContext as string != name) return;
        Background = Brushes.Transparent;
        Child = new Image { Source = image };
    }

    private static bool LocalFile(string path) => Path.IsPathFullyQualified(path) && !path.StartsWith('\\') &&
        new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed && File.Exists(path);

    private static ImageSource? Extract(string path)
    {
        try
        {
            if (!LocalFile(path)) return null;
            ExtractIconEx(path, 0, out var handle, IntPtr.Zero, 1);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var image = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally { DestroyIcon(handle); }
        }
        catch (Exception) { return null; }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string path, int index, out IntPtr large, IntPtr small, uint count);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
