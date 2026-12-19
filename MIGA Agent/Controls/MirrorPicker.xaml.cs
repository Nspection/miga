using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MIGA_Agent.Controls;

public sealed record MirrorOption(string Id, string Name, string Host)
{
    public string Label => string.IsNullOrWhiteSpace(Name) ? Host : $"{Name} · {Host}";
}

public partial class MirrorPicker : StackPanel
{
    private MirrorOption[] options = [];
    private bool updating, administration;
    public string? SelectedId { get; private set; }
    public bool MirrorEnabled => Switch.IsChecked == true;
    public event EventHandler? SelectionApplied;
    public event EventHandler? Retry;
    public event EventHandler? ModeChanged;
    internal Func<MirrorOption, bool>? IsEligible { get; set; }
    private IEnumerable<MirrorOption> Eligible => options.Where(item => IsEligible?.Invoke(item) != false);
    public Func<string, bool>? ConfirmChange { get; set; }

    public MirrorPicker() => InitializeComponent();

    public void Configure(IEnumerable<MirrorOption> options, string? selectedId, bool administration = false)
    {
        this.options = options.ToArray();
        this.administration = administration;
        SelectedId = string.IsNullOrEmpty(selectedId) ? null : selectedId;
        Switch.IsChecked = SelectedId != null;
        Render();
        if (MirrorEnabled && Current == null) ShowError("Зеркало удалено или недоступно. Выберите другое.");
    }

    private MirrorOption? Current => Eligible.FirstOrDefault(item => item.Id == SelectedId);
    private void Render()
    {
        updating = true;
        Menu.IsOpen = false;
        Field.Visibility = MirrorEnabled ? Visibility.Visible : Visibility.Collapsed;
        Search.Text = Current?.Label ?? "";
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowError("");
        updating = false;
    }

    public bool ValidateChoice()
    {
        if (!MirrorEnabled || Current != null) return true;
        ShowError(!Eligible.Any() ? "Нет подходящих серверов." : "Выберите зеркало.");
        return false;
    }

    public void ShowError(string text)
    {
        Error.Text = text;
        Error.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Again.Visibility = text.Length > 0 && Retry != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => Retry?.Invoke(this, e);
    private void Caption_Click(object sender, MouseButtonEventArgs e)
    {
        Switch.IsChecked = !MirrorEnabled;
        Switch_Click(sender, e);
    }

    private void Switch_Click(object sender, RoutedEventArgs e)
    {
        SelectedId = null;
        Render();
        if (MirrorEnabled && !Eligible.Any()) ShowError("Нет подходящих серверов.");
        ModeChanged?.Invoke(this, e);
        if (!MirrorEnabled) SelectionApplied?.Invoke(this, e);
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (updating || !IsLoaded) return;
        if (!administration && SelectedId != null)
        {
            SelectedId = null;
            ModeChanged?.Invoke(this, EventArgs.Empty);
        }
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Filter();
    }

    private void Search_Click(object sender, MouseButtonEventArgs e) => Filter();
    private void Search_Focused(object sender, KeyboardFocusChangedEventArgs e) => Filter();

    private void Filter()
    {
        if (!MirrorEnabled || updating) return;
        string query = Search.Text == Current?.Label ? "" : Search.Text.Trim();
        Results.ItemsSource = Eligible.Where(item => item.Label.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Empty.Text = !Eligible.Any() ? "Нет подходящих серверов" : "Ничего не найдено";
        Empty.Visibility = Results.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Menu.IsOpen = true;
    }

    private void Menu_Closed(object? sender, EventArgs e)
    {
        if (!updating && administration && !Menu.IsOpen && Search.Text != (Current?.Label ?? "")) Render();
    }

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Render();
        else if (e.Key is Key.Down or Key.Up)
        {
            if (!Menu.IsOpen) Filter();
            if (Results.Items.Count > 0)
            {
                Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, Results.Items.Count - 1);
                Results.ScrollIntoView(Results.SelectedItem);
            }
        }
        else if (e.Key == Key.Enter && Menu.IsOpen && Results.Items.Count > 0)
            Choose((MirrorOption)(Results.SelectedItem ?? Results.Items[0]));
        else return;
        e.Handled = true;
    }

    private void Results_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Results, source) is ListBoxItem { DataContext: MirrorOption item })
            Choose(item);
    }

    internal void Choose(MirrorOption item)
    {
        Menu.IsOpen = false;
        if (!MirrorEnabled || !Eligible.Contains(item) || SelectedId == item.Id) { Render(); return; }
        if (administration && SelectedId != null)
        {
            string text = $"Сменить зеркало с {Current?.Label ?? "недоступного сервера"} на {item.Label}?";
            if (ConfirmChange?.Invoke(text) != true) { Render(); return; }
        }
        SelectedId = item.Id;
        Render();
        SelectionApplied?.Invoke(this, EventArgs.Empty);
    }
}
