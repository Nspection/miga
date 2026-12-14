using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace MIGA_Agent.Views.Dialogs;

/// <summary>
/// MIGA-11 §2.8: the compact site-update banner reused by the summary and the
/// «Обновления» tab. Both instances are fed from the same state/model.
/// </summary>
internal sealed class SiteBanner
{
    private readonly Border _root;
    private readonly TextBlock _icon = new()
    {
        FontSize = 15,
        FontWeight = FontWeights.Bold,
        Margin = new Thickness(0, 0, 10, 0),
        VerticalAlignment = VerticalAlignment.Top,
    };
    private readonly TextBlock _title = new()
    {
        FontWeight = FontWeights.SemiBold,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 14,
    };
    private readonly TextBlock _text = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Margin = new Thickness(0, 2, 0, 0),
    };
    private readonly Button _action = new()
    {
        Padding = new Thickness(12, 5, 12, 5),
        MinWidth = 110,
        Margin = new Thickness(12, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _actionSub = new()
    {
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12, 2, 0, 0),
    };
    private bool _actionEnabled = true;

    internal SiteBanner()
    {
        _text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        _actionSub.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var body = new StackPanel();
        body.Children.Add(_title);
        body.Children.Add(_text);
        var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(_action);
        actions.Children.Add(_actionSub);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(_icon);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        _root = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 10, 0, 0),
            Child = grid,
            Visibility = Visibility.Collapsed,
        };
        _root.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        _root.SetResourceReference(Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
        AutomationProperties.SetLiveSetting(_root, AutomationLiveSetting.Polite);
    }

    internal Border Root => _root;
    internal Button ActionButton => _action;
    internal TextBlock TitleText => _title;
    internal TextBlock MessageText => _text;
    internal TextBlock ActionSubText => _actionSub;
    internal SiteUpdatePresentation Presentation { get; private set; } = SiteUpdatePresentation.Hidden;

    internal void Apply(SiteUpdatePresentation presentation)
    {
        Presentation = presentation;
        if (presentation.Kind == SiteBannerKind.Hidden)
        {
            _root.Visibility = Visibility.Collapsed;
            return;
        }
        _root.Visibility = Visibility.Visible;
        _title.Text = presentation.Title;
        _text.Text = presentation.Text;
        _text.Visibility = string.IsNullOrEmpty(presentation.Text) ? Visibility.Collapsed : Visibility.Visible;
        _icon.Text = presentation.Kind switch
        {
            SiteBannerKind.Error => "!",
            SiteBannerKind.Success => "✓",
            SiteBannerKind.Warning => "!",
            SiteBannerKind.Checking => "…",
            _ => "i",
        };
        var hasAction = presentation.Action != SiteBannerAction.None &&
                        !string.IsNullOrEmpty(presentation.ActionText);
        _action.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
        _action.Content = presentation.ActionText ?? "";
        _action.IsEnabled = hasAction && _actionEnabled;
        _actionSub.Text = presentation.ActionSub ?? "";
        _actionSub.Visibility = string.IsNullOrEmpty(presentation.ActionSub)
            ? Visibility.Collapsed
            : Visibility.Visible;
        _root.SetResourceReference(Border.BorderBrushProperty, presentation.Kind switch
        {
            SiteBannerKind.Error => "SystemFillColorCriticalBrush",
            SiteBannerKind.Warning => "SystemFillColorCautionBrush",
            SiteBannerKind.Success => "SystemFillColorSuccessBrush",
            _ => "DividerStrokeColorDefaultBrush",
        });
        AutomationProperties.SetName(_root, presentation.Title);
        AutomationProperties.SetName(_action, presentation.ActionText ?? "");
    }

    internal void SetActionEnabled(bool enabled)
    {
        _actionEnabled = enabled;
        if (Presentation.Action != SiteBannerAction.None)
            _action.IsEnabled = enabled && !string.IsNullOrEmpty(Presentation.ActionText);
    }
}
