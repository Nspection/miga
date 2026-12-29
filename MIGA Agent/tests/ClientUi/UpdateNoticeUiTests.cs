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
            // R4: the window presence event must wake the shared automatic-check scheduler.
            var scheduler = (UpdateCheckScheduler)typeof(MainWindow)
                .GetField("_updateScheduler", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            var wakeSignalsBefore = scheduler.PresenceWakeSignals;
            InvokePrivate(window, "OnUpdateCardPresenceEvent", window, EventArgs.Empty);
            if (scheduler.PresenceWakeSignals != wakeSignalsBefore + 1)
                throw new Exception("window presence (restore/activate) did not call UpdateCheckScheduler.OnPresenceWake");
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await Drain(window.Dispatcher);
            await Task.Delay(1200);
            await Drain(window.Dispatcher);
            if (!card.IsVisible) throw new Exception("repeated window activation hid the open card");
            if (File.ReadAllText(lastShownPath) != firstRecord)
                throw new Exception("repeated window activation recorded a second presentation");
            Say("2.4 s of 1 s ticks + repeated activation: card still open, exactly one unchanged record " +
                recordedAt.ToString("O") + "; presence wake signals=" + scheduler.PresenceWakeSignals);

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

        CheckHighContrastPalette();
        Say("High Contrast palette: card, primary and quiet actions use system Window/WindowText/Highlight/HighlightText brushes");
        await RunInstallConfirmationTestsAsync(workDirectory, authority, model, Say);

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

        // R3 live: a corrupt last-shown.json must never be read as "no mark yet".
        {
            var corruptDir = Path.Combine(workDirectory, "boundary-corrupt");
            Directory.CreateDirectory(corruptDir);
            var markPath = Path.Combine(corruptDir, "last-shown.json");
            File.WriteAllText(markPath, "{");
            var (_, corruptCoordinator) = CreateCoordinator(corruptDir, authority, markPath);
            using (corruptCoordinator)
            {
                var corruptWindow = NewNoticeWindow(model, corruptCoordinator);
                corruptWindow.Show();
                await WaitUntilAsync(corruptWindow.Dispatcher, () => corruptCoordinator.CurrentOffer != null, 20,
                    "corrupt-mark: background check produced no offer");
                var corruptCard = (Border)corruptWindow.FindName("UpdateNoticeCard");
                var end = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < end)
                {
                    await Task.Delay(60);
                    await Drain(corruptWindow.Dispatcher);
                    if (corruptCard.IsVisible)
                        throw new Exception("corrupt last-shown.json admitted the update card (treated as empty history)");
                }
                Say("R3 corrupt last-shown.json via MainWindow: card never shown for 3 s (Unreadable is not an empty history)");
                corruptWindow.Close();
                await Drain(corruptWindow.Dispatcher);
            }
        }

        // R2 live: RecordShown fails (the mark path's parent is a regular file). The rendered
        // frame is counted in memory, the card does not flicker or re-admit on ticks and
        // "Позже" keeps it hidden (a bounded delayed write retry also cannot create a show).
        {
            var blockedDir = Path.Combine(workDirectory, "boundary-unwritable");
            Directory.CreateDirectory(blockedDir);
            var blocker = Path.Combine(blockedDir, "blocker");
            File.WriteAllText(blocker, "not a directory");
            var badMarkPath = Path.Combine(blocker, "last-shown.json");
            var (_, blockedCoordinator) = CreateCoordinator(blockedDir, authority, badMarkPath);
            using (blockedCoordinator)
            {
                var blockedWindow = NewNoticeWindow(model, blockedCoordinator);
                blockedWindow.Show();
                await WaitUntilAsync(blockedWindow.Dispatcher, () => blockedCoordinator.CurrentOffer != null, 20,
                    "record-failure: background check produced no offer");
                var blockedCard = (Border)blockedWindow.FindName("UpdateNoticeCard");
                await WaitUntilAsync(blockedWindow.Dispatcher, () => blockedCard.IsVisible, 15,
                    "record-failure: the card did not appear when its first-frame mark could not be persisted");
                var deadline = DateTime.UtcNow.AddSeconds(1.5);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(60);
                    await Drain(blockedWindow.Dispatcher);
                    if (!blockedCard.IsVisible)
                        throw new Exception("record-failure: the card flickered/hid after RecordShown failed");
                }
                ((Button)blockedWindow.FindName("UpdateNoticeLaterButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Drain(blockedWindow.Dispatcher);
                await Task.Delay(2300);
                await Drain(blockedWindow.Dispatcher);
                if (blockedCard.IsVisible)
                    throw new Exception("record-failure: Позже re-admitted the card because RecordShown failed");
                Say("R2 failed RecordShown via MainWindow: frame shown and kept in memory, no flicker, no re-admission after Позже");
                blockedWindow.Close();
                await Drain(blockedWindow.Dispatcher);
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
            ? (bg: Hex("#EAF4FF"), line: Hex("#C8DFF4"), tile: Hex("#DEF0FF"), glyph: Hex("#075EA8"),
                primaryBg: Hex("#075EA8"), primaryFg: Colors.White, primaryHover: Hex("#084E85"),
                primaryPressed: Hex("#043865"), quiet: Hex("#075EA8"), quietHoverBg: Hex("#DEF0FF"),
                quietPressedBg: Hex("#C8DFF4"))
            : (bg: Hex("#1A324A"), line: Hex("#315578"), tile: Hex("#203B53"), glyph: Hex("#69BAFF"),
                primaryBg: Hex("#69BAFF"), primaryFg: Hex("#102237"), primaryHover: Hex("#9ED5FF"),
                primaryPressed: Hex("#5AA8E8"), quiet: Hex("#69BAFF"), quietHoverBg: Hex("#203B53"),
                quietPressedBg: Hex("#24415A"));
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

        // Review 3: the previous checks stopped at tint/line/tile/glyph. The colours of the
        // actions themselves (normal, hover, pressed, focus) are part of the accepted mockup.
        Color ColorOf(Brush? brush, string what) => brush is SolidColorBrush solid ? solid.Color :
            throw new Exception($"{theme}: {what} is not a solid colour brush ({brush?.GetType().Name ?? "null"})");
        var install = Descendants(card).OfType<Button>().FirstOrDefault(button => Equals(button.Content, "Установить"))
            ?? throw new Exception($"{theme}: the install action button is missing");
        var later = Descendants(card).OfType<Button>().FirstOrDefault(button => Equals(button.Content, "Позже"))
            ?? throw new Exception($"{theme}: the later action button is missing");
        if (ColorOf(install.Background, "install background") != expected.primaryBg)
            throw new Exception($"{theme}: install background is {install.Background}, expected {expected.primaryBg}");
        if (ColorOf(install.Foreground, "install foreground") != expected.primaryFg)
            throw new Exception($"{theme}: install foreground is {install.Foreground}, expected {expected.primaryFg}");
        if (ColorOf(later.Foreground, "later foreground") != expected.quiet)
            throw new Exception($"{theme}: later foreground is {later.Foreground}, expected {expected.quiet}");

        var hoverKey = (DependencyPropertyKey)typeof(UIElement)
            .GetField("IsMouseOverPropertyKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var pressedKey = (DependencyPropertyKey)typeof(ButtonBase)
            .GetField("IsPressedPropertyKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var focusedKey = (DependencyPropertyKey)typeof(UIElement)
            .GetField("IsKeyboardFocusedPropertyKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Border Surface(Button button)
        {
            button.ApplyTemplate();
            return button.Template.FindName("Surface", button) as Border ??
                throw new Exception($"{theme}: action {button.Content} has no Surface border");
        }
        void AtLeast(Color fg, Color on, double min, string what)
        {
            var ratio = ContrastRatio(fg, on);
            if (ratio < min)
                throw new Exception($"{theme}: {what} contrast {ratio:F2} ({fg} on {on}) is below {min:F2}");
        }
        try
        {
            // Primary action: normal -> hover -> pressed, foreground stays the mockup's --on.
            install.SetValue(hoverKey, true);
            if (ColorOf(Surface(install).Background, "install hover background") != expected.primaryHover)
                throw new Exception($"{theme}: install hover background is {Surface(install).Background}, expected {expected.primaryHover}");
            install.SetValue(pressedKey, true);
            if (ColorOf(Surface(install).Background, "install pressed background") != expected.primaryPressed)
                throw new Exception($"{theme}: install pressed background is {Surface(install).Background}, expected {expected.primaryPressed}");
            if (ColorOf(install.Foreground, "install hover/pressed foreground") != expected.primaryFg)
                throw new Exception($"{theme}: install hover/pressed foreground is {install.Foreground}");
            install.SetValue(pressedKey, false);
            install.SetValue(hoverKey, false);
            install.SetValue(focusedKey, true);
            if (ColorOf(Surface(install).BorderBrush, "install focus border") != expected.primaryFg)
                throw new Exception($"{theme}: install focus border is {Surface(install).BorderBrush}");
            install.SetValue(focusedKey, false);

            // Quiet action "Позже": the reported dark defect was #008CFF on #1A324A = 3.87:1.
            later.SetValue(hoverKey, true);
            if (ColorOf(Surface(later).Background, "later hover background") != expected.quietHoverBg ||
                ColorOf(later.Foreground, "later hover foreground") != expected.quiet)
                throw new Exception($"{theme}: later hover is {later.Foreground}/{Surface(later).Background}");
            later.SetValue(pressedKey, true);
            if (ColorOf(Surface(later).Background, "later pressed background") != expected.quietPressedBg ||
                ColorOf(later.Foreground, "later pressed foreground") != expected.quiet)
                throw new Exception($"{theme}: later pressed is {later.Foreground}/{Surface(later).Background}");
            later.SetValue(pressedKey, false);
            later.SetValue(hoverKey, false);
            later.SetValue(focusedKey, true);
            if (ColorOf(Surface(later).BorderBrush, "later focus border") != expected.quiet)
                throw new Exception($"{theme}: later focus border is {Surface(later).BorderBrush}");
            later.SetValue(focusedKey, false);

            AtLeast(expected.primaryFg, expected.primaryBg, 4.5, "install");
            AtLeast(expected.primaryFg, expected.primaryHover, 4.5, "install hover");
            AtLeast(expected.primaryFg, expected.primaryPressed, 4.5, "install pressed");
            AtLeast(expected.quiet, expected.bg, 4.5, "later");
            AtLeast(expected.quiet, expected.quietHoverBg, 4.5, "later hover");
            AtLeast(expected.quiet, expected.quietPressedBg, 4.5, "later pressed");
            AtLeast(expected.primaryFg, expected.primaryBg, 3.0, "install focus");
            AtLeast(expected.quiet, expected.bg, 3.0, "later focus");
        }
        finally
        {
            install.SetValue(hoverKey, false);
            install.SetValue(pressedKey, false);
            install.SetValue(focusedKey, false);
            later.SetValue(hoverKey, false);
            later.SetValue(pressedKey, false);
            later.SetValue(focusedKey, false);
        }
    }

    /// <summary>
    /// High Contrast must not leave the notice card's actions on fixed #008CFF/#075EA8/white
    /// colours: every card brush is a system Window/WindowText/Highlight/HighlightText brush.
    /// The system's High Contrast switch cannot be toggled from an isolated process, so the
    /// palette function is exercised directly with highContrast=true.
    /// </summary>
    private static void CheckHighContrastPalette()
    {
        foreach (var light in new[] { true, false })
        {
            var resources = new ResourceDictionary();
            ThemePreference.ApplyUpdateNoticePalette(resources, highContrast: true, light: light);
            void Same(string key, Brush system)
            {
                var actual = resources[key] as SolidColorBrush;
                var wanted = system as SolidColorBrush;
                if (actual == null || wanted == null || actual.Color != wanted.Color)
                    throw new Exception($"High Contrast {key}: {resources[key]} is not the system brush {system}");
            }
            Same("UpdateNoticeBackgroundBrush", SystemColors.WindowBrush);
            Same("UpdateNoticeBorderBrush", SystemColors.WindowTextBrush);
            Same("UpdateNoticeIconBackgroundBrush", SystemColors.HighlightBrush);
            Same("UpdateNoticeIconForegroundBrush", SystemColors.HighlightTextBrush);
            Same("UpdateNoticePrimaryBackgroundBrush", SystemColors.HighlightBrush);
            Same("UpdateNoticePrimaryForegroundBrush", SystemColors.HighlightTextBrush);
            Same("UpdateNoticePrimaryHoverBrush", SystemColors.HighlightBrush);
            Same("UpdateNoticePrimaryPressedBrush", SystemColors.HighlightBrush);
            Same("UpdateNoticePrimaryFocusBrush", SystemColors.HighlightTextBrush);
            Same("UpdateNoticeQuietForegroundBrush", SystemColors.HighlightBrush);
            Same("UpdateNoticeQuietHoverBrush", SystemColors.HighlightBrush);
            Same("UpdateNoticeQuietHoverForegroundBrush", SystemColors.HighlightTextBrush);
            Same("UpdateNoticeQuietPressedBrush", SystemColors.HighlightBrush);
            Same("UpdateNoticeQuietFocusBrush", SystemColors.HighlightBrush);
        }
    }

    private static double ContrastRatio(Color a, Color b)
    {
        static double Linear(double value) =>
            value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        static double Luminance(Color c) =>
            // WPF's ScR/ScG/ScB are already linear scRGB; use the sRGB byte channels for WCAG.
            0.2126 * Linear(c.R / 255.0) + 0.7152 * Linear(c.G / 255.0) + 0.0722 * Linear(c.B / 255.0);
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static MainWindow NewNoticeWindow(MainViewModel model, UpdateCoordinator coordinator) =>
        new(model, new NotificationCenter(), DispatchProxy.Create<IDialogService, TestDialogs>(), null, coordinator)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -12000,
            Top = -12000,
            Width = 1000,
            Height = 570
        };

    /// <summary>
    /// Arms a DispatcherTimer that clicks [buttonContent] as soon as an owned modal dialog
    /// with [title] is visible. It runs inside the dialog's nested message loop without
    /// moving the desktop pointer.
    /// </summary>
    private static DispatcherTimer ArmDialogResponse(Window owner, string title, string buttonContent, Action onSeen)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            var dialog = owner.OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.Title == title);
            if (dialog == null)
            {
                if (DateTime.UtcNow > deadline) timer.Stop();
                return;
            }
            timer.Stop();
            onSeen();
            var button = Buttons(dialog.Content).FirstOrDefault(b => Equals(b.Content, buttonContent))
                ?? throw new Exception("dialog button not found: " + buttonContent);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        timer.Start();
        return timer;
    }

    private static IEnumerable<Button> Buttons(object? root)
    {
        switch (root)
        {
            case Button button:
                yield return button;
                yield break;
            case Panel panel:
                foreach (var child in panel.Children.OfType<object>())
                foreach (var found in Buttons(child))
                    yield return found;
                break;
            case Border border:
                foreach (var found in Buttons(border.Child))
                    yield return found;
                break;
            case ContentControl control when control.Content is not string:
                foreach (var found in Buttons(control.Content))
                    yield return found;
                break;
        }
    }

    /// <summary>
    /// Review blocker 2: "Установить" opens the standard confirmation WITHOUT destroying the
    /// card first. Cancel/close keeps the current screen, the same card and its original
    /// mark and starts nothing; consent (even after a double click) opens the standard update
    /// window exactly once and starts its process without a second confirmation. If the offer
    /// context changes while the dialog is open, consent is refused and nothing is started.
    /// </summary>
    private static async Task RunInstallConfirmationTestsAsync(string workDirectory, ManifestAuthority authority,
        MainViewModel model, Action<string> say)
    {
        var title = UpdateTexts.ConfirmTitle("1.4.11");

        // ---------- cancel / double click / retry / consent ----------
        var dir = Path.Combine(workDirectory, "install-flow");
        Directory.CreateDirectory(dir);
        var markPath = Path.Combine(dir, "user", "update-notification", "last-shown.json");
        var (_, coordinator) = CreateCoordinator(dir, authority, markPath);
        using (coordinator)
        {
            var window = NewNoticeWindow(model, coordinator);
            window.Show();
            await WaitUntilAsync(window.Dispatcher, () => coordinator.CurrentOffer != null, 20, "install-flow: no offer");
            var card = (Border)window.FindName("UpdateNoticeCard");
            await WaitUntilAsync(window.Dispatcher, () => card.IsVisible, 15, "install-flow: card not shown");
            await WaitUntilAsync(window.Dispatcher, () => File.Exists(markPath), 5, "install-flow: no first mark");
            var originalMark = File.ReadAllText(markPath);
            var install = (Button)window.FindName("UpdateNoticeInstallButton");

            // First click: the confirmation is a separate owned dialog. A second (double)
            // click while it is open must not open another prompt or start anything.
            var seen = 0;
            var dialogsAfterDoubleClick = -1;
            var timer = ArmDialogResponse(window, title, "Отмена", () =>
            {
                seen++;
                install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                dialogsAfterDoubleClick = window.OwnedWindows.OfType<Window>()
                    .Count(w => w.IsVisible && w.Title == title);
            });
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timer.Stop();
            if (seen != 1)
                throw new Exception($"install: the confirmation was not shown exactly once (seen {seen})");
            if (dialogsAfterDoubleClick != 1)
                throw new Exception($"install: a double click opened {dialogsAfterDoubleClick} confirmation dialogs");
            if (window.OwnedWindows.OfType<UpdateWindow>().Any())
                throw new Exception("install: cancel opened the standard update window");
            if (coordinator.IsInstallOperationInProgress)
                throw new Exception("install: cancel started an install operation");
            if (File.ReadAllText(markPath) != originalMark)
                throw new Exception("install: cancel changed the original last-shown mark");
            // After the modal confirmation closes, the next tick re-shows the same card.
            await WaitUntilAsync(window.Dispatcher, () => card.IsVisible, 6, "the same card did not return after cancel");
            if (!Equals(install.Content, "Установить"))
                throw new Exception("install: the card action text changed after cancel");
            if (((TextBlock)window.FindName("UpdateNoticeText")).Text != "Доступна MIGA 1.4.11")
                throw new Exception("install: the card text changed after cancel");
            say("install/cancel: подтверждение — отдельный диалог, двойное нажатие не открывает второй; " +
                "отмена сохраняет карточку и исходную отметку, загрузка не начинается");

            // Retry from the same card: consent opens the standard update window and starts
            // its process there without asking for confirmation a second time.
            var accepted = 0;
            timer = ArmDialogResponse(window, title, UpdateTexts.ConfirmAccept, () => accepted++);
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timer.Stop();
            await Drain(window.Dispatcher);
            if (accepted != 1)
                throw new Exception($"install: accept confirmation seen {accepted} times");
            var updateWindow = window.OwnedWindows.OfType<UpdateWindow>().SingleOrDefault()
                ?? throw new Exception("install: consent did not open the standard update window");
            if (card.IsVisible)
                throw new Exception("install: the card stayed visible after consent");
            if (window.OwnedWindows.OfType<UpdateWindow>().Count() != 1)
                throw new Exception("install: consent opened more than one update window");
            if (updateWindow.OwnedWindows.OfType<Window>().Any(w => w.IsVisible))
                throw new Exception("install: a second confirmation dialog is open inside the update window");
            // A repeated click right after consent (double click) must not open a second
            // window or a second prompt: the operation gate / dismissed offer rejects it.
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Drain(window.Dispatcher);
            if (window.OwnedWindows.OfType<UpdateWindow>().Count() != 1 ||
                window.OwnedWindows.OfType<Window>().Count(w => w.IsVisible && w.Title == title) != 0)
                throw new Exception("install: a repeated click after consent opened a second window or prompt");
            // The isolated fixture's artifact bytes are the signed manifest (wrong size/hash),
            // so the standard process must start (Progress/operation or its failure card).
            await WaitUntilAsync(window.Dispatcher,
                () => updateWindow.ErrorCard.IsVisible || coordinator.IsInstallOperationInProgress, 12,
                "install: consent did not start the standard install process");
            await WaitUntilAsync(window.Dispatcher, () => !coordinator.IsInstallOperationInProgress, 15,
                "install: the isolated fixture's process did not settle");
            if (!updateWindow.ErrorCard.IsVisible)
                throw new Exception("install: the wrong-size fixture package did not stop in the error state");
            if (window.OwnedWindows.OfType<UpdateWindow>().Count() != 1)
                throw new Exception("install: a second update window appeared after the process settled");
            say("install/confirm: согласие один раз открывает стандартное окно и запускает его процесс без повторного подтверждения; " +
                "фикстурный пакет отклонён проверкой размера/хэша, установка не выполнялась");
            updateWindow.Close();
            await Drain(window.Dispatcher);
            window.Close();
            await Drain(window.Dispatcher);
        }

        // ---------- the offer context changes while the confirmation is open ----------
        var changeDir = Path.Combine(workDirectory, "install-context-change");
        Directory.CreateDirectory(changeDir);
        var changeMarkPath = Path.Combine(changeDir, "user", "update-notification", "last-shown.json");
        var (_, changeCoordinator) = CreateCoordinator(changeDir, authority, changeMarkPath);
        using (changeCoordinator)
        {
            var window = NewNoticeWindow(model, changeCoordinator);
            window.Show();
            await WaitUntilAsync(window.Dispatcher, () => changeCoordinator.CurrentOffer != null, 20,
                "context-change: no offer");
            var card = (Border)window.FindName("UpdateNoticeCard");
            await WaitUntilAsync(window.Dispatcher, () => card.IsVisible, 15, "context-change: card not shown");
            await WaitUntilAsync(window.Dispatcher, () => File.Exists(changeMarkPath), 5,
                "context-change: no first mark");
            var originalMark = File.ReadAllText(changeMarkPath);
            var install = (Button)window.FindName("UpdateNoticeInstallButton");
            var changed = false;
            var timer = ArmDialogResponse(window, title, UpdateTexts.ConfirmAccept, () =>
            {
                // While the modal consent is open the source/offer context changes.
                changeCoordinator.SaveSiteSource("https://changed.example.org");
                changed = changeCoordinator.CurrentOffer == null;
            });
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timer.Stop();
            await Drain(window.Dispatcher);
            if (!changed)
                throw new Exception("context-change fixture: changing the source did not withdraw the offer");
            if (window.OwnedWindows.OfType<UpdateWindow>().Any())
                throw new Exception("context-change: stale consent opened the update window after the context changed");
            if (changeCoordinator.IsInstallOperationInProgress)
                throw new Exception("context-change: stale consent started an install operation");
            if (File.ReadAllText(changeMarkPath) != originalMark)
                throw new Exception("context-change: the original last-shown mark changed");
            if (card.IsVisible)
                throw new Exception("context-change: the card stayed visible with a withdrawn offer");
            say("install/context-change: смена источника во время подтверждения отменяет согласие — " +
                "окно не открывается, операция не начинается, отметка не меняется");
            window.Close();
            await Drain(window.Dispatcher);
        }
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
            new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(options.UpdatesRoot, "last-check.json")));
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
