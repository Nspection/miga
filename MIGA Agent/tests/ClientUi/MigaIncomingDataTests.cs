using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MIGA_Agent;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;
using QRCoder;

internal static class MigaIncomingDataTests
{
    internal static async Task RunAsync(string dir)
    {
        const string key = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string id = "AAAAAAAAAAAAAAAAAAAAAA";
        string vpnJson = $$"""{"v":2,"host":"8.8.8.8","ports":[12000,12005],"server_key":"{{key}}","server_secret":"{{key}}","client_id":"{{id}}","client_secret":"{{key}}"}""";
        string vpn = "miga2:" + Convert.ToBase64String(UserPackageCodec.Utf8.GetBytes(vpnJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string settings = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "user-package-v1.json"));
        var config = new ClientConfigService(Path.Combine(dir, "incoming-data-client.json"));
        var adminConfig = new AdminConfigService(Path.Combine(dir, "incoming-data-admin.json"));
        var dialogs = DispatchProxy.Create<IDialogService, MockDialogs>();
        var model = new MainViewModel(new Offline(), config, dialogs);
        await model.Initialization;

        var window = new MainWindow(model, new NotificationCenter(), dialogs, adminConfig);
        window.Show();
        try
        {
            async Task VerifyPreviewAsync(Func<Task<bool>> open, string expectedTitle)
            {
                Exception? failure = null;
                _ = window.Dispatcher.InvokeAsync(async () =>
                {
                    Window? preview = null;
                    try
                    {
                        var deadline = DateTime.UtcNow.AddSeconds(3);
                        while (preview == null && DateTime.UtcNow < deadline)
                        {
                            preview = window.OwnedWindows.Cast<Window>().FirstOrDefault(child => child.IsVisible);
                            if (preview == null) await Task.Delay(10);
                        }
                        Check(preview?.Title == expectedTitle, "wrong preview for incoming MIGA data");
                    }
                    catch (Exception error) { failure = error; }
                    finally { preview?.Close(); }
                }, DispatcherPriority.Background);
                Check(!await open(), "closing a preview applied incoming data");
                if (failure != null) throw failure;
            }

            foreach (var (name, value, title) in new[]
            {
                ("settings", settings, "Импорт .miga"), ("vpn", vpn, "Импорт приглашения")
            })
            {
                string path = Path.Combine(dir, name + ".miga");
                await File.WriteAllTextAsync(path, value);
                string payload = await ClientFileActivation.ReadFileAsync(path);
                await VerifyPreviewAsync(() => window.OpenUserPackageAsync(payload), title);
            }

            await VerifyPreviewAsync(() => ForwardFromSecondProcessAsync(window, Path.Combine(dir, "vpn.miga"), vpn), "Импорт приглашения");
            Console.WriteLine("A second process opened a .miga file in the running WPF window");

            foreach (var (name, value, title) in new[]
            {
                ("vpn", vpn, "Импорт приглашения")
            })
            {
                string path = Path.Combine(dir, name + ".png");
                using var generator = new QRCodeGenerator();
                using var data = generator.CreateQrCode(value, QRCodeGenerator.ECCLevel.M);
                using var qr = new PngByteQRCode(data);
                await File.WriteAllBytesAsync(path, qr.GetGraphic(6));
                string decoded = MigaQrScanWindow.ReadInvitationImage(path);
                Check(decoded == value, "QR image changed the original invitation");
                await VerifyPreviewAsync(() => window.OpenUserPackageAsync(decoded), title);
            }

            var png = Path.Combine(dir, "vpn.png");
            var bitmap = BitmapDecoder.Create(new Uri(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var gray = new FormatConvertedBitmap(bitmap, PixelFormats.Gray8, null, 0);
            byte[] pixels = new byte[gray.PixelWidth * gray.PixelHeight];
            gray.CopyPixels(pixels, gray.PixelWidth, 0);
            Check(InvitationQrReader.ReadFrame(pixels, gray.PixelWidth, gray.PixelHeight) == vpn,
                "scanner could not read the synthetic camera frame");
            Console.WriteLine("Personal invitation from a QR image and a synthetic camera frame passed.");

            var blank = Path.Combine(dir, "without-qr.png");
            var white = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Gray8, null, Enumerable.Repeat((byte)255, 1024).ToArray(), 32);
            var pngEncoder = new PngBitmapEncoder();
            pngEncoder.Frames.Add(BitmapFrame.Create(white));
            using (var stream = File.Create(blank)) pngEncoder.Save(stream);

            async Task DriveAddAsync(string? file, string? expected, string? errorText = null, bool administration = false)
            {
                int picks = 0;
                var add = new MigaAddServerWindow(window, _ => { picks++; return file; }, administration);
                Exception? failure = null;
                _ = add.Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        Button ButtonNamed(string label) => Elements(add).OfType<Button>()
                            .Single(button => Equals(button.Content, label));
                        Check(ButtonNamed("Добавить по QR").IsVisible, "the QR input is missing");
                        Check(Elements(add).OfType<Button>().Any(button => Equals(button.Content, "Новый сервер")) != administration,
                            "the administration import should only offer invitation inputs");
                        var fileButton = ButtonNamed("Из файла");
                        fileButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (expected == null)
                        {
                            var deadline = DateTime.UtcNow.AddSeconds(3);
                            while (!fileButton.IsEnabled && DateTime.UtcNow < deadline)
                                await Task.Delay(10);
                            Check(add.IsVisible && fileButton.IsEnabled, "add dialog did not return after failure");
                            if (errorText != null)
                                Check(Elements(add).OfType<TextBlock>().Any(text => text.Text == errorText), "incorrect non-QR feedback");
                            add.Close();
                        }
                    }
                    catch (Exception error) { failure = error; add.Close(); }
                }, DispatcherPriority.Background);
                string? result = add.Read()?.Payload;
                if (failure != null) throw failure;
                Check(result == expected && picks == 1, "add entry picked a file again or misread input");
                if (result != null && administration)
                    Check(MigaIncomingData.DecodeInvitation(result).Invitation == vpn, "administration input changed the invitation");
                else if (result != null)
                    await VerifyPreviewAsync(() => window.OpenUserPackageAsync(result), "Импорт приглашения");
            }

