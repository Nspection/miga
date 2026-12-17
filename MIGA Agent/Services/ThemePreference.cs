using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace MIGA_Agent.Services;

internal static class ThemePreference
{
    internal static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MIGA", "theme");

    internal static string Read(string path)
    {
        try
        {
            var selected = File.ReadAllText(path).Trim();
            return selected is "Light" or "Dark" ? selected : "System";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "System";
        }
    }

    private const string FluentThemes = "pack://application:,,,/PresentationFramework.Fluent;component/Themes/";
    private const int UseImmersiveDarkMode = 20;
    private const uint NonClientActivate = 0x0086;
    private const string BrandBrushKey = "MigaBrandBrush";
    private static readonly SolidColorBrush LightBrandBrush = new(Color.FromRgb(0x16, 0x74, 0xC5));
    private static readonly SolidColorBrush LightNavigationSelectionBrush = new(Color.FromRgb(0xAD, 0xD4, 0xF3));
    private static bool useDarkFrame;
    internal static bool DarkFrame => useDarkFrame;
    internal static string Selected { get; private set; } = "System";

    static ThemePreference()
    {
        LightBrandBrush.Freeze();
        LightNavigationSelectionBrush.Freeze();
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => ApplyWindowFrame((Window)sender)));
    }

    internal static void Initialize(Application application)
    {
        Apply(application, Read(FilePath));
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        application.Exit += (_, _) => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;

        void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
            _ = application.Dispatcher.InvokeAsync(() => Apply(application, Selected));
    }

    internal static void Apply(Application application, string selected)
    {
        string suffix = SystemParameters.HighContrast ? "HC" : selected switch
        {
            "Light" => "Light",
            "Dark" => "Dark",
            _ => SystemUsesLightTheme() ? "Light" : "Dark"
        };
        var source = new Uri($"{FluentThemes}Fluent.{suffix}.xaml");
        var dictionaries = application.Resources.MergedDictionaries;
        var current = dictionaries.FirstOrDefault(dictionary =>
            dictionary.Source?.OriginalString.StartsWith(FluentThemes, StringComparison.Ordinal) == true);
        if (current?.Source != source)
        {
            var theme = new ResourceDictionary { Source = source };
            if (current is null) dictionaries.Insert(0, theme);
            else dictionaries[dictionaries.IndexOf(current)] = theme;
        }
        bool light = suffix == "Light";
        bool lightBrandApplied = ReferenceEquals(application.Resources[BrandBrushKey], LightBrandBrush);
        if (light && !lightBrandApplied)
            application.Resources[BrandBrushKey] = LightBrandBrush;
        else if (!light && lightBrandApplied)
            application.Resources.Remove(BrandBrushKey);
        application.Resources["MigaNavigationSelectionBrush"] = light ? LightNavigationSelectionBrush : application.Resources[BrandBrushKey];
        application.Resources["MigaNavigationSelectionTextBrush"] = application.Resources[light
            ? "TextFillColorPrimaryBrush" : "TextOnAccentFillColorSelectedTextBrush"];
        var resources = application.Resources;
        var highContrast = SystemParameters.HighContrast;
        void SiteColor(string key, string day, string night, Brush contrast) =>
            resources["Site" + key] = highContrast ? contrast :
                new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + (light ? day : night)));
        resources["VpsTabBrush"] = highContrast ? SystemColors.WindowTextBrush :
            light ? new SolidColorBrush(Color.FromRgb(17, 103, 175)) : new SolidColorBrush(Color.FromRgb(129, 202, 255));
        resources["VpsTintBrush"] = highContrast ? SystemColors.WindowBrush :
            new SolidColorBrush(light ? Color.FromRgb(229, 243, 255) : Color.FromRgb(24, 56, 85));
        resources["VpsSurfaceBrush"] = highContrast ? SystemColors.WindowBrush :
            light ? Brushes.White : new SolidColorBrush(Color.FromRgb(32, 32, 32));
        resources["VpsSelectionBrush"] = highContrast ? SystemColors.HighlightBrush : new SolidColorBrush(Color.FromRgb(9, 108, 187));
        resources["VpsSelectionTextBrush"] = highContrast ? SystemColors.HighlightTextBrush : Brushes.White;
        resources["VpsOutlineBrush"] = highContrast ? SystemColors.WindowTextBrush :
            new SolidColorBrush(light ? Color.FromRgb(211, 225, 241) : Color.FromRgb(70, 78, 91));
        resources["VpsSecondaryBrush"] = highContrast ? SystemColors.WindowTextBrush :
            new SolidColorBrush(light ? Color.FromRgb(74, 97, 129) : Color.FromRgb(187, 203, 219));
        SiteColor("Surface","f6f7f8","202020",SystemColors.WindowBrush);
        SiteColor("Card","ffffff","2c2c2c",SystemColors.WindowBrush);
        SiteColor("Outline","d9dfe4","454545",SystemColors.WindowTextBrush);
        SiteColor("Stroke","747b83","9a9a9a",SystemColors.WindowTextBrush);
        SiteColor("Button","ffffff","393939",SystemColors.ControlBrush);
        SiteColor("Hover","edf3f8","494949",SystemColors.ControlBrush);
        SiteColor("Accent","0067a5","60cdff",SystemColors.HighlightBrush);
        SiteColor("OnAccent","ffffff","101010",SystemColors.HighlightTextBrush);
        SiteColor("Text","202124","fafafa",SystemColors.WindowTextBrush);
        SiteColor("Muted","4e5862","d0d0d0",SystemColors.WindowTextBrush);
        SiteColor("ReadOnly","f1f3f5","373737",SystemColors.WindowBrush);
        SiteColor("Panel","f3f5f7","202020",SystemColors.WindowBrush);
        void Banner(string key,string fill,string line,string icon,string night)
        {
            SiteColor(key, fill, "292929", SystemColors.WindowBrush);
            SiteColor(key+"Line",line,night,SystemColors.WindowTextBrush);
            SiteColor(key+"Icon",icon,night,SystemColors.WindowTextBrush);
        }
        Banner("Info","edf6ff","bdd9ef","00619c","69caff");
        Banner("New","fff8e6","e9d296","885700","ffcc66");
        Banner("Ok","ecf8ed","bcddc0","19652c","76ce6a");
        Banner("Bad","fff1f0","f1c1bb","a91c19","ff9898");
        // MIGA-22 v2 update card (surface, tint border, icon tile, glyph and the two action
        // buttons) in the accepted light/dark palette and with system colours in High Contrast.
        ApplyUpdateNoticePalette(resources, highContrast, light);
        resources["MigaPrimaryTextBrush"] = highContrast ? SystemColors.HighlightTextBrush : Brushes.White;
        resources["MigaPrimaryHoverBrush"] = highContrast ? SystemColors.HighlightBrush :
            new SolidColorBrush(Color.FromRgb(5, 78, 139));
        resources["MigaPrimaryPressedBrush"] = highContrast ? SystemColors.HighlightBrush :
            new SolidColorBrush(Color.FromRgb(4, 56, 101));
        if (highContrast)
            resources["MigaPrimaryActionBrush"] = SystemColors.HighlightBrush;
        else
            resources.Remove("MigaPrimaryActionBrush");
        // Shared by Fluent buttons and our custom icon, navigation and tab templates.
        resources["TextFillColorDisabledBrush"] = highContrast ? SystemColors.GrayTextBrush :
            new SolidColorBrush(light ? Color.FromRgb(95, 100, 108) : Color.FromRgb(172, 179, 188));
        Selected = selected;
        useDarkFrame = suffix == "Dark";
        foreach (var window in application.Windows.OfType<Window>().ToArray())
            ApplyWindowFrame(window);
    }

    /// <summary>
    /// The update card's own palette (MIGA-22 v2). It is deliberately card-local: the global
    /// MigaPrimary*/MigaBrand brushes used by the rest of the application are not changed.
    ///  - light (Windows .device): accent #075EA8, on #FFFFFF, accent-hover #084E85,
    ///    select #DEF0FF; the quiet action is #075EA8 on #EAF4FF and hovers on #DEF0FF;
    ///  - dark (.device.dark): accent #69BAFF, on #102237, accent-hover #9ED5FF,
    ///    select #203B53 (the previous #008CFF on #1A324A was only 3.87:1);
    ///  - High Contrast: system Window/WindowText/Highlight/HighlightText brushes.
    /// </summary>
    internal static void ApplyUpdateNoticePalette(ResourceDictionary resources, bool highContrast, bool light)
    {
        SolidColorBrush Brush(byte r, byte g, byte b) => new(Color.FromRgb(r, g, b));
        resources["UpdateNoticeBackgroundBrush"] = highContrast ? SystemColors.WindowBrush :
            light ? Brush(0xEA, 0xF4, 0xFF) : Brush(0x1A, 0x32, 0x4A);
        resources["UpdateNoticeBorderBrush"] = highContrast ? SystemColors.WindowTextBrush :
            light ? Brush(0xC8, 0xDF, 0xF4) : Brush(0x31, 0x55, 0x78);
        resources["UpdateNoticeIconBackgroundBrush"] = highContrast ? SystemColors.HighlightBrush :
            light ? Brush(0xDE, 0xF0, 0xFF) : Brush(0x20, 0x3B, 0x53);
        resources["UpdateNoticeIconForegroundBrush"] = highContrast ? SystemColors.HighlightTextBrush :
            light ? Brush(0x07, 0x5E, 0xA8) : Brush(0x69, 0xBA, 0xFF);

        // Primary action ("Установить"): dark theme must use the v2 pair #69BAFF/#102237
        // (hover #9ED5FF), not the generic #075EA8/white; light keeps #075EA8/white with the
        // v2 accent-hover #084E85. The pressed value is a slightly deeper accent; the focus
        // border uses the action's own foreground which contrasts with the accent fill.
        resources["UpdateNoticePrimaryBackgroundBrush"] = highContrast ? SystemColors.HighlightBrush :
            light ? Brush(0x07, 0x5E, 0xA8) : Brush(0x69, 0xBA, 0xFF);
        resources["UpdateNoticePrimaryForegroundBrush"] = highContrast ? SystemColors.HighlightTextBrush :
            light ? Brushes.White : Brush(0x10, 0x22, 0x37);
        resources["UpdateNoticePrimaryHoverBrush"] = highContrast ? SystemColors.HighlightBrush :
            light ? Brush(0x08, 0x4E, 0x85) : Brush(0x9E, 0xD5, 0xFF);
        resources["UpdateNoticePrimaryPressedBrush"] = highContrast ? SystemColors.HighlightBrush :
            light ? Brush(0x04, 0x38, 0x65) : Brush(0x5A, 0xA8, 0xE8);
        resources["UpdateNoticePrimaryFocusBrush"] = highContrast ? SystemColors.HighlightTextBrush :
            light ? Brushes.White : Brush(0x10, 0x22, 0x37);

        // Quiet action ("Позже"): accent text on the card tint; hover/pressed fills from
        // --select. In High Contrast the foreground and hover caption switch to the system
        // Highlight/HighlightText pair so the button is not #008CFF on a system surface.
        resources["UpdateNoticeQuietForegroundBrush"] = highContrast ? SystemColors.HighlightBrush :
            light ? Brush(0x07, 0x5E, 0xA8) : Brush(0x69, 0xBA, 0xFF);
        resources["UpdateNoticeQuietHoverBrush"] = highContrast ? SystemColors.HighlightBrush :
            light ? Brush(0xDE, 0xF0, 0xFF) : Brush(0x20, 0x3B, 0x53);
        resources["UpdateNoticeQuietHoverForegroundBrush"] = highContrast ? SystemColors.HighlightTextBrush :
            light ? Brush(0x07, 0x5E, 0xA8) : Brush(0x69, 0xBA, 0xFF);
        resources["UpdateNoticeQuietPressedBrush"] = highContrast ? SystemColors.HighlightBrush :
            light ? Brush(0xC8, 0xDF, 0xF4) : Brush(0x24, 0x41, 0x5A);
        resources["UpdateNoticeQuietFocusBrush"] = highContrast ? SystemColors.HighlightBrush :
            light ? Brush(0x07, 0x5E, 0xA8) : Brush(0x69, 0xBA, 0xFF);
    }

    private static void ApplyWindowFrame(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;

        int darkMode = useDarkFrame ? 1 : 0;
        if (DwmGetWindowAttribute(handle, UseImmersiveDarkMode, out int currentDarkMode, sizeof(int)) == 0 &&
            currentDarkMode == darkMode)
            return;

        if (DwmSetWindowAttribute(handle, UseImmersiveDarkMode, in darkMode, sizeof(int)) != 0 ||
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !window.IsVisible || window.WindowState == WindowState.Minimized)
            return;

        int active = window.IsActive ? 1 : 0;
        SendMessageW(handle, NonClientActivate, 1 - active, IntPtr.Zero);
        SendMessageW(handle, NonClientActivate, active, IntPtr.Zero);
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private static bool SystemUsesLightTheme()
    {
        try
        {
            return Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is not 0;
        }
        catch (Exception error) when (error is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static void Save(string path, string selected)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string pending = Path.Combine(directory, $"theme-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(pending, selected);
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }
}
