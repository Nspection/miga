using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using MIGA_Agent;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;

internal static class ButtonContrastTests
{
    // Exercise WPF's template triggers without moving the desktop pointer.
    internal static void Check(MainViewModel model, IDialogService dialogs)
    {
        var saved = ThemePreference.Selected;
        ThemePreference.Apply(Application.Current, "Light");
        var window = new MainWindow(model, new NotificationCenter(), dialogs);
        try
        {
            var apply = (Button)window.FindName("ApplyChangesButton");
            var routing = new RoutingEditor();
            var catalog = new Button { Style = (Style)routing.FindResource("PrimaryRuleAction"), Content = "Из каталога…" };
            foreach (var theme in new[] { "Light", "Dark" })
            {
                ThemePreference.Apply(Application.Current, theme);
                foreach (var button in new[] { new Button { Style = apply.Style, Content = "Применить изменения" }, catalog })
                {
                    button.ApplyTemplate();
                    button.Measure(new Size(200, 48));
                    button.Arrange(new Rect(0, 0, 200, 48));
                    var border = (Border)button.Template.FindName("Surface", button);
                    if (border == null) throw new Exception("Primary button template missing");
                    var hover = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
                        BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                    var pressed = (DependencyPropertyKey)typeof(ButtonBase).GetField("IsPressedPropertyKey",
                        BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                    foreach (var (over, down) in new[] { (false, false), (true, false), (true, true) })
                    {
                        button.SetValue(hover, over);
                        button.SetValue(pressed, down);
                        var fg = ((SolidColorBrush)button.Foreground).Color;
                        var bg = ((SolidColorBrush)border.Background).Color;
                        var ratio = (Luminance(fg) + .05) / (Luminance(bg) + .05);
                        if (!SystemParameters.HighContrast && (bg.A != 255 || ratio < 4.5))
                            throw new Exception($"{theme} button {button.Content}: {fg}/{bg} ratio {ratio}");
                        Console.WriteLine($"{theme} {button.Content} hover={over} pressed={down}: {fg}/{bg}");
                    }
                    button.SetValue(pressed, false);
                    button.SetValue(hover, false);
                }
            }
        }
        finally
        {
            window.Close();
            ThemePreference.Apply(Application.Current, saved);
        }
    }

    private static double Luminance(Color c) => .2126 * c.ScR + .7152 * c.ScG + .0722 * c.ScB;
}
