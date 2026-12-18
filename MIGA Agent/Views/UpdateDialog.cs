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

        /// <summary>
        /// Confirmation for starting an update installation (card and «Версия и обновления»).
        /// Approved v2 layout: «Отмена» is the first (left) button and owns the initial
        /// keyboard/logical focus and the default/Enter action; the explicit install action
        /// is on the right and is never the default. This is deliberately a separate method:
        /// the generic <see cref="Confirm"/> keeps its existing focus order and Accept as the
        /// default for source reset, unsaved changes, service stop and every other prompt.
        /// </summary>
        public static bool ConfirmInstall(Window? owner, string title, string message, string accept, string cancel)
        {
            var window = CreateWindow(owner, title, message, autoFocusFirstButton: false);
            var accepted = false;
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0)
            };
            // Visual order (left to right) and focus/default order are explicit: cancel first.
            var cancelButton = MakeButton(cancel, 100);
            cancelButton.IsCancel = true;
            cancelButton.IsDefault = true;
            cancelButton.Click += (_, _) => window.Close();
            var acceptButton = MakeButton(accept, 130);
            acceptButton.IsDefault = false;
            acceptButton.IsCancel = false;
            acceptButton.Click += (_, _) => { accepted = true; window.Close(); };
            panel.Children.Add(cancelButton);
            panel.Children.Add(acceptButton);
            ((StackPanel)window.Content).Children.Add(panel);
            window.Loaded += (_, _) =>
            {
                window.Activate();
                // Both logical focus in the dialog's focus scope and the WPF keyboard focus.
                cancelButton.Focus();
                Keyboard.Focus(cancelButton);
            };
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

        private static Window CreateWindow(Window? owner, string title, string message, bool autoFocusFirstButton = true)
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
            if (autoFocusFirstButton)
            {
                window.Loaded += (_, _) =>
                {
                    window.Activate();
                    var first = FindFirstButton(window);
                    first?.Focus();
                };
            }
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
