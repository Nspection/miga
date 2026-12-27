using System.Windows;
using System.Windows.Controls;

namespace MIGA_Agent.Views.Dialogs;

public partial class CaptureDialog : Window
{
    private readonly CapturePresentation view;
    internal string Selection => Filter.IsChecked == true ? "winpkfilter" : "windivert";

    internal CaptureDialog(CapturePresentation view, bool diagnostics, bool retry = false)
    {
        this.view = view;
        InitializeComponent();
        if (diagnostics)
        {
            Title = "Диагностика перехвата";
            Save.Visibility = Options.Visibility = ReturnHint.Visibility = Visibility.Collapsed;
            Cancel.Content = "Закрыть";
            foreach (var (label, value) in view.Diagnostics)
            {
                int row = Rows.RowDefinitions.Count;
                Rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var key = new TextBlock { Text = label, Margin = new Thickness(0, 0, 16, 5) };
                key.SetResourceReference(ForegroundProperty, "TextFillColorSecondaryBrush");
                var text = new TextBlock { Text = value, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
                Grid.SetRow(key, row);
                Grid.SetRow(text, row);
                Grid.SetColumn(text, 1);
                Rows.Children.Add(key);
                Rows.Children.Add(text);
            }
            Hint.Text = view.Warning.Length > 0 ? view.Warning :
                view.Actual.Length > 0 && view.Snapshot.Delivered ? "Доставку подтвердило тестовое приложение." :
                "Для подтверждения доставки нужен отдельный тест в приложении.";
            Loaded += (_, _) => Cancel.Focus();
            return;
        }

        Filter.IsEnabled = view.CanChooseFilter && (!view.Snapshot.Held || retry);
        Hint.Text = Filter.IsEnabled ? "WinpkFilter готов. При подключении MIGA ещё раз проверит совместимость."
            : view.Warning.Length > 0 ? view.Warning : "Готовность WinpkFilter не подтверждена.";
        var selected = retry || view.Next == "WinpkFilter" ? Filter : Divert;
        selected.IsChecked = true;
        Loaded += (_, _) => (selected.IsEnabled ? selected : Divert).Focus();
    }

    private void OptionChanged(object sender, RoutedEventArgs e) =>
        Save.IsEnabled = view.Snapshot.State != "legacy" && (Selection != "winpkfilter" || Filter.IsEnabled)
            && (Selection != view.Snapshot.Preference || view.Snapshot.Held);

    private void SaveClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
