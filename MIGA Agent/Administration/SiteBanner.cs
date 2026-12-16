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

        private readonly bool _overview;

        internal Banner(bool release, bool overview = false)
        {
            _overview = overview;
            if (overview)
            {
                Title.FontSize = release ? 18 : 14;
                Title.FontWeight = FontWeights.Bold;
                AutomationProperties.SetLiveSetting(Title, AutomationLiveSetting.Polite);
                _body.SetResourceReference(TextBlock.ForegroundProperty, "SiteMuted");
                var description = new StackPanel { Children = { Title, _body, Stamp } };
                if (release)
                {
                    Root = Card(description, Schedule, new WrapPanel { Children = { Action, Probe } });
                }
                else
                {
                    Root = new Border { Child = WithActions(description, Action) };
                }
                return;
            }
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

        internal readonly TextBlock Schedule = Hint("");

        internal void Set(string tone, string title, string body)
        {
            if (_overview)
            {
                Title.Text = title;
                _body.Text = body;
                _body.Visibility = Show(body.Length > 0);
                Title.SetResourceReference(TextBlock.ForegroundProperty, tone == "Bad" ? "SiteBadIcon" : "SiteText");
                return;
            }
            Root.SetResourceReference(Border.BackgroundProperty, "Site" + tone);
            Root.SetResourceReference(Border.BorderBrushProperty, "Site" + tone + "Line");
            _icon.SetResourceReference(TextBlock.ForegroundProperty, "Site" + tone + "Icon");
            _icon.Text = tone switch { "Ok" => "✓", "Bad" => "!", "Info" => "ⓘ", _ => "↑" };
            Title.Text = title;
            _body.Text = body;
        }
    }
}
