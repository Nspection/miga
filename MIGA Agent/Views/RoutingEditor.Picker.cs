using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views;

public partial class RoutingEditor
{
    internal static string HideDisabledPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MIGA", "hide-disabled-lists");

    private void HideDisabled_Click(object sender, RoutedEventArgs e)
    {
        RefreshLists();
        try
        {
            if (HideDisabled.IsChecked == true)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(HideDisabledPath)!);
                File.WriteAllText(HideDisabledPath, "1");
            }
            else File.Delete(HideDisabledPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ListStatus.Text = "Не удалось запомнить фильтр. " + ex.Message;
        }
    }

    private sealed record Choice(string Label, ServerTabViewModel? Server = null)
    {
        public override string ToString() => Label;
    }

    private static readonly Choice AllLists = new("Все списки");
    private static readonly Choice Assigned = new("С назначением");
    private static readonly Choice Unassigned = new("Без назначения");
    private Choice _filter = AllLists;
    private Choice[] _targets = [];

    private void SetFilterOptions(ServerTabViewModel[] servers, ServerTabViewModel? requested)
    {
        _targets = [.. servers.Select(s => new Choice(s.SelectionLabel, s)), Unassigned];
        if ((requested ?? _filter.Server) is { } target)
            _filter = _targets.FirstOrDefault(c => c.Server == target) ?? AllLists;
        FilterHost.Content = Picker("Показать", [AllLists, .. _targets.SkipLast(1), Assigned, Unassigned], _filter, choice =>
        {
            _filter = choice;
            RefreshLists();
        });
    }

    // Only committing a suggestion changes the model. Typing and keyboard navigation are provisional.
    private static ComboBox Picker(string name, Choice[] choices, Choice initial, Action<Choice> commit)
    {
        var style = new Style(typeof(ComboBoxItem), Application.Current.TryFindResource(typeof(ComboBoxItem)) as Style);
        style.Setters.Add(new Setter(HeightProperty, 32d));
        var box = new ComboBox
        {
            IsEditable = true, IsTextSearchEnabled = false, StaysOpenOnEdit = true,
            ItemsSource = choices, SelectedItem = initial, ItemContainerStyle = style,
            MinHeight = 36, MaxDropDownHeight = 160, VerticalAlignment = VerticalAlignment.Center, ToolTip = initial.Label
        };
        AutomationProperties.SetName(box, name);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        bool updating = false;
        bool cancel = false;
        box.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((sender, e) =>
        {
            if (updating || e.OriginalSource is not TextBox input || !input.IsKeyboardFocused ||
                box.SelectedItem is Choice selected && input.Text == selected.Label) return;
            updating = true;
            var text = input.Text;
            var caret = input.CaretIndex;
            box.SelectedItem = null;
            box.ItemsSource = choices.Where(c => c.Label.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            box.IsDropDownOpen = true;
            box.Text = text;
            input.CaretIndex = caret;
            updating = false;
        }), true);
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && box.IsDropDownOpen)
            {
                cancel = true;
                box.IsDropDownOpen = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && box.IsDropDownOpen && box.Items.Count == 1)
            {
                box.SelectedIndex = 0;
                box.IsDropDownOpen = false;
                e.Handled = true;
            }
        };
        box.DropDownClosed += (_, _) =>
        {
            updating = true;
            var next = box.SelectedItem as Choice;
            if (!cancel && next != null && next != initial)
            {
                initial = next;
                commit(next);
            }
            cancel = false;
            box.ItemsSource = choices;
            box.SelectedItem = initial;
            box.ToolTip = box.Text = initial.Label;
            updating = false;
        };
        return box;
    }
}
