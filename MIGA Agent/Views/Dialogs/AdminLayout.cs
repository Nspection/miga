using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MIGA_Agent.Views.Dialogs;

internal static class AdminLayout
{
    internal static Border Card(UIElement child)
    {
        var box = new Border { Child = child, CornerRadius = new CornerRadius(12), Padding = new Thickness(15),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 12) };
        box.SetResourceReference(Border.BorderBrushProperty, "VpsOutlineBrush");
        box.SetResourceReference(Border.BackgroundProperty, "VpsSurfaceBrush");
        return box;
    }

    internal static TextBlock Caption(string text, bool title = false)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10), FontSize = title ? 18 : 13,
            FontWeight = title ? FontWeights.SemiBold : FontWeights.Normal };
        label.SetResourceReference(TextBlock.ForegroundProperty, title ? "TextFillColorPrimaryBrush" : "VpsSecondaryBrush");
        return label;
    }

    internal static void Action(Button button, bool primary = false)
    {
        button.MinHeight = 36;
        button.FontSize = 14;
        button.FontWeight = FontWeights.SemiBold;
        button.Padding = new Thickness(11, 6, 11, 6);
        button.SetResourceReference(Control.BorderBrushProperty, primary ? "MigaBrandBrush" : "VpsOutlineBrush");
        button.SetResourceReference(Control.BackgroundProperty, primary ? "MigaBrandBrush" : "VpsSurfaceBrush");
        if (primary) button.SetResourceReference(Control.ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
    }

    internal static UniformGrid Pair(FrameworkElement left, FrameworkElement right)
    {
        var grid = new UniformGrid { Columns = 2, Margin = new Thickness(-6,0,-6,0) };
        foreach (var item in new[] { left, right })
        {
            var container = new Border { Margin = new Thickness(6,0,6,0), Child = item };
            grid.Children.Add(container);
        }
        grid.SizeChanged += (_, _) => grid.Columns = grid.ActualWidth < 580 ? 1 : 2;
        return grid;
    }

    internal static StackPanel Field(string label, Control input, string hint)
    {
        var panel = new StackPanel();
        panel.Children.Add(new Label { Content = label, Target = input, Padding = new Thickness(0, 5, 0, 6), FontSize = 14 });
        input.MinHeight = 36;
        input.FontSize = 14;
        input.VerticalContentAlignment = VerticalAlignment.Center;
        panel.Children.Add(input);
        var help = Caption(hint);
        help.Margin = new Thickness(0,4,0,10);
        panel.Children.Add(help);
        return panel;
    }

    internal static void Header(Panel header, Button back, string heading, string context)
    {
        back.Background = System.Windows.Media.Brushes.Transparent;
        back.BorderThickness = new Thickness(0);
        back.SetResourceReference(Control.ForegroundProperty, "SiteAccent");
        back.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(back);
        var name = new StackPanel();
        name.Children.Add(new TextBlock { Text = heading, FontSize = 22, FontWeight = FontWeights.Bold });
        name.Children.Add(Caption(context));
        header.Children.Add(name);
    }
}