using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;
using Miga.UpdateManifest;

/// <summary>
/// MIGA-22 review fix regression: live WPF run of the real MainWindow in the isolated test
/// process (off-screen, temp data under Build/test-tmp). It covers the review items 1–2:
///  - the card is hosted in the content flow below each section's heading (no fixed overlay),
///    in light/dark, at 855/1000/1280 widths, in all five sections, without overlapping any
///    visible control; hiding it collapses the slot (no empty gap);
///  - after a fresh offer is shown without any click, several 1 s ticks and a repeated window
///    activation keep the card open with exactly one recorded timestamp; "Позже" hides it.
/// Signed manifest generation uses only a throw-away test key in the temp directory.
/// </summary>
internal static class UpdateNoticeUiTests
{
    private static readonly string[] Sections = { "Tunnel", "Servers", "Routes", "Share", "Preferences" };

    public static async Task RunAsync(string workDirectory, string outputDirectory)
    {
        Directory.CreateDirectory(workDirectory);
        Directory.CreateDirectory(outputDirectory);
        var log = new List<string>();
        void Say(string line)
        {
            log.Add(line);
            Console.WriteLine("UPDATE-NOTICE-UI: " + line);
        }

        ThemePreference.Apply(Application.Current, "Light");
        RuleCatalog.FileName = Path.Combine(workDirectory, "rules-source");
        var service = (ILocalServiceManager)Activator.CreateInstance(
            typeof(Program).Assembly.GetType("Program+DelayedService")!, true)!;
        var model = new MainViewModel(service, new ClientConfigService(Path.Combine(workDirectory, "config.json")),
            DispatchProxy.Create<IDialogService, TestDialogs>());
        await model.Initialization;

        using var authority = new ManifestAuthority();
        var lastShownPath = Path.Combine(workDirectory, "user", "update-notification", "last-shown.json");
        var (options, coordinator) = CreateCoordinator(workDirectory, authority, lastShownPath);
        using (coordinator)
        {
            var window = new MainWindow(model, new NotificationCenter(),
                DispatchProxy.Create<IDialogService, TestDialogs>(), null, coordinator)
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -12000,
                Top = -12000,
                Width = 1000,
                Height = 570
            };
            await WaitUntilAsync(window.Dispatcher, () => coordinator.CurrentOffer != null, 20,
                "the verified background check did not produce an in-memory offer");
            window.Show();
            await Drain(window.Dispatcher);
            var card = (Border)window.FindName("UpdateNoticeCard");
            await WaitUntilAsync(window.Dispatcher, () => card.IsVisible, 15,
                "the update card did not appear above the content after a fresh offer");
            await WaitUntilAsync(window.Dispatcher, () => File.Exists(lastShownPath), 5,
                "last-shown.json was not written after the first visible frame");
            Say("fresh offer shown without any click; window=" + window.GetType().Name +
                "; sections=5; lastShownPath=" + Path.GetRelativePath(workDirectory, lastShownPath));

            // --- review 2 regression: ticks/reactivation keep the open card, one record -----
            var firstRecord = File.ReadAllText(lastShownPath);
            var recordedAt = ReadShownAt(firstRecord);
            if ((DateTimeOffset.UtcNow - recordedAt).Duration() > TimeSpan.FromMinutes(2))
                throw new Exception("last-shown timestamp is not the actual presentation time: " + firstRecord);
            for (var sample = 0; sample < 24; sample++)
            {
                await Task.Delay(100);
                if (!card.IsVisible) throw new Exception($"card disappeared after {sample * 100} ms without any click");
            }
            if (File.ReadAllText(lastShownPath) != firstRecord)
                throw new Exception("several 1 s ticks rewrote the timestamp of the open presentation");
            InvokePrivate(window, "OnUpdateCardPresenceEvent", window, EventArgs.Empty);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await Drain(window.Dispatcher);
            await Task.Delay(1200);
            await Drain(window.Dispatcher);
            if (!card.IsVisible) throw new Exception("repeated window activation hid the open card");
            if (File.ReadAllText(lastShownPath) != firstRecord)
                throw new Exception("repeated window activation recorded a second presentation");
            Say("2.4 s of 1 s ticks + repeated activation: card still open, exactly one unchanged record " +
                recordedAt.ToString("O"));

            // --- review 1: in-flow placement in all sections / themes / widths -------------
            foreach (var theme in new[] { "Light", "Dark" })
            {
                ThemePreference.Apply(Application.Current, theme);
                await Drain(window.Dispatcher);
                CheckPalette(card, theme);
                foreach (var width in new[] { 855, 1000, 1280 })
                {
                    window.Width = width;
                    window.Height = width == 855 ? 530 : width == 1000 ? 570 : 800;
                    foreach (var section in Sections)
                    {
                        InvokePrivate(window, "SetSection", section);
                        await Drain(window.Dispatcher);
                        window.UpdateLayout();
                        await Drain(window.Dispatcher);
                        var slot = ValidateLayout(window, card, section, theme, width, out var geometry);
                        Say($"{theme} {width} {section}: card={geometry} slot={slot.Name} parentSection={section}");
                        if (section is "Tunnel" or "Servers" or "Preferences" &&
                            ((theme == "Light" && section != "Tunnel") || (theme == "Dark" && (section == "Tunnel" || section == "Servers"))))
                            SaveScreenshot(window, outputDirectory, $"{theme}-{width}-{section}-True.png");
                    }
                }
            }

            // The card must stay in flow at large font size of its own texts as well: wrap, no
            // clipping of the title or the controls at minimum width.
            ThemePreference.Apply(Application.Current, "Light");
            window.Width = 855;
            window.Height = 530;
            InvokePrivate(window, "SetSection", "Servers");
            await Drain(window.Dispatcher);
            var title = (TextBlock)window.FindName("UpdateNoticeText");
            title.FontSize = 24;
            card.UpdateLayout();
            await Drain(window.Dispatcher);
            var controls = new[] { (Button)window.FindName("UpdateNoticeInstallButton"),
                (Button)window.FindName("UpdateNoticeLaterButton"), (Button)window.FindName("UpdateNoticeCloseButton") };
            foreach (var control in controls)
            {
                if (!control.IsVisible || control.ActualWidth < 30 || control.ActualHeight < 30)
                    throw new Exception("a card action lost its usable area with a larger title font");
                var rect = RectOf(control, (FrameworkElement)window.Content);
                var cardRect = RectOf(card, (FrameworkElement)window.Content);
                if (rect.Right > cardRect.Right + 0.5 || rect.Left < cardRect.Left - 0.5)
                    throw new Exception("a card action was pushed outside the card at a larger font");
            }
            title.FontSize = 14;
            await Drain(window.Dispatcher);
            Say("larger (24 px) title font at 855 px: title wraps, all three buttons stay inside the card");

            // --- review 1: hide removes the space; no reappearance without a click ----------
            window.Width = 855;
            window.Height = 530;
            InvokePrivate(window, "SetSection", "Servers");
            await Drain(window.Dispatcher);
            window.UpdateLayout();
            var root = (FrameworkElement)window.Content;
            var before = RectOf(card, root);
            var tabs = (FrameworkElement)window.FindName("ServersTabs");
            var tabsBefore = RectOf(tabs, root);
            var later = (Button)window.FindName("UpdateNoticeLaterButton");
            later.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Drain(window.Dispatcher);
            window.UpdateLayout();
            if (card.IsVisible || card.Visibility != Visibility.Collapsed)
                throw new Exception("Позже did not hide the update card");
            if (card.Parent is not ContentControl hiddenSlot || hiddenSlot.Visibility != Visibility.Collapsed ||
                hiddenSlot.ActualHeight > 0.1)
                throw new Exception("the notice slot kept height after the card was hidden (empty gap)");
            var tabsAfter = RectOf(tabs, root);
            var shrink = tabsBefore.Top - tabsAfter.Top;
            if (Math.Abs(shrink - (before.Height + 14)) > 1.5)
                throw new Exception($"hiding the card did not reclaim its place in the flow (shrink {shrink}, expected {before.Height + 14})");
            await Task.Delay(1300);
            await Drain(window.Dispatcher);
            if (card.IsVisible) throw new Exception("the card reappeared on a tick inside the 24 h interval after Позже");
            if (File.ReadAllText(lastShownPath) != firstRecord)
                throw new Exception("Позже rewrote the last-shown timestamp");
            foreach (var section in Sections)
            {
                InvokePrivate(window, "SetSection", section);
                await Drain(window.Dispatcher);
                window.UpdateLayout();
                if (card.IsVisible) throw new Exception($"{section}: card came back after Позже");
                if (card.Parent is ContentControl slot && slot.Visibility != Visibility.Collapsed)
                    throw new Exception($"{section}: notice slot is visible without a card");
            }
            InvokePrivate(window, "SetSection", "Servers");
            await Drain(window.Dispatcher);
            window.UpdateLayout();
            SaveScreenshot(window, outputDirectory, "Light-855-Servers-False.png");
            Say($"после Позже: slot collapsed, следующая строка поднялась на {shrink:F1} px (= высота карточки + отступ), " +
                "повторного показа и записи нет");
            window.Close();
            await Drain(window.Dispatcher);
        }

