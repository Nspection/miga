using System.IO;
using System.Reflection;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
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

    private const string Origin = "https://mirror.example.org";
    private const string UpdateUrl = "https://mirror.example.org/update/qa/v2/custom.json";
    private const string InitialStatus = """
        {"origin":"https://mirror.example.org","site_mode":"full","site_setup_v2":true,"configured":true,"enabled":true,"github_supported":true,"source":"github","channel":"qa","release":"1.4.2","site_url":"https://mirror.example.org/","login_url":"https://mirror.example.org/?p=login","download_url":"https://mirror.example.org/?p=download","update_url":"https://mirror.example.org/update/qa/v2/custom.json","site_update_supported":true,"module_revision":"3.4.0","portal_schema":7,"portal_schema_required":7,"https":{"state":"working","not_after":"2027-02-10"}}
        """;
    private const string UpdatedStatus = """
        {"origin":"https://mirror.example.org","site_mode":"full","site_setup_v2":true,"configured":true,"enabled":true,"github_supported":true,"source":"github","channel":"qa","release":"1.4.4-qa","site_url":"https://mirror.example.org/","login_url":"https://mirror.example.org/?p=login","download_url":"https://mirror.example.org/?p=download","update_url":"https://mirror.example.org/update/qa/v2/custom.json","site_update_supported":true,"module_revision":"3.4.0","portal_schema":7,"portal_schema_required":7,"https":{"state":"working","not_after":"2027-02-10"}}
        """;
    private const string UpdateAvailable = """
        {"ok":true,"state":"update_available","origin":"https://mirror.example.org","channel":"qa","published":{"release":"1.4.2","channel":"qa","sequence":36,"manifest_sha256":"aaaa"},"latest":{"release":"1.4.4-qa","channel":"qa","sequence":38,"manifest_sha256":"bbbb","supports_target_hash":true}}
        """;
    private const string UpToDate144 = """
        {"ok":true,"state":"up_to_date","origin":"https://mirror.example.org","channel":"qa","published":{"release":"1.4.4-qa","channel":"qa","sequence":38,"manifest_sha256":"bbbb"},"latest":{"release":"1.4.4-qa","channel":"qa","sequence":38,"manifest_sha256":"bbbb"}}
        """;
    private const string UpdateAvailable146 = """
        {"ok":true,"state":"update_available","origin":"https://mirror.example.org","channel":"qa","published":{"release":"1.4.4-qa","channel":"qa","sequence":38,"manifest_sha256":"bbbb"},"latest":{"release":"1.4.6-qa","channel":"qa","sequence":40,"manifest_sha256":"cccc"}}
        """;
    private const string LegacyStatus = """
        {"configured":false,"enabled":false,"site_setup_v2":true,"github_supported":true,"legacy_site":true,"suggested_channel":"qa","site_update_supported":true}
        """;
    private const string NewSiteStatus = """
        {"configured":false,"enabled":false,"site_setup_v2":true,"github_supported":true,"suggested_channel":"qa","origin":null,"site_update_supported":true,"module_revision":"3.4.0"}
        """;
    private const string LegacyAfterOwner = """
        {"configured":true,"enabled":true,"site_mode":"full","site_setup_v2":true,"github_supported":true,"origin":"https://mirror.example.org","channel":"qa","source":"github","release":"1.4.2","site_update_supported":true,"module_revision":"3.4.0","portal_schema":7,"portal_schema_required":7,"https":{"state":"working","not_after":"2027-02-10"},"site_url":"https://mirror.example.org/","login_url":"https://mirror.example.org/?p=login","download_url":"https://mirror.example.org/?p=download"}
        """;
    private const string ExistingAfterApply = """
        {"configured":true,"enabled":true,"site_mode":"full","site_setup_v2":true,"github_supported":true,"origin":"https://mirror.example.org","channel":"qa","source":"github","release":"1.4.2","site_update_supported":true,"module_revision":"3.4.0","portal_schema":7,"portal_schema_required":7,"https":{"state":"working"},"site_url":"https://mirror.example.org/","download_url":"https://mirror.example.org/?p=download"}
        """;
    private const string FolderAfterPublish = """
        {"configured":true,"enabled":true,"site_mode":"full","site_setup_v2":true,"github_supported":true,"origin":"https://mirror.example.org","channel":"qa","source":"folder","release":"1.4.3","site_update_supported":true,"module_revision":"3.4.0","portal_schema":7,"portal_schema_required":7,"https":{"state":"working"},"site_url":"https://mirror.example.org/","download_url":"https://mirror.example.org/?p=download"}
        """;
    private const string OldModuleStatus = """
        {"configured":true,"enabled":true,"site_mode":"full","site_setup_v2":true,"github_supported":true,"origin":"https://mirror.example.org","channel":"qa","source":"github","release":"1.4.2","site_url":"https://mirror.example.org/miga/","https":{"state":"working"},"update_url":"https://mirror.example.org/update/qa/v2/custom.json"}
        """;
    private const string ModuleUpdatedStatus = """
        {"configured":true,"enabled":true,"site_mode":"full","site_setup_v2":true,"github_supported":true,"origin":"https://mirror.example.org","channel":"qa","source":"github","release":"1.4.2","site_update_supported":true,"module_revision":"3.4.0","portal_schema":6,"portal_schema_required":7,"https":{"state":"working"},"update_url":"https://mirror.example.org/update/qa/v2/custom.json"}
        """;
    private const string ComponentsUpdatedStatus = """
        {"configured":true,"enabled":true,"site_mode":"full","site_setup_v2":true,"github_supported":true,"origin":"https://mirror.example.org","channel":"qa","source":"github","release":"1.4.2","site_update_supported":true,"module_revision":"3.4.0","portal_schema":7,"portal_schema_required":7,"https":{"state":"working"},"update_url":"https://mirror.example.org/update/qa/v2/custom.json"}
        """;
    private const string OldLightModuleStatus = """
        {"configured":true,"enabled":true,"site_mode":"light","site_setup_v2":true,"github_supported":true,"origin":"https://mirror.example.org","channel":"qa","source":"github","release":"1.4.2","site_url":"https://mirror.example.org/miga/","https":{"state":"working"},"update_url":"https://mirror.example.org/update/qa/v2/custom.json"}
        """;
    private const string ModernLightStatus = """
        {"configured":true,"enabled":true,"site_mode":"light","site_setup_v2":true,"github_supported":true,"origin":"https://mirror.example.org","channel":"qa","source":"github","release":"1.4.2","site_url":"https://mirror.example.org/miga/","download_url":"https://mirror.example.org/miga/","site_update_supported":true,"module_revision":"3.4.0","https":{"state":"working"},"update_url":"https://mirror.example.org/update/qa/v2/custom.json"}
        """;
    private const string UpToDate142 = """
        {"ok":true,"state":"up_to_date","origin":"https://mirror.example.org","channel":"qa","published":{"release":"1.4.2","channel":"qa","sequence":36,"manifest_sha256":"aaaa"},"latest":{"release":"1.4.2","channel":"qa","sequence":36,"manifest_sha256":"aaaa"}}
        """;

    internal static async Task RunAsync(string directory, MainViewModel model)
    {
        ThemePreference.Apply(Application.Current, "Dark");
        var options = new UpdateOptions { InstalledVersionOverride = "1.3.41", UpdatesRoot = directory,
            BackupRoot = directory, RecoveryRoot = directory, InstallDirectory = directory };
        using (var coordinator = new UpdateCoordinator(options, new FileUpdateStateStore(options, false, false, false),
            new SlowSource(), new Sources()))
        {
            var updates = new UpdateWindow(coordinator, model);
            if (!updates.InstalledText.Text.Contains("1.3.41") ||
                updates.SourceUrlText.Text != $"https://manual.example.org/update/{UpdateOptions.BuildChannel}/v2/manifest.json")
                throw new Exception("wrong installed version or effective source");
            if (updates.FindName("ContentScroll") is not ScrollViewer ||
                !UpdateWindow.ShouldAutoScroll(true, UpdateCheckStatus.UpdateAvailable) ||
                UpdateWindow.ShouldAutoScroll(false, UpdateCheckStatus.UpdateAvailable) ||
                UpdateWindow.ShouldAutoScroll(true, UpdateCheckStatus.UpToDate) ||
                UpdateWindow.ShouldAutoScroll(true, UpdateCheckStatus.Failed))
                throw new Exception("MIGA-11 §2.10: update autoscroll policy or named ScrollViewer is missing");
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
            // MIGA-11 §2.10: on a short window the available-update card and its install
            // button are scrolled into view; the ScrollViewer is the named one from XAML.
            updates.MaxHeight = 260;
            updates.ShowActivated = false;
            updates.Show();
            updates.AvailableCard.Visibility = Visibility.Visible;
            updates.InstallButton.Visibility = Visibility.Visible;
            await updates.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            typeof(UpdateWindow).GetMethod("ScrollOfferIntoView", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(updates, null);
            await updates.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await updates.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (updates.ContentScroll.ScrollableHeight <= 0 || updates.ContentScroll.VerticalOffset <= 0)
                throw new Exception("MIGA-11 §2.10: available-update card was not scrolled into view on a short window");
            updates.Close();
        }
        Console.WriteLine("Update window: MSI version, manual origin priority, cancellation, HTTP rejection and named autoscroll target passed");

        if (!UpdateWindow.ShouldAutoScroll(true, UpdateCheckStatus.UpdateAvailable) ||
            UpdateWindow.ShouldAutoScroll(false, UpdateCheckStatus.UpdateAvailable))
            throw new Exception("autoscroll policy changed");

        CheckSiteHelpers();
        await CheckSiteWindowAsync();

        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var site = new DownloadSiteWindow(ssh, "Test", "example.org", null);
        T F<T>(string name) => (T)typeof(DownloadSiteWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(site)!;
        if (F<DockPanel>("_advanced").Visibility != Visibility.Collapsed ||
            F<TextBox>("_siteOrigin").Text != "https://example.org")
            throw new Exception("simple mode or inferred address is missing");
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
        site.Close();
        Console.WriteLine("Site window: inferred address, simple/full navigation and package pair checks passed");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void CheckSiteHelpers()
    {
        using (var full = System.Text.Json.JsonDocument.Parse("""
            {"site_mode":"full","origin":"https://mirror.example.org","site_url":"https://mirror.example.org/","login_url":"https://mirror.example.org/?p=login","download_url":"https://mirror.example.org/?p=download","update_url":"https://mirror.example.org/update/qa/v2/manifest.json"}
            """))
        {
            var links = SiteLinks.Resolve(full.RootElement, "https://mirror.example.org", "qa", true);
            Check(links.FullPortal && links.SiteUrl == "https://mirror.example.org/" &&
                  links.LoginUrl == "https://mirror.example.org/?p=login" &&
                  links.DownloadUrl == "https://mirror.example.org/?p=download" &&
                  links.UpdateUrl == "https://mirror.example.org/update/qa/v2/manifest.json",
                "MIGA-11 §2.1: server addresses are used verbatim");
        }
        using (var light = System.Text.Json.JsonDocument.Parse("""
            {"site_mode":"light","origin":"https://mirror.example.org","site_url":"https://mirror.example.org/miga/","login_url":null,"download_url":"https://mirror.example.org/miga/"}
            """))
        {
            var links = SiteLinks.Resolve(light.RootElement, "https://mirror.example.org", "stable", true);
            Check(!links.FullPortal && links.SiteUrl == "https://mirror.example.org/miga/" &&
                  links.LoginUrl == "" && links.DownloadUrl == "https://mirror.example.org/miga/" &&
                  links.UpdateUrl == "https://mirror.example.org/update/stable/v2/manifest.json",
                "MIGA-11 §2.1: light site has no login address");
        }
        // Real old-module JSON: site_url is origin + "/miga/" even for a full portal and the
        // new login_url/download_url/site_update_supported fields are absent.
        using (var oldFull = System.Text.Json.JsonDocument.Parse("""
            {"configured":true,"enabled":true,"site_mode":"full","origin":"https://old.example.org","site_url":"https://old.example.org/miga/","update_url":"https://old.example.org/update/stable/v2/manifest.json","channel":"stable","release":"1.4.2","github_supported":true,"site_setup_v2":true}
            """))
        {
            var links = SiteLinks.Resolve(oldFull.RootElement, "https://old.example.org", "stable", false);
            Check(links.SiteUrl == "https://old.example.org/" &&
                  links.LoginUrl == "https://old.example.org/?p=login" &&
                  links.DownloadUrl == "https://old.example.org/?p=download" &&
                  links.UpdateUrl == "https://old.example.org/update/stable/v2/manifest.json",
                "MIGA-11 B3: old full module ignores site_url=/miga/ and uses portal addresses; update_url is kept");
        }
        using (var oldLight = System.Text.Json.JsonDocument.Parse("""
            {"configured":true,"enabled":true,"site_mode":"light","origin":"https://old.example.org","site_url":"https://old.example.org/miga/","update_url":"https://old.example.org/update/qa/v2/manifest.json","channel":"qa","release":"1.4.2","github_supported":true,"site_setup_v2":true}
            """))
        {
            var links = SiteLinks.Resolve(oldLight.RootElement, "https://old.example.org", "qa", false);
            Check(links.SiteUrl == "https://old.example.org/miga/" && links.LoginUrl == "" &&
                  links.DownloadUrl == "https://old.example.org/miga/" &&
                  links.UpdateUrl == "https://old.example.org/update/qa/v2/manifest.json",
                "MIGA-11 B3: old light module keeps /miga/ and update_url");
        }

        Check(SiteOwnerRules.ValidLogin(SiteOwnerRules.GenerateLogin()), "generated login must be valid");
        Check(SiteOwnerRules.ValidPassword(SiteOwnerRules.GeneratePassword()), "generated password must be valid");
        Check(SiteOwnerRules.PasswordByteCount(SiteOwnerRules.GeneratePassword()) == 32, "generated password is 32 bytes");
        Check(SiteOwnerRules.ValidLogin("owner.user-1_x") &&
              SiteOwnerRules.ValidLogin("владелец") &&
              SiteOwnerRules.ValidLogin("Владелец-1_2") &&
              SiteOwnerRules.ValidLogin("用户123") &&
              SiteOwnerRules.ValidLogin(new string('a', 64)) &&
              SiteOwnerRules.LoginCharacterCount("владелец") == 8 &&
              SiteOwnerRules.LoginCharacterCount("😀😀😀") == 3 &&
              !SiteOwnerRules.ValidLogin("ab") &&
              !SiteOwnerRules.ValidLogin("bad login") &&
              !SiteOwnerRules.ValidLogin("owner😀") &&
              !SiteOwnerRules.ValidLogin("owner!") &&
              !SiteOwnerRules.ValidLogin("😀😀😀") &&
              !SiteOwnerRules.ValidLogin(new string('a', 65)) &&
              SiteOwnerRules.LoginError("bad login")!.Contains("Логин может содержать") &&
              SiteOwnerRules.LoginError("ab") == "Логин: от 3 до 64 символов." &&
              SiteOwnerRules.LoginError("😀😀😀")!.Contains("Логин может содержать"),
            "MIGA-11 N6: unified owner login contract (Unicode letters/digits + _.-, 3–64 characters, no emoji/spaces)");
        Check(SiteOwnerRules.PasswordByteCount("парольпароль") == 24 &&
              SiteOwnerRules.ValidPassword("парольпароль"), "password length is measured in UTF-8 bytes");
        Check(!SiteOwnerRules.ValidPassword("12345") && !SiteOwnerRules.ValidPassword(new string('a', 73)) &&
              SiteOwnerRules.ValidPassword(new string('a', 12)) && SiteOwnerRules.ValidPassword(new string('a', 72)),
            "password 12–72 byte limits");
        using (var taken = System.Text.Json.JsonDocument.Parse("""{"ok":true,"state":"taken","available":false}"""))
        using (var available = System.Text.Json.JsonDocument.Parse("""{"ok":true,"state":"available","available":true}"""))
        using (var invalid = System.Text.Json.JsonDocument.Parse("""{"ok":true,"state":"invalid","available":false}"""))
        {
            Check(SiteOwnerRules.ParseAvailability(taken.RootElement) == OwnerLoginState.Taken &&
                  SiteOwnerRules.ParseAvailability(available.RootElement) == OwnerLoginState.Available &&
                  SiteOwnerRules.ParseAvailability(invalid.RootElement) == OwnerLoginState.Invalid,
                "owner availability states");
        }

        CheckOwnerDialogValidation();
    }

    private static void CheckOwnerDialogValidation()
    {
        var checkedLogins = new List<string>();
        var dialog = new SiteOwnerDialog(Origin, "Создать сайт", (login, _) =>
        {
            checkedLogins.Add(login);
            return Task.FromResult(login == "taken-login" ? OwnerLoginState.Taken : OwnerLoginState.Available);
        });
        var login = (TextBox)typeof(SiteOwnerDialog).GetField("_login", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
        var password = (PasswordBox)typeof(SiteOwnerDialog).GetField("_password", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
        var passwordShown = (TextBox)typeof(SiteOwnerDialog).GetField("_passwordShown", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
        var loginError = (TextBlock)typeof(SiteOwnerDialog).GetField("_loginError", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
        var passwordError = (TextBlock)typeof(SiteOwnerDialog).GetField("_passwordError", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
        var submit = (Button)typeof(SiteOwnerDialog).GetField("_submit", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
        var show = (Button)typeof(SiteOwnerDialog).GetField("_show", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
        Check(SiteOwnerRules.ValidLogin(login.Text) && SiteOwnerRules.ValidPassword(password.Password) &&
              password.Password.Length == 32, "first owner dialog defaults");
        login.Text = "bad login";
        password.Password = "12345";
        submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(loginError.Text.Contains("Логин может содержать") && passwordError.Text.Contains("12 до 72 байт") &&
              checkedLogins.Count == 0, "first owner dialog local validation");
        var generated = password.Password;
        password.Password = "";
        dialog.Close();
        _ = passwordShown;
        _ = generated;
    }

    internal static async Task CheckSiteWindowAsync(string? output = null)
    {
        if (output != null) Directory.CreateDirectory(output);
        void Capture(Window window, string name)
        {
            if (output == null) return;
            window.UpdateLayout();
            var root = (FrameworkElement)window.Content;
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth),
                (int)Math.Ceiling(root.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(root);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, name + ".png"));
            png.Save(file);
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static string Modern(string data) => data.Replace("\"site_setup_v2\":true", "\"site_setup_v2\":true,\"release_only_supported\":true");
        foreach (var scenario in new[] { "both", "release", "site", "current", "empty", "old", "unknown", "blocked", "folder", "newer", "first", "switch-github", "switch-folder" })
        {
            var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
            var fake = (SiteSsh)ssh;
            var status = Modern(InitialStatus);
            fake.CustomStatus = scenario switch
            {
                "switch-github" or "switch-folder" => status.Replace("3.4.0","3.5.0")
                    .Replace("\"source\":\"github\"", $"\"source\":\"{scenario[7..]}\",\"source_channel\":\"stable\""),
                "old" => InitialStatus,
                "empty" => Modern(NewSiteStatus),
                "unknown" => status.Replace("3.4.0","?"),
                "blocked" => OldModuleStatus,
                "folder" => Modern(FolderAfterPublish),
                "newer" => status.Replace("3.4.0","3.6.0"),
                "current" or "release" => status.Replace("3.4.0","3.5.0"),
                "first" => status.Replace("\"release\":\"1.4.2\",",""),
                _ => status
            };
            fake.UpdateCheckResponse = scenario switch
            {
                "switch-github" or "switch-folder" => """{"ok":true,"origin":"https://mirror.example.org","channel":"stable","state":"not_published","published":null,"latest":{"release":"1.4.4","channel":"stable","manifest_sha256":"bbbb"}}""",
                "current" or "site" => UpToDate142,
                "first" => """{"ok":true,"origin":"https://mirror.example.org","channel":"qa","state":"not_published","latest":{"release":"1.4.4-qa","manifest_sha256":"bbbb"}}""",
                _ => UpdateAvailable
            };
            var site = new DownloadSiteWindow(ssh, "Демо", "example.org", Origin, () => new Version(3,5,0), (_,_) => Task.CompletedTask)
            { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000 };
            T F<T>(string name) => Field<T>(site, name);
            async Task Ready()
            {
                await site.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                for (var i=0; i<500 && F<bool>("_busy"); i++) await Task.Delay(10);
                Check(!F<bool>("_busy"), scenario + " busy");
                await site.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            site.Show();
            await Ready();
            var release = F<DownloadSiteWindow.Banner>("_releaseHome");
            var portal = F<DownloadSiteWindow.Banner>("_siteHome");
            var auto = scenario is not ("empty" or "old" or "folder" or "blocked" or "switch-folder");
            Check(fake.UpdateCheckCalls == (auto ? 1 : 0) && fake.SiteUpdateCalls == 0, scenario + " opening");
            Check(portal.Action.IsVisible == (scenario is "both" or "site" or "old" or "first" or "folder"), scenario + " site visibility");
            Check(release.Action.IsVisible == (auto && scenario is not ("site" or "current")), scenario + " release action " + release.Title.Text);
            Capture(site, scenario);
            Click(F<Button>("_refresh"));
            await Ready();
            Check(fake.UpdateCheckCalls == (auto ? 1 : 0) && fake.SiteUpdateCalls == 0, scenario + " status");
            if (scenario is "switch-github" or "switch-folder")
            {
                var directory = Directory.CreateTempSubdirectory("miga14-switch");
                try
                {
                    foreach (var file in new[] { "MIGA.msi","MIGA.apk","manifest-stable.json" })
                        File.WriteAllText(Path.Combine(directory.FullName,file),"fixture");
                    async Task Probe()
                    {
                        if (scenario == "switch-folder") await site.CheckFolderAsync(directory.FullName);
                        else Click(release.Probe);
                        await Ready();
                        Check(release.Action.IsVisible, "stable candidate");
                    }
                    void Previous(string step)
                    {
                        Check(F<string>("_release") == "1.4.2" && F<string>("_publishedChannel") == "qa" &&
                            F<string>("_sourceChannel") == "stable" && F<TextBlock>("_packages").Text.Contains("MSI 1.4.2") &&
                            F<TextBlock>("_summary").Text.Contains("Канал QA. Для обновлений выбран STABLE.") &&
                            F<string>("_updateUrl") == UpdateUrl, scenario + " " + step);
                        Capture(site,scenario + "-" + step);
                    }
                    await Probe();
                    Previous("available");
                    ConfirmNext(site,"Отмена");
                    Click(release.Action);
                    await Ready();
                    Check(fake.SiteUpdateCalls == 0, "no publication on cancel");
                    Previous("cancel");
                    Click(F<Button>("_toggle"));
                    await Ready();
                    Check(Equals(F<ComboBox>("_channel").SelectedItem,"stable"), "source selector stable");
                    Click(F<Button>("_back"));
                    await Ready();
                    Previous("return");
                    fake.SiteUpdateError = """{"ok":false,"error":"signature_invalid"}""";
                    ConfirmNext(site,"Опубликовать 1.4.4");
                    Click(release.Action);
                    await Ready();
                    Check(fake.SiteUpdateCalls == 1 && release.Title.Text.Contains("подпись"), "failed switch");
                    Previous("error");
                    fake.SiteUpdateError = null;
                    fake.SiteUpdateStatusAfter = fake.CustomStatus!.Replace("\"channel\":\"qa\"", "\"channel\":\"stable\"")
                        .Replace("1.4.2","1.4.4").Replace("/update/qa/","/update/stable/");
                    await Probe();
                    ConfirmNext(site,"Опубликовать 1.4.4");
                    Click(release.Action);
                    await Ready();
                    Check(fake.SiteUpdateCalls == 2 && !fake.LastSiteUpdateCommand!.Contains("--expected-") &&
                        fake.LastSiteUpdateCommand.Contains("--target-manifest-sha256 'bbbb'") &&
                        fake.LastSiteUpdateCommand.Contains("--folder") == (scenario == "switch-folder") &&
                        F<string>("_publishedChannel") == "stable" && F<string>("_release") == "1.4.4" &&
                        F<string>("_updateUrl").Contains("/stable/") && release.Title.Text == "Опубликован 1.4.4", "published stable");
                    Capture(site,scenario + "-success");
                }
                finally { directory.Delete(true); }
            }
            if (scenario == "old")
            {
                fake.MirrorOnlyStatus = Modern(InitialStatus).Replace("3.4.0","3.5.0");
                ConfirmNext(site, "Обновить");
                Click(portal.Action);
                await Ready();
                Check(fake.MirrorOnly && fake.Cleaned && fake.SiteModeCalls == 0 && fake.SiteUpdateCalls == 0 &&
                    fake.Commands.Any(c => c.EndsWith("--mirror-only '3.4.0'")) && fake.UpdateCheckCalls == 1 &&
                    !portal.Action.IsVisible && release.Action.IsVisible, "upgrade old module without release publication");
                Capture(site, "upgraded");
            }
            if (scenario == "site")
            {
                fake.FailMigration = true;
                ConfirmNext(site,"Обновить");
                Click(portal.Action);
                await Ready();
                Check(fake.MirrorOnly && fake.Cleaned && fake.SiteUpdateCalls == 0 && portal.Action.IsVisible &&
                    F<string>("_release") == "1.4.2" && portal.Title.Text.Contains("Ошибка"), "failed migration retains previous publication");
                Capture(site,"migration");
            }
            if (scenario == "folder")
            {
                var directory = Directory.CreateTempSubdirectory("miga14-folder");
                try
                {
                    foreach (var file in new[] { "MIGA.msi","MIGA.apk","manifest.json","MIGA.msp" })
                        File.WriteAllText(Path.Combine(directory.FullName,file),"fixture");
                    fake.UpdateCheckError = """{"ok":false,"error":"folder_signature_mismatch"}""";
                    await site.CheckFolderAsync(directory.FullName);
                    Check(!release.Action.IsVisible && fake.PairCleaned && fake.SiteUpdateCalls == 0, "reject invalid folder signature");
                    fake.UpdateCheckError = null;
                    fake.UpdateCheckResponse = UpdateAvailable.Replace("1.4.2","1.4.3");
                    await site.CheckFolderAsync(directory.FullName);
                    Check(release.Action.IsVisible && fake.PairCleaned, "verified folder");
                    fake.SiteUpdateStatusAfter = Modern(UpdatedStatus).Replace("github\"","folder\"");
                    ConfirmNext(site,"Опубликовать 1.4.4-qa");
                    Click(release.Action);
                    await Ready();
                    Check(fake.SiteUpdateCalls == 1 && fake.PairCleaned && !fake.AttemptedGitHub &&
                        fake.LastSiteUpdateCommand!.Contains("--release-only --folder") &&
                        fake.Commands.Where(c=>c.Contains("site-update-check ")).All(c=>c.Contains("--folder")) &&
                        release.Title.Text == "Опубликован 1.4.4-qa", "verified offline publication");
                }
                finally { directory.Delete(true); }
            }
            if (scenario == "empty")
            {
                Click(F<Button>("_toggle"));
                await Ready();
                ConfirmNext(site,"Отмена");
                Click(F<Button>("_apply"));
                await Ready();
                Check(fake.SiteModeCalls == 0 && fake.Input == null, "cancel setup");
                fake.PortBusy = true;
                ConfirmNext(site,"Применить");
                Click(F<Button>("_apply"));
                await Ready();
                Check(fake.SiteModeCalls == 0 && F<TextBlock>("_operation").Text.Contains("443"), "busy port blocks changes");
                fake.PortBusy = false;
                WhenOwned<SiteOwnerDialog>(site, dialog => Click(Field<Button>(dialog,"_cancel")));
                ConfirmNext(site,"Применить");
                Click(F<Button>("_apply"));
                await Ready();
                Check(fake.SiteModeCalls == 0 && fake.Input == null, "cancel first owner");
                var password = SiteOwnerRules.GeneratePassword();
                WhenOwned<SiteOwnerDialog>(site, dialog =>
                {
                    Field<TextBox>(dialog,"_login").Text = "owner-sentinel";
                    Field<PasswordBox>(dialog,"_password").Password = password;
                    Click(Field<Button>(dialog,"_submit"));
                });
                fake.SiteModeStatusAfter = Modern(InitialStatus).Replace("\"release\":\"1.4.2\",","");
                fake.UpdateCheckError = """{"ok":false,"error":"github_unavailable"}""";
                ConfirmNext(site,"Применить");
                Click(F<Button>("_apply"));
                await Ready();
                Check(fake.SiteModeCalls == 1 && fake.SiteUpdateCalls == 0 && fake.UpdateCheckCalls == 1 &&
                    fake.Login == "owner-sentinel" && fake.Password == password && fake.RequestId.Length == 32 &&
                    fake.Input!.All(b => b == 0) && fake.Commands.Concat(fake.InputActions).All(c => !c.Contains(password)) &&
                    fake.InputActions.Single().Contains("--no-publish --source github") &&
                    fake.Commands.Any(c=>c.Contains("site-owner-check")) && F<StackPanel>("_ownerInfo").IsVisible &&
                    F<TextBox>("_ownerSecret").Text != password, "first owner via stdin retained on failed check");
                Click(F<Button>("_show"));
                Check(F<TextBox>("_ownerSecret").Text == password, "owner secret revealed only on demand");
                Click(F<Button>("_saved"));
                Check(!F<StackPanel>("_ownerInfo").IsVisible && F<TextBox>("_ownerSecret").Text == "", "clear owner");
            }
            if (scenario == "release")
            {
                Click(F<Button>("_toggle"));
                var tabs = F<TabControl>("_tabs");
                site.UpdateLayout();
                var bounds = site.RenderSize;
                var origin = tabs.TranslatePoint(new Point(), site);
                foreach (int index in new[] { 1, 2, 3, 2, 1, 0, 1 })
                {
                    tabs.SelectedIndex = index;
                    site.UpdateLayout();
                    Check(tabs.SelectedIndex == index && site.RenderSize == bounds &&
                        tabs.TranslatePoint(new Point(), site) == origin, "site tab changed layout");
                }
                F<ComboBox>("_releaseSource").SelectedIndex = 1;
                F<ComboBox>("_channel").SelectedIndex = 1;
                ConfirmNext(site,"Сохранить");
                Click(F<Button>("_saveSource"));
                await Ready();
                Check(fake.SiteModeCalls == 0 && fake.SiteUpdateCalls == 0 && fake.UpdateCheckCalls == 1 &&
                    F<bool>("_folderActive") && F<string>("_sourceChannel") == "stable" && F<string>("_publishedChannel") == "qa" && !F<TextBlock>("_dirty").IsVisible,
                    "save folder source and channel without publication");
            }
            if (scenario == "blocked")
            {
                fake.CustomStatus = Modern(InitialStatus).Replace("3.4.0","3.5.0");
                Click(F<Button>("_refresh"));
                await Ready();
                Check(fake.UpdateCheckCalls == 0 && release.Title.Text == "Проверьте обновления" && release.Probe.IsVisible, "restored");
                Capture(site, "restored");
            }
            if (scenario == "current")
            {
                fake.UpdateCheckResponse = UpdateAvailable;
                await Task.Delay(100);
                Check(fake.UpdateCheckCalls == 1, "no background poll");
                Click(release.Probe);
                await Ready();
                Check(release.Action.IsVisible && fake.UpdateCheckCalls == 2, "manual refresh");
                fake.UpdateCheckResponse = UpToDate144;
                Click(release.Action);
                await Ready();
                Check(fake.SiteUpdateCalls == 0 && !release.Action.IsVisible && F<string>("_release") == "1.4.4-qa", "scheduled race");
            }
            if (scenario == "both")
            {
                Click(F<Button>("_toggle"));
                await Ready();
                Capture(site,"settings");
                F<TabControl>("_tabs").SelectedIndex = 1;
                F<ComboBox>("_channel").SelectedIndex = 1;
                await Ready();
                Check(F<TextBlock>("_dirty").IsVisible, "dirty channel");
                F<ComboBox>("_channel").Focus();
                Capture(site,"draft");
                WhenOwned<Window>(site, dialog =>
                {
                    Capture(dialog,"exit");
                    Click(Buttons(dialog.Content).First(b => Equals(b.Content,"Остаться")));
                });
                Click(F<Button>("_back"));
                Check(F<TextBlock>("_dirty").IsVisible, "stay");
                ConfirmNext(site, "Отказаться от изменений");
                Click(F<Button>("_back"));
                await Ready();
                Check(Equals(F<ComboBox>("_channel").SelectedItem,"qa"), "discard");
                ConfirmNext(site, "Отмена");
                Click(release.Action);
                await Ready();
                Check(fake.SiteUpdateCalls == 0 && fake.UpdateCheckCalls == 2, "fresh check and cancel");
                fake.UpdateCheckResponse = UpdateAvailable146;
                Click(release.Action);
                await Ready();
                Check(fake.SiteUpdateCalls == 0 && Equals(release.Action.Content,"Опубликовать 1.4.6-qa"), "target changed");
                fake.UpdateCheckResponse = UpdateAvailable;
                fake.UpdateCheckError = """{"ok":false,"error":"github_unavailable"}""";
                Click(release.Probe);
                await Ready();
                Check(!release.Action.IsVisible && release.Title.Text.Contains("GitHub"), "network failure");
                Capture(site,"network");
                fake.UpdateCheckError = null;
                Click(release.Probe);
                await Ready();
                fake.SiteUpdateError = """{"ok":false,"error":"signature_invalid"}""";
                ConfirmNext(site, "Опубликовать 1.4.4-qa");
                Click(release.Action);
                await Ready();
                Check(release.Title.Text.Contains("подпись") && F<string>("_release") == "1.4.2", "signature failure");
                Capture(site,"signature");
                fake.SiteUpdateError = null;
                fake.SiteUpdateStatusAfter = Modern(UpdatedStatus);
                Click(release.Probe);
                await Ready();
                ConfirmNext(site, "Опубликовать 1.4.4-qa");
                Click(release.Action);
                await Ready();
                Check(fake.SiteUpdateCalls == 2 && fake.LastSiteUpdateCommand!.Contains("--release-only") &&
                    fake.LastSiteUpdateCommand.Contains("--expected-release '1.4.2' --expected-manifest-sha256 'aaaa' --target-manifest-sha256 'bbbb'") &&
                    release.Title.Text == "Опубликован 1.4.4-qa" && portal.Action.IsVisible && fake.SiteModeCalls == 0, "release-only");
                Capture(site,"published");
                ConfirmNext(site, "Отмена");
                Click(portal.Action);
                await Ready();
                Check(portal.Action.IsVisible && fake.SiteModeCalls == 0, "cancel upgrade");
            }
            site.Close();
            Console.WriteLine("PASS site " + scenario);
        }
        await CheckEmbeddedAsync();
        await CheckOwnerFlowAsync();
        await CheckPortalStateFailedMessageAsync();

        async Task CheckEmbeddedAsync()
        {
            using var panel = new MIGA_Agent.AdminPanel(DispatchProxy.Create<IDialogService, TestDialogs>(), _ => Task.FromResult(false));
            var host = new Window
            {
                Content = panel, Width = 810, Height = 760, WindowStyle = WindowStyle.None,
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -12000, Top = -12000
            };
            var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
            var fake = (SiteSsh)ssh;
            static string Demo(string json) => json.Replace("1.4.2", "1.4.7").Replace("\"qa\"", "\"stable\"").Replace("/qa/", "/stable/")
                .Replace("\"sequence\":36", "\"sequence\":7");
            fake.CustomStatus = Demo(Modern(InitialStatus)).Replace("3.4.0", "3.5.0")
                .Replace("\"site_mode\":\"full\"", "\"site_mode\":\"light\",\"sequence\":7");
            fake.UpdateCheckResponse = Demo(UpToDate142);
            var site = new DownloadSiteWindow(ssh, "Север", "example.org", Origin, () => new Version(3,5,0));
            T F<T>(string name) => Field<T>(site, name);
            bool current = true;
            var page = (FrameworkElement)site.Content;
            var section = (ContentControl)panel.FindName("SectionHost");
            host.Show();
            try
            {
                site.PrepareEmbedded(host, () => current && ReferenceEquals(section.Content, page));
                var show = typeof(MIGA_Agent.AdminPanel).GetMethod("HostSectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var closed = (Task)show.Invoke(panel, new object?[] { site, null })!;
                await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                for (int i = 0; i < 500 && F<bool>("_busy"); i++) await Task.Delay(10);
                Check(!site.IsVisible && page.IsVisible && Window.GetWindow(page) == host && F<bool>("_verified") &&
                    fake.StatusCalls == 1 && fake.UpdateCheckCalls == 1, "embedded site initialization");
                Capture(host, "embedded-site");
                section.Content = null;
                await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                section.Content = page;
                await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Check(fake.StatusCalls == 1 && fake.UpdateCheckCalls == 1, "embedded site reloaded on navigation");
                Click(F<Button>("_toggle"));
                await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Capture(host, "embedded-settings");
                var tabs = F<TabControl>("_tabs");
                foreach (var (index, label) in new[] { (1, "updates"), (2, "owner"), (3, "advanced") })
                {
                    tabs.SelectedIndex = index;
                    await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Capture(host, "embedded-" + label);
                }
                Check(F<Button>("_cleanCache").IsEnabled && !F<Button>("_uploadFiles").IsEnabled, "advanced actions");
                ConfirmNext(host, "Очистить");
                Click(F<Button>("_cleanCache"));
                await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Check(fake.Commands.Count(c => c.EndsWith("gc --json")) == 1, "cache cleanup command");
                tabs.SelectedIndex = 0;
                var channel = F<ComboBox>("_channel");
                channel.SelectedIndex = channel.SelectedIndex == 0 ? 1 : 0;
                ConfirmNext(host, "Остаться");
                Check(!panel.CloseSection() && !closed.IsCompleted && F<TextBlock>("_dirty").IsVisible,
                    "embedded site discarded edits on cancelled close");
                ConfirmNext(host, "Отказаться от изменений");
                Click(F<Button>("_back"));
                Check(F<StackPanel>("_simple").IsVisible, "embedded site did not return to overview");
                current = false;
                Click(F<Button>("_refresh"));
                Check(fake.StatusCalls == 1 && F<TextBlock>("_operation").Text.Contains("Подключение к VPS изменилось"),
                    "embedded site used stale context");
                Check(panel.NavigateBack(), "embedded site navigation");
                await closed.WaitAsync(TimeSpan.FromSeconds(3));
                Check(!host.OwnedWindows.Cast<Window>().Any() && host.IsVisible, "embedded site closed the host");
                Console.WriteLine("PASS embedded download site");
            }
            finally { host.Close(); }
        }
        await CheckCanceledCloseAsync();
    }

    private static async Task CheckOwnerFlowAsync()
    {
        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var fake = (SiteSsh)ssh;
        fake.CustomStatus = InitialStatus;
        var site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin) { ShowActivated = false };
        T F<T>(string name) => (T)typeof(DownloadSiteWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(site)!;
        void Click(string name) => F<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task WaitFor(Func<bool> condition, string message)
        {
            for (var i = 0; i < 2000; i++)
            {
                if (condition()) return;
                await Task.Delay(10);
            }
            throw new Exception(message);
        }
        site.MaxHeight = 760;
        site.Show();
        await WaitFor(() => F<StackPanel>("_ownerInfo").Visibility == Visibility.Collapsed &&
                             F<TextBox>("_state").Text.Contains("1.4.2"), "status before owner reset");
        fake.OwnerLogin = "owner-sentinel";
        fake.LoseReply = false;
        var oldPassword = fake.Password;
        ConfirmNext(site, "Получить доступ");
        Click("_access");
        await WaitFor(() => F<StackPanel>("_ownerInfo").IsVisible, "owner reset shows password");
        Check(fake.Password != oldPassword && fake.Password.Length >= 32 &&
              F<TextBox>("_ownerLogin").Text == "owner-sentinel" &&
              F<TextBox>("_ownerLoginUrl").Text == Origin + "/?p=login",
            "MIGA-11 §2.2: owner reset shows a new password");
        Click("_show");
        Check(F<TextBox>("_ownerSecret").Text == fake.Password, "reset password reveal");
        Click("_saved");
        fake.LoseReply = true;
        ConfirmNext(site, "Получить доступ");
        Click("_access");
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Операция не подтверждена") ||
                             F<TextBlock>("_operation").Text.Contains("Ожидание"), "lost reset reply");
        Check(F<StackPanel>("_ownerInfo").Visibility == Visibility.Collapsed,
            "MIGA-11 §2.2: unconfirmed reset password is not shown");
        fake.LoseReply = false;
        var requestId = fake.RequestId;
        fake.CustomStatus = InitialStatus.Replace("{", "{\"owner_request_id\":\"" + requestId + "\",");
        Click("_refresh");
        await WaitFor(() => F<StackPanel>("_ownerInfo").IsVisible, "owner recovered by request id");
        Click("_show");
        Check(F<TextBox>("_ownerSecret").Text == fake.Password,
            "MIGA-11 §2.2: owner password recovered by owner_request_id");
        Click("_saved");
        site.Close();
    }

    private static async Task CheckPortalStateFailedMessageAsync()
    {
        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var fake = (SiteSsh)ssh;
        fake.CustomStatus = InitialStatus;
        fake.UpdateCheckResponse = UpToDate142;
        fake.DisableError = """{"ok":false,"error":"portal_state_failed"}""";
        var site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin) { ShowActivated = false };
        T F<T>(string name) =>
            (T)typeof(DownloadSiteWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(site)!;
        async Task WaitFor(Func<bool> condition, string message)
        {
            for (var i = 0; i < 2000; i++)
            {
                if (condition()) return;
                await Task.Delay(10);
            }
            throw new Exception(message);
        }
        site.MaxHeight = 760;
        site.Show();
        await WaitFor(() => F<bool>("_verified") && !F<bool>("_busy"), "portal_state_failed window ready");
        const string expected =
            "Изменение сайта отменено: не удалось сохранить состояние или страницу сайта. " +
            "Проверьте свободное место на диске и журнал VPS.";
        ConfirmNext(site, "Отключить");
        F<Button>("_disable").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitFor(() => F<TextBlock>("_operation").Text == expected,
            "portal_state_failed mapped message");
        Check(F<TextBlock>("_operation").Text != "Операция не подтверждена. Проверьте SSH, комплект Linux и журнал сайта." &&
              F<TextBlock>("_operation").Text.Contains("свободное место"),
            "MIGA-11 O2: portal_state_failed shows the specific understandable message, not the generic fallback");
        site.Close();
        Console.WriteLine("Site errors: portal_state_failed shows the specific understandable message");
    }

    private static async Task CheckCanceledCloseAsync()
    {
        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        ((SiteSsh)ssh).CustomStatus = InitialStatus;
        var dialog = new DownloadSiteWindow(ssh, "Test", "example.org", Origin)
            { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        var attempts = 0;
        bool testing = true;
        dialog.Closing += (_, e) =>
        {
            if (testing) { attempts++; e.Cancel = true; }
        };
        dialog.ContentRendered += async (_, _) =>
        {
            try
            {
                for (int i = 0; i < 200 && Field<bool>(dialog, "_busy"); i++) await Task.Delay(10);
                var cancel = (Button)typeof(DownloadSiteWindow).GetField("_cancel", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
                var close = ((Panel)cancel.Parent).Children.OfType<Button>().Single(b => Equals(b.Content, "Закрыть"));
                typeof(Button).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(close, null);
            }
            finally { testing = false; dialog.Close(); }
        };
        dialog.ShowDialog();
        if (attempts != 1) throw new Exception($"One click produced {attempts} close attempts");
        Console.WriteLine("Download site: cancelled close requested once");
        await Task.CompletedTask;
    }

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private static void WhenOwned<T>(Window owner, Action<T> action) where T : Window
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            var dialog = owner.OwnedWindows.OfType<T>().FirstOrDefault();
            if (dialog != null)
            {
                timer.Stop();
                action(dialog);
            }
            else if (DateTime.UtcNow > deadline)
            {
                timer.Stop();
            }
        };
        timer.Start();
    }

    private static void ConfirmNext(Window owner, string expected, Action? seen = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            foreach (var prompt in owner.OwnedWindows.OfType<Window>())
            {
                var button = Buttons(prompt.Content).FirstOrDefault(candidate => Equals(candidate.Content, expected));
                if (button == null) continue;
                timer.Stop();
                seen?.Invoke();
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return;
            }
            if (DateTime.UtcNow > deadline) timer.Stop();
        };
        timer.Start();
    }

    private static IEnumerable<Button> Buttons(object? root)
    {
        switch (root)
        {
            case Button button:
                yield return button;
                yield break;
            case Panel panel:
                foreach (var child in panel.Children.OfType<object>())
                    foreach (var found in Buttons(child)) yield return found;
                break;
            case Border border:
                foreach (var found in Buttons(border.Child)) yield return found;
                break;
            case ContentControl control when control.Content is not string:
                foreach (var found in Buttons(control.Content)) yield return found;
                break;
        }
    }

    private static IEnumerable<TextBox> TextBoxes(object? root)
    {
        switch (root)
        {
            case TextBox box:
                yield return box;
                yield break;
            case Panel panel:
                foreach (var child in panel.Children.OfType<object>())
                    foreach (var found in TextBoxes(child)) yield return found;
                break;
            case Border border:
                foreach (var found in TextBoxes(border.Child)) yield return found;
                break;
            case ContentControl control when control.Content is not string:
                foreach (var found in TextBoxes(control.Content)) yield return found;
                break;
        }
    }

    private static IEnumerable<TextBlock> TextBlocks(object? root)
    {
        switch (root)
        {
            case TextBlock block:
                yield return block;
                yield break;
            case Panel panel:
                foreach (var child in panel.Children.OfType<object>())
                    foreach (var found in TextBlocks(child)) yield return found;
                break;
            case Border border:
                foreach (var found in TextBlocks(border.Child)) yield return found;
                break;
            case ContentControl control when control.Content is not string:
                foreach (var found in TextBlocks(control.Content)) yield return found;
                break;
        }
    }

    public class SiteSsh : DispatchProxy
    {
        public string Login { get; private set; } = "";
        public string Password { get; private set; } = "";
        public byte[]? Input { get; private set; }
        public bool LoseReply { get; set; }
        public string RequestId { get; private set; } = "";
        private string? _stage;
        private readonly List<string> _uploads = new();
        public bool PairApplied { get; private set; }
        public bool PairCleaned { get; private set; }
        public bool FailMigration { get; set; }
        public bool MirrorOnly { get; set; }
        public bool Cleaned { get; set; }
        public bool PortBusy { get; set; }
        public bool Scheduled { get; private set; }
        public bool AttemptedGitHub { get; private set; }
        public bool OwnerRequired { get; set; } = true;
        public bool FailGitHubPublication { get; set; } = true;
        public bool FolderSignatureAvailable { get; set; } = true;
        public string? DisableError { get; set; }
        public bool EmptySiteMode { get; set; }
        public bool SiteModePublished { get; set; }
        public bool SiteModeChannelIgnored { get; set; }
        public string? LastSiteModeInput { get; private set; }
        public string? CustomStatus { get; set; }
        public string? MirrorOnlyStatus { get; set; }
        public string? SiteModeStatusAfter { get; set; }
        public string? FolderPublishStatus { get; set; } = FolderAfterPublish;
        public string? UpdateCheckResponse { get; set; }
        public string? UpdateCheckError { get; set; }
        public string? SiteUpdateError { get; set; }
        public string? SiteUpdateRelease { get; set; }
        public string? SiteUpdateStatusAfter { get; set; }
        public string? UpdateCheckAfterSiteUpdate { get; set; }
        public string? OwnerCheckResponse { get; set; }
        public string OwnerLogin { get; set; } = "owner";
        public string ReleaseCheckVersion { get; set; } = "1.4.2";
        public int StatusCalls { get; private set; }
        public int SiteModeCalls { get; private set; }
        public int SiteUpdateCalls { get; private set; }
        public int UpdateCheckCalls { get; private set; }
        public string? LastSiteUpdateCommand { get; private set; }
        public List<string> Commands { get; } = new();
        public List<string> InputActions { get; } = new();

        public void ClearOwner()
        {
            Login = "";
            Password = "";
            RequestId = "";
            Input = null;
        }

        private static string? StatusText(string? status, string name)
        {
            if (string.IsNullOrWhiteSpace(status)) return null;
            try
            {
                using var document = JsonDocument.Parse(status);
                return document.RootElement.TryGetProperty(name, out var value) &&
                       value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            }
            catch (JsonException) { return null; }
        }

        private static bool StatusFlag(string? status, string name)
        {
            if (string.IsNullOrWhiteSpace(status)) return false;
            try
            {
                using var document = JsonDocument.Parse(status);
                return document.RootElement.TryGetProperty(name, out var value) &&
                       value.ValueKind == JsonValueKind.True;
            }
            catch (JsonException) { return false; }
        }

        private static string UpdateStatus(string? status, Action<JsonObject> edit)
        {
            if (string.IsNullOrWhiteSpace(status)) return InitialStatus;
            if (JsonNode.Parse(status) is not JsonObject node) return status;
            edit(node);
            return node.ToJsonString();
        }

        private static string? OptionValue(string action, string option)
        {
            var marker = option + " ";
            var index = action.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0) return null;
            var rest = action[(index + marker.Length)..];
            if (rest.StartsWith("'", StringComparison.Ordinal))
            {
                var end = rest.IndexOf('\'', 1);
                return end < 0 ? rest[1..] : rest[1..end];
            }
            var space = rest.IndexOf(' ');
            return space < 0 ? rest : rest[..space];
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(ISshManager.UploadFileAsync) && args is [string _, string destination])
            {
                _uploads.Add(destination);
                return Task.CompletedTask;
            }
            if (method?.Name == nameof(ISshManager.UploadFileAsync) && args is [Stream _, string remote] &&
                remote.EndsWith("/miga-server-linux-x86_64.tar.gz")) return Task.CompletedTask;
            if (method?.Name == nameof(ISshManager.ExecuteCheckedAsync) && args is [string setup, _])
            {
                Commands.Add(setup);
                if (setup.StartsWith("mkdir -m 700 -p -- /var/lib/miga-mirror/staging/")) _stage = setup.Split(' ').Last();
                else if (_stage != null && setup.EndsWith($"rmdir -- {_stage}")) PairCleaned = true;
                else if (setup.Contains("bash install-admin.sh --mirror-only"))
                {
                    MirrorOnly = true;
                    if (FailMigration) throw new IOException("migration failed");
                    if (MirrorOnlyStatus != null) CustomStatus = MirrorOnlyStatus;
                }
                else if (setup.StartsWith("rm -rf -- /usr/local/.miga-package-")) Cleaned = true;
                else if (!setup.StartsWith("mkdir -m 700 /usr/local/.miga-package-") && !setup.Contains("sha256sum -c SHA256SUMS") &&
                         !setup.Contains("bash install-admin.sh "))
                    throw new Exception("unexpected module upgrade command: " + setup);
                return Task.FromResult("");
            }
            if (method?.Name == nameof(ISshManager.ExecuteWithInputAsync) &&
                args is [string action, byte[] input, TimeSpan _, CancellationToken _])
            {
                InputActions.Add(action);
                Input = input;
                using var json = System.Text.Json.JsonDocument.Parse(input);
                var root = json.RootElement;
                var hasLogin = root.TryGetProperty("login", out var loginElement) && loginElement.ValueKind == System.Text.Json.JsonValueKind.String;
                var hasPassword = root.TryGetProperty("password", out var passwordElement) && passwordElement.ValueKind == System.Text.Json.JsonValueKind.String;
                if (hasLogin) Login = loginElement.GetString()!;
                if (hasPassword) Password = passwordElement.GetString()!;
                var id = root.TryGetProperty("owner_request_id", out var idElement) && idElement.ValueKind == System.Text.Json.JsonValueKind.String
                    ? idElement.GetString() ?? "" : "";
                if (hasLogin || hasPassword)
                {
                    if (id.Length != 32 || !id.All(char.IsAsciiHexDigit) || action.Contains(Password, StringComparison.Ordinal) ||
                        action.Contains(Login, StringComparison.Ordinal))
                        throw new Exception("invalid owner transfer");
                    RequestId = id;
                }
                if (action.EndsWith("site-owner --reset --json"))
                {
                    if (LoseReply) throw new IOException("connection closed");
                    OwnerLogin = Login;
                    return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { ok = true, owner_reset = true, login = Login }));
                }
                if (!action.Contains("site-mode"))
                    throw new Exception("wrong site mode");
                SiteModeCalls++;
                var mode = action.Contains("--mode full") ? "full" : "light";
                if (action.Contains("--no-publish"))
                {
                    CustomStatus = SiteModeStatusAfter ?? CustomStatus;
                    return Task.FromResult(JsonSerializer.Serialize(new { ok = true, mode, owner_created = hasLogin }));
                }
                var actionChannel = OptionValue(action, "--channel");
                var oldStatus = CustomStatus;
                var oldConfigured = StatusFlag(oldStatus, "configured");
                var oldOrigin = StatusText(oldStatus, "origin");
                var oldLegacy = StatusFlag(oldStatus, "legacy_site");
                var oldChannel = StatusText(oldStatus, "channel");
                var oldRelease = StatusText(oldStatus, "release");
                var actionOrigin = OptionValue(action, "--origin") ?? oldOrigin ?? Origin;
                var hasFolder = action.Contains("--folder ");
                var managed = oldConfigured && !string.IsNullOrEmpty(oldOrigin) && !oldLegacy;
                if (hasFolder && !string.IsNullOrEmpty(actionChannel) && !managed)
                {
                    // sync_locked(github=True) with --folder still verifies the MSI/APK pair
                    // against a signed GitHub release manifest.
                    if (FailGitHubPublication)
                        throw new SshCommandFailure("""{"ok":false,"error":"github_unavailable"}""", 1);
                    if (!FolderSignatureAvailable)
                        throw new SshCommandFailure("""{"ok":false,"error":"folder_signature_mismatch"}""", 1);
                }
                string? baseAfter = SiteModeStatusAfter ?? oldStatus;
                if (hasFolder && _stage != null && action.Contains($"--folder '{_stage}'") &&
                    _uploads.SequenceEqual(new[] { _stage + "/MIGA.msi", _stage + "/MIGA.apk" }))
                {
                    PairApplied = true;
                    if (SiteModeStatusAfter == null && FolderPublishStatus != null)
                        baseAfter = FolderPublishStatus;
                }
                if (managed)
                {
                    // The real server keeps the channel/release of a configured managed site and
                    // ignores site-mode --channel (no publication).
                    SiteModePublished = false;
                    if (!string.IsNullOrEmpty(actionChannel) && actionChannel != oldChannel)
                        SiteModeChannelIgnored = true;
                    CustomStatus = UpdateStatus(baseAfter, node =>
                    {
                        if (oldChannel != null) node["channel"] = oldChannel;
                        if (oldRelease != null) node["release"] = oldRelease;
                    });
                }
                else if (!string.IsNullOrEmpty(actionChannel))
                {
                    // New or legacy site with a channel: site-mode runs sync_locked(github=True)
                    // and publishes a signed release.
                    SiteModePublished = true;
                    CustomStatus = UpdateStatus(baseAfter, node =>
                    {
                        node["configured"] = true;
                        node["enabled"] = true;
                        node["site_mode"] = mode;
                        node["origin"] = actionOrigin;
                        node["channel"] = actionChannel;
                        node["source"] = hasFolder ? "folder" : "github";
                        var release = node["release"]?.GetValue<string>();
                        if (string.IsNullOrEmpty(release)) node["release"] = ReleaseCheckVersion;
                        if (node["site_update_supported"] == null) node["site_update_supported"] = true;
                        if (node["module_revision"] == null) node["module_revision"] = "3.4.0";
                        if (mode == "full")
                        {
                            if (node["portal_schema"] == null) node["portal_schema"] = 7;
                            if (node["portal_schema_required"] == null) node["portal_schema_required"] = 7;
                            if (node["site_url"] == null) node["site_url"] = actionOrigin.TrimEnd('/') + "/";
                            if (node["login_url"] == null) node["login_url"] = actionOrigin.TrimEnd('/') + "/?p=login";
                            if (node["download_url"] == null) node["download_url"] = actionOrigin.TrimEnd('/') + "/?p=download";
                        }
                        else
                        {
                            if (node["site_url"] == null) node["site_url"] = actionOrigin.TrimEnd('/') + "/miga/";
                            node["login_url"] = null;
                            if (node["download_url"] == null) node["download_url"] = actionOrigin.TrimEnd('/') + "/miga/";
                        }
                        if (node["https"] == null)
                            node["https"] = new JsonObject { ["state"] = "working", ["not_after"] = "2027-02-10" };
                    });
                }
                else
                {
                    SiteModePublished = false;
                    CustomStatus = baseAfter ?? oldStatus;
                }
                if (!hasLogin && !hasPassword)
                {
                    EmptySiteMode = true;
                    LastSiteModeInput = "empty";
                    if (LoseReply) throw new IOException("connection closed");
                    return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { ok = true, mode }));
                }
                LastSiteModeInput = "owner";
                if (LoseReply) throw new IOException("connection closed");
                return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { ok = true, mode, owner_created = true }));
            }
            if (method?.Name != nameof(ISshManager.ExecuteCheckedAsync) ||
                args is not [string command, TimeSpan _, Func<string, CancellationToken, Task> onLine, CancellationToken token])
                throw new Exception("unexpected SSH operation");
            Commands.Add(command);
            if (command.EndsWith("site-preflight --mode full --origin 'https://mirror.example.org' --json"))
                return Task.FromResult(PortBusy
                    ? """{"ok":true,"ready":false,"checks":{"listeners":{"443":"apache2"}},"errors":["port_443_busy"]}"""
                    : System.Text.Json.JsonSerializer.Serialize(new { ok = true, ready = true, checks = new { }, owner_required = OwnerRequired }));
            if (command.EndsWith("site-preflight --mode light --origin 'https://mirror.example.org' --json"))
                return Task.FromResult("""{"ok":true,"ready":true,"checks":{},"owner_required":false}""");
            if (command.Contains("site-source --source folder --channel stable"))
            {
                CustomStatus = CustomStatus!.Replace("\"source\":\"github\"","\"source\":\"folder\",\"source_channel\":\"stable\"");
                return Task.FromResult("""{"ok":true}""");
            }
            if (command.EndsWith(" disable"))
            {
                if (DisableError != null) throw new SshCommandFailure(DisableError, 1);
                return Task.FromResult("""{"ok":true}""");
            }
            if (command.Contains("site-update-check --origin 'https://mirror.example.org'"))
            {
                UpdateCheckCalls++;
                if (UpdateCheckError != null) throw new SshCommandFailure(UpdateCheckError, 1);
                return Task.FromResult(UpdateCheckResponse ?? UpToDate142);
            }
            if (command.Contains("site-update --origin 'https://mirror.example.org' --channel "))
            {
                SiteUpdateCalls++;
                LastSiteUpdateCommand = command;
                if (SiteUpdateError != null) throw new SshCommandFailure(SiteUpdateError, 1);
                if (SiteUpdateStatusAfter != null) CustomStatus = SiteUpdateStatusAfter;
                if (UpdateCheckAfterSiteUpdate != null) UpdateCheckResponse = UpdateCheckAfterSiteUpdate;
                return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new
                {
                    ok = true,
                    release = SiteUpdateRelease ?? "1.4.4-qa",
                    previous_release = "1.4.2",
                    up_to_date = false,
                }));
            }
            if (command.Contains("site-owner-check --origin 'https://mirror.example.org' --login "))
                return Task.FromResult(OwnerCheckResponse ?? """{"ok":true,"state":"available","available":true}""");
            if (command.Contains("site-remove --origin 'https://mirror.example.org' --json"))
                return Task.FromResult("""{"ok":true,"archive":"/var/backups/miga-site.tar.gz"}""");
            if (command.EndsWith("gc --json"))
                return Task.FromResult("""{"ok":true,"removed":["old"]}""");
            if (command.EndsWith("site-owner --json"))
                return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { ok = true, login = OwnerLogin }));
            if (command.Contains("github --origin") && command.EndsWith("--check-only --json"))
                return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { ok = true, release = ReleaseCheckVersion }));
            if (command.Contains("github --origin") && command.EndsWith(" --json"))
            {
                AttemptedGitHub = true;
                // sync_locked(github=True) always verifies against a signed GitHub release,
                // even when --folder supplies the MSI/APK pair locally.
                if (FailGitHubPublication)
                    return Task.FromResult("""{"ok":false,"error":"github_unavailable"}""");
                if (command.Contains("--folder ") && !FolderSignatureAvailable)
                    return Task.FromResult("""{"ok":false,"error":"folder_signature_mismatch"}""");
                return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { ok = true, release = ReleaseCheckVersion }));
            }
            if (command.Contains("github --scheduled --json"))
            {
                Scheduled = true;
                return Task.FromResult("""{"ok":true,"up_to_date":true,"release":"1.4.2"}""");
            }
            if (command.EndsWith(" status"))
            {
                StatusCalls++;
                return Task.FromResult(CustomStatus ?? InitialStatus);
            }
            throw new Exception("unexpected SSH command: " + command);
        }
    }
}
