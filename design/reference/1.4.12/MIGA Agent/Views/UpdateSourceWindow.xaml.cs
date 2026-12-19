using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using MIGA_Agent.Updater;

namespace MIGA_Agent.Views
{
    /// <summary>
    /// «Изменить источник обновлений» (04-UX §3.3): local origin validation, then the five
    /// mandatory preflight steps. «Сохранить» is enabled only after a fully successful
    /// preflight; cancelling or failing never changes the saved source.
    /// </summary>
    public partial class UpdateSourceWindow : Window
    {
        private readonly UpdateCoordinator coordinator;
        internal delegate Task<SourcePreflightResult> CheckSource(string origin, string channel,
            IProgress<System.Collections.Generic.IReadOnlyList<SourcePreflightStep>> progress, CancellationToken token);
        private readonly CheckSource checkSource;
        private CancellationTokenSource? cancellation;
        private string? normalizedOrigin;
        private bool checking;

        public UpdateSourceWindow(UpdateCoordinator coordinator)
            : this(coordinator, new UpdateSourcePreflight(coordinator.Options, coordinator.Verifier).CheckAsync) { }

        internal UpdateSourceWindow(UpdateCoordinator coordinator, CheckSource checkSource)
        {
            // D2: the fixed footer keeps Close visible when the height reaches the 320 DIP minimum.
            MaxHeight = UpdateWindowLayout.MaxHeight(SystemParameters.WorkArea.Height);
            InitializeComponent();
            this.coordinator = coordinator;
            this.checkSource = checkSource;
            var source = coordinator.ReloadSource();
            if (!source.IsOfficial)
            {
                AddressBox.Text = source.Origin;
                AddressBox.CaretIndex = AddressBox.Text.Length;
            }
            RenderSteps(UpdateSourcePreflight.InitialSteps());
            ResultText.Text = UpdateTexts.SourceCheckNotRun;
            ResultText.Visibility = Visibility.Visible;
            Loaded += (_, _) => AddressBox.Focus();
        }

        private void AddressBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (checking) return;
            ValidateInput();
        }

