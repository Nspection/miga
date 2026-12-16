using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MIGA_Agent.Views
{
    /// <summary>
    /// Minimal modal dialogs with the exact button labels from DESIGNER-UX.md
    /// (MessageBox would localise its own Yes/No captions).
    /// </summary>
    public static class UpdateDialog
    {
        public static bool Confirm(Window? owner, string title, string message, string accept, string cancel, bool defaultAccept = true)
        {
            var window = CreateWindow(owner, title, message);
            var accepted = false;
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0)
            };
            var acceptButton = MakeButton(accept, 130);
            acceptButton.IsDefault = defaultAccept;
            acceptButton.Click += (_, _) => { accepted = true; window.Close(); };
            var cancelButton = MakeButton(cancel, 100);
            cancelButton.IsCancel = true;
            if (!defaultAccept)
            {
                cancelButton.IsDefault = true;
                window.Loaded += (_, _) => cancelButton.Focus();
            }
            cancelButton.Click += (_, _) => window.Close();
            panel.Children.Add(acceptButton);
            panel.Children.Add(cancelButton);
            ((StackPanel)window.Content).Children.Add(panel);
            window.ShowDialog();
            return accepted;
        }

        public static void Info(Window? owner, string title, string message, string button = "Понятно")
        {
            var window = CreateWindow(owner, title, message);
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0)
            };
            var close = MakeButton(button, 110);
            close.IsDefault = true;
            close.IsCancel = true;
            close.Click += (_, _) => window.Close();
            panel.Children.Add(close);
            ((StackPanel)window.Content).Children.Add(panel);
            window.ShowDialog();
        }

        private static Window CreateWindow(Window? owner, string title, string message)
        {
            var text = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                LineHeight = 19
            };
            var scroll = new ScrollViewer
            {
                Content = text,
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var stack = new StackPanel { Margin = new Thickness(20) };
            stack.Children.Add(scroll);
            var window = new Window
            {
                Title = title,
                Content = stack,
                Width = 470,
                SizeToContent = SizeToContent.Height,
                MaxHeight = 640,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                Owner = owner
            };
            window.Loaded += (_, _) =>
            {
                window.Activate();
                var first = FindFirstButton(window);
                first?.Focus();
            };
            return window;
        }

        private static Button? FindFirstButton(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is Button button) return button;
                if (FindFirstButton(child) is { } nested) return nested;
            }
            return null;
        }

        private static Button MakeButton(string content, double minWidth) => new()
        {
            Content = content,
            MinWidth = minWidth,
            MinHeight = 30,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(12, 4, 12, 4)
        };
    }
}