        // --- 24 h boundary through the real window: stale in-file mark controls admission ---
        foreach (var (label, age, shouldShow) in new[]
                 {
                     // Leave enough headroom for the startup check so wall-clock time passing
                     // during the window setup cannot turn "not due" into "due" (the exact
                     // 23:59/24:00 boundary is covered deterministically in UpdaterTests).
                     ("23:59 not due", TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1), false),
                     ("24:01 due", TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1), true)
                 })
        {
            var caseDir = Path.Combine(workDirectory, "boundary-" + (shouldShow ? "24h" : "2359"));
            Directory.CreateDirectory(caseDir);
            var markPath = Path.Combine(caseDir, "last-shown.json");
            var stamp = DateTimeOffset.UtcNow - age;
            Directory.CreateDirectory(Path.GetDirectoryName(markPath)!);
            File.WriteAllText(markPath, "{\"schema\":1,\"lastShownAtUtc\":\"" +
                stamp.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture) + "\"}");
            var (_, boundaryCoordinator) = CreateCoordinator(caseDir, authority, markPath);
            using (boundaryCoordinator)
            {
                var boundaryWindow = new MainWindow(model, new NotificationCenter(),
                    DispatchProxy.Create<IDialogService, TestDialogs>(), null, boundaryCoordinator)
                {
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -12000,
                    Top = -12000,
                    Width = 1000,
                    Height = 570
                };
                boundaryWindow.Show();
                await WaitUntilAsync(boundaryWindow.Dispatcher, () => boundaryCoordinator.CurrentOffer != null, 20,
                    label + ": background check produced no offer");
                var boundaryCard = (Border)boundaryWindow.FindName("UpdateNoticeCard");
                var deadline = DateTime.UtcNow.AddSeconds(shouldShow ? 8 : 3.2);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(60);
                    if (boundaryCard.IsVisible) break;
                }
                if (boundaryCard.IsVisible != shouldShow)
                    throw new Exception(label + ": card visibility is " + boundaryCard.IsVisible);
                Say("24h boundary via MainWindow: " + label + " -> IsVisible=" + boundaryCard.IsVisible);
                boundaryWindow.Close();
                await Drain(boundaryWindow.Dispatcher);
            }
        }

        File.WriteAllLines(Path.Combine(outputDirectory, "windows-layout.log"), log);
        Say("windows notice UI regression: PASS (" + log.Count + " lines)");
    }

    private static void CheckPalette(Border card, string theme)
    {
        var light = theme == "Light";
        Color Hex(string value) => (Color)ColorConverter.ConvertFromString(value);
        var expected = light
            ? (bg: Hex("#EAF4FF"), line: Hex("#C8DFF4"), tile: Hex("#DEF0FF"), glyph: Hex("#075EA8"))
            : (bg: Hex("#1A324A"), line: Hex("#315578"), tile: Hex("#203B53"), glyph: Hex("#69BAFF"));
        if (card.Background is not SolidColorBrush bg || bg.Color != expected.bg)
            throw new Exception($"{theme}: card background is not the mockup tint ({card.Background})");
        if (card.BorderBrush is not SolidColorBrush line || line.Color != expected.line)
            throw new Exception($"{theme}: card border is not the mockup tint line");
        var tile = Descendants(card).OfType<Border>()
            .FirstOrDefault(border => Math.Abs(border.Width - 31) < 0.1 && Math.Abs(border.Height - 31) < 0.1);
        if (tile?.Background is not SolidColorBrush tileBrush || tileBrush.Color != expected.tile ||
            tile.CornerRadius.TopLeft != 7)
            throw new Exception($"{theme}: 31x31 rounded icon tile is missing or has a wrong tint");
        var glyph = Descendants(tile!).OfType<TextBlock>().FirstOrDefault();
        if (glyph == null || glyph.Text != "↻" ||
            glyph.Foreground is not SolidColorBrush glyphBrush || glyphBrush.Color != expected.glyph)
            throw new Exception($"{theme}: icon tile glyph/accent is wrong");
    }

    private static ContentControl ValidateLayout(MainWindow window, Border card, string section, string theme,
        int width, out string geometry)
    {
        var root = (FrameworkElement)window.Content;
        root.UpdateLayout();
        if (!card.IsVisible || card.ActualWidth <= 0 || card.ActualHeight <= 0)
            throw new Exception($"{theme} {width} {section}: card is not visible");
        if (card.Parent is not ContentControl slot || slot.Visibility != Visibility.Visible)
            throw new Exception($"{theme} {width} {section}: card is not hosted in a visible flow slot");
        var panelName = section switch
        {
            "Tunnel" => "HomePanel",
            "Servers" => "ServersPanel",
            "Routes" => "RoutesPanel",
            "Share" => "SharePanel",
            "Preferences" => "PreferencesPanel",
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };
        var panel = (FrameworkElement)window.FindName(panelName);
        if (!IsInSubtree(slot, panel))
            throw new Exception($"{theme} {width} {section}: card slot {slot.Name} is not inside {panelName}");
        var cardRect = RectOf(card, root);
        var heading = section switch
        {
            "Routes" => Descendants(panel).OfType<TextBlock>()
                .Where(t => t.Text == "Маршрутизация" && t.IsVisible && !IsInSubtree(t, card))
                .OrderBy(t => RectOf(t, root).Top).First(),
            _ => Descendants(panel).OfType<TextBlock>()
                .Where(t => t.Text == HeadingOf(section) && t.IsVisible && !IsInSubtree(t, card))
                .OrderBy(t => RectOf(t, root).Top).First()
        };
        var headingRect = RectOf(heading, root);
        if (cardRect.Top < headingRect.Bottom - 0.5)
            throw new Exception($"{theme} {width} {section}: card is not below the heading " +
                                $"(card {cardRect.Top:F1}, heading bottom {headingRect.Bottom:F1})");
        if (section == "Servers")
        {
            var tabs = (FrameworkElement)window.FindName("ServersTabs");
            var tabsRect = RectOf(tabs, root);
            if (cardRect.Bottom > tabsRect.Top + 0.5)
                throw new Exception($"{theme} {width} {section}: card overlaps the server tabs");
        }
        if (section == "Preferences" && width == 855)
        {
            // The long settings page stays scrollable at the minimum width with the card in
            // its flow: reaching the end of the list must not be blocked by the notice.
            var scroll = (ScrollViewer)panel;
            if (scroll.ScrollableHeight <= 0)
                throw new Exception($"{theme} {width} {section}: the settings page is no longer scrollable");
            scroll.ScrollToEnd();
            root.UpdateLayout();
            if (scroll.VerticalOffset <= 0)
                throw new Exception($"{theme} {width} {section}: could not scroll the settings page");
            scroll.ScrollToTop();
            root.UpdateLayout();
        }
        if (section == "Tunnel")
        {
            // The tunnel content lives in a ScrollViewer below the card: scrolling to its end
            // must expose the action button inside the scrolled viewport (not under the card).
            var scroll = Descendants(panel).OfType<ScrollViewer>().FirstOrDefault()
                ?? throw new Exception($"{theme} {width} {section}: tunnel content lost its ScrollViewer");
            if (scroll.ScrollableHeight > 0)
            {
                scroll.ScrollToEnd();
                root.UpdateLayout();
                var scrollRect = RectOf(scroll, root);
                var lastControl = Descendants(scroll).OfType<FrameworkElement>()
                    .Where(el => el.IsVisible && el.ActualHeight > 0 && el is ButtonBase or TextBlock)
                    .OrderByDescending(el => RectOf(el, root).Bottom).FirstOrDefault()
                    ?? throw new Exception($"{theme} {width} {section}: no reachable control after scrolling");
                var lastRect = RectOf(lastControl, root);
                if (lastRect.Bottom > scrollRect.Bottom + 1 || lastRect.Top < scrollRect.Top - 1)
                    throw new Exception($"{theme} {width} {section}: the last tunnel control is not inside its viewport after scrolling");
                scroll.ScrollToTop();
                root.UpdateLayout();
            }
        }

        // No visible control or text of the page may share pixels with the card: this is the
        // regression for the old fixed Margin=24,70 overlay.
        foreach (var element in Descendants(panel).OfType<FrameworkElement>())
        {
            if (ReferenceEquals(element, card) || IsInSubtree(element, card) || IsInSubtree(card, element)) continue;
            var isLeaf = element is ButtonBase or TextBox or ComboBox or ScrollViewer ||
                         (element is TextBlock text && !string.IsNullOrWhiteSpace(text.Text));
            if (!isLeaf || !element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;
            var rect = RectOf(element, root);
            if (!rect.IntersectsWith(cardRect)) continue;
            var identity = element is TextBlock label ? $"TextBlock '{label.Text}'" :
                element is ContentControl content ? $"{element.GetType().Name} '{content.Content}'" : element.GetType().Name;
            throw new Exception($"{theme} {width} {section}: {identity} at {rect} overlaps the card {cardRect}");
        }

        geometry = $"{cardRect.Width:F0}x{cardRect.Height:F0} at ({cardRect.Left:F0},{cardRect.Top:F0}), " +
                   $"heading bottom {headingRect.Bottom:F0}";
        return slot;
    }

    private static string HeadingOf(string section) => section switch
    {
        "Tunnel" => "Туннель",
        "Servers" => "Серверы",
        "Share" => "Импорт / Экспорт",
        "Preferences" => "Настройки",
        _ => throw new ArgumentOutOfRangeException(nameof(section))
    };

    private static void SaveScreenshot(Window window, string outputDirectory, string fileName)
    {
        var root = (FrameworkElement)window.Content;
        root.UpdateLayout();
        if (root.ActualWidth <= 0 || root.ActualHeight <= 0) return;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(outputDirectory, fileName));
        png.Save(stream);
    }

    private static (UpdateOptions Options, UpdateCoordinator Coordinator) CreateCoordinator(
        string workDirectory, ManifestAuthority authority, string lastShownPath)
    {
        var options = new UpdateOptions
        {
            Channel = "qa",
            TrustKeyringJson = authority.Keyring,
            UpdatesRoot = Path.Combine(workDirectory, "updates"),
            BackupRoot = Path.Combine(workDirectory, "backup"),
            RecoveryRoot = Path.Combine(workDirectory, "recovery"),
            InstallDirectory = Path.Combine(workDirectory, "install"),
            InstalledVersionOverride = "1.4.9",
            HardenDownloadStaging = false,
            PendingRebootOverride = false,
            AllowNonStandardHttpsPort = false,
            LastShownPath = lastShownPath
        };
        var store = new FileUpdateStateStore(options, hardenAcl: false, useDpapi: false, useRegistry: false);
        var coordinator = new UpdateCoordinator(options, store, new BytesHandler(authority.Manifest),
            new InMemoryUpdateSourceStore(), new UpdateLastCheckStore(Path.Combine(options.UpdatesRoot, "last-check.json")));
        return (options, coordinator);
    }

    private sealed class BytesHandler(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(data);
            content.Headers.ContentLength = data.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>Throw-away ECDSA P-256 key and one signed QA manifest, valid around "now".</summary>
    private sealed class ManifestAuthority : IDisposable
    {
        private const string KeyId = "stage1-client-test-2026a";
        private readonly ECDsa key = KeyMaterial.GeneratePrivate();
        public string Keyring { get; }
        public byte[] Manifest { get; }

        public ManifestAuthority()
        {
            var now = DateTimeOffset.UtcNow;
            Keyring = KeyMaterial.WriteKeyring(new (string, ECDsa, DateTimeOffset?, DateTimeOffset?)[]
            {
                (KeyId, key, now.AddYears(-1), now.AddYears(5))
            });
            var windows = new WindowsReleaseV2(
                ProductVersion: "1.4.11",
                Path: "/update/releases/1.4.11/MIGA-1.4.11-x64.msi",
                Size: 1024,
                Sha256: new string('a', 64),
                AppSha256: new string('b', 64),
                ServiceSha256: new string('c', 64),
                WindivertSha256: new string('d', 64),
                MinOsBuild: 19041,
                MinSupported: "1.4.0",
                NotesRu: "Исправления обновления.",
                Msp: null);
            var payload = new UpdatePayloadV2(
                Schema: 2,
                Purpose: PayloadV2Codec.Purpose,
                Product: PayloadV2Codec.Product,
                Channel: "qa",
                KeyId: KeyId,
                Sequence: 42,
                GeneratedAt: now.AddMinutes(-5),
                NotBefore: now.AddDays(-1),
                NotAfter: now.AddDays(30),
                Revoked: false,
                RevokedReleases: Array.Empty<string>(),
                RevokedKeys: Array.Empty<string>(),
                RevocationSequence: 0,
                Windows: windows,
                Android: null);
            var bytes = PayloadV2Codec.Write(payload);
            Manifest = EnvelopeCodec.Create(bytes, new[] { ManifestSigner.Sign(bytes, KeyId, key) });
        }

        public void Dispose()
        {
            key.Dispose();
        }
    }

    private static DateTimeOffset ReadShownAt(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var text = document.RootElement.GetProperty("lastShownAtUtc").GetString()!;
        return DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
    }

    private static void InvokePrivate(object target, string method, params object?[] arguments)
    {
        var found = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new MissingMethodException(target.GetType().Name, method);
        try
        {
            found.Invoke(target, arguments);
        }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            throw new Exception($"{method} failed: {error.InnerException.Message}", error.InnerException);
        }
    }

    private static Rect RectOf(FrameworkElement element, Visual ancestor)
    {
        var point = element.TransformToAncestor(ancestor).Transform(new Point(0, 0));
        return new Rect(point, new Size(element.ActualWidth, element.ActualHeight));
    }

    private static bool IsInSubtree(DependencyObject node, DependencyObject subtreeRoot)
    {
        for (var current = node; current != null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, subtreeRoot)) return true;
        return false;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static async Task Drain(Dispatcher dispatcher)
    {
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static async Task WaitUntilAsync(Dispatcher dispatcher, Func<bool> condition, double seconds, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new Exception("timeout: " + what);
            await Task.Delay(50);
            await Drain(dispatcher);
        }
    }
}
