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
    internal record Catalog(string[] Running, string[] Installed);
    private static readonly ConcurrentDictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, ImageSource> Images = new(StringComparer.OrdinalIgnoreCase);
    private static Task<Catalog>? loading;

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
                    if (process.MainModule?.FileName is { } path) Paths[name] = path;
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

    private async void Render()
    {
        var name = DataContext as string;
        if (name == null || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        Visibility = Visibility.Visible;
        Background = (StringComparer.OrdinalIgnoreCase.GetHashCode(name) & 3) switch
        {
            0 => Brushes.SlateBlue, 1 => Brushes.Teal, 2 => Brushes.SteelBlue, _ => Brushes.IndianRed
        };
        Child = new TextBlock { Text = name[..1].ToUpperInvariant(), Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        if (!IsLoaded) return;
        await Load();
        if (!Paths.TryGetValue(name, out var path)) return;
        if (!Images.TryGetValue(path, out var image))
        {
            image = await Task.Run(() => Extract(path));
            if (image == null) return;
            if (Images.Count < 512) Images[path] = image;
        }
        if (DataContext as string != name) return;
        Background = Brushes.Transparent;
        Child = new Image { Source = image };
    }

    private static ImageSource? Extract(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith('\\') ||
                new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed || !File.Exists(path)) return null;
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
