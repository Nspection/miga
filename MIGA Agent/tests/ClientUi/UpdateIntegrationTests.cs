using System.IO;
using System.Reflection;
using System.Net.Http;
using MIGA_Agent.Updater;
using MIGA_Agent.Views;
using MIGA_Agent.ViewModels;
using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Services;
using MIGA_Agent.Views.Dialogs;

internal static class UpdateIntegrationTests
{
    private sealed class Sources : IUpdateSourceStore
    {
        public UpdateSourceChoice? ReadSelection() => new(UpdateSourceKind.Site, "https://manual.example.org", DateTimeOffset.UtcNow);
        public UpdateSourceChoice? ReadSeed() => new(UpdateSourceKind.Site, "https://seed.example.org", DateTimeOffset.UtcNow);
        public void SaveOfficial() => throw new Exception("unexpected source write");
        public void SaveSite(string origin) => throw new Exception("unexpected source write");
        public void SaveAdoptedSeed(string origin) => throw new Exception("explicit source replaced by seed");
    }

    private sealed class SlowSource : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new Exception("unexpected completion");
        }
    }

    internal static async Task RunAsync(string directory, MainViewModel model)
    {
        ThemePreference.Apply(Application.Current, "Dark");
        var options = new UpdateOptions { InstalledVersionOverride = "1.3.41", UpdatesRoot = directory,
            BackupRoot = directory, RecoveryRoot = directory, InstallDirectory = directory };
        using var coordinator = new UpdateCoordinator(options, new FileUpdateStateStore(options, false, false, false),
            new SlowSource(), new Sources());
        var updates = new UpdateWindow(coordinator, model);
        if (!updates.InstalledText.Text.Contains("1.3.41") ||
            updates.SourceUrlText.Text != $"https://manual.example.org/update/{UpdateOptions.BuildChannel}/v2/manifest.json")
            throw new Exception("wrong installed version or effective source");
        updates.CheckButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!coordinator.CheckGate.IsBusy || updates.ChangeSourceButton.IsEnabled)
            throw new Exception("manual check did not lock source changes");
        updates.CancelDownloadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 100 && !updates.CheckButton.IsEnabled; i++) await Task.Delay(10);
        if (!updates.CheckButton.IsEnabled || updates.LastResultText.Text != UpdateTexts.SourceCheckCancelled)
            throw new Exception("manual check cancellation failed");
        var source = new UpdateSourceWindow(coordinator);
        source.AddressBox.Text = "http://insecure.example.org";
        if (source.SaveSourceButton.IsEnabled || source.InputErrorText.Visibility != Visibility.Visible)
            throw new Exception("plain HTTP source accepted");
        source.Close();
        updates.Close();
        Console.WriteLine("Update window: MSI version, manual origin priority, cancellation and HTTP rejection passed");
        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var site = new DownloadSiteWindow(ssh, "Test", "example.org", null);
        T Field<T>(string name) => (T)typeof(DownloadSiteWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(site)!;
        void Click(string name) => Field<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (Field<StackPanel>("_advanced").Visibility != Visibility.Collapsed ||
            Field<TextBox>("_siteOrigin").Text != "https://example.org")
            throw new Exception("simple mode or inferred address is missing");
        Click("_toggle");
        if (Field<StackPanel>("_simple").Visibility != Visibility.Collapsed)
            throw new Exception("advanced controls are unreachable");
        Click("_toggle");
        if (DownloadSiteWindow.SuggestedOrigin(null, "127.0.0.1") != "" ||
            DownloadSiteWindow.SuggestedOrigin("mirror.example.com", "other.example.com") != "https://mirror.example.com")
            throw new Exception("invalid public address selection");
        var folder = Directory.CreateTempSubdirectory("MigaTestPair-");
        try
        {
            void RejectPair()
            {
                try { DownloadSiteWindow.FindPackages(folder.FullName); }
                catch (InvalidDataException) { return; }
                throw new Exception("incomplete or ambiguous pair accepted");
            }
            File.WriteAllText(Path.Combine(folder.FullName, "Miga.MSI"), "windows");
            RejectPair();
            File.WriteAllText(Path.Combine(folder.FullName, "Miga.apk"), "android");
            File.WriteAllText(Path.Combine(folder.FullName, "other.txt"), "unrelated");
            var pair = DownloadSiteWindow.FindPackages(folder.FullName);
            if (!pair.Windows.EndsWith("Miga.MSI") || !pair.Android.EndsWith("Miga.apk"))
                throw new Exception("wrong package pair");
            File.WriteAllText(Path.Combine(folder.FullName, "another.apk"), "android");
            RejectPair();
        }
        finally { folder.Delete(recursive: true); }
        Click("_refresh");
        if (!Field<TextBox>("_state").Text.Contains("1.3.41") || !Field<Button>("_disable").IsEnabled ||
            Field<Button>("_enable").IsEnabled || Field<ComboBox>("_channel").SelectedItem as string != "stable")
            throw new Exception("real mirror status shape was not accepted");
        Click("_sync");
        if (!Field<Button>("_cancel").IsEnabled || Field<Button>("_refresh").IsEnabled)
            throw new Exception("sync did not lock conflicting actions");
        Click("_cancel");
        for (int i = 0; i < 100 && !Field<Button>("_refresh").IsEnabled; i++) await Task.Delay(10);
        if (!Field<TextBlock>("_operation").Text.Contains("Ожидание отменено"))
            throw new Exception("site sync cancellation did not warn about an unknown outcome");
        Click("_refresh");
        if (!Field<Button>("_disable").IsEnabled) throw new Exception("status retry failed");
        var fake = (SiteSsh)ssh;
        fake.CustomStatus = """{"configured":false,"enabled":false,"github_supported":true,"channel":null,"origin":null}""";
        Click("_refresh");
        if (Field<ComboBox>("_siteType").SelectedIndex != 1 || Field<ComboBox>("_channel").SelectedItem as string != "stable" ||
            !Field<Button>("_checkNow").IsEnabled || !Field<TextBlock>("_updates").Text.Contains("Nspection/miga"))
            throw new Exception("new deployment defaults not selected");
        Click("_checkNow");
        if (!Field<TextBlock>("_operation").Text.Contains("1.4.2"))
            throw new Exception("read-only release check did not report version");
        fake.CustomStatus = """{"origin":"https://mirror.example.org","site_mode":"full","configured":true,"enabled":true,"github_supported":true,"source":"folder","channel":"stable","release":"1.4.2","https":{"state":"working"}}""";
        Click("_refresh");
        if (!Field<Button>("_access").IsEnabled || !Field<Button>("_remove").IsEnabled ||
            Field<Button>("_checkNow").Visibility != Visibility.Collapsed || Field<RadioButton>("_local").IsChecked != true)
            throw new Exception("folder source, recovery and removal were not restored");
        fake.CustomStatus = """{"origin":"https://mirror.example.org","site_mode":"full","configured":true,"enabled":true,"github_supported":true,"source":"github","channel":"stable","release":"1.4.2","checked_at":"2026-12-14T09:30:00Z","https":{"state":"working","not_after":"2027-02-10"}}""";
        Click("_refresh");
        Click("_checkNow");
        if (!fake.Scheduled || !Field<TextBlock>("_operation").Text.Contains("актуальная версия 1.4.2"))
            throw new Exception("active source did not check the locked channel");
        site.MaxHeight = 440;
        site.ShowActivated = false;
        site.Show();
        foreach (var theme in new[] { "Light", "Dark" })
        {
            ThemePreference.Apply(Application.Current, theme);
            foreach (var mode in new[] { "simple", "advanced" })
            {
                await site.Dispatcher.InvokeAsync(site.UpdateLayout, System.Windows.Threading.DispatcherPriority.Background);
                var frame = (DockPanel)site.Content;
                var scroll = frame.Children.OfType<ScrollViewer>().Single();
                var toggle = Field<Button>("_toggle");
                var y = toggle.TranslatePoint(new Point(), frame).Y;
                if (!toggle.IsVisible || y < 0 || y + toggle.ActualHeight > frame.ActualHeight + 1 ||
                    mode == "advanced" && scroll.ScrollableHeight <= 0)
                    throw new Exception("site controls clipped at low height");
                if (frame.Background is not System.Windows.Media.SolidColorBrush { Color.A: 255 } background ||
                    (background.Color.R < 128) != (theme == "Dark"))
                    throw new Exception("window did not follow the selected theme");
                if (Environment.GetEnvironmentVariable("MIGA_SITE_SNAPSHOTS") is { Length: > 0 } snapshots)
                {
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(frame.ActualWidth),
                        (int)Math.Ceiling(frame.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(frame);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var output = File.Create(Path.Combine(snapshots, $"site-{theme}-{mode}.png"));
                    encoder.Save(output);
                }
                Click("_toggle");
            }
        }
        // A failed publication must not discard the already confirmed owner.
        fake.CustomStatus = """{"configured":false,"enabled":false,"github_supported":true,"origin":null}""";

        Click("_refresh");
        void ConfirmNext(string expected)
        {
            site.Dispatcher.InvokeAsync(() =>
            {
                var prompt = site.OwnedWindows.OfType<Window>().SingleOrDefault();
                if (prompt == null) return;
                var panel = (StackPanel)prompt.Content;
                var button = panel.Children.OfType<StackPanel>().SelectMany(p => p.Children.OfType<Button>())
                    .SingleOrDefault(b => Equals(b.Content, expected));
                if (button == null) prompt.Close();
                else button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
        }
        ConfirmNext("Применить");
        Click("_primary");
        if (fake.Input == null || fake.Input.Any(b => b != 0) || !fake.AttemptedGitHub ||
            fake.Password.Length < 24 || Field<TextBox>("_ownerLogin").Text != fake.Login ||
            Field<TextBox>("_ownerSecret").Text == fake.Password || !Field<StackPanel>("_ownerInfo").IsVisible ||
            !Field<TextBlock>("_operation").Text.Contains("GitHub недоступен"))
            throw new Exception("partial publication lost the owner or leaked a password");
        Click("_show");
        if (Field<TextBox>("_ownerSecret").Text != fake.Password)
            throw new Exception("revealed password differs from stdin");
        Click("_primary");
        if (Field<TextBox>("_ownerSecret").Text.Length != 0 || Field<StackPanel>("_ownerInfo").IsVisible)
            throw new Exception("acknowledged owner was retained");
        Click("_primary");
        var oldPassword = fake.Password;
        ConfirmNext("Сбросить пароль");
        Click("_access");
        Click("_show");
        if (fake.Password == oldPassword || Field<TextBox>("_ownerSecret").Text != fake.Password)
            throw new Exception("owner password recovery failed");
        Click("_primary");
        fake.CustomStatus = """{"origin":"https://mirror.example.org","site_mode":"full","configured":true,"enabled":true,"github_supported":true,"source":"github","channel":"stable","release":"1.4.2"}""";
        Click("_refresh");
        fake.LoseReply = true;
        ConfirmNext("Сбросить пароль");
        Click("_access");
        if (Field<StackPanel>("_ownerInfo").IsVisible)
            throw new Exception("an unconfirmed password was shown");
        Click("_primary");
        if (Field<StackPanel>("_ownerInfo").IsVisible)
            throw new Exception("owner was restored without matching request id");
        fake.CustomStatus = fake.CustomStatus!.Replace("{", "{\"owner_request_id\":\"" + fake.RequestId + "\",");
        Click("_primary");
        Click("_show");
        if (Field<TextBox>("_ownerSecret").Text != fake.Password)
            throw new Exception("owner was not recovered by confirmed request id");
        Click("_primary");
        site.Close();
        Console.WriteLine("Windows updater UI: mirror compatibility, stable channel, GitHub, folder selection, small-window themes, partial publication, owner reset, cancellation and retry passed");
    }

    public class SiteSsh : DispatchProxy
    {
        public string Login { get; private set; } = "";
        public string Password { get; private set; } = "";
        public byte[]? Input { get; private set; }
        public bool LoseReply { get; set; }
        public string RequestId { get; private set; } = "";
        public bool Scheduled { get; private set; }
        public bool AttemptedGitHub { get; private set; }
        public string? CustomStatus { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(ISshManager.ExecuteWithInputAsync) &&
                args is [string action, byte[] input, TimeSpan _, CancellationToken _])
            {
                using var json = System.Text.Json.JsonDocument.Parse(input);
                Login = json.RootElement.GetProperty("login").GetString()!;
                Password = json.RootElement.GetProperty("password").GetString()!;
                var id = json.RootElement.GetProperty("owner_request_id").GetString()!;
                if (id.Length != 32 || !id.All(char.IsAsciiHexDigit) || action.Contains(Password) || action.Contains(Login))
                    throw new Exception("invalid owner transfer");
                Input = input;
                RequestId = id;
                if (LoseReply) throw new IOException("connection closed");
                if (action.EndsWith("site-owner --reset --json"))
                    return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { ok = true, owner_reset = true, login = Login }));
                if (!action.EndsWith("site-mode --origin 'https://mirror.example.org' --mode full --json"))
                    throw new Exception("wrong site mode");
                CustomStatus = """{"configured":false,"enabled":false,"site_mode":"full","github_supported":true,"origin":"https://mirror.example.org"}""";
                return Task.FromResult("""{"ok":true,"mode":"full","owner_created":true}""");
            }
            if (method?.Name != nameof(ISshManager.ExecuteCheckedAsync) ||
                args is not [string command, TimeSpan _, Func<string, CancellationToken, Task> onLine, CancellationToken token])
                throw new Exception("unexpected SSH operation");
            if (command.EndsWith("site-preflight --mode full --origin 'https://mirror.example.org' --json"))
                return Task.FromResult("""{"ok":true,"ready":true,"checks":{},"owner_required":true}""");
            if (command.EndsWith("github --scheduled --json"))
            {
                Scheduled = true;
                return Task.FromResult("""{"ok":true,"up_to_date":true,"release":"1.4.2"}""");
            }
            if (command.EndsWith("site-owner --json"))
                return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { ok = true, login = Login }));
            if (command.EndsWith("github --origin 'https://mirror.example.org' --channel stable --json"))
            {
                AttemptedGitHub = true;
                return Task.FromResult("""{"ok":false,"error":"github_unavailable"}""");
            }
            if (command.EndsWith(" status", StringComparison.Ordinal))
            {
                const string status = """{"origin":"https://mirror.example.org","release":"1.3.41","configured":true,"enabled":true,"channel":"stable","https":{"state":"working"}}""";
                onLine(CustomStatus ?? status, token).GetAwaiter().GetResult();
                return Task.FromResult("");
            }
            if (command.EndsWith("github --origin 'https://mirror.example.org' --channel stable --check-only --json", StringComparison.Ordinal))
            {
                onLine("""{"ok":true,"release":"1.4.2"}""", token).GetAwaiter().GetResult();
                return Task.FromResult("");
            }
            if (!command.Contains("sync --origin 'https://mirror.example.org' --channel stable --upstream"))
                throw new Exception("wrong origin or channel");
            return WaitAsync(token);
        }

        private static async Task<string> WaitAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return "";
        }
    }
}
