using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace MIGA_Agent.Views.Dialogs;

internal sealed partial class DownloadSiteWindow
{
    internal sealed class Banner
    {
        internal readonly Border Root;
        internal readonly Button Probe = ActionButton("Проверить обновления");
        internal readonly Button Action = ActionButton("");
        internal readonly TextBlock Stamp = Hint("");
        internal readonly TextBlock Title = Paragraph("");
        private readonly TextBlock _icon = Paragraph("",17);
        private readonly TextBlock _body = Paragraph("",13);

        internal Banner(bool release)
        {
            var panel = new StackPanel();
            Root = new Border { Child = panel, CornerRadius = new CornerRadius(8), Padding = new Thickness(13),
                Margin = new Thickness(0,10,0,8), BorderThickness = new Thickness(1) };
            Title.FontWeight = FontWeights.Bold;
            Title.Margin = _body.Margin = new Thickness(0);
            _icon.VerticalAlignment = VerticalAlignment.Top;
            _icon.Margin = new Thickness(0,0,10,0);
            AutomationProperties.SetLiveSetting(Title, AutomationLiveSetting.Polite);
            var row = new DockPanel();
            row.Children.Add(_icon);
            Action.Margin = new Thickness(0);
            if (!release)
            {
                DockPanel.SetDock(Action, Dock.Right);
                Action.VerticalAlignment = VerticalAlignment.Center;
                Action.Margin = new Thickness(10,0,0,0);
                row.Children.Add(Action);
            }
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Title, _body } };
            if (release) info.Children.Add(Stamp);
            row.Children.Add(info);
            panel.Children.Add(row);
            if (release)
            {
                Probe.Margin = new Thickness(0,0,8,0);
                panel.Children.Add(new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0,10,0,0), Children = { Probe, Action } });
            }
        }

        internal void Set(string tone, string title, string body)
        {
            Root.SetResourceReference(Border.BackgroundProperty, "Site" + tone);
            Root.SetResourceReference(Border.BorderBrushProperty, "Site" + tone + "Line");
            _icon.SetResourceReference(TextBlock.ForegroundProperty, "Site" + tone + "Icon");
            _icon.Text = tone switch { "Ok" => "✓", "Bad" => "!", "Info" => "ⓘ", _ => "↑" };
            Title.Text = title;
            _body.Text = body;
        }
    }
}