            await DriveAddAsync(Path.Combine(dir, "vpn.miga"), vpn);
            await DriveAddAsync(Path.Combine(dir, "vpn.png"), vpn);
            await DriveAddAsync(Path.Combine(dir, "vpn.miga"), vpn, administration: true);
            await DriveAddAsync(Path.Combine(dir, "vpn.png"), vpn, administration: true);
            await DriveAddAsync(blank, null, "QR-код не найден.");
            await DriveAddAsync(null, null);
            Console.WriteLine("Add Server file picker, PNG and cancellation passed in both sections.");

            foreach (bool administration in new[] { false, true })
            {
                var add = new MigaAddServerWindow(window, _ => throw new InvalidOperationException("unexpected file picker"), administration);
                var drive = add.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        Button Find(string title) => Elements(add).OfType<Button>().Single(b => Equals(b.Content, title));
                        void Click(string title) => Find(title).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        add.UpdateLayout();
                        UnifiedServersTests.Capture(add, $"import-source-{administration}.png");
                        Click("Ввести текст");
                        add.UpdateLayout();
                        UnifiedServersTests.Capture(add, $"import-text-{administration}.png");
                        var input = Elements(add).OfType<TextBox>().Single(box => box.IsVisible && box.AcceptsReturn);
                        Check(!input.IsUndoEnabled && !Find("Продолжить").IsEnabled, "empty text or undo history enabled");
                        input.Text = "invalid invitation";
                        Click("Продолжить");
                        Check(add.IsVisible, "invalid invitation passed text validation");
                        input.Text = vpn;
                        Click("‹ Назад");
                        Check(input.Text.Length == 0 && !input.CanUndo, "return kept the invitation");
                        Click("Ввести текст");
                        input.Text = "\uFEFF\r\n" + vpn + "\r\n";
                        Check(Find("Продолжить").IsEnabled, "text submission disabled");
                        Click("Продолжить");
                        Check(!add.IsVisible && input.Text.Length == 0 && !input.CanUndo, "closing kept the invitation");
                    }
                    finally { if (add.IsVisible) add.Close(); }
                }, DispatcherPriority.Background);
                var result = add.Read();
                await drive;
                Check(result is (MigaAddServerWindow.Method.Import, string entered) && entered == vpn,
                    "text differs from file input");
                if (!administration)
                    await VerifyPreviewAsync(() => window.OpenUserPackageAsync(result!.Value.Payload!), "Импорт приглашения");
            }
            Console.WriteLine("Pasted invitation and validation passed in both sections.");

            var addByQr = new MigaAddServerWindow(window);
            Exception? scannerFailure = null;
            var openScanner = addByQr.Dispatcher.InvokeAsync(() =>
            {
                var qrButton = Elements(addByQr).OfType<Button>().Single(button => Equals(button.Content, "Добавить по QR"));
                _ = addByQr.Dispatcher.InvokeAsync(() =>
                {
                    var scanner = addByQr.OwnedWindows.OfType<MigaQrScanWindow>().SingleOrDefault();
                    try
                    {
                        Check(scanner != null && Elements(scanner).OfType<Button>().Any(button =>
                            Equals(button.Content, "Открыть изображение…") && button.IsEnabled),
                            "QR image input is unavailable when opening the scanner from Add Server");
                    }
                    catch (Exception error) { scannerFailure = error; }
                    finally { scanner?.Close(); }
                }, DispatcherPriority.Background);
                try { qrButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
                finally { addByQr.Close(); }
            }, DispatcherPriority.Background);
            Check(addByQr.Read() == null, "closing the QR scanner imported data");
            await openScanner;
            if (scannerFailure != null) throw scannerFailure;
            Console.WriteLine("QR input chooser passed without opening a camera.");

            var chooseSource = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = window.OwnedWindows.OfType<MigaAddServerWindow>().Single();
                try
                {
                    var choices = Elements(dialog).OfType<Button>().Where(button => button.IsVisible).ToArray();
                    Check(choices.Select(button => button.Content).SequenceEqual(new[] { "Новый сервер", "Из файла", "Ввести текст", "Добавить по QR" }),
                        "the home Add Server dialog did not show exactly the four expected actions in order");
                    var positions = choices.Select(button => button.TranslatePoint(new Point(), dialog)).ToArray();
                    Check(dialog.SizeToContent == SizeToContent.WidthAndHeight && positions[0].X == positions[1].X && positions[1].X == positions[2].X && positions[2].X == positions[3].X &&
                          positions[0].Y < positions[1].Y && positions[1].Y < positions[2].Y && positions[2].Y < positions[3].Y,
                        "the home Add Server dialog did not size to its vertical actions");
                    Check(choices.All(button => Math.Abs(button.ActualWidth - choices[0].ActualWidth) < .1 &&
                          button.HorizontalContentAlignment == HorizontalAlignment.Center),
                        "the Add Server actions did not have equal widths and centered labels");
                }
                finally { dialog.Close(); }
            }, DispatcherPriority.Background);
            ((Button)window.FindName("HomeAddServerButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await chooseSource;

            try
            {
                MigaIncomingData.ValidateQr(settings);
                throw new InvalidOperationException("settings accepted from a QR");
            }
            catch (InvalidDataException) { }
            Check((await config.LoadAsync()).Servers.Count == 0 && !File.Exists(adminConfig.FilePath),
                "reading or cancelling a preview saved a profile or grant");
        }
        finally { window.Close(); }
        await VerifyAdministrativeImportAsync(dir, vpn);
        await VerifyDualAccessPersistenceAsync(dir, vpn);
        Console.WriteLine("MIGA inputs: settings/VPN .miga, VPN PNG QR, correct WPF previews, Add Server file and QR choices, non-QR and cancellation passed");
    }

    internal static async Task RunConfirmedAccessAsync(string dir)
    {
        string invitation = QuickVpsTests.MakeInvitation("8.8.8.8", 3, 1);
        await VerifyAdministrativeImportAsync(dir, invitation);
        await VerifyDualAccessPersistenceAsync(dir, invitation);
        await VerifyReplacementAsync(dir, invitation);
        await VerifyAdministrativeReplacementAsync(dir, invitation);
        await VerifyMigratedProfileAsync(dir, invitation);
        await VerifyLegacyAdministrationAsync(dir, invitation);
    }

    internal static async Task RunLegacyStartupAsync(string directory)
    {
        string root = Path.Combine(directory, "state");
        var previousBase = UserStateDirectory.BaseOverride;
        UserStateDirectory.BaseOverride = root;
        try
        {
            await VerifyCorruptLegacyStateAsync(directory);
            await VerifyUnwritableLegacyStateAsync(directory);
        }
        finally { UserStateDirectory.BaseOverride = previousBase; }
    }

    private static async Task VerifyCorruptLegacyStateAsync(string directory)
    {
        string old = new('1', 32);
        string removed = new('2', 32);
        string added = new('3', 32);
        var config = new ClientConfigService(Path.Combine(directory, "corrupt-state-client.json"));
        var admin = new AdminConfigService(Path.Combine(directory, "corrupt-state-admin.json"));
        var dialogs = DispatchProxy.Create<IDialogService, MockDialogs>();
        var access = new AdministrativeImportAccess(old, added) { AdminReady = true };
        access.Values[old] = QuickVpsTests.MakeInvitation("8.8.8.8", 3, 1);
        access.Values[removed] = ChangeClientId(access.Values[old], "removed");
        access.Values[added] = access.Values[old];
        var tunnel = new ReplacementTunnel();
        await config.SaveAsync(new ClientConfig { DnsResolverEnabled = false, PrimaryProfileId = old,
            Servers = [StartupProfile(old, "keep.example"), StartupProfile(removed, "removed.example")] });
        await admin.SaveAsync([], [removed]);

        var initial = new MainViewModel(tunnel, config, dialogs, access);
        await initial.Initialization;
        using (var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), admin) { AdminModel = initial })
        {
            await panel.ActivateAsync();
            Check(panel.HasAdministrativeProfile(initial.SavedClientProfiles.First()), "confirmed role was not discovered");
        }
        string state = Path.Combine(UserStateDirectory.ForConfig(config.ConfigFilePath), "legacy-administration-profiles.json");
        var original = await File.ReadAllBytesAsync(state);
        using (File.Open(state, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = new MainViewModel(tunnel, config, dialogs, access);
            await locked.Initialization;
            CheckStartupVpn(locked, old);
            Check(!locked.CanDiscoverLegacyAdministration(old, old), "a locked snapshot yielded discovery candidates");
        }
        await File.WriteAllTextAsync(state, "[");
        var afterFailure = new MainViewModel(tunnel, config, dialogs, access);
        await afterFailure.Initialization;
        CheckStartupVpn(afterFailure, old);
        Check(!afterFailure.CanDiscoverLegacyAdministration(old, old), "corrupt state yielded discovery candidates");
        using (var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), admin) { AdminModel = afterFailure })
        {
            await panel.ActivateAsync();
            Check(panel.HasAdministrativeProfile(afterFailure.SavedClientProfiles.First()) &&
                !panel.HasAdministrativeProfile(afterFailure.SavedClientProfiles.Last()), "stored proof or deletion was lost");
        }

        var snapshot = await config.ReadSnapshotAsync();
        snapshot.Config.Servers.Add(StartupProfile(added, "new.example"));
        Check(await config.TrySaveAsync(snapshot.Config, snapshot), "failed to write VPN with corrupt migration state");
        var retry = new MainViewModel(tunnel, config, dialogs, access);
        await retry.Initialization;
        CheckStartupVpn(retry, old);
        Check(!retry.CanDiscoverLegacyAdministration(added, added), "retry included a VPN added during failure");

        await File.WriteAllBytesAsync(state, original);
        var restored = new MainViewModel(tunnel, config, dialogs, access);
        await restored.Initialization;
        CheckStartupVpn(restored, old);
        Check(restored.CanDiscoverLegacyAdministration(old, old) && !restored.CanDiscoverLegacyAdministration(added, added),
            "restoring the original snapshot widened the cohort");
        using (var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), admin) { AdminModel = restored })
        {
            await panel.ActivateAsync();
            Check(restored.SavedClientProfiles.Count(panel.HasAdministrativeProfile) == 1 &&
                access.Probes.SequenceEqual([old]), "recovered snapshot changed confirmed, removed or new roles");
        }
        Console.WriteLine("Locked and corrupt cohort: VPN ID, DNS and rules loaded; positive proof survived; restored snapshot excluded new and removed profiles.");
    }

    private static async Task VerifyUnwritableLegacyStateAsync(string directory)
    {
        string old = new('4', 32);
        string added = new('5', 32);
        var config = new ClientConfigService(Path.Combine(directory, "unwritable-state-client.json"));
        var dialogs = DispatchProxy.Create<IDialogService, MockDialogs>();
        var access = new AdministrativeImportAccess(old, added);
        await config.SaveAsync(new ClientConfig { DnsResolverEnabled = false, PrimaryProfileId = old,
            Servers = [StartupProfile(old, "keep.example")] });
        var dir = new DirectoryInfo(UserStateDirectory.ForConfig(config.ConfigFilePath));
        var permissions = dir.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        var blocked = new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
        permissions.AddAccessRule(blocked);
        dir.SetAccessControl(permissions);
        try
        {
            var model = new MainViewModel(new Offline(), config, dialogs, access);
            await model.Initialization;
            CheckStartupVpn(model, old);
            Check(!model.CanDiscoverLegacyAdministration(old, old), "an unwritten snapshot granted discovery");
            var snapshot = await config.ReadSnapshotAsync();
            snapshot.Config.Servers.Add(StartupProfile(added, "new.example"));
            Check(await config.TrySaveAsync(snapshot.Config, snapshot), "auxiliary write failure blocked a VPN save");
        }
        finally
        {
            permissions.RemoveAccessRuleSpecific(blocked);
            dir.SetAccessControl(permissions);
        }
        var reopened = new MainViewModel(new Offline(), config, dialogs, access);
        await reopened.Initialization;
        CheckStartupVpn(reopened, old);
        Check(reopened.CanDiscoverLegacyAdministration(old, old) && !reopened.CanDiscoverLegacyAdministration(added, added),
            "restart after write failure froze the post-edit profiles");
        Check((await config.LoadAsync()).Servers.Count == 2, "VPN save was lost");
        Console.WriteLine("Denied cohort creation: VPN started and saved; restart loaded the frozen pre-edit cohort without the new VPN.");
    }

    private static ServerEntry StartupProfile(string id, string domain) => new()
    {
        ProfileId = id, ServerIp = "8.8.8.8", ConnectionName = id,
        ControlPorts = new() { Start = 12000, End = 12001 }, RedirectDomains = [domain]
    };

    private static void CheckStartupVpn(MainViewModel model, string id)
    {
        var profile = model.SavedClientProfiles.Single(row => row.ProfileId == id);
        Check(profile.Enabled && !profile.RequiresInvitation && !model.DnsResolverEnabled &&
            profile.ToServerEntry(true).RedirectDomains.SequenceEqual(["keep.example"]), "VPN startup lost its ID, setting, or rule");
    }

    private static async Task VerifyAdministrativeImportAsync(string directory, string invitation)
    {
        const string route = "Existing route";
        string routeId = new('a', 32);
        string importedId = new('b', 32);
        var config = new ClientConfigService(Path.Combine(directory, "administrative-import.json"));
        var admin = new AdminConfigService(Path.Combine(directory, "administrative-import-ssh.json"));
        var access = new AdministrativeImportAccess(routeId, importedId);
        var dialogs = DispatchProxy.Create<IDialogService, MockDialogs>();
        var before = new ClientConfig
        {
            PrimaryProfileId = routeId,
            Servers = [new() { ProfileId = routeId, ConnectionName = route, ServerIp = "192.0.2.11",
                RedirectDomains = ["keep.example"] }]
        };
        await config.SaveAsync(before);
        var model = new MainViewModel(new Offline(), config, dialogs, access);
        await model.Initialization;
        var window = new MainWindow(model, new NotificationCenter(), dialogs, admin);
        window.Show();
        try
        {
            await ConfirmAsync(invitation, InvitationImportSource.Administration, approve: false, vpn: true, management: false);
            Check((await config.LoadAsync()).Servers.Count == 1 && access.Imports == 0, "cancelling wrote an access");

            string pending = ChangeClientId(invitation, "MIGA16");
            await ConfirmAsync(pending, InvitationImportSource.MyServers, approve: false, vpn: true, management: true);
            await ConfirmAsync(pending, InvitationImportSource.External, approve: false, vpn: false, management: true);
            Check((await config.LoadAsync()).Servers.Count == 1 && access.Imports == 0, "administrative preview wrote an access");

            await ConfirmAsync(invitation, InvitationImportSource.Administration, approve: true, vpn: true, management: false);
            var saved = await config.LoadAsync();
            var added = saved.Servers.Single(row => row.ProfileId == importedId);
            var unchanged = saved.Servers.Single(row => row.ProfileId == routeId);
            Check(!added.HiddenFromRoutes && !added.Enabled && !added.LocalAdminOnly && saved.PrimaryProfileId == routeId &&
                unchanged.RedirectDomains.SequenceEqual(["keep.example"]) && access.Imports == 1 && !File.Exists(admin.FilePath),
                "legacy import failed to persist only neutral VPN or changed the existing profile");
            await ConfirmAsync(invitation, InvitationImportSource.Exchange, approve: true, vpn: false, management: false);
            Check(access.Imports == 1, "reopening the invitation duplicated a profile");

            async Task ConfirmAsync(string value, InvitationImportSource source, bool approve, bool vpn, bool management)
            {
                Exception? failure = null;
                var automate = window.Dispatcher.InvokeAsync(async () =>
                {
                    Window? dialog = null;
                    try
                    {
                        var deadline = DateTime.UtcNow.AddSeconds(4);
                        while (dialog == null && DateTime.UtcNow < deadline)
                        {
                            dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault(child => child.IsVisible);
                            if (dialog == null) await Task.Delay(10);
                        }
                        Check(dialog?.Title == "Импорт приглашения", "short invitation confirmation is missing");
                        var notice = ((TextBlock)dialog!.FindName("MessageTextBlock")).Text;
                        Check(notice.Contains("Мои серверы") == vpn && notice.Contains("Администрирование") == management,
                            "confirmation listed different bindings");
                        if (management) Check(notice.Contains("привяжется к этому устройству"), "device warning is missing");
                        if (approve)
                            ((Button)dialog.FindName("AcceptButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        else
                        {
                            Check(dialog.FindName("DeclineButton") is Button { IsCancel: true, Content: "Отмена" },
                                "short confirmation is missing the cancel action");
                            dialog.Close();
                        }
                    }
                    catch (Exception error) { failure = error; dialog?.Close(); }
                }, DispatcherPriority.Background);
                bool imported = await window.OpenUserPackageAsync(value, source);
                await (await automate);
                if (failure != null) throw failure;
                Check(imported == approve, "the result did not follow the explicit confirmation");
            }
        }
        finally { window.Close(); }

        var reopened = new MainViewModel(new Offline(), config, dialogs, access);
        await reopened.Initialization;
        Check(reopened.RouteClientProfiles.Select(profile => profile.ProfileId).ToHashSet().SetEquals([routeId, importedId]),
            "reopening MIGA lost the VPN access");
        Console.WriteLine("Short confirmation, offline role-less import, cancellation, duplicate and restart passed.");
    }

    private static string ChangeClientId(string invitation, string prefix)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse(ProtocolInvitation.Decode(invitation[6..]))!.AsObject();
        byte[] id = new byte[16];
        System.Text.Encoding.ASCII.GetBytes(prefix).CopyTo(id, 0);
        data["client_id"] = Encode(id);
        return "miga2:" + Encode(UserPackageCodec.Utf8.GetBytes(data.ToJsonString()));

        static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static async Task VerifyDualAccessPersistenceAsync(string directory, string invitation)
    {
        string existingId = new('a', 32);
        string addedId = new('b', 32);
        string bound = ChangeClientId(invitation, "MIGA17");
        string unbound = ChangeClientId(invitation, "MIGA16");
        var access = new AdministrativeImportAccess(existingId, addedId);
        var config = new ClientConfigService(Path.Combine(directory, "dual-invitation.json"));
        var dialogs = DispatchProxy.Create<IDialogService, MockDialogs>();
        var model = new MainViewModel(new Offline(), config, dialogs, access);
        await model.Initialization;
        var plan = await model.PlanInvitationAsync(unbound, "VPS", InvitationImportSource.MyServers, null, null,
            (row, _) => row.LocalAdminOnly);
        Check(plan.AddVpn && plan.AddAdministration, "both requested access types must be planned");
        var operation = new PendingInvitation(InvitationImportJournal.Id(ProtocolInvitation.Parse(bound)), bound, "VPS",
            InvitationImportSource.MyServers, null, null, plan.Effects);
        model.InvitationImports.Save(operation);
        Check(await model.CommitInvitationAsync(plan, operation, bound) == addedId, "dual commit returned the wrong profile");
        var reopened = new MainViewModel(new Offline(), config, dialogs, access);
        await reopened.Initialization;
        var duplicate = await reopened.PlanInvitationAsync(bound, "VPS", InvitationImportSource.MyServers, null, null,
            (row, _) => row.LocalAdminOnly);
        Check(duplicate.IsEmpty && access.Imports == 1, "restart lost or duplicated one of the requested bindings");
        var stored = (await config.LoadAsync()).Servers.Single();
        Check(!stored.HiddenFromRoutes && stored.LocalAdminOnly && !stored.Enabled,
            "both bindings must persist without enabling VPN");
        Console.WriteLine("Confirmed dual access persisted atomically and reopened with one credential.");
    }

    private static async Task VerifyReplacementAsync(string directory, string invitation)
    {
        string existing = new('a', 32);
        string added = new('b', 32);
        var access = new AdministrativeImportAccess(existing, added);
        var config = new ClientConfigService(Path.Combine(directory, "verified-replacement.json"));
        var dialogs = DispatchProxy.Create<IDialogService, MockDialogs>();
        static bool HasAdmin(ServerEntry row, ProtocolInvitation _) => row.LocalAdminOnly;
        string bound = ChangeClientId(invitation, "MIGA17");
        var endpoint = ProtocolInvitation.Parse(invitation);
        var empty = new ServerEntry { ConnectionName = "Пустой VPS", ServerIp = endpoint.Host,
            SharedId = Guid.NewGuid().ToString("D"), RequiresInvitation = true, Enabled = false,
            ControlPorts = new() { Start = endpoint.FirstPort, End = endpoint.LastPort } };
        await config.SaveAsync(new ClientConfig { Servers = [empty] });
        var model = new MainViewModel(new Offline(), config, dialogs, access);
        await model.Initialization;
        try
        {
            await model.PlanInvitationAsync(bound, "VPS", InvitationImportSource.MyServers, null, null, HasAdmin);
            throw new InvalidOperationException("accepted a bound bearer in an empty matching profile");
        }
        catch (InvalidDataException) { }
        Check(access.Imports == 0, "rejecting a foreign bound credential wrote access");

        var previousData = System.Text.Json.Nodes.JsonNode.Parse(ProtocolInvitation.Decode(invitation[6..]))!.AsObject();
        previousData["client_secret"] = Convert.ToBase64String(Enumerable.Repeat((byte)42, 32).ToArray())
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        previousData["ports"] = new System.Text.Json.Nodes.JsonArray(11990, 11991);
        string previous = "miga2:" + Convert.ToBase64String(UserPackageCodec.Utf8.GetBytes(previousData.ToJsonString()))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Check(ProtocolInvitation.Parse(previous).ClientId == endpoint.ClientId, "replacement fixture needs the same client ID");
        access.Values[existing] = previous;
        var original = new ServerEntry { ProfileId = existing, ConnectionName = "VPS",
            ServerIp = "8.8.8.8", Enabled = true, ControlPorts = new() { Start = 11990, End = 11991 },
            RedirectDomains = ["rule.example"] };
        await config.SaveAsync(new ClientConfig { Servers = [original], PrimaryProfileId = existing });
        var tunnel = new ReplacementTunnel();
        model = new MainViewModel(tunnel, config, dialogs, access);
        await model.Initialization;
        var plan = await model.PlanInvitationAsync(invitation, "VPS", InvitationImportSource.Replacement,
            UserPackageExchange.ExchangeId(original), existing, HasAdmin);
        Check(plan.DeferredVpnReplacement, "replacement must be staged for Apply");
        await VerifyConflictDialogAsync(model, config, dialogs, invitation, directory);
        var changed = await config.LoadAsync();
        changed.LogLevel = changed.LogLevel == "debug" ? "none" : "debug";
        await config.SaveAsync(changed);
        try
        {
            await model.CommitInvitationAsync(plan, new("stale", invitation, "VPS", InvitationImportSource.Replacement, null,
                existing, plan.Effects), invitation);
            throw new InvalidOperationException("stale invitation plan wrote access");
        }
        catch (IOException) { }
        model = new MainViewModel(tunnel, config, dialogs, access);
        await model.Initialization;
        plan = await model.PlanInvitationAsync(invitation, "VPS", InvitationImportSource.Replacement,
            UserPackageExchange.ExchangeId(original), existing, HasAdmin);
        await model.CommitInvitationAsync(plan, new("test", invitation, "VPS", InvitationImportSource.Replacement, null,
            existing, plan.Effects), invitation);
        var prior = (await config.LoadAsync()).Servers.Single();
        Check(prior.ControlPorts.Start == 11990 && prior.StoredCredentialId == existing && access.Imports == 0 &&
            model.HasUnsavedNetworkDraft && tunnel.Started == 0 && tunnel.Stopped == 0,
            "confirmation changed the working VPN or failed to stage the replacement");
        var reopened = new MainViewModel(tunnel, config, dialogs, access);
        await reopened.Initialization;
        Check(!reopened.HasUnsavedNetworkDraft && reopened.SavedClientProfiles.Single().StoredCredentialId == existing,
            "restart did not restore the previous VPN credential");
        model.DiscardNetworkDraft();
        Check(!model.HasUnsavedNetworkDraft && (await config.LoadAsync()).Servers.Single().StoredCredentialId == existing,
            "discard changed the working credential");
        await model.CommitInvitationAsync(plan, new("test", invitation, "VPS", InvitationImportSource.Replacement, null,
            existing, plan.Effects), invitation);
        Check(await model.SaveAndApplyConfigurationAsync(), $"Apply rejected replacement: {model.ApplyPreparedError}");
        var updated = (await config.LoadAsync()).Servers.Single();
        Check(updated.ProfileId == existing && updated.StoredCredentialId == added &&
            updated.ControlPorts.Start == endpoint.FirstPort && updated.ControlPorts.End == endpoint.LastPort &&
            tunnel.Started == 1 && tunnel.Stopped == 1 &&
            updated.RedirectDomains.SequenceEqual(["rule.example"]) && access.Imports == 1 && !access.Values.ContainsKey(existing) &&
            access.Values[added] == invitation,
            $"Apply replacement mismatch: credential changed={updated.StoredCredentialId == added}, ports={updated.ControlPorts.Start}, " +
            $"starts={tunnel.Started}, stops={tunnel.Stopped}, imports={access.Imports}");
        Console.WriteLine("Foreign bound access rejected. VPN replacement kept old access until Apply, kept rules and supported discard.");
    }

    private static async Task VerifyMigratedProfileAsync(string directory, string invitation)
    {
        string previous = new('c', 32);
        string added = new('d', 32);
        var access = new AdministrativeImportAccess(previous, added);
        string path = Path.Combine(directory, "migrated-profile-client.json");
        await File.WriteAllTextAsync(path, """
            {"servers":[{"server_ip":"192.0.2.10","connection_name":"Прежний профиль","enabled":false,
            "server_ports":{"start":10000,"end":15000},"encryption":{"xor_key":"obsolete","swap_key":"obsolete"},
            "redirect_processes":["app.exe"],"redirect_domains":["rule.example"],"redirect_ips":["192.0.2.17"]}]}
            """);
        var config = new ClientConfigService(path);
        var first = (await config.LoadAsync()).Servers.Single();
        var stable = first.SharedId ?? throw new InvalidOperationException("legacy row has no stable exchange ID");
        Check(first.RequiresInvitation && (await config.LoadAsync()).Servers.Single().SharedId == stable,
            "legacy read generated two different identities");
        var dialogs = DispatchProxy.Create<IDialogService, MockDialogs>();
        var model = new MainViewModel(new Offline(), config, dialogs, access);
        await model.Initialization;
        var choice = await model.PlanInvitationAsync(invitation, "VPN", InvitationImportSource.Replacement, null, stable, (_, _) => false);
        Check(choice.Choices.Any(option => option.Key == "update-profile") &&
            choice.Choices.Any(option => option.Key == "separate"), "changed address offered no update inside the selected row");
        await VerifyProfileCancellationAsync(directory, model, dialogs, invitation);
        Check((await config.LoadAsync()).Servers.Single().SharedId == stable && access.Imports == 0,
            "cancelling a selected-row import changed the legacy row");
        var plan = await model.PlanInvitationAsync(invitation, "VPN", InvitationImportSource.Replacement,
            "update-profile", stable, (_, _) => false);
        await model.CommitInvitationAsync(plan, new("migration", invitation, "VPN", InvitationImportSource.Replacement,
            "update-profile", stable, plan.Effects), invitation);
        var reopened = new MainViewModel(new Offline(), config, dialogs, access);
        await reopened.Initialization;
        var updated = (await config.LoadAsync()).Servers.Single();
        Check(updated.SharedId == stable && updated.ProfileId == added && updated.StoredCredentialId == added &&
            updated.ServerIp == ProtocolInvitation.Parse(invitation).Host && !updated.RequiresInvitation &&
            updated.RedirectProcesses.SequenceEqual(first.RedirectProcesses) && updated.RedirectIps.SequenceEqual(first.RedirectIps) &&
            updated.RedirectDomains.SequenceEqual(first.RedirectDomains), "migration lost its row, new endpoint, or rules");
        Console.WriteLine("Selected legacy profile kept its exchange ID and all rules after endpoint change and restart.");
    }

    private static async Task VerifyProfileCancellationAsync(string directory, MainViewModel model, IDialogService dialogs,
        string invitation)
    {
        var application = Application.Current;
        var previousMain = application.MainWindow;
        var main = new MainWindow(model, new NotificationCenter(), dialogs,
            new AdminConfigService(Path.Combine(directory, "cancel-admin.json")));
        application.MainWindow = main;
        main.Show();
        try
        {
            var tab = model.SavedClientProfiles.Single();
            async Task CancelPreviewAsync(Window owner, Func<Task> open)
            {
                var clicked = false;
                var expired = false;
                var deadline = DateTime.UtcNow.AddSeconds(5);
                var cancel = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
                cancel.Tick += (_, _) =>
                {
                    if (application.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible &&
                        w.Title == "Импорт приглашения") is not { } preview) return;
                    if (DateTime.UtcNow >= deadline)
                    {
                        expired = true;
                        preview.Close();
                        cancel.Stop();
                        return;
                    }
                    if (clicked) return;
                    var button = Program.VisualDescendants(preview).OfType<Button>().SingleOrDefault(b => b.IsCancel);
                    if (button == null) return;
                    clicked = true;
                    ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                };
                cancel.Start();
                try
                {
                    await open();
                    Check(clicked && !expired && owner.IsVisible, "invitation cancellation did not close only the confirmation");
                }
                finally { cancel.Stop(); }
            }
            string file = Path.Combine(directory, "cancel-selected.miga");
            await File.WriteAllTextAsync(file, invitation);
            string image = Path.Combine(directory, "cancel-selected.png");
            using (var stream = File.Create(image))
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(InvitationWindow.CreateQrBitmap(invitation)));
                png.Save(stream);
            }
            foreach (string value in new[] { await ClientFileActivation.ReadFileAsync(file), InvitationQrReader.Read(image) })
                await CancelPreviewAsync(main, async () => Check(!await tab.OpenInvitationImportAsync(value),
                    "file or QR cancellation was not propagated as a normal result"));
            var text = new InvitationWindow(null, false, invitation, import: tab.OpenInvitationImportAsync) { Owner = main };
            text.Show();
            try
            {
                var controls = Program.VisualDescendants(text).ToArray();
                var button = controls.OfType<Button>().Single(b => Equals(b.Content, "Применить"));
                await CancelPreviewAsync(text, async () =>
                {
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    while (!button.IsEnabled) await Task.Delay(20, timeout.Token);
                });
                Check(controls.OfType<NotificationHost>().Single().Center.Items.Count == 0,
                    "text cancellation displayed an error or success notification");
            }
            finally { text.Close(); }
        }
        finally { main.Close(); application.MainWindow = previousMain; }
        Console.WriteLine("File, decoded QR and pasted text share quiet cancellation from the selected-profile adapter.");
    }

    private static async Task VerifyLegacyAdministrationAsync(string directory, string invitation)
    {
        string oldId = new('1', 32);
        string removedId = new('2', 32);
        string newId = new('3', 32);
        var config = new ClientConfigService(Path.Combine(directory, "legacy-admin-client.json"));
        var adminConfig = new AdminConfigService(Path.Combine(directory, "legacy-admin-directory.json"));
        var access = new AdministrativeImportAccess(oldId, newId) { AdminReady = true };
        var tunnel = new ReplacementTunnel();
        var dialogs = DispatchProxy.Create<IDialogService, MockDialogs>();
        access.Values[oldId] = invitation;
        access.Values[removedId] = ChangeClientId(invitation, "removed");
        access.Values[newId] = ChangeClientId(invitation, "new-vpn");
        ServerEntry Row(string id, bool enabled) => new() { ProfileId = id, ConnectionName = id, Enabled = enabled,
            ServerIp = "8.8.8.8", ControlPorts = new() { Start = 12000, End = 12001 } };
        await config.SaveAsync(new ClientConfig { Servers = [Row(oldId, true), Row(removedId, true)] });
        await adminConfig.SaveAsync([], [removedId]);
        var first = new MainViewModel(tunnel, config, dialogs, access);
        await first.Initialization;
        Check(first.CanDiscoverLegacyAdministration(oldId, oldId) &&
            !first.CanDiscoverLegacyAdministration(oldId, newId), "upgrade cohort did not bind the stored credential");
        await config.SaveAsync(new ClientConfig { Servers = [Row(oldId, true), Row(removedId, true), Row(newId, true)] });
        var reopened = new MainViewModel(tunnel, config, dialogs, access);
        await reopened.Initialization;
        using var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), adminConfig) { AdminModel = reopened };
        await panel.ActivateAsync();
        Check(access.Probes.SequenceEqual([oldId]) && reopened.SavedClientProfiles.Count(panel.HasAdministrativeProfile) == 1 &&
            panel.HasAdministrativeProfile(reopened.SavedClientProfiles.Single(p => p.ProfileId == oldId)),
            "legacy positive response, removed administrator, or new ordinary profile handled incorrectly");
        Console.WriteLine("Only the original, nonremoved credential recovered its legacy admin role from a positive capabilities response.");
    }

    private static async Task VerifyConflictDialogAsync(MainViewModel model, ClientConfigService config, IDialogService dialogs,
        string invitation, string directory)
    {
        var window = new MainWindow(model, new NotificationCenter(), dialogs,
            new AdminConfigService(Path.Combine(directory, "conflict-administration.json")));
        string previousTheme = ThemePreference.Selected;
        try
        {
            window.Show();
            foreach (string theme in new[] { "Light", "Dark" })
            {
                ThemePreference.Apply(Application.Current, theme);
                Exception? error = null;
                var inspect = window.Dispatcher.InvokeAsync(async () =>
                {
                    Window? dialog = null;
                    try
                    {
                        var deadline = DateTime.UtcNow.AddSeconds(5);
                        while (dialog == null && DateTime.UtcNow < deadline)
                        {
                            dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault(child => child.IsVisible);
                            if (dialog == null) await Task.Delay(10);
                        }
                        Check(dialog?.Title == "Импорт приглашения", "conflict did not open the import confirmation");
                        var choices = (ComboBox)dialog!.FindName("Choices");
                        var accept = (Button)dialog.FindName("AcceptButton");
                        Check(choices.IsVisible && !accept.IsEnabled && Equals(accept.Content, "Импортировать"),
                            "a conflicting import was available without choosing a profile");
                        CaptureConflict(dialog, $"dev2-conflict-{theme}-unselected.png");
                        var toggle = (ToggleButton)choices.Template.FindName("DropDownToggle", choices);
                        Check(toggle.ActualWidth >= choices.ActualWidth - 1, "the clickable field did not span the list");
                        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                        Check(choices.IsDropDownOpen, "the list did not open through its visible control");
                        choices.SelectedIndex = 0;
                        while (!accept.IsEnabled && DateTime.UtcNow < deadline) await Task.Delay(10);
                        dialog.UpdateLayout();
                        Check(accept.IsEnabled && window.OwnedWindows.OfType<Window>().Count(child => child.IsVisible) == 1,
                            "selecting a profile did not enable import in the same dialog");
                        Check(choices.ItemContainerGenerator.ContainerFromIndex(0) is ComboBoxItem selected &&
                            Equals(selected.Foreground, dialog.FindResource("VpsSelectionTextBrush")),
                            "selected row did not use the contrast palette");
                        choices.IsDropDownOpen = false;
                        CaptureConflict(dialog, $"dev2-conflict-{theme}-selected.png");
                    }
                    catch (Exception failure) { error = failure; }
                    finally { dialog?.Close(); }
                }, DispatcherPriority.Background);
                Check(!await window.OpenUserPackageAsync(invitation), "closing a conflict committed access");
                await (await inspect);
                if (error != null) throw error;
            }
            Check((await config.LoadAsync()).Servers.Count == 1, "cancelled conflict unexpectedly added a profile");
        }
        finally
        {
            window.Close();
            ThemePreference.Apply(Application.Current, previousTheme);
        }
        Console.WriteLine("UI-31-01/02: selected and disabled controls in both themes, one confirmation and cancellation passed.");
    }

    private static void CaptureConflict(Window dialog, string name)
    {
        var directory = Environment.GetEnvironmentVariable("MIGA_UNIFIED_SNAPSHOT_DIRECTORY");
        if (string.IsNullOrEmpty(directory)) return;
        dialog.UpdateLayout();
        var content = (FrameworkElement)dialog.Content;
        var bounds = new Size(content.ActualWidth + content.Margin.Left + content.Margin.Right,
            content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
        var target = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height), 96, 96,
            PixelFormats.Pbgra32);
        var picture = new DrawingVisual();
        using (var drawing = picture.RenderOpen())
        {
            drawing.DrawRectangle(dialog.Background ?? Brushes.Transparent, null, new Rect(bounds));
            drawing.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(content.Margin.Left, content.Margin.Top, content.ActualWidth, content.ActualHeight));
        }
        target.Render(picture);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(target));
        using var file = File.Create(Path.Combine(directory, name));
        png.Save(file);
    }

    private static async Task VerifyAdministrativeReplacementAsync(string directory, string invitation)
    {
        string oldId = new('a', 32);
        string newId = new('b', 32);
        var access = new AdministrativeImportAccess(oldId, newId);
        access.Values[oldId] = ChangeClientId(invitation, "oldadm");
        var config = new ClientConfigService(Path.Combine(directory, "admin-replacement.json"));
        var oldRow = new ServerEntry { ProfileId = oldId, ConnectionName = "VPS", ServerIp = "8.8.8.8",
            LocalAdminOnly = true, HiddenFromRoutes = true, Enabled = false,
            ControlPorts = new() { Start = 11990, End = 11991 } };
        await config.SaveAsync(new ClientConfig { Servers = [oldRow] });
        var model = new MainViewModel(new Offline(), config, DispatchProxy.Create<IDialogService, MockDialogs>(), access);
        await model.Initialization;
        string pending = ChangeClientId(invitation, "MIGA16");
        var plan = await model.PlanInvitationAsync(pending, "VPS", InvitationImportSource.Replacement, "replace-admin", oldId,
            (row, _) => row.LocalAdminOnly);
        Check(plan.Replace && plan.AddAdministration && !plan.AddVpn && plan.RowIndex == 0,
            "replacement did not select the administration-only profile");
        string bound = ChangeClientId(invitation, "MIGA17");
        var operation = new PendingInvitation("admin-replacement", pending, "VPS", InvitationImportSource.Replacement,
            "replace-admin", oldId, plan.Effects);
        Check(await model.CommitInvitationAsync(plan, operation, bound) == oldId, "administrative replacement did not retain the row");
        var saved = (await config.LoadAsync()).Servers.Single();
        var card = (await model.ReadAdminCardProfilesAsync()).Single();
        Check(saved.ProfileId == oldId && saved.StoredCredentialId == newId &&
            saved.ControlPorts.Start == ProtocolInvitation.Parse(bound).FirstPort &&
            card.ClientId == ProtocolInvitation.Parse(bound).ClientId, "administrator card did not use the replacement credential");
        Console.WriteLine("Replacement retained the selected administration row and read its new credential.");
    }

    private static async Task<bool> ForwardFromSecondProcessAsync(MainWindow window, string path, string expectedPayload)
    {
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var pipeName = $"MigaClientActivation-test-{Guid.NewGuid():N}";
        var preview = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = ClientFileActivation.ListenAsync(async payload =>
        {
            try
            {
                Check(payload == expectedPayload, "the second process forwarded a different .miga payload");
                preview.SetResult(await window.OpenUserPackageAsync(payload, InvitationImportSource.External));
            }
            catch (Exception error) { preview.SetException(error); }
        }, stopping.Token, pipeName);
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("--forward-miga");
            start.ArgumentList.Add(path);
            start.ArgumentList.Add(pipeName);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("could not launch the second process");
            var diagnostic = child.StandardError.ReadToEndAsync(stopping.Token);
            try
            {
                await child.WaitForExitAsync(stopping.Token);
                if (child.ExitCode != 0)
                    throw new InvalidOperationException($"the second process did not receive an acknowledgement ({child.ExitCode})\n{await diagnostic}");
                return await preview.Task.WaitAsync(stopping.Token);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync();
                }
            }
        }
        finally
        {
            stopping.Cancel();
            await listener;
        }
    }

    private static IEnumerable<DependencyObject> Elements(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Elements(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void Check(bool passed, string error)
    {
        if (!passed) throw new InvalidOperationException(error);
    }

    private sealed class Offline : ILocalServiceManager
    {
        public System.ServiceProcess.ServiceControllerStatus? GetStatus() => System.ServiceProcess.ServiceControllerStatus.Stopped;
        public void Start() => throw new InvalidOperationException();
        public void Stop() => throw new InvalidOperationException();
        public void ReloadConfig() => throw new InvalidOperationException();
        public Task ReloadAndWaitForAppliedConfigurationAsync(string path, string revision, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
    }

    private sealed class ReplacementTunnel : ILocalServiceManager
    {
        private bool running = true;
        internal int Started { get; private set; }
        internal int Stopped { get; private set; }
        public System.ServiceProcess.ServiceControllerStatus? GetStatus() => running
            ? System.ServiceProcess.ServiceControllerStatus.Running : System.ServiceProcess.ServiceControllerStatus.Stopped;
        public void Start() { Started++; running = true; }
        public void Stop() { Stopped++; running = false; }
        public void ReloadConfig() => throw new InvalidOperationException("replacement must restart the tunnel");
        public Task<bool> HasAppliedConfigurationAsync(string path, string revision) => Task.FromResult(true);
        public Task ReloadAndWaitForAppliedConfigurationAsync(string path, string revision, CancellationToken token) =>
            throw new InvalidOperationException("replacement must restart the tunnel");
    }

    public class MockDialogs : DispatchProxy
    {
        internal bool Confirm { get; set; }
        internal int Prompts { get; private set; }
        internal int Successes { get; private set; }
        internal int Warnings { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IDialogService.ShowError)) throw new InvalidOperationException((string?)args?[0]);
            if (method?.Name == nameof(IDialogService.ShowYesNo)) { Prompts++; return Confirm; }
            if (method?.Name == nameof(IDialogService.ShowInfo)) Successes++;
            if (method?.Name == nameof(IDialogService.ShowWarning)) Warnings++;
            return method?.ReturnType == typeof(bool) ? false : null;
        }
    }

    private sealed class AdministrativeImportAccess(string routeId, string importedId) : IClientProfileAccess
    {
        internal Dictionary<string, string> Values { get; } = new()
        {
            [routeId] = QuickVpsTests.MakeInvitation("192.0.2.11", 5, 1)
        };
        internal int Imports { get; private set; }
        internal bool AdminReady { get; init; }
        internal List<string> Probes { get; } = [];
        public Task<string> ExportAccessAsync(string profileId) => Task.FromResult(Values[profileId]);
        public Task<string> GetStatusAsync(string profileId) => throw new InvalidOperationException("The tunnel should stay disconnected");
        public Task<ProfileSessionStatus> GetSessionStatusAsync(string profileId) => Task.FromResult(
            new ProfileSessionStatus(AdminReady ? "ready" : "offline") { AdminReady = AdminReady });
        public Task<System.Text.Json.JsonElement> RunBoundServerAdminAsync(string profileId, Guid operationId,
            System.Text.Json.JsonElement command, string expectedFingerprint, string expectedClientId, string? expectedMirrorProfileId = null)
        {
            Check(AdminReady && command.GetProperty("operation").GetString() == "capabilities", "unexpected capability probe");
            Probes.Add(profileId);
            return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(new { management = 1 }));
        }
        public Task<string> ImportNewAsync(string invitation, IReadOnlyList<string> existingProfiles)
        {
            var identity = ProtocolInvitation.Parse(invitation);
            var duplicate = existingProfiles.FirstOrDefault(id => Values.TryGetValue(id, out var value) &&
                ProtocolInvitation.Parse(value) is var old && old.ServerKeyFingerprint == identity.ServerKeyFingerprint &&
                old.ClientId == identity.ClientId);
            if (duplicate != null) return Task.FromResult(duplicate);
            Values.Add(importedId, invitation);
            Imports++;
            return Task.FromResult(importedId);
        }
        public Task RemoveUnreferencedAccessAsync(string profileId)
        {
            Values.Remove(profileId);
            return Task.CompletedTask;
        }
    }
}