        private void AddressBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            _ = StartCheckAsync();
        }

        private bool ValidateInput()
        {
            normalizedOrigin = null;
            SaveSourceButton.IsEnabled = SaveSourceButton.IsDefault = false;
            RenderSteps(UpdateSourcePreflight.InitialSteps());
            ResultText.Visibility = Visibility.Collapsed;
            var text = AddressBox.Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowInputError(UpdateTexts.OriginEmpty, allowEmpty: true);
                return false;
            }
            if (!UpdateOrigin.TryNormalize(text, out var origin, out var error))
            {
                ShowInputError(error, allowEmpty: false);
                return false;
            }
            InputErrorText.Visibility = Visibility.Collapsed;
            HintText.Text = origin;
            normalizedOrigin = origin;
            IpWarningText.Visibility = System.Net.IPAddress.TryParse(new Uri(origin).Host, out _)
                ? Visibility.Visible
                : Visibility.Collapsed;
            return true;
        }

        private void ShowInputError(string message, bool allowEmpty)
        {
            InputErrorText.Text = message;
            InputErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            IpWarningText.Visibility = Visibility.Collapsed;
            HintText.Text = allowEmpty
                ? UpdateTexts.SourceAddressHint
                : UpdateTexts.SourceAddressHint;
        }

        private async void CheckSourceButton_Click(object sender, RoutedEventArgs e)
        {
            if (checking)
            {
                cancellation?.Cancel();
                return;
            }
            await StartCheckAsync();
        }

        private async Task StartCheckAsync()
        {
            if (checking) return;
            if (!ValidateInput() || normalizedOrigin is not { } origin) return;
            checking = true;
            AddressBox.IsReadOnly = true;
            cancellation = new CancellationTokenSource();
            CheckSourceButton.Content = UpdateTexts.SourceCancelCheckButton;
            SaveSourceButton.IsEnabled = false;
            ResultText.Visibility = Visibility.Collapsed;
            InputErrorText.Visibility = Visibility.Collapsed;
            var progress = new Progress<System.Collections.Generic.IReadOnlyList<SourcePreflightStep>>(RenderSteps);
            try
            {
                var result = await checkSource(origin, coordinator.Options.Channel, progress,
                    cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                RenderSteps(result.Steps);
                if (result.Success)
                {
                    var same = UpdateOrigin.SameOrigin(origin, coordinator.EffectiveOrigin);
                    var official = UpdateOrigin.SameOrigin(origin, coordinator.Options.OfficialOrigin);
                    ResultText.Text = same ? UpdateTexts.SourceAlreadySelected :
                        official ? UpdateTexts.SourceIsOfficial : UpdateTexts.SourceChecked;
                    ResultText.Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorSecondaryBrush");
                    ResultText.Visibility = Visibility.Visible;
                    SaveSourceButton.IsEnabled = !same && !official;
                    SaveSourceButton.IsDefault = SaveSourceButton.IsEnabled;
                }
                else
                {
                    ResultText.Text = result.ErrorText ?? UpdateTexts.SourceCheckFailed;
                    ResultText.Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xA1, 0x2A, 0x35));
                    ResultText.Visibility = Visibility.Visible;
                }
            }
            catch (OperationCanceledException)
            {
                ResultText.Text = UpdateTexts.SourceCheckCancelled;
                ResultText.Visibility = Visibility.Visible;
                RenderSteps(UpdateSourcePreflight.InitialSteps());
            }
            finally
            {
                checking = false;
                AddressBox.IsReadOnly = false;
                cancellation?.Dispose();
                cancellation = null;
                CheckSourceButton.Content = UpdateTexts.SourceCheckButton;
            }
        }

        /// <summary>
        /// D9: the visible line is «{marker} {title}» only; the step status goes to the
        /// AutomationProperties.Name so a screen reader announces «Манифест обновлений: готово»
        /// without duplicating status text in the visible list.
        /// </summary>
        private void RenderSteps(System.Collections.Generic.IReadOnlyList<SourcePreflightStep> steps)
        {
            var texts = new[] { StepText1, StepText2, StepText3, StepText4, StepText5 };
            for (var index = 0; index < texts.Length && index < steps.Count; index++)
            {
                var step = steps[index];
                var marker = step.Status switch
                {
                    SourcePreflightStatus.Done => "✓",
                    SourcePreflightStatus.Running => "⟳",
                    SourcePreflightStatus.Failed => "!",
                    SourcePreflightStatus.Skipped => "—",
                    _ => "·"
                };
                texts[index].Text = $"{marker} {step.Title}";
                System.Windows.Automation.AutomationProperties.SetName(texts[index], step.AutomationName);
                texts[index].Foreground = step.Status == SourcePreflightStatus.Failed
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0x2A, 0x35))
                    : (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush");
            }
            for (var index = steps.Count; index < texts.Length; index++) texts[index].Text = "";
        }

        private void SaveSourceButton_Click(object sender, RoutedEventArgs e)
        {
            if (!SaveSourceButton.IsEnabled || normalizedOrigin is not { } origin) return;
            try
            {
                if (UpdateOrigin.SameOrigin(origin, coordinator.EffectiveOrigin)) return;
                coordinator.SaveSiteSource(origin);
                DialogResult = true;
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                ResultText.Text = "Не удалось сохранить источник. Проверьте права на запись в реестр.";
                ResultText.Visibility = Visibility.Visible;
            }
            catch (ArgumentException error)
            {
                ResultText.Text = error.Message;
                ResultText.Visibility = Visibility.Visible;
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            cancellation?.Cancel();
            DialogResult = false;
        }

        protected override void OnClosed(EventArgs e)
        {
            cancellation?.Cancel();
            base.OnClosed(e);
        }
    }
}
