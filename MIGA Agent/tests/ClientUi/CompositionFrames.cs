using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Views;

internal static class CompositionFrames
{
    internal static async Task Run(string folder)
    {
        var output = Directory.CreateDirectory(Path.Combine(folder, "actual"));
        string[] names = ["Firefox", "Telegram", "Spotify", "Discord", "Zoom", "Chrome", "Teams",
            "Signal", "VLC", "Outlook", "Opera", "Edge", "Obsidian"];
        Dictionary<string, ExeAvatar.AppInfo> details = new();
        foreach (var name in names.Append("PortableNotes"))
        {
            string exe = name.ToLowerInvariant() + ".exe";
            string image = Path.GetFullPath(Path.Combine(folder, "icons", name.ToLowerInvariant() + ".png"));
            details[exe] = new(exe, name, details.Count, File.Exists(image) ? new BitmapImage(new Uri(image)) : null);
        }
        string[] apps = names.Select(x => x.ToLowerInvariant() + ".exe").ToArray();
        var source = new ExeAvatar.Catalog(apps[..7], apps, details);
        var list = new RuleList(Guid.NewGuid().ToString(), "Работа", [apps[0], apps[4], apps[6], apps[7], apps[9], apps[12]],
            ["team.example.org", "docs.example.org", "*.office.example.org"], ["192.0.2.1", "198.51.100.0/24"]);
        const string media = "Медиа · Франция · отключено", chat = "Общение · Германия · активно", web = "Браузеры · Финляндия · активно";
        Dictionary<string, string> owners = new()
        {
            [apps[0]] = web, [apps[1]] = chat + "\n" + media, [apps[2]] = media,
            [apps[3]] = chat + "\nВстречи · Германия · активно", [apps[5]] = web
        };
        foreach (var theme in new[] { "Light", "Dark" })
        {
            ThemePreference.Apply(Application.Current, theme);
            await CompositionTests.RetryAfterFailure(Path.Combine(folder, $"retry-{theme}.png"));
            foreach (var state in new[] { "empty", "editor", "selected", "search", "picker", "portable", "error", "replace" })
            {
                bool picker = state is "picker" or "portable";
                int width = picker ? 660 : 1080, height = picker ? 680 : 720;
                var item = state == "empty" ? list with { Name = "", Apps = [], Domains = [], Ips = [] } : list;
                var window = new RuleCompositionWindow(item, state == "empty" ? "Без назначения" : "Финляндия · активно",
                    owners, picker ? null : _ => true, source: source)
                {
                    ShowActivated = false, Opacity = 0, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize, Width = width, Height = height
                };
                window.Show();
                if (state == "selected")
                {
                    foreach (var value in item.Apps[..2])
                    {
                        window.Search.Text = value;
                        window.All.IsChecked = true;
                        window.All.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    }
                    window.Search.Clear();
                }
                if (state == "search") window.Search.Text = "zzz";
                if (state == "portable") window.ImportFiles(["Chrome.exe", "PortableNotes.exe"]);
                if (state is "error" or "replace")
                {
                    window.Tabs.SelectedIndex = 1;
                    window.Input.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    window.Mode.SelectedIndex = state == "replace" ? 1 : 0;
                    window.Raw.Text = state == "replace" ? "example.org\n*.example.org" : "example.org\nbad rule";
                }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var root = window.Surface;
                System.Windows.Input.Keyboard.ClearFocus();
                root.UpdateLayout();
                if (root.ActualWidth != width || root.ActualHeight != height)
                    throw new Exception($"Unexpected client area {root.RenderSize}");
                foreach (int scale in new[] { 100, 150 })
                {
                    var bitmap = new RenderTargetBitmap(width * scale / 100, height * scale / 100, 96 * scale / 100, 96 * scale / 100, PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(output.FullName, $"win-1080x720-d{scale}-{theme.ToLowerInvariant()}-{state}.png"));
                    encoder.Save(stream);
                }
                window.Raw.Clear();
                window.Close();
            }
        }
        Console.WriteLine("PASS WPF render 32 PNG, 96/144 DPI");
    }
}
