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
        site.Close();
        Console.WriteLine("Windows updater UI: draft and SSH guards, mirror status, stable channel, cancellation and retry passed");
    }

    public class SiteSsh : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(ISshManager.ExecuteCheckedAsync) ||
                args is not [string command, TimeSpan _, Func<string, CancellationToken, Task> onLine, CancellationToken token])
                throw new Exception("unexpected SSH operation");
            if (command.EndsWith(" status", StringComparison.Ordinal))
            {
                const string status = """{"origin":"https://mirror.example.org","release":"1.3.41","configured":true,"enabled":true,"channel":"stable","https":{"state":"working"}}""";
                onLine(status, token).GetAwaiter().GetResult();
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
