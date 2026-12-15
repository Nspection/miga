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
        void Click(string name) => F<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (F<StackPanel>("_advanced").Visibility != Visibility.Collapsed ||
            F<TextBox>("_siteOrigin").Text != "https://example.org")
            throw new Exception("simple mode or inferred address is missing");
        Click("_toggle");
        if (F<StackPanel>("_simple").Visibility != Visibility.Collapsed)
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

        CheckUpdateTexts();
        CheckOwnerDialogValidation();
    }

    private static void CheckUpdateTexts()
    {
        using var update = System.Text.Json.JsonDocument.Parse(UpdateAvailable);
        var check = SiteUpdateCheck.Parse(update.RootElement);
        var banner = SiteUpdateTexts.Describe(check, "1.4.2", "qa", true);
        Check(banner.Title == "Сайт устарел: опубликована 1.4.2, доступна 1.4.4-qa" &&
              banner.Action == SiteBannerAction.UpdateSite && banner.ActionText == "Обновить сайт" &&
              banner.ActionSub == "1.4.4-qa · канал qa",
            "MIGA-11 §2.8: update available banner");
        Check(SiteUpdateTexts.Describe(check, "1.4.2", "qa", false).Text.Contains("Сайт отключён: обновление сохранит отключённое состояние"),
            "disabled site update warning");

        using var actualDoc = System.Text.Json.JsonDocument.Parse(UpToDate144);
        var actual = SiteUpdateTexts.Describe(SiteUpdateCheck.Parse(actualDoc.RootElement), "1.4.4-qa", "qa", true);
        Check(actual.Title == "Сайт актуален: опубликована 1.4.4-qa (канал qa)." &&
              actual.Action == SiteBannerAction.None, "MIGA-11 §2.8: up-to-date banner has no button");

        using var notPublishedDoc = System.Text.Json.JsonDocument.Parse("""
            {"ok":true,"state":"not_published","channel":"qa","published":null,"latest":{"release":"1.4.4-qa","channel":"qa","sequence":38,"manifest_sha256":"bbbb"}}
            """);
        var notPublished = SiteUpdateTexts.Describe(SiteUpdateCheck.Parse(notPublishedDoc.RootElement), null, "qa", true);
        Check(notPublished.Title == "На сайте ещё нет опубликованного выпуска. Доступна 1.4.4-qa." &&
              notPublished.Action == SiteBannerAction.UpdateSite, "MIGA-11 §2.8: not published banner");

        using var noReleaseDoc = System.Text.Json.JsonDocument.Parse("""{"ok":true,"state":"no_release","channel":"qa","published":null,"latest":null}""");
        var noRelease = SiteUpdateTexts.Describe(SiteUpdateCheck.Parse(noReleaseDoc.RootElement), null, "qa", true);
        Check(noRelease.Action == SiteBannerAction.None &&
              !noRelease.Title.Contains("актуален", StringComparison.OrdinalIgnoreCase) &&
              !noRelease.Text.Contains("актуален", StringComparison.OrdinalIgnoreCase),
            "MIGA-11 §2.8: no release is not shown as up to date");

        var githubError = SiteUpdateTexts.Describe(
            SiteUpdateCheck.Error("github_unavailable"), "1.4.4-qa", "qa", true);
        Check(githubError.Title == "Не удалось проверить обновления сайта: GitHub недоступен" &&
              githubError.Text == "Текущая публикация 1.4.4-qa не изменена." &&
              githubError.Action == SiteBannerAction.RetryCheck,
            "MIGA-11 §2.8: GitHub error is not shown as up to date");
        var signatureError = SiteUpdateTexts.Describe(
            SiteUpdateCheck.Error("signature_invalid"), "1.4.4-qa", "qa", true);
        Check(signatureError.Title.Contains("подпись выпуска не подтверждена"),
            "MIGA-11 §2.8: signature error reason is distinguished");
        var components = SiteUpdateTexts.Components("3.3.0", 6, 7);
        Check(components.Title == "Компоненты сайта устарели" &&
              components.Action == SiteBannerAction.UpdateComponents &&
              components.Text.Contains("6") && components.Text.Contains("7"),
            "MIGA-11 §2.8: old components banner");
        var checking = SiteUpdateTexts.Checking("1.4.2", "qa");
        Check(checking.Title == "Проверяем доступный выпуск…" && checking.Kind == SiteBannerKind.Checking,
            "MIGA-11 §2.8: checking banner");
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

    private static async Task CheckSiteWindowAsync()
    {
        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var fake = (SiteSsh)ssh;
        fake.CustomStatus = InitialStatus;
        fake.UpdateCheckResponse = UpdateAvailable;
        var site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin)
            { ShowActivated = false };
        T F<T>(string name) => (T)typeof(DownloadSiteWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(site)!;
        T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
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

        fake.PortBusy = true;
        fake.CustomStatus = """{"configured":false,"enabled":false,"github_supported":true,"channel":null,"origin":null}""";
        fake.MirrorOnlyStatus = """{"configured":false,"enabled":false,"site_setup_v2":true,"suggested_channel":"qa","origin":null}""";
        var siteMaxHeight = site.MaxHeight;
        site.MaxHeight = 760;
        var fixtures = new List<string>();
        foreach (var file in new[] { "miga-server-linux-x86_64.tar.gz", "miga_server" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, file);
            if (File.Exists(path)) continue;
            using var stream = new FileStream(path, FileMode.CreateNew);
            fixtures.Add(path);
            stream.WriteByte(1);
        }
        site.Show();
        await WaitFor(() => F<TextBox>("_state").Text.Contains("не настроен"), "initial site status did not load");
        Check(!fake.MirrorOnly && F<Button>("_primary").Content as string == "Настроить или заменить сайт MIGA",
            "old new-site primary action");
        Check(F<TextBlock>("_moduleNote").Visibility == Visibility.Visible, "new-site module hint");
        ConfirmNext(site, "Опубликовать");
        Click("_primary");
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Порт 443 — apache2"), "automatic module upgrade and busy port");
        Check(fake.MirrorOnly && fake.Cleaned && fake.Input == null, "module-only upgrade ran before site creation");
        site.Close();
        foreach (var path in fixtures) File.Delete(path);
        site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin) { ShowActivated = false };
        fake.PortBusy = false;
        fake.CustomStatus = InitialStatus;
        fake.UpdateCheckResponse = UpdateAvailable;
        fake.OwnerRequired = true;
        fake.SiteModeStatusAfter = LegacyAfterOwner;
        fake.SiteUpdateStatusAfter = UpdatedStatus;
        fake.UpdateCheckAfterSiteUpdate = UpToDate144;
        fake.SiteUpdateRelease = "1.4.4-qa";
        siteMaxHeight = site.MaxHeight;
        site.MaxHeight = 760;
        site.Show();
        await WaitFor(() => F<SiteBanner>("_summaryBanner").TitleText.Text.Contains("Сайт устарел"), "automatic update check banner");
        Check(F<TextBox>("_state").Text.Contains("1.4.2"), "configured site status");
        Check(F<string>("_siteUrl") == Origin + "/" &&
              F<string>("_loginUrl") == Origin + "/?p=login" &&
              F<string>("_downloadUrl") == Origin + "/?p=download" &&
              F<TextBox>("_addressText").Text == Origin + "/" &&
              F<TextBox>("_downloadUrlText").Text == Origin + "/?p=download" &&
              F<TextBox>("_updateAddressText").Text == UpdateUrl &&
              F<TextBlock>("_publicPage").Text == Origin + "/",
            "MIGA-11 §2.1: status addresses, update_url and page");
        var summaryBanner = F<SiteBanner>("_summaryBanner");
        var updatesBanner = F<SiteBanner>("_updatesBanner");
        Check(summaryBanner.TitleText.Text == "Сайт устарел: опубликована 1.4.2, доступна 1.4.4-qa" &&
              summaryBanner.ActionButton.Content as string == "Обновить сайт" &&
              summaryBanner.ActionButton.Visibility == Visibility.Visible &&
              summaryBanner.ActionSubText.Text == "1.4.4-qa · канал qa" &&
              updatesBanner.TitleText.Text == summaryBanner.TitleText.Text,
            "MIGA-11 §2.8: update-available banner on summary and updates tab");
        Check(fake.Commands.Any(command => command.Contains("site-update-check --origin 'https://mirror.example.org' --channel 'qa' --json")),
            "MIGA-11 §2.8: automatic site-update-check after status");
        Check(F<WrapPanel>("_links").Visibility == Visibility.Visible &&
              F<Button>("_signInSummary").Visibility == Visibility.Visible &&
              F<Button>("_openUpdates").Visibility == Visibility.Visible &&
              F<Button>("_openOwner").Visibility == Visibility.Visible,
            "full portal summary actions");
        Check(AutomationProperties.GetName(F<TextBox>("_siteOrigin")) == "Адрес HTTPS" &&
              AutomationProperties.GetName(F<Button>("_checkNow")).Length > 0,
            "automation names for keyboard/accessibility");

        Click("_toggle");
        Check(F<StackPanel>("_advanced").Visibility == Visibility.Visible &&
              F<StackPanel>("_simple").Visibility == Visibility.Collapsed, "full settings visible");
        var tabs = F<TabControl>("_tabs");
        Check(tabs.Items.Count == 4 &&
              tabs.Items[0] is TabItem { Header: "Сайт" } &&
              tabs.Items[1] is TabItem { Header: "Обновления" } &&
              tabs.Items[2] is TabItem { Header: "Доступ владельца" } &&
              tabs.Items[3] is TabItem { Header: "Дополнительно" },
            "MIGA-11 §2.6: four settings tabs");
        tabs.SelectedIndex = 3;
        tabs.SelectedIndex = 0;
        F<TextBox>("_siteOrigin").Text = "https://entered.example.org";
        F<ComboBox>("_channel").SelectedItem = "stable";
        tabs.SelectedIndex = 1;
        tabs.SelectedIndex = 0;
        Check(F<TextBox>("_siteOrigin").Text == "https://entered.example.org" &&
              F<ComboBox>("_channel").SelectedItem as string == "stable",
            "MIGA-11 §2.6: tabs preserve entered values");
        F<TextBox>("_siteOrigin").Text = Origin;
        F<ComboBox>("_channel").SelectedItem = "qa";
        Click("_toggle");

        // MIGA-11 §2.8: confirmed site update, then status and site-update-check again.
        var beforeChecks = fake.UpdateCheckCalls;
        var confirmed = false;
        ConfirmNext(site, "Обновить сайт", () => confirmed = true);
        summaryBanner.ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitFor(() => F<TextBlock>("_operation").Text == "Сайт обновлён до 1.4.4-qa.", "site update success text");
        Check(confirmed && fake.SiteUpdateCalls == 1 &&
              fake.LastSiteUpdateCommand!.Contains("site-update --origin 'https://mirror.example.org' --channel 'qa'") &&
              fake.LastSiteUpdateCommand!.Contains("--expected-release '1.4.2' --expected-manifest-sha256 'aaaa' --target-manifest-sha256 'bbbb'"),
            "MIGA-11 §2.8: explicit update command carries expected publication");
        Check(F<string>("_release") == "1.4.4-qa" && fake.UpdateCheckCalls > beforeChecks &&
              summaryBanner.TitleText.Text == "Сайт актуален: опубликована 1.4.4-qa (канал qa)." &&
              summaryBanner.ActionButton.Visibility == Visibility.Collapsed,
            "MIGA-11 §2.8: after update status and check refresh the banner");

        // An update error must keep the current publication and report the reason.
        fake.UpdateCheckResponse = UpdateAvailable146;
        Click("_refresh");
        await WaitFor(() => summaryBanner.TitleText.Text.Contains("доступна 1.4.6-qa"), "second update offer");
        fake.SiteUpdateError = """{"ok":false,"error":"signature_invalid"}""";
        ConfirmNext(site, "Обновить сайт");
        summaryBanner.ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Не удалось обновить сайт"), "site update error text");
        Check(F<TextBlock>("_operation").Text.Contains("подпись выпуска не подтверждена") &&
              F<TextBlock>("_operation").Text.Contains("Проверьте состояние сайта") &&
              F<string>("_release") == "1.4.4-qa",
            "MIGA-11 §2.8: failed update preserves current publication");
        fake.SiteUpdateError = null;

        // A failed check is never shown as "up to date"; retry works.
        fake.UpdateCheckError = """{"ok":false,"error":"github_unavailable"}""";
        fake.UpdateCheckResponse = UpToDate144;
        Click("_refresh");
        await WaitFor(() => summaryBanner.TitleText.Text.Contains("GitHub недоступен"), "check error banner");
        Check(summaryBanner.TitleText.Text == "Не удалось проверить обновления сайта: GitHub недоступен" &&
              summaryBanner.MessageText.Text == "Текущая публикация 1.4.4-qa не изменена." &&
              summaryBanner.ActionButton.Content as string == "Повторить проверку",
            "MIGA-11 §2.8: check error banner");
        fake.UpdateCheckError = null;
        summaryBanner.ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitFor(() => summaryBanner.TitleText.Text.StartsWith("Сайт актуален"), "check retry");
        Check(summaryBanner.ActionButton.Visibility == Visibility.Collapsed, "up-to-date retry has no update button");

        // Disabled site still checks and warns that updating keeps the disabled state.
        fake.CustomStatus = InitialStatus.Replace("\"enabled\":true", "\"enabled\":false");
        fake.UpdateCheckResponse = UpdateAvailable;
        Click("_refresh");
        await WaitFor(() => summaryBanner.TitleText.Text.Contains("доступна 1.4.4-qa"), "disabled site update offer");
        Check(summaryBanner.MessageText.Text.Contains("Сайт отключён: обновление сохранит отключённое состояние") &&
              F<Button>("_summaryEnable").Visibility == Visibility.Visible &&
              F<Button>("_open").Visibility == Visibility.Collapsed,
            "MIGA-11 §2.8: disabled site checks and warns");

        // Old module: show stale components, update module + site-mode without asking the owner.
        fake.CustomStatus = OldModuleStatus;
        fake.MirrorOnlyStatus = ModuleUpdatedStatus;
        fake.SiteModeStatusAfter = ComponentsUpdatedStatus;
        fake.UpdateCheckResponse = UpToDate142;
        fake.OwnerRequired = true;
        Click("_refresh");
        await WaitFor(() => summaryBanner.TitleText.Text == "Компоненты сайта устарели", "old components banner");
        Check(summaryBanner.ActionButton.Content as string == "Обновить компоненты сайта", "old components action");
        var componentFixtures = new List<string>();
        try
        {
            foreach (var file in new[] { "miga-server-linux-x86_64.tar.gz", "miga_server" })
            {
                var path = Path.Combine(AppContext.BaseDirectory, file);
                if (File.Exists(path)) continue;
                using var stream = new FileStream(path, FileMode.CreateNew);
                componentFixtures.Add(path);
                stream.WriteByte(1);
            }
            fake.MirrorOnly = false;
            fake.Cleaned = false;
            fake.EmptySiteMode = false;
            fake.ClearOwner();
            ConfirmNext(site, "Обновить компоненты");
            summaryBanner.ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => F<TextBlock>("_operation").Text == "Компоненты сайта обновлены.", "components update text");
            Check(fake.MirrorOnly && fake.Cleaned && fake.EmptySiteMode && fake.SiteModeCalls > 0 &&
                  (fake.Input == null || fake.Input.All(b => b == 0)) &&
                  fake.Login.Length == 0 && fake.Password.Length == 0 &&
                  F<Button>("_primary").IsVisible == false,
                "MIGA-11 §2.8/§2.12: components update runs module + site-mode without owner dialog");
            await WaitFor(() => summaryBanner.TitleText.Text.StartsWith("Сайт актуален"), "check after components update");
        }
        finally { foreach (var path in componentFixtures) File.Delete(path); }

        // MIGA-11 §2.6: both themes, low window heights (100/150/200% work areas), fixed footer
        // actions and a scrollable full settings area without clipping.
        foreach (var height in new[] { 440.0, 360.0 })
        {
            site.MaxHeight = height;
            foreach (var theme in new[] { "Light", "Dark" })
            {
                ThemePreference.Apply(Application.Current, theme);
                foreach (var mode in new[] { "simple", "advanced" })
                {
                    await site.Dispatcher.InvokeAsync(site.UpdateLayout, DispatcherPriority.Background);
                    var frame = (DockPanel)site.Content;
                    var scroll = frame.Children.OfType<ScrollViewer>().Single();
                    var toggle = F<Button>("_toggle");
                    var y = toggle.TranslatePoint(new Point(0, 0), frame).Y;
                    if (!toggle.IsVisible || y < 0 || y + toggle.ActualHeight > frame.ActualHeight + 1 ||
                        mode == "advanced" && scroll.ScrollableHeight <= 0)
                        throw new Exception($"site controls clipped or settings not scrollable at {height}/{theme}/{mode}");
                    if (frame.Background is not System.Windows.Media.SolidColorBrush { Color.A: 255 } background ||
                        (background.Color.R < 128) != (theme == "Dark"))
                        throw new Exception("window did not follow the selected theme");
                    Click("_toggle");
                }
            }
        }

        // MIGA-11 §2.6: deletion lives in the settings danger zone and requires typing the
        // site address before the destructive button becomes available.
        {
            var disabledInitially = false;
            var enabledAfterTyping = false;
            WhenOwned<Window>(site, prompt =>
            {
                var input = TextBoxes(prompt.Content).FirstOrDefault();
                var remove = Buttons(prompt.Content).FirstOrDefault(candidate => Equals(candidate.Content, "Удалить сайт"));
                disabledInitially = remove != null && !remove.IsEnabled;
                if (input != null) input.Text = Origin + "/";
                enabledAfterTyping = remove != null && remove.IsEnabled;
                remove?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            Click("_remove");
            await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Архив на VPS"), "site removal archive");
            Check(disabledInitially && enabledAfterTyping, "MIGA-11 §2.6: delete requires typing the site address");
        }

        site.MaxHeight = siteMaxHeight;
        site.Close();
        await CheckOwnerFlowAsync();
        await CheckApplyAndGitHubPublishAsync();
        await CheckApplyPublicationAsync();
        await CheckApplyFolderSourceAsync();
        await CheckPortalStateFailedMessageAsync();
        await CheckCanceledCloseAsync();
        Console.WriteLine("Site management: addresses, first owner, owner reset, update check/update states, old components, tabs and disabled checks passed");
    }

    private static async Task CheckOwnerFlowAsync()
    {
        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var fake = (SiteSsh)ssh;
        const string sentinelLogin = "owner-sentinel";
        const string sentinelPassword = "S3ntinel-Password-For-Tests-123";
        fake.CustomStatus = LegacyStatus;
        fake.OwnerRequired = true;
        fake.SiteModeStatusAfter = LegacyAfterOwner;
        fake.FailGitHubPublication = true;
        var site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin) { ShowActivated = false };
        T F<T>(string name) => (T)typeof(DownloadSiteWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(site)!;
        T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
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
        await WaitFor(() => F<Button>("_primary").Content as string == "Заменить сайт MIGA", "legacy replacement primary");
        Check(F<TextBlock>("_summary").Text.Contains("После успешной проверки удалим прежнюю страницу") &&
              F<TextBlock>("_operation").Text.Contains("прежний сайт MIGA"), "replacement is explicit");

        // MIGA-11 A3: summary creation asks for publication confirmation before ConfigureSite/
        // site-mode; cancelling must leave the server unchanged and not open the owner dialog.
        var beforeSiteMode = fake.SiteModeCalls;
        WhenOwned<Window>(site, prompt =>
        {
            var cancel = Buttons(prompt.Content).FirstOrDefault(button => Equals(button.Content, "Отмена"));
            cancel?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        Click("_primary");
        await WaitFor(() => F<TextBlock>("_operation").Text == "Публикация отменена. Сервер не изменён.",
            "summary publication cancellation");
        Check(fake.SiteModeCalls == beforeSiteMode && fake.Input == null && fake.Login.Length == 0,
            "MIGA-11 A3: cancelled summary creation must not run ConfigureSite/site-mode or publish");

        // Cancel the first-owner dialog: no site-mode and no server change.
        WhenOwned<SiteOwnerDialog>(site, dialog =>
            Field<Button>(dialog, "_cancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        ConfirmNext(site, "Опубликовать");
        Click("_primary");
        await WaitFor(() => F<TextBlock>("_operation").Text == "Создание сайта отменено. Сервер не изменён.", "owner cancel");
        Check(fake.SiteModeCalls == beforeSiteMode && fake.Input == null, "cancelled owner dialog must not create the site");

        // Successful first-owner creation with sentinel credentials, then a failed GitHub
        // publication that must keep the owner card and never leak the password.
        WhenOwned<SiteOwnerDialog>(site, dialog =>
        {
            Field<TextBox>(dialog, "_login").Text = sentinelLogin;
            Field<PasswordBox>(dialog, "_password").Password = sentinelPassword;
            Field<Button>(dialog, "_submit").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        ConfirmNext(site, "Опубликовать");
        Click("_primary");
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("GitHub недоступен"), "partial publication failure");
        Check(fake.Login == sentinelLogin && fake.Password == sentinelPassword &&
              fake.RequestId.Length == 32 && fake.Input != null && fake.Input.All(b => b == 0),
            "MIGA-11 §2.2: owner password went via stdin and the buffer was zeroed");
        Check(fake.Commands.All(command => !command.Contains(sentinelPassword, StringComparison.Ordinal)) &&
              fake.InputActions.All(action => !action.Contains(sentinelPassword, StringComparison.Ordinal)) &&
              fake.InputActions.All(action => !action.Contains(sentinelLogin, StringComparison.Ordinal)) &&
              fake.Commands.Where(command => command.Contains(sentinelLogin, StringComparison.Ordinal))
                  .All(command => command.Contains("site-owner-check", StringComparison.Ordinal)),
            "MIGA-11 §2.2: password never appears in commands/logs; login is used only by the availability check");
        Check(fake.Commands.Any(command => command.Contains($"site-owner-check --origin '{Origin}' --login '{sentinelLogin}' --json")),
            "MIGA-11 §2.2: login availability uses the read-only server check");
        Check(F<TextBox>("_ownerLogin").Text == sentinelLogin &&
              F<TextBox>("_ownerLoginUrl").Text == Origin + "/?p=login" &&
              F<TextBox>("_ownerSecret").Text != sentinelPassword &&
              F<StackPanel>("_ownerInfo").IsVisible,
            "MIGA-11 §2.2: owner card shows the correct login URL and hides the password");
        Click("_show");
        Check(F<TextBox>("_ownerSecret").Text == sentinelPassword, "owner password reveal");
        Click("_refresh");
        await WaitFor(() => F<TextBox>("_state").Text.Contains("1.4.2"), "status refresh with owner card");
        Check(F<TextBox>("_ownerSecret").Text == sentinelPassword && F<StackPanel>("_ownerInfo").IsVisible,
            "MIGA-11 §2.2: owner password is not lost on state refresh");
        Click("_saved");
        Check(F<StackPanel>("_ownerInfo").Visibility == Visibility.Collapsed &&
              F<TextBox>("_ownerSecret").Text.Length == 0, "owner acknowledged and hidden");

        // Re-applying an existing site (owner_required=false) does not ask for the owner.
        fake.OwnerRequired = false;
        fake.CustomStatus = LegacyStatus;
        fake.SiteModeStatusAfter = ExistingAfterApply;
        fake.UpdateCheckResponse = UpToDate142;
        fake.FailGitHubPublication = false;
        fake.ClearOwner();
        Click("_refresh");
        await WaitFor(() => F<Button>("_primary").Content as string == "Заменить сайт MIGA", "replacement ready");
        ConfirmNext(site, "Опубликовать");
        Click("_primary");
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Опубликована версия 1.4.2"), "existing site apply");
        Check(fake.EmptySiteMode && fake.LastSiteModeInput == "empty" && fake.Login.Length == 0 &&
              fake.Password.Length == 0, "MIGA-11 §2.2: existing site does not ask or change the owner");

        // Folder publication creates the first owner through the dialog, stages both packages,
        // and the owner dialog is not shown again.
        fake.CustomStatus = LegacyStatus;
        fake.OwnerRequired = true;
        fake.SiteModeStatusAfter = FolderAfterPublish;
        fake.UpdateCheckResponse = UpToDate142;
        // Folder publication verifies the pair against a signed GitHub release manifest.
        fake.FailGitHubPublication = false;
        Click("_refresh");
        await WaitFor(() => F<Button>("_primary").Content as string == "Заменить сайт MIGA", "folder replacement ready");
        Click("_toggle");
        F<RadioButton>("_local").IsChecked = true;
        typeof(DownloadSiteWindow).GetField("_files", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(site, ("windows.msi", "android.apk"));
        Click("_toggle");
        WhenOwned<SiteOwnerDialog>(site, dialog =>
            Field<Button>(dialog, "_submit").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        ConfirmNext(site, "Опубликовать");
        Click("_primary");
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Опубликована версия 1.4.3"), "folder publication");
        Check(fake.PairApplied && fake.PairCleaned, "MIGA-11 §2.6: folder publication staged and cleaned");
        Click("_saved");

        // «Получить доступ»: separate confirmed reset with a new password and lost-reply recovery.
        fake.CustomStatus = InitialStatus;
        fake.OwnerRequired = true;
        fake.UpdateCheckResponse = UpToDate144;
        Click("_refresh");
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

    private static async Task CheckApplyAndGitHubPublishAsync()
    {
        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var fake = (SiteSsh)ssh;
        fake.CustomStatus = InitialStatus;
        fake.UpdateCheckResponse = UpToDate142;
        fake.FailGitHubPublication = false;
        fake.OwnerRequired = false;
        var site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin) { ShowActivated = false };
        T F<T>(string name) => (T)typeof(DownloadSiteWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(site)!;
        T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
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
        int PublishCount() => fake.Commands.Count(command =>
            command.Contains("github --origin") && command.EndsWith(" --json") &&
            !command.Contains("--check-only"));

        // Verify the test fake itself models the real server rules: a configured managed site
        // ignores site-mode --channel (no publication); a new/legacy site publishes.
        static string? StatusValue(string? status, string name)
        {
            using var document = JsonDocument.Parse(status!);
            return document.RootElement.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        var probeSsh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var probe = (SiteSsh)probeSsh;
        probe.CustomStatus = InitialStatus;
        await probeSsh.ExecuteWithInputAsync(
            "site-mode --origin 'https://mirror.example.org' --mode full --channel stable --json",
            JsonSerializer.SerializeToUtf8Bytes(new { }), TimeSpan.FromSeconds(5), CancellationToken.None);
        Check(probe.SiteModeChannelIgnored && !probe.SiteModePublished &&
              StatusValue(probe.CustomStatus, "channel") == "qa" &&
              StatusValue(probe.CustomStatus, "release") == "1.4.2",
            "MIGA-11 A2: fake models configured managed site ignoring site-mode --channel");
        probe.CustomStatus = LegacyStatus;
        probe.SiteModeStatusAfter = LegacyAfterOwner;
        await probeSsh.ExecuteWithInputAsync(
            "site-mode --origin 'https://mirror.example.org' --mode full --channel qa --json",
            JsonSerializer.SerializeToUtf8Bytes(new { }), TimeSpan.FromSeconds(5), CancellationToken.None);
        Check(probe.SiteModePublished &&
              StatusValue(probe.CustomStatus, "channel") == "qa" &&
              StatusValue(probe.CustomStatus, "release") == "1.4.2" &&
              StatusValue(probe.CustomStatus, "source") == "github",
            "MIGA-11 A3: fake models site-mode --channel publishing on a new/legacy site");

        site.MaxHeight = 760;
        site.Show();
        await WaitFor(() => F<SiteBanner>("_summaryBanner").TitleText.Text.StartsWith("Сайт актуален"), "modern configured site check");

        // MIGA-11 R2: status.runtime_error is shown in diagnostics and cleared by the next
        // clean status.
        fake.CustomStatus = InitialStatus.Replace("\"origin\":",
            "\"runtime_error\":\"restart_failed\",\"origin\":");
        Click("_refresh");
        await WaitFor(() => F<TextBox>("_state").Text.Contains("restart_failed") &&
                             F<TextBlock>("_runtimeErrorText").Visibility == Visibility.Visible,
            "runtime_error diagnostics");
        Check(F<TextBox>("_state").Text.Contains("возможна старая CSP/скрипт") &&
              F<TextBlock>("_runtimeErrorText").Text.Contains("restart_failed") &&
              F<TextBlock>("_runtimeErrorText").Text.Contains("возможна старая CSP/скрипт"),
            "MIGA-11 R2: runtime_error is shown in state diagnostics with a clear explanation");
        fake.CustomStatus = InitialStatus;
        Click("_refresh");
        await WaitFor(() => !F<TextBox>("_state").Text.Contains("restart_failed") &&
                             F<TextBlock>("_runtimeErrorText").Visibility == Visibility.Collapsed,
            "runtime_error cleared on clean status");
        Check(F<TextBlock>("_runtimeErrorText").Text.Length == 0,
            "MIGA-11 R2: clean status clears the runtime_error text");

        // MIGA-11 N5: read-only check and explicit GitHub publish are available for the GitHub
        // source, not only for the folder source; the publish button is controlled by UpdateControls.
        Check(F<Button>("_manualCheck").Visibility == Visibility.Visible && F<Button>("_manualCheck").IsEnabled,
            "MIGA-11 N5: manual check must be visible and enabled for GitHub source");
        Check(F<Button>("_publish").Visibility == Visibility.Visible && F<Button>("_publish").IsEnabled,
            "MIGA-11 N5: publish button must be visible and enabled for GitHub source");
        var beforeManualCheck = PublishCount();
        Click("_manualCheck");
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("актуальная версия 1.4.2"),
            "GitHub read-only release check");
        Check(PublishCount() == beforeManualCheck && !fake.AttemptedGitHub,
            "MIGA-11 N5: manual check is read-only for GitHub source");

        // MIGA-11 B2: «Применить» on the «Сайт» tab only applies settings. It must not publish a
        // GitHub release, even when the site is configured and the source is GitHub.
        var beforeApplyPublish = PublishCount();
        var beforeApplySiteMode = fake.SiteModeCalls;
        Click("_apply");
        await WaitFor(() => F<TextBlock>("_operation").Text == "Настройки сайта применены. Публикация не выполнялась.",
            "Apply settings-only result");
        Check(PublishCount() == beforeApplyPublish && fake.SiteModeCalls == beforeApplySiteMode &&
              !fake.AttemptedGitHub,
            "MIGA-11 B2: Apply on the Site tab must not publish a GitHub release");

        // MIGA-11 A2: the server ignores --channel for an already configured managed site.
        // Apply must not claim the channel changed; it reverts the selection and explains where
        // to change it, without calling site-mode or publishing.
        var beforeChannelPublish = PublishCount();
        var beforeChannelSiteMode = fake.SiteModeCalls;
        F<ComboBox>("_channel").SelectedItem = "stable";
        Click("_apply");
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Канал не изменён"),
            "Apply channel-not-changed message");
        Check(fake.SiteModeCalls == beforeChannelSiteMode &&
              F<ComboBox>("_channel").SelectedItem as string == "qa" &&
              PublishCount() == beforeChannelPublish && !fake.AttemptedGitHub &&
              F<TextBlock>("_operation").Text.Contains("Обновления"),
            "MIGA-11 A2: Apply does not change the channel on a configured managed site and explains where to change it");

        // MIGA-11 B2/N5: the GitHub publish button requires confirmation; cancelling publishes nothing.
        var beforeCancelPublish = PublishCount();
        WhenOwned<Window>(site, prompt =>
        {
            var cancel = Buttons(prompt.Content).FirstOrDefault(button => Equals(button.Content, "Отмена"));
            cancel?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        Click("_publish");
        await WaitFor(() => F<TextBlock>("_operation").Text == "Публикация отменена.", "GitHub publish cancellation");
        Check(PublishCount() == beforeCancelPublish && !fake.AttemptedGitHub,
            "MIGA-11 N5: cancelling the GitHub publish confirmation must not publish");
        ConfirmNext(site, "Опубликовать");
        Click("_publish");
        await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Опубликована версия 1.4.2"), "confirmed GitHub publish");
        Check(PublishCount() == beforeCancelPublish + 1 && fake.AttemptedGitHub &&
              fake.Commands.Any(command => command.Contains($"github --origin '{Origin}'") &&
                                           command.Contains("--channel qa") &&
                                           command.EndsWith(" --json") &&
                                           !command.Contains("--check-only")),
            "MIGA-11 B2/N5: GitHub publication is reachable through the explicit confirmed button");

        var fixtures = new List<string>();
        foreach (var file in new[] { "miga-server-linux-x86_64.tar.gz", "miga_server" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, file);
            if (File.Exists(path)) continue;
            using var stream = new FileStream(path, FileMode.CreateNew);
            fixtures.Add(path);
            stream.WriteByte(1);
        }
        try
        {
            // MIGA-11 N1/B2: Apply on an old module updates the module + site-mode before
            // applying, and still must not publish a GitHub release.
            fake.CustomStatus = OldModuleStatus;
            fake.MirrorOnlyStatus = ModuleUpdatedStatus;
            fake.SiteModeStatusAfter = ComponentsUpdatedStatus;
            fake.ClearOwner();
            fake.MirrorOnly = false;
            fake.Cleaned = false;
            fake.EmptySiteMode = false;
            Click("_refresh");
            await WaitFor(() => F<SiteBanner>("_summaryBanner").TitleText.Text == "Компоненты сайта устарели",
                "old full module components banner");
            Check(F<string>("_siteUrl") == Origin + "/" &&
                  F<string>("_loginUrl") == Origin + "/?p=login" &&
                  F<string>("_downloadUrl") == Origin + "/?p=download",
                "MIGA-11 B3: old full module with site_url=/miga/ uses portal addresses in the UI");
            var beforeOldApplyPublish = PublishCount();
            var beforeOldApplySiteMode = fake.SiteModeCalls;
            Click("_apply");
            await WaitFor(() => F<TextBlock>("_operation").Text == "Настройки сайта применены. Публикация не выполнялась.",
                "old module Apply result");
            Check(fake.MirrorOnly && fake.Cleaned && fake.EmptySiteMode &&
                  fake.SiteModeCalls == beforeOldApplySiteMode + 1 &&
                  PublishCount() == beforeOldApplyPublish,
                "MIGA-11 N1/B2: old-module Apply updates components and site-mode without publishing");

            // MIGA-11 N1: old-module GitHub publication updates the module + site-mode before
            // publishing; the publication itself still requires explicit confirmation.
            fake.CustomStatus = OldModuleStatus;
            fake.MirrorOnlyStatus = ModuleUpdatedStatus;
            fake.SiteModeStatusAfter = ComponentsUpdatedStatus;
            fake.ClearOwner();
            fake.MirrorOnly = false;
            fake.Cleaned = false;
            fake.EmptySiteMode = false;
            Click("_refresh");
            await WaitFor(() => F<SiteBanner>("_summaryBanner").TitleText.Text == "Компоненты сайта устарели",
                "old full module before publish");
            var beforeOldPublish = PublishCount();
            ConfirmNext(site, "Опубликовать");
            Click("_publish");
            await WaitFor(() => F<TextBlock>("_operation").Text.Contains("Опубликована версия 1.4.2"),
                "old module GitHub publish");
            Check(fake.MirrorOnly && fake.Cleaned && fake.EmptySiteMode &&
                  PublishCount() == beforeOldPublish + 1,
                "MIGA-11 N1: publishing from GitHub on an old module updates components first");

            // MIGA-11 N1: old module light site — components action updates module and applies
            // light site-mode without asking for the owner or publishing anything.
            fake.CustomStatus = OldLightModuleStatus;
            fake.MirrorOnlyStatus = ModernLightStatus;
            fake.SiteModeStatusAfter = ModernLightStatus;
            fake.UpdateCheckResponse = UpToDate142;
            fake.ClearOwner();
            fake.MirrorOnly = false;
            fake.Cleaned = false;
            fake.EmptySiteMode = false;
            Click("_refresh");
            await WaitFor(() => F<SiteBanner>("_summaryBanner").TitleText.Text == "Компоненты сайта устарели",
                "old light module components banner");
            Check(F<string>("_siteUrl") == Origin + "/miga/" &&
                  F<string>("_loginUrl") == "" &&
                  F<string>("_downloadUrl") == Origin + "/miga/",
                "MIGA-11 B3: old light module keeps /miga/");
            var beforeLightPublish = PublishCount();
            ConfirmNext(site, "Обновить компоненты");
            F<SiteBanner>("_summaryBanner").ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => F<TextBlock>("_operation").Text == "Компоненты сайта обновлены.",
                "old light components update");
            Check(fake.MirrorOnly && fake.Cleaned && fake.EmptySiteMode &&
                  fake.InputActions.Any(action => action.Contains("--mode light")) &&
                  PublishCount() == beforeLightPublish,
                "MIGA-11 N1: light components update updates module + light site-mode without publication");
            await WaitFor(() => F<SiteBanner>("_summaryBanner").TitleText.Text.StartsWith("Сайт актуален"),
                "light check after components update");

            // MIGA-11 N1 + old-module banner: even an unconfigured/new site must expose the
            // components-outdated banner and update action instead of failing later on a missing
            // site-owner-check/site-update command.
            fake.CustomStatus = """{"configured":false,"enabled":false,"github_supported":true,"site_setup_v2":true,"origin":null}""";
            fake.MirrorOnlyStatus = """{"configured":false,"enabled":false,"site_setup_v2":true,"github_supported":true,"suggested_channel":"qa","origin":null,"site_update_supported":true}""";
            fake.UpdateCheckResponse = UpToDate142;
            fake.ClearOwner();
            fake.MirrorOnly = false;
            fake.Cleaned = false;
            fake.EmptySiteMode = false;
            Click("_refresh");
            await WaitFor(() => F<SiteBanner>("_summaryBanner").TitleText.Text == "Компоненты сайта устарели",
                "old module new-site components banner");
            ConfirmNext(site, "Обновить компоненты");
            F<SiteBanner>("_summaryBanner").ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => F<TextBlock>("_operation").Text == "Компоненты сайта обновлены.",
                "old module new-site components update");
            Check(fake.MirrorOnly && fake.Cleaned && !fake.EmptySiteMode &&
                  F<SiteBanner>("_summaryBanner").Root.Visibility == Visibility.Collapsed &&
                  F<Button>("_primary").Content as string == "Создать сайт",
                "MIGA-11 N1: new-site components action updates the module without owner/site-mode and keeps creation available");
        }
        finally
        {
            foreach (var path in fixtures) File.Delete(path);
        }
        site.Close();
        Console.WriteLine("Site apply/publish: Apply is settings-only, GitHub publish requires confirmation, old-module light/full components update before apply/publish passed");
    }

    private static async Task CheckApplyPublicationAsync()
    {
        T FieldOf<T>(object target, string name) =>
            (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
        void ClickOf(object target, string name) =>
            ((Button)FieldOf<Button>(target, name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task WaitFor(Func<bool> condition, string message)
        {
            for (var i = 0; i < 2000; i++)
            {
                if (condition()) return;
                await Task.Delay(10);
            }
            throw new Exception(message);
        }
        int PublishCount(SiteSsh fake) => fake.Commands.Count(command =>
            command.Contains("github --origin") && command.EndsWith(" --json") &&
            !command.Contains("--check-only"));

        var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var fake = (SiteSsh)ssh;
        fake.CustomStatus = NewSiteStatus;
        fake.UpdateCheckResponse = UpToDate142;
        fake.OwnerRequired = false;
        fake.SiteModeStatusAfter = ModernLightStatus;
        var site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin) { ShowActivated = false };
        site.MaxHeight = 760;
        site.Show();
        await WaitFor(() => FieldOf<TextBox>(site, "_state").Text.Contains("не настроен"), "new site status");
        FieldOf<ComboBox>(site, "_siteType").SelectedIndex = 0;
        await WaitFor(() => FieldOf<Button>(site, "_apply").IsEnabled, "new site Apply enabled");

        // MIGA-11 A4: folder source without selected MSI/APK must not create the site or publish.
        FieldOf<RadioButton>(site, "_local").IsChecked = true;
        var beforeEmptyFolder = fake.SiteModeCalls;
        ClickOf(site, "_apply");
        await WaitFor(() => FieldOf<TextBlock>(site, "_operation").Text == "Выберите папку с MSI и APK в разделе «Обновления».",
            "Apply new-site folder missing");
        Check(fake.SiteModeCalls == beforeEmptyFolder && !fake.SiteModePublished &&
              PublishCount(fake) == 0 && fake.CustomStatus == NewSiteStatus,
            "MIGA-11 A4: Apply with folder source and no files must not create the site or publish");
        FieldOf<RadioButton>(site, "_local").IsChecked = false;

        // MIGA-11 A3: Apply on a new site must not let site-mode --channel publish without
        // confirmation. Cancelling leaves the server untouched.
        var beforeSiteMode = fake.SiteModeCalls;
        WhenOwned<Window>(site, prompt =>
        {
            var cancel = Buttons(prompt.Content).FirstOrDefault(button => Equals(button.Content, "Отмена"));
            cancel?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        ClickOf(site, "_apply");
        await WaitFor(() => FieldOf<TextBlock>(site, "_operation").Text == "Публикация отменена. Сервер не изменён.",
            "Apply new-site publication cancellation");
        Check(fake.SiteModeCalls == beforeSiteMode && !fake.SiteModePublished &&
              PublishCount(fake) == 0 && fake.CustomStatus == NewSiteStatus,
            "MIGA-11 A3: Apply must not publish a new site without confirmation");

        // Confirmed Apply on the new site runs site-mode publication and reports the release.
        string? githubConfirmText = null;
        WhenOwned<Window>(site, prompt =>
        {
            githubConfirmText = string.Join(" ", TextBlocks(prompt.Content).Select(block => block.Text));
            var accept = Buttons(prompt.Content).FirstOrDefault(button => Equals(button.Content, "Опубликовать"));
            accept?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        ClickOf(site, "_apply");
        await WaitFor(() => FieldOf<TextBlock>(site, "_operation").Text == "Сайт настроен, выпуск 1.4.2 опубликован.",
            "Apply new-site publication result");
        Check(githubConfirmText != null && githubConfirmText.Contains("GitHub Releases") &&
              !githubConfirmText.Contains("папк"),
            "MIGA-11 A4: GitHub Apply confirmation names GitHub Releases as the actual source");
        Check(fake.SiteModePublished && fake.SiteModeCalls == beforeSiteMode + 1 && fake.EmptySiteMode &&
              PublishCount(fake) == 0 &&
              FieldOf<string>(site, "_siteUrl") == Origin + "/miga/" &&
              FieldOf<ComboBox>(site, "_channel").SelectedItem as string == "qa",
            "MIGA-11 A3: confirmed Apply on a new site publishes through site-mode and reports the release");
        site.Close();

        // Legacy site Apply follows the same confirmation rule (site-mode --channel publishes).
        var legacySsh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var legacy = (SiteSsh)legacySsh;
        legacy.CustomStatus = LegacyStatus;
        legacy.UpdateCheckResponse = UpToDate142;
        legacy.OwnerRequired = false;
        legacy.SiteModeStatusAfter = LegacyAfterOwner;
        var legacySite = new DownloadSiteWindow(legacySsh, "Test", "example.org", Origin) { ShowActivated = false };
        legacySite.MaxHeight = 760;
        legacySite.Show();
        await WaitFor(() => FieldOf<Button>(legacySite, "_primary").Content as string == "Заменить сайт MIGA",
            "legacy Apply ready");
        FieldOf<RadioButton>(legacySite, "_local").IsChecked = true;
        var beforeLegacyEmptyFolder = legacy.SiteModeCalls;
        ClickOf(legacySite, "_apply");
        await WaitFor(() => FieldOf<TextBlock>(legacySite, "_operation").Text == "Выберите папку с MSI и APK в разделе «Обновления».",
            "Apply legacy folder missing");
        Check(legacy.SiteModeCalls == beforeLegacyEmptyFolder && !legacy.SiteModePublished &&
              PublishCount(legacy) == 0,
            "MIGA-11 A4: Apply legacy with folder source and no files must not create or publish");
        FieldOf<RadioButton>(legacySite, "_local").IsChecked = false;
        var beforeLegacySiteMode = legacy.SiteModeCalls;
        WhenOwned<Window>(legacySite, prompt =>
        {
            var cancel = Buttons(prompt.Content).FirstOrDefault(button => Equals(button.Content, "Отмена"));
            cancel?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        ClickOf(legacySite, "_apply");
        await WaitFor(() => FieldOf<TextBlock>(legacySite, "_operation").Text == "Публикация отменена. Сервер не изменён.",
            "Apply legacy publication cancellation");
        Check(legacy.SiteModeCalls == beforeLegacySiteMode && !legacy.SiteModePublished &&
              PublishCount(legacy) == 0,
            "MIGA-11 A3: Apply must not publish a legacy site without confirmation");
        ConfirmNext(legacySite, "Опубликовать");
        ClickOf(legacySite, "_apply");
        await WaitFor(() => FieldOf<TextBlock>(legacySite, "_operation").Text == "Сайт настроен, выпуск 1.4.2 опубликован.",
            "Apply legacy publication result");
        Check(legacy.SiteModePublished && legacy.SiteModeCalls == beforeLegacySiteMode + 1 &&
              PublishCount(legacy) == 0 &&
              legacy.InputActions.Any(action => action.Contains("--replace-legacy") && action.Contains("--channel qa")),
            "MIGA-11 A3: confirmed Apply on a legacy site publishes through site-mode and reports the release");
        legacySite.Close();
        Console.WriteLine("Site apply publication: new/legacy Apply requires confirmation, site-mode publication is modeled, configured channel is ignored");
    }

    private static async Task CheckApplyFolderSourceAsync()
    {
        T FieldOf<T>(object target, string name) =>
            (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
        void ClickOf(object target, string name) =>
            ((Button)FieldOf<Button>(target, name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task WaitFor(Func<bool> condition, string message)
        {
            for (var i = 0; i < 2000; i++)
            {
                if (condition()) return;
                await Task.Delay(10);
            }
            throw new Exception(message);
        }
        int PublishCount(SiteSsh fake) => fake.Commands.Count(command =>
            command.Contains("github --origin") && command.EndsWith(" --json") &&
            !command.Contains("--check-only"));
        string? StatusValue(string? status, string name)
        {
            using var document = JsonDocument.Parse(status!);
            return document.RootElement.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        async Task RunCase(string status, bool legacy)
        {
            var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
            var fake = (SiteSsh)ssh;
            fake.CustomStatus = status;
            fake.UpdateCheckResponse = UpToDate142;
            fake.OwnerRequired = false;
            fake.SiteModeStatusAfter = legacy ? LegacyAfterOwner : ModernLightStatus;
            // Folder publication requires a signed GitHub release manifest whose SHA-256 matches
            // the selected MSI/APK pair.
            fake.FailGitHubPublication = false;
            fake.FolderSignatureAvailable = true;
            var site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin) { ShowActivated = false };
            site.MaxHeight = 760;
            site.Show();
            await WaitFor(() => FieldOf<Button>(site, "_primary").Content as string ==
                                (legacy ? "Заменить сайт MIGA" : "Создать сайт"),
                "folder Apply window ready");
            FieldOf<ComboBox>(site, "_siteType").SelectedIndex = 0;
            FieldOf<RadioButton>(site, "_local").IsChecked = true;
            typeof(DownloadSiteWindow).GetField("_files", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(site, ("windows.msi", "android.apk"));
            string? confirmText = null;
            WhenOwned<Window>(site, prompt =>
            {
                confirmText = string.Join(" ", TextBlocks(prompt.Content).Select(block => block.Text));
                var accept = Buttons(prompt.Content).FirstOrDefault(button => Equals(button.Content, "Опубликовать"));
                accept?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            ClickOf(site, "_apply");
            await WaitFor(() => FieldOf<TextBlock>(site, "_operation").Text ==
                                 "Сайт настроен, выпуск 1.4.2 опубликован из папки." && fake.PairCleaned,
                "folder Apply result: " + (legacy ? "legacy" : "new"));
            Check(fake.PairApplied && fake.PairCleaned && fake.SiteModePublished && fake.EmptySiteMode &&
                  fake.InputActions.Any(action => action.Contains("--folder '") &&
                                                  action.Contains("--channel qa") &&
                                                  action.Contains("--replace-legacy") == legacy) &&
                  PublishCount(fake) == 0 && !fake.AttemptedGitHub &&
                  StatusValue(fake.CustomStatus, "source") == "folder" &&
                  StatusValue(fake.CustomStatus, "release") == "1.4.2",
                "MIGA-11 A4/R3: folder Apply stages MSI/APK, passes --folder, publishes from folder without a separate github CLI command");
            Check(confirmText != null && confirmText.Contains("папк") && confirmText.Contains("MSI") &&
                  !confirmText.Contains("GitHub"),
                "MIGA-11 A4: folder Apply confirmation names the folder/MSI+APK source");
            Check(typeof(DownloadSiteWindow).GetField("_files", BindingFlags.NonPublic | BindingFlags.Instance)!
                      .GetValue(site) == null &&
                  FieldOf<TextBlock>(site, "_folderDetails").Text.Length == 0,
                "MIGA-11 R5: successful folder Apply clears the selected files and folder details");
            site.Close();
        }
        async Task RunFailure(string status, bool legacy, bool githubUnavailable)
        {
            var ssh = DispatchProxy.Create<ISshManager, SiteSsh>();
            var fake = (SiteSsh)ssh;
            fake.CustomStatus = status;
            fake.UpdateCheckResponse = UpToDate142;
            fake.OwnerRequired = false;
            fake.SiteModeStatusAfter = legacy ? LegacyAfterOwner : ModernLightStatus;
            fake.FailGitHubPublication = githubUnavailable;
            fake.FolderSignatureAvailable = githubUnavailable;
            var site = new DownloadSiteWindow(ssh, "Test", "example.org", Origin) { ShowActivated = false };
            site.MaxHeight = 760;
            site.Show();
            await WaitFor(() => FieldOf<Button>(site, "_primary").Content as string ==
                                (legacy ? "Заменить сайт MIGA" : "Создать сайт"),
                "folder failure window ready");
            FieldOf<ComboBox>(site, "_siteType").SelectedIndex = 0;
            FieldOf<RadioButton>(site, "_local").IsChecked = true;
            typeof(DownloadSiteWindow).GetField("_files", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(site, ("windows.msi", "android.apk"));
            WhenOwned<Window>(site, prompt =>
            {
                var accept = Buttons(prompt.Content).FirstOrDefault(button => Equals(button.Content, "Опубликовать"));
                accept?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            ClickOf(site, "_apply");
            var expectedError = githubUnavailable
                ? "GitHub недоступен. Повторите проверку позже."
                : "Подпись выпуска не подтверждена. Выберите доверенные MSI и APK одной версии.";
            await WaitFor(() => FieldOf<TextBlock>(site, "_operation").Text == expectedError && fake.PairCleaned,
                "folder Apply failure: " + (githubUnavailable ? "github_unavailable" : "folder_signature_mismatch"));
            Check(fake.CustomStatus == status && !fake.SiteModePublished && !fake.PairApplied &&
                  fake.PairCleaned && PublishCount(fake) == 0 && !fake.AttemptedGitHub &&
                  typeof(DownloadSiteWindow).GetField("_files", BindingFlags.NonPublic | BindingFlags.Instance)!
                      .GetValue(site) != null,
                "MIGA-11 R3: folder Apply with unavailable GitHub or missing signed manifest must not publish or change the site");
            site.Close();
        }
        // Fake model for the configured-site folder publication path (github --folder).
        var probeSsh = DispatchProxy.Create<ISshManager, SiteSsh>();
        var probe = (SiteSsh)probeSsh;
        async Task<string> GithubFolder() => await probeSsh.ExecuteCheckedAsync(
            "github --origin 'https://mirror.example.org' --channel qa --folder '/var/lib/miga-mirror/staging/probe' --json",
            TimeSpan.FromSeconds(5), (_, _) => Task.CompletedTask, CancellationToken.None);
        probe.FailGitHubPublication = true;
        Check((await GithubFolder()).Contains("github_unavailable"),
            "MIGA-11 R3: fake folder publication fails with github_unavailable when GitHub is down");
        probe.FailGitHubPublication = false;
        probe.FolderSignatureAvailable = false;
        Check((await GithubFolder()).Contains("folder_signature_mismatch"),
            "MIGA-11 R3: fake folder publication fails without a matching signed GitHub manifest");
        probe.FolderSignatureAvailable = true;
        Check((await GithubFolder()).Contains("\"ok\":true"),
            "MIGA-11 R3: fake folder publication succeeds with a matching signed GitHub manifest");

        await RunCase(NewSiteStatus, legacy: false);
        await RunCase(LegacyStatus, legacy: true);
        await RunFailure(NewSiteStatus, legacy: false, githubUnavailable: true);
        await RunFailure(NewSiteStatus, legacy: false, githubUnavailable: false);
        await RunFailure(LegacyStatus, legacy: true, githubUnavailable: true);
        Console.WriteLine("Site apply folder source: staged MSI/APK uses site-mode --folder, confirmation names folder/MSI+APK, signed GitHub manifest required");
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
        await WaitFor(() => F<SiteBanner>("_summaryBanner").TitleText.Text.StartsWith("Сайт актуален"),
            "portal_state_failed window ready");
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
        var dialog = new DownloadSiteWindow(ssh, "Test", "example.org", null)
            { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        var attempts = 0;
        bool testing = true;
        dialog.Closing += (_, e) =>
        {
            if (testing) { attempts++; e.Cancel = true; }
        };
        dialog.ContentRendered += (_, _) =>
        {
            try
            {
                var cancel = (Button)typeof(DownloadSiteWindow).GetField("_cancel", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dialog)!;
                var close = ((Panel)cancel.Parent).Children.OfType<Button>().Single(b => b.IsCancel);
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
                else if (setup.EndsWith("bash install-admin.sh --mirror-only"))
                {
                    MirrorOnly = true;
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
            if (command.Contains("site-update --origin 'https://mirror.example.org' --channel 'qa'"))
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
