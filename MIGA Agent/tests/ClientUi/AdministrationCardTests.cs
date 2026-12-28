using System.IO;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Input;
using MIGA_Agent.Controls;
using System.Windows.Threading;
using MIGA_Agent;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;

internal static class AdministrationCardTests
{
    internal static async Task VerifyPartialInvitationsAsync()
    {
        const string clientId = "AAAAAAAAAAAAAAAAAAAAAA";
        foreach (var failedPage in new[] { 1, 2 })
        {
            int syncCalls = 0;
            int mutations = 0;
            int routeCalls = 0;
            ServerAdminRequest request = (_, scope, operation, _) => Task.FromResult((scope, operation) switch
            {
                ("client", "capabilities") => Json("""{"management":1,"access_v1":true}"""),
                ("client", "list") => JsonSerializer.SerializeToElement(new[]
                    { new { id = clientId, name = "Доступ из основного списка", limit = 3, sessions = 2, role = "user" } }),
                ("access", "status") => Json("""{"own":2,"transit":0,"total":2,"max_sessions":64}"""),
                ("access", "list") when ++routeCalls == failedPage => throw new IOException("route request failed"),
                ("access", "list") => Json("""{"rows":[{"id":"abc"}],"next":"abc"}"""),
                ("settings", "get") => Json("""{"max_sessions":64}"""),
                _ => throw new InvalidOperationException("Unexpected command " + ++mutations)
            });
            var overview = new ServerClientsWindow(request, _ => Task.CompletedTask, syncLocalInvitations: _ =>
                { syncCalls++; return Task.CompletedTask; });
            overview.Show();
            try
            {
                await RenderAsync(overview);
                var list = Walk(overview).OfType<ListBox>().Single();
                Require(list.Items.Count == 1 && Walk(overview).OfType<TextBlock>().Any(text =>
                    text.Text == "Доступ из основного списка"), "partial routes hid the confirmed invitation");
                Require(Walk(overview).OfType<TextBlock>().Any(text =>
                    text.Text.Contains("Маршрут и права изменения не подтверждены")), "partial route was shown as direct");
                list.SelectedIndex = 0;
                await RenderAsync(overview);
                Require(!Buttons(overview).Any(button => button.IsVisible && button.IsEnabled &&
                    button.Content is "Удалить приглашение" or "Сохранить изменения" or "Отключить текущие сеансы…"),
                    "partial routes enabled an invitation mutation");
                Require(syncCalls == 0 && mutations == 0 && routeCalls == failedPage,
                    "the partial snapshot triggered an authoritative operation");
            }
            finally { overview.Close(); }
        }
    }

    internal static async Task VerifyPartialPortsAsync()
    {
        ThemePreference.Apply(Application.Current, "Light");
        const string operationId = "0123456789abcdef0123456789abcdef";
        bool accessFailed = true;
        Func<bool>? openedImport = null;
        int writes = 0;
        ServerAdminRequest request = (_, scope, operation, _) => Task.FromResult((scope, operation) switch
        {
            ("control_ports", "get") => JsonSerializer.SerializeToElement(new
                { control_ports = new[] { 10000, 15000 }, revision = 1, pending_id = operationId, package_id = operationId }),
            ("access", "ports") when accessFailed => throw new IOException("access ports request failed"),
            ("access", "ports") => Json("""{"awg2":51820,"awg31":51821}"""),
            _ => throw new InvalidOperationException("Unexpected command " + ++writes)
        });
        var ports = new OnlineControlPortsWindow(request, "192.0.2.1", _ => throw new InvalidOperationException(),
            profileId: "fixture-profile", importProfile: (_, valid) => { openedImport = valid; return Task.CompletedTask; }, supportsAwg: true);
        ports.Show();
        try
        {
            await RenderAsync(ports);
            Button Action(string label) => Buttons(ports).Single(button => Equals(button.Content, label));
            bool CanChange() => Action("Обновить диапазон").IsEnabled;
            Require(Walk(ports).OfType<TextBlock>().Any(text => text.Text.Contains("10000–15000")) &&
                Buttons(ports).Single(button => Equals(button.Content, "Сохранить пакет…")).IsEnabled &&
                Buttons(ports).Single(button => Equals(button.Content, "Проверить исход")).IsVisible &&
                !Buttons(ports).Single(button => Equals(button.Content, "Применить")).IsEnabled,
                "AWG failure hid MIGA ports or opened unconfirmed writes");
            accessFailed = false;
            Click(Action("Обновить данные"));
            await RenderAsync(ports);
            Require(Walk(ports).OfType<TextBlock>().Any(text => text.Text.Contains("51820")) &&
                Action("Импорт обновления портов").IsEnabled && Action("Обновить профиль").IsEnabled && writes == 0,
                "retry did not restore the AWG read");
            Click(Action("Импорт обновления портов"));
            Require(openedImport?.Invoke() == true, "confirmed import did not open");
            accessFailed = true;
            for (int i = 0; i < 2; i++)
            {
                Click(Action("Обновить данные"));
                await RenderAsync(ports);
                Require(Walk(ports).OfType<TextBlock>().Any(text => text.Text.Contains("Последние подтверждённые порты") &&
                    text.Text.Contains("51820") && text.Text.Contains("51821")), "repeated failure hid the last confirmed AWG range");
                Require(!CanChange() && !Action("Применить").IsEnabled && !Action("Импорт обновления портов").IsEnabled &&
                    !Action("Обновить профиль").IsEnabled && Action("Сохранить пакет…").IsEnabled && openedImport?.Invoke() == false,
                    "partial read left a write or an open import authorized");
                Click(Action("Обновить профиль"));
                Require(writes == 0, "partial read attempted to load a package for a profile write");
            }
            UnifiedServersTests.Capture(ports, "miga34-ports-partial.png");
            accessFailed = false;
            Click(Action("Обновить данные"));
            await RenderAsync(ports);
            Require(Action("Импорт обновления портов").IsEnabled && Action("Обновить профиль").IsEnabled &&
                Walk(ports).OfType<TextBlock>().Any(text => text.Text.StartsWith("Сейчас 2.0")), "complete refresh did not restore port actions");
        }
        finally { ports.Close(); }
    }

    internal static async Task VerifyPortRetryAsync()
    {
        var operations = new ServerAdminOperations();
        var attempts = new List<(Guid Id, ushort First, long Revision)>();
        long revision = 1;
        bool current = true;
        var channel = new ServerAdminChannel("fixture", "vpn:fixture", "192.0.2.1", Json("""{"control_ports":1}"""),
            (id, scope, command, fields) =>
            {
                if (command == "get") return Task.FromResult(JsonSerializer.SerializeToElement(new
                    { control_ports = new[] { 10000, 15000 }, revision }));
                Require(scope == "control_ports" && command == "begin", "unexpected port request");
                attempts.Add((id, (ushort)fields!["first_port"]!, (long)fields["revision"]!));
                return attempts.Count switch
                {
                    1 => throw new SshCommandFailure("""{"error":"control_ports_unchanged"}"""),
                    2 => throw new IOException("reply lost"),
                    3 => throw new SshCommandFailure("""{"error":"revision_conflict"}"""),
                    _ => Task.FromResult(JsonSerializer.SerializeToElement(new { id = id.ToString("N"), state = "rolled_back" }))
                };
            });
        var view = new OnlineControlPortsWindow((id, scope, command, fields) => operations.ExecuteAsync(channel, id, scope, command, fields),
            channel.Host, null, readPendingOperation: () => operations.GetPendingPortId(channel.Initiator), isCurrent: () => current);
        view.Show();
        try
        {
            await RenderAsync(view);
            Button Action(string label) => Buttons(view).Single(button => Equals(button.Content, label));
            var inputs = Walk(view).OfType<TextBox>().ToArray();
            async Task Change() { Click(Action("Обновить диапазон")); await RenderAsync(view); }
            view.ConfirmRange = _ => { current = false; return true; };
            await Change();
            Require(attempts.Count == 0, "lost authority during confirmation sent a write");
            current = true;
            Click(Action("Обновить данные"));
            await RenderAsync(view);
            view.ConfirmRange = _ => true;
            await Change();
            Require(attempts.Count == 1 && !operations.HasPending && !Action("Проверить исход").IsVisible &&
                Action("Обновить диапазон").IsEnabled, "definite rejection left a pending operation");
            inputs[0].Text = "11000";
            await Change();
            Require(attempts.Count == 2 && attempts[0].Id != attempts[1].Id && operations.HasPending,
                "new range did not get its own operation after rejection");
            inputs[0].Text = "12000";
            await Change();
            Require(attempts.Count == 2 && operations.HasPending, "pending operation accepted a modified range");
            revision++;
            Click(Action("Обновить данные"));
            await RenderAsync(view);
            Require(inputs[0].Text == "11000" && Action("Проверить исход").IsVisible, "refresh lost the original pending range");
            await Change();
            Require(attempts.Count == 3 && attempts[1] == attempts[2] && operations.HasPending && Action("Проверить исход").IsVisible,
                "a rejected replay erased the unknown original operation");
            await Change();
            Require(attempts.Count == 4 && attempts[2] == attempts[3] && !operations.HasPending && !Action("Проверить исход").IsVisible,
                "retry did not preserve its ID and original parameters");
        }
        finally { view.Close(); }
        var legacyJournal = new ServerAdminOperations();
        using var ssh = DispatchProxy.Create<ISshManager, UnifiedServersTests.SimulatedSsh>();
        var dialogs = DispatchProxy.Create<IDialogService, ConnectionDialogs>();
        int legacyWrites = 0;
        var legacy = channel with
        {
            Initiator = "ssh",
            Ssh = new ManagedServerViewModel(dialogs, ssh, _ => Task.FromResult(false)),
            Request = (id, _, _, _) =>
            {
                Require(id == Guid.Empty, "legacy fixture unexpectedly supports request IDs");
                legacyWrites++;
                throw new IOException("legacy reply lost");
            }
        };
        var legacyId = Guid.NewGuid();
        var fields = new Dictionary<string, object?> { ["first_port"] = (ushort)11000, ["last_port"] = (ushort)15000, ["revision"] = 1L };
        await ExpectUnknown(() => legacyJournal.ExecuteAsync(legacy, legacyId, "control_ports", "begin", fields));
        await ExpectUnknown(() => legacyJournal.ExecuteAsync(legacy, legacyId, "control_ports", "begin", fields));
        Require(legacyWrites == 1 && legacyJournal.HasPending, "legacy SSH replayed an untracked write");
    }

    internal static async Task RunAsync(string directory)
    {
        using var failure = JsonDocument.Parse("""{"ok":false,"error":"storage_write"}""");
        try { ClientProfileAccess.ReadImportReply(failure.RootElement); throw new Exception("accepted a failed import"); }
        catch (IOException error)
        {
            Require(AdminPanel.AdministrationImportMessage(error).Contains("свободное место") &&
                !AdminPanel.AdministrationImportMessage(new IOException("secret")).Contains("secret"),
                "administration must show only safe import errors");
        }
        await VerifyPartialInvitationsAsync();
        await VerifyAdminMirrorRouteAsync(directory);
        await VerifyLocalAdministrationAsync(directory);
        await VerifyAddressRowsAsync(directory);
        await VerifyAutomaticSshAsync(directory);
        const string host = "server.example";
        const string alias = "alias.example";
        var primary = new string('a', 32);
        var alternate = new string('b', 32);
        var distinct = new string('c', 32);
        var profileOnly = new string('d', 32);
        var hiddenWithRules = new string('e', 32);
        var access = new LocalInvitations(new()
        {
            [primary] = QuickVpsTests.MakeInvitation(host, 1, 1),
            [alternate] = QuickVpsTests.MakeInvitation(alias, 1, 2),
            [distinct] = QuickVpsTests.MakeInvitation(host, 2, 3),
            [profileOnly] = QuickVpsTests.MakeInvitation(alias, 3, 4),
            [hiddenWithRules] = QuickVpsTests.MakeInvitation(alias, 1, 5)
        });
        string key = ProtocolInvitation.Parse(access.Values[primary]).ServerKeyFingerprint!;
        string pin = new string('b', 64);
        var accepted = new VerifiedVpsManagement(host, key, host, 22, "root", pin);
        var legacy = new VerifiedVpsManagement(alias, key.ToLowerInvariant(), alias, 22, "root", pin);
        var config = new AdminConfigService(Path.Combine(directory, "ssh-admin-card-fixture.json"));
        await config.SaveAsync([
            new("Confirmed", host, "root", accepted, AcceptedManagement: accepted),
            new("Verified legacy", alias, "root", legacy),
            new("Unconfirmed", host, "root"),
            new("Duplicate SSH record", host.ToUpperInvariant() + ".", "root"),
            new("Inspection only", host, "root", accepted, ManagementInspectionOnly: true),
            new("Unpinned", host, "other", accepted with { SshUser = "other", SshFingerprint = new string('e', 64) })
        ]);
        byte[] saved = await File.ReadAllBytesAsync(config.FilePath);
        var tunnel = new ClientConfigService(Path.Combine(directory, "vpn-admin-card-fixture.json"));
        await tunnel.SaveAsync(new ClientConfig
        {
            PrimaryProfileId = primary,
            Servers =
            [
                new() { ProfileId = primary, ServerIp = host, RedirectDomains = ["example.org"], RedirectIps = ["192.0.2.1"] },
                new() { ProfileId = alternate, ServerIp = alias, Enabled = false, HiddenFromRoutes = true },
                new() { ProfileId = hiddenWithRules, ServerIp = alias, Enabled = false, HiddenFromRoutes = true,
                    RedirectDomains = ["retained.example.org"] },
                new() { LocalAdminOnly = true, ProfileId = distinct, ServerIp = host },
                new() { LocalAdminOnly = true, ProfileId = profileOnly, ServerIp = alias }
            ]
        });
        var dialogs = DispatchProxy.Create<IDialogService, UnifiedServersTests.TestDialogs>();
        var service = new TestLocalService();
        var model = new MainViewModel(service, tunnel, dialogs, access);
        await model.Initialization;
        using var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), config)
        {
            AdminModel = model,
            CardPinCheck = (_, _, fingerprint) => fingerprint == pin
        };
        await SeedLegacyAccessAsync(panel, access, primary, alternate, hiddenWithRules);
        await panel.ActivateAsync();
        var list = (ListView)panel.FindName("VpsTable");
        var details = (ContentControl)panel.FindName("VpsDetails");
        var cards = list.Items.Cast<ServerAdministrationCard>().ToArray();
        Require(cards.Length == 6, "expected one shared card, two VPN-only cards and three independent SSH entries");
        var grouped = cards.Single(card => card.Fingerprint == key);
        Require(grouped.SshRecords.Count == 2 && grouped.Profiles.Select(row => row.Id).SequenceEqual([primary, alternate, hiddenWithRules]),
            "a confirmed key should group aliases and prioritize the primary VPN profile");
        Require(cards.Count(card => card.HasIdentity && card.HasNoSsh) == 2,
            "different keys must remain separate even with the same endpoint");
        Require(cards.Single(card => card.DisplayName == "Unconfirmed").SshRecords.Count == 2,
            "identical unconfirmed SSH endpoints should appear in one card");
        var profile = model.SavedClientProfiles.Single(tab => tab.ProfileId == alternate);
        Require(await panel.OpenProfileCardAsync(profile) && ReferenceEquals(details.Content, grouped),
            "a VPN profile should open the same card as its confirmed SSH bindings");
        grouped.Ssh = grouped.SshRecords[1];
        await panel.RefreshQuickProfilesAsync();
        Require(ReferenceEquals(details.Content, grouped) && ReferenceEquals(list.SelectedItem, grouped) &&
            ReferenceEquals(grouped.Ssh, grouped.SshRecords[1]), "refresh changed the card or SSH selection");
        var beforeCopy = JsonSerializer.Serialize((await tunnel.ReadSnapshotAsync()).Config);
        foreach (var hidden in grouped.Profiles.Where(row => row.Profile.HiddenFromRoutes && !row.Profile.LocalAdminOnly))
            Require(await model.ReadHiddenAdminInvitationAsync(hidden) == access.Values[hidden.Id],
                "copying one of multiple hidden invitations must return that saved invitation");
        Require(beforeCopy == JsonSerializer.Serialize((await tunnel.ReadSnapshotAsync()).Config) &&
            profile.HiddenFromRoutes && access.StatusReads == 0, "copying changed routing or opened a session");

        VerifySharingForm(model, grouped.Profiles[0], grouped.Profiles.Single(row => row.Id == alternate));
        var vpnOnly = model.SavedClientProfiles.Single(tab => tab.ProfileId == profileOnly);
        bool openedVpnOnly = await panel.OpenProfileCardAsync(vpnOnly);
        byte[] afterOpening = await File.ReadAllBytesAsync(config.FilePath);
        Require(openedVpnOnly && details.Content is ServerAdministrationCard { HasNoSsh: true } &&
            saved.SequenceEqual(afterOpening) && access.StatusReads == 0,
            "opening a VPN-only card touched SSH configuration or contacted an inactive local service");

        var vpnCard = (ServerAdministrationCard)details.Content;
        Require(!vpnCard.ShowOperations, "inactive service exposed administrative actions");
        await VerifyProfileRefreshRemainsResponsiveAsync(panel, access);
        await VerifyCardAccessAsync(panel, vpnCard, service, access);
        await VerifyLiveAccessRefreshAsync(panel, vpnCard, profile, service, access);
        await VerifyCompatibleSshAsync(panel, dialogs, host, grouped.Profiles);
        await VerifyClientCommandRestrictionsAsync();
        await VerifyTimeSyncAsync();
        await VerifyServiceControlAsync();
        Require(ServerManagementWindow.TryRange("0", "", out _, out _) &&
            ServerManagementWindow.TryRange("1024", "65535", out _, out _) &&
            !ServerManagementWindow.TryRange("1023", "", out _, out _) &&
            !ServerManagementWindow.TryRange("0", "3000", out _, out _) &&
            !ServerManagementWindow.TryRange("65535", "1024", out _, out _), "UDP range validation");
        await CheckUdpReportAsync();
        await RemovalReceiptTests.RunAsync();
        await AdministrationTransportTests.RunAsync(directory);
        await VerifyUnknownOutcomeAsync();
        await VerifyInvitationRevisionAsync();
        await VerifyIssuanceWindowLifetimeAsync();
        await VerifyOwnSessionAsync();
        await VerifyCardRemovalAsync(directory, saved, model, tunnel, access, dialogs, key, pin, primary, profileOnly, alternate);
        Require(await model.StageRemovedInstallationAsync(key), "removed installation did not revoke its local profile bindings");
        Require(model.SavedClientProfiles.All(tab => tab.ProfileId != primary && tab.ProfileId != hiddenWithRules) &&
            model.SavedClientProfiles.Any(tab => tab.RequiresInvitation && !tab.Enabled && tab.RedirectDomains.Count != 0) &&
            model.SavedClientProfiles.Any(tab => tab.ProfileId == distinct && !tab.RequiresInvitation) &&
            model.SavedClientProfiles.Any(tab => tab.ProfileId == profileOnly && !tab.RequiresInvitation),
            "revocation discarded routes or affected another server on the same address");
        Console.WriteLine("Administration cards: live access refresh, SSH pagination, compatible settings and ports, client restrictions, time sync, invitation rebase and late issuance passed");
    }

    private static async Task SeedLegacyAccessAsync(AdminPanel panel, LocalInvitations access, params string[] ids)
    {
        foreach (string id in ids)
        {
            var invitation = ProtocolInvitation.Parse(access.Values[id]);
            string path = panel.ProofPath(invitation.ServerKeyFingerprint!, invitation.ClientId!);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "1");
        }
    }

    private static async Task VerifyAutomaticSshAsync(string directory)
    {
        const string host = "fixture.example";
        var transport = DispatchProxy.Create<ISshManager, UnifiedServersTests.SimulatedSsh>();
        var ssh = (UnifiedServersTests.SimulatedSsh)(object)transport;
        ssh.Outcome = "auth";
        var config = new AdminConfigService(Path.Combine(directory, "auto-ssh.json"));
        var id = Guid.NewGuid();
        var store = new SshPasswordStore(config.FilePath + ".ssh-passwords",
            (address, port, key) => address == host && port == 22 && key == ssh.Fingerprint);
        store.Save(id, new(host, 22, "root", ssh.Fingerprint!, "fixture-only"));
        await config.SaveAsync([new("Auto", host, "root", SshCredentialId: id)]);
        var dialogs = DispatchProxy.Create<IDialogService, UnifiedServersTests.TestDialogs>();
        using var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), config) { CreateSshManager = () => transport };
        await panel.ActivateAsync();
        Require(ServerAdministrationCard.ConfirmsMissingManagement(Json("""{"add_request_id":true}""")) &&
            !ServerAdministrationCard.ConfirmsMissingManagement(Json("""{"management":1,"add_request_id":true}""")) &&
            !ServerAdministrationCard.ConfirmsMissingManagement(Json("{}")),
            "Linux 1.3.0.8 capabilities, compatible build and failed probe must be distinct");
        var list = (ListView)panel.FindName("VpsTable");
        var details = (ContentControl)panel.FindName("VpsDetails");
        var card = (ServerAdministrationCard)list.Items[0];
        card.Ssh!.ConfigureSshPasswords(store, id);
        card.Ssh.MarkClean();
        var window = new Window { Content = panel, Width = 810, Height = 580, ShowActivated = false };
        window.Show();
        try
        {
            await RenderAsync(window);
            void Open() => Click(Buttons(list).Single(button => button.DataContext == card &&
                Equals(button.Content, card.DisplayName)));
            Open();
            window.UpdateLayout();
            Require(details.Tag as string == "Подключение…" && !Buttons(details).Any(b => b.IsVisible),
                "first frame showed commands before the probe");
            await RenderAsync(window);
            Require(ssh.ConnectCalls == 1 && !card.Ssh.IsSshConnected && card.AccessNotice.Length > 0,
                "automatic SSH rejection was retried or left no reason");
            panel.NavigateBack();
            await RenderAsync(window);
            ssh.Outcome = "clean";
            Open();
            await RenderAsync(window);
            Require(ssh.ConnectCalls == 2 && card.Ssh.IsSshConnected && ssh.ExpectedFingerprint == ssh.Fingerprint &&
                ssh.RecoverCalls == 0 && ssh.InterfaceRequests == 0, "opening did not use exactly one pinned SSH login");
            Require(await panel.SaveOwnerAsync(card, card.Ssh, "root", "", false) && card.Ssh.IsSshConnected &&
                !card.Ssh.HasSavedSshPassword && store.Read(id, host, 22, "root") == null &&
                (await config.LoadAsync()).Single().SshCredentialId == null, "unchecking save retained the SSH secret or disrupted the live login");
            Require(await panel.SaveOwnerAsync(card, card.Ssh, "operator", "", false) && card.Ssh.IsSshConnected &&
                card.Ssh.SavedLogin == "operator" && card.Ssh.ServerSshUser == "root" &&
                (await config.LoadAsync()).Single().User == "operator", "changing the saved login replaced the connected SSH user");
            Click(Buttons(details).Single(button => button.IsVisible && Equals(button.Content, "Отключить SSH")));
            await RenderAsync(window);
            await panel.RefreshSelectedAdminAccessAsync();
            Require(card.Ssh.ServerSshUser == "operator" && !card.Ssh.CanAutoConnect && ssh.ConnectCalls == 2 && !card.Ssh.IsSshConnected, "manual disconnect reconnected on status refresh");
        }
        finally { window.Close(); }
    }

    private static async Task VerifyLocalAdministrationAsync(string directory)
    {
        const string first = "north.example";
        const string second = "east.example";
        string id = new('f', 32);
        var access = new LocalInvitations(new() { [id] = QuickVpsTests.MakeInvitation(first, 3, 7) });
        var key = ProtocolInvitation.Parse(access.Values[id]).ServerKeyFingerprint!;
        var binding = new VerifiedVpsManagement(first, key, first, 22, "root", new string('D', 64));
        var admin = new AdminConfigService(Path.Combine(directory, "local-admin.json"));
        var vpn = new ClientConfigService(Path.Combine(directory, "local-vpn.json"));
        await vpn.SaveAsync(new ClientConfig { PrimaryProfileId = id,
            Servers = [new() { ConnectionName = "VPN", ServerIp = first, ProfileId = id, RedirectDomains = ["keep.example"] }] });
        var before = await File.ReadAllBytesAsync(vpn.ConfigFilePath);
        var dialogs = DispatchProxy.Create<IDialogService, ConnectionDialogs>();
        var model = new MainViewModel(new TestLocalService(), vpn, dialogs, access);
        await model.Initialization;
        AdminPanel Open() => new(dialogs, _ => Task.FromResult(false), admin)
            { AdminModel = model, CardPinCheck = (_, _, _) => true };
        ServerAdministrationCard[] Rows(AdminPanel panel) =>
            ((ListView)panel.FindName("VpsTable")).Items.Cast<ServerAdministrationCard>().ToArray();
        using (var empty = Open())
        {
            await empty.ActivateAsync();
            Require(Rows(empty).Length == 0 && !await empty.OpenProfileCardAsync(model.SavedClientProfiles.Single()),
                "ordinary VPN created a VPS or offered management");
        }
        var inviteOnly = new AdminConfigService(Path.Combine(directory, "invite-only-admin.json"));
        using (var invited = new AdminPanel(dialogs, _ => Task.FromResult(false), inviteOnly)
            { AdminModel = model, CardPinCheck = (_, _, _) => true })
        {
            await SeedLegacyAccessAsync(invited, access, id);
            await invited.ActivateAsync();
            var card = Rows(invited).Single();
            var transport = DispatchProxy.Create<ISshManager, UnifiedServersTests.SimulatedSsh>();
            var fake = (UnifiedServersTests.SimulatedSsh)(object)transport;
            invited.CreateSshManager = () => transport;
            Require(!await invited.SaveOwnerAsync(card, null, "root", "", false) && fake.ConnectCalls == 0,
                "SSH credentials without a first login created an independent SSH record");
            fake.Outcome = "auth";
            Require(!await invited.SaveOwnerAsync(card, null, "root", "fixture-only", false) &&
                !await invited.SaveOwnerAsync(card, null, "root", "fixture-only", true) &&
                fake.ConnectCalls == 2 && !File.Exists(inviteOnly.FilePath) && card.HasNoSsh && card.HasProfile,
                "failed login through credentials persisted SSH or removed the administrative invitation");
            fake.Outcome = "clean";
            Require(await invited.SaveOwnerAsync(card, null, "root", "fixture-only", false) && fake.ConnectCalls == 3 &&
                (await inviteOnly.LoadAsync()) is [{ SshCredentialId: null, Host: first }] && Rows(invited).Length == 1,
                "authenticated credentials did not attach to the invitation or retained a password without consent");
        }
        await admin.SaveAsync([new("A", first, "root", binding, AcceptedManagement: binding), new("B", second, "root")]);
        using (var panel = Open())
        {
            await panel.ActivateAsync();
            var rows = Rows(panel);
            Require(rows.Length == 2 && rows.All(row => !row.HasProfile && !row.HasSeparateVpn),
                "ordinary VPN was treated as an administrative grant for an SSH server");
            var prompts = (ConnectionDialogs)dialogs;
            await panel.RenameCardAsync(rows[0]);
            Require(rows[0].DisplayName == "A", "cancel renamed the selected server");
            prompts.Input = "New name";
            await panel.RenameCardAsync(rows[1]);
            Require(rows[0].DisplayName == "A" && rows[1].DisplayName == "New name", "renamed the wrong server");
            panel.ChooseRemoval = (_, records, grants) => records.Count == 1 && grants.Count == 0;
            await panel.RemoveCardAsync(rows[0]);
            Require(Rows(panel).Length == 1, "ordinary VPN restored an SSH record after local deletion");
        }
        using var reopened = Open();
        await reopened.ActivateAsync();
        Require(Rows(reopened) is [{ DisplayName: "New name", ServerIp: second }] &&
            before.SequenceEqual(File.ReadAllBytes(vpn.ConfigFilePath)), "restart lost rename or altered VPN routing");
    }

    private static async Task VerifyAddressRowsAsync(string directory)
    {
        await VerifyDirectConnectionMessagesAsync();
        var hosts = new[] { "192.0.2.10", "vpn.example", "192.0.2.30" };
        var ids = hosts.Select((_, i) => new string((char)('a' + i), 32)).ToArray();
        var access = new LocalInvitations(ids.Select((id, i) => (id, i)).ToDictionary(item => item.id,
            item => QuickVpsTests.MakeInvitation(hosts[item.i], (byte)(item.i + 1), 1)));
        var proof = new VerifiedVpsManagement(hosts[0], ProtocolInvitation.Parse(access.Values[ids[0]]).ServerKeyFingerprint!,
            hosts[0], 22, "root", new string('b', 64));
        var config = new AdminConfigService(Path.Combine(directory, "ssh-address-rows.json"));
        await config.SaveAsync([new("First", hosts[0], "root", proof, ManagementInspectionOnly: true),
            new("Second", "VPN.EXAMPLE.", "other"), new("Third", hosts[2], "root")]);
        var tunnel = new ClientConfigService(Path.Combine(directory, "vpn-address-rows.json"));
        await tunnel.SaveAsync(new ClientConfig
        {
            Servers = [new() { LocalAdminOnly = true, ProfileId = ids[0], ServerIp = hosts[0], Enabled = false, HiddenFromRoutes = true },
                new() { LocalAdminOnly = true, ProfileId = ids[1], ServerIp = hosts[1] }, new() { LocalAdminOnly = true, ProfileId = ids[2], ServerIp = hosts[2] }]
        });
        var dialogs = DispatchProxy.Create<IDialogService, ConnectionDialogs>();
        var model = new MainViewModel(new TestLocalService(), tunnel, dialogs, access);
        await model.Initialization;
        using var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), config)
            { AdminModel = model, CardPinCheck = (_, _, _) => true };
        await panel.ActivateAsync();
        var list = (ListView)panel.FindName("VpsTable");
        var details = (ContentControl)panel.FindName("VpsDetails");
        var rows = list.Items.Cast<ServerAdministrationCard>().ToArray();
        Require(rows.Length == 3 && rows.All(row => row.HasSeparateVpn && !row.HasIdentity && !row.ShowOperations &&
            row.Profiles.Count == 0 && row.VpnAtSameHost is { HasNoSsh: true, Profiles.Count: 1 } vpn &&
            vpn.ListStatus.Contains("сохранён") && !vpn.ShowOperations), "address grouping changed authority or lost the VPN status");
        var window = new Window { Content = panel, Width = 800, Height = 640, ShowActivated = false };
        try
        {
            ThemePreference.Apply(Application.Current, "Light");
            window.Show();
            await RenderAsync(window);
            var scrolling = Walk(list).OfType<ScrollViewer>().First();
            var scrollbar = (ScrollBar)scrolling.Template.FindName("PART_VerticalScrollBar", scrolling);
            var viewport = (ScrollContentPresenter)scrolling.Template.FindName("PART_ScrollContentPresenter", scrolling);
            list.Height = 390;
            list.SelectedIndex = 0;
            await RenderAsync(window);
            var item = (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var row = (Border)item.Template.FindName("Row", item);
            var menu = Buttons(row).Single(button => Equals(button.Content, "⋯"));
            double Edge(FrameworkElement element) => element.TranslatePoint(new Point(element.ActualWidth, 0), list).X;
            double Bottom(FrameworkElement element) => element.TranslatePoint(new Point(0, element.ActualHeight), viewport).Y;
            ListViewItem LastItem() => (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(rows.Length - 1);
            double menuEdge = Edge(menu);
            Require(scrollbar.Visibility == Visibility.Hidden && !scrollbar.IsVisible && scrolling.ScrollableHeight == 0 &&
                Bottom(LastItem()) <= viewport.ActualHeight && row.Background != null && row.BorderBrush != null,
                $"short VPS list displayed a scrollbar: extent {scrolling.ExtentHeight}, viewport {scrolling.ViewportHeight}");
            UnifiedServersTests.Capture(window, "miga34-vps-list-short.png");
            list.Height = 245;
            await RenderAsync(window);
            Require(scrollbar.IsVisible && Math.Abs(menuEdge - Edge(menu)) < 1 &&
                Edge(row) < scrollbar.TranslatePoint(new Point(), list).X && Edge(menu) <= Edge(row),
                "selected VPS row or its menu overlaps the scrollbar or shifts when it appears");
            UnifiedServersTests.Capture(window, "miga34-vps-list-overflow.png");
            scrolling.ScrollToEnd();
            await RenderAsync(window);
            Require(scrolling.VerticalOffset > 0 && Bottom(LastItem()) <= viewport.ActualHeight + 1 &&
                LastItem().TranslatePoint(new Point(), viewport).Y >= 0, "the end of the VPS list cannot be scrolled into view");
            UnifiedServersTests.Capture(window, "miga34-vps-list-end.png");
            scrolling.ScrollToHome();
            list.ClearValue(FrameworkElement.HeightProperty);
            await RenderAsync(window);
            var link = Walk(list).OfType<TextBlock>().Where(text => text.IsVisible && text.DataContext == rows[0])
                .SelectMany(text => text.Inlines.OfType<Hyperlink>()).Single();
            link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
            await panel.RefreshQuickProfilesAsync();
            Require(details.Content == rows[0].VpnAtSameHost && list.SelectedItem == rows[0] && access.StatusReads == 0,
                "VPN link opened SSH or lost its row on refresh");
            await RenderAsync(window);
            VerifyVpnView(details);
            Require(rows[0].VpnAtSameHost!.VpnStatus == "Сеанс управления MIGA не открыт.", "unexpected direct session status");
            Require(((ConnectionDialogs)dialogs).Warning.Contains("miga_client.exe"),
                "opening the administrative row must try the stored invitation automatically");
            var connect = Walk(details).OfType<Button>().Single(button => button.IsVisible && button.IsEnabled &&
                Equals(button.Content, "Подключиться по MIGA"));
            Click(connect);
            await RenderAsync(window);
            var warning = ((ConnectionDialogs)dialogs).Warning;
            Require(warning.Contains("miga_client.exe") && !warning.Contains("SSH") && connect.IsEnabled &&
                !rows[0].VpnAtSameHost!.ShowOperations, "missing MIGA client reported the wrong channel or left a busy card");
            var picker = Walk(details).OfType<MirrorPicker>().Single(p => p.IsVisible);
            var first = new MirrorOption(ids[1], "Finland", hosts[1]);
            var second = new MirrorOption(ids[2], "Germany", hosts[2]);
            foreach (Window dialog in new Window[] { new MigaAddServerWindow(window),
                new InvitationSourceWindow(window, model.Servers.First()) })
            {
                dialog.ShowActivated = false;
                dialog.ShowInTaskbar = false;
                dialog.Show();
                try
                {
                    await RenderAsync(dialog);
                    var field = Walk(dialog).OfType<MirrorPicker>().Single();
                    field.Configure([first, second], first.Id);
                    var search = (TextBox)field.FindName("Search");
                    search.Text = "Germany";
                    var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(search), 0, Key.Escape)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    search.RaiseEvent(escape);
                    Require(escape.Handled && dialog.IsVisible && !((Popup)field.FindName("Menu")).IsOpen,
                        "Escape in mirror search closed the dialog or left the list open");
                }
                finally { dialog.Close(); }
            }
            panel.MirrorOptionsOverride = () => [first, second];
            picker.Configure([first, second], null, administration: true);
            var attempts = new List<string?>();
            panel.OpenDirectSession = grant =>
            {
                attempts.Add(grant.Profile.AdminMirrorProfileId);
                throw new IOException("simulated offline");
            };
            var toggle = (ToggleButton)picker.FindName("Switch");
            async Task VerifyMirrorAsync(string? expected)
            {
                for (int i = 0; i < 100 && rows[0].VpnAtSameHost!.Busy; i++) await Task.Delay(15);
                await RenderAsync(window);
                var entry = (await tunnel.ReadSnapshotAsync()).Config.Servers.Single(s => s.ProfileId == ids[0]);
                Require(entry.AdminMirrorProfileId == expected && entry.MirrorProfileId == null &&
                    entry.HiddenFromRoutes && entry.LocalAdminOnly, "administrative mirror changed invitation or VPN");
            }
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            picker.Choose(first);
            await VerifyMirrorAsync(ids[1]);
            picker.ConfirmChange = _ => true;
            picker.Choose(second);
            await VerifyMirrorAsync(ids[2]);
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await VerifyMirrorAsync(null);
            Require(attempts.SequenceEqual([ids[1], ids[2], null]), "invitation mirror reconnect path");
            panel.OpenDirectSession = null;
            panel.MirrorOptionsOverride = null;
            Click((Button)panel.FindName("BackToVps"));
            await RenderAsync(window);
            Click(Walk(list).OfType<Button>().Single(button => button.DataContext == rows[0] &&
                Equals(button.Content, rows[0].DisplayName)));
            await RenderAsync(window);
            Require(details.Content == rows[0] && rows[0].ShowDisconnected &&
                !Walk(details).OfType<PasswordBox>().Any(box => box.IsVisible), "disconnected SSH showed the legacy editor");
            Click(Buttons(details).Single(button => button.IsVisible && Equals(button.Content, "Подключиться по SSH")));
            await RenderAsync(window);
            Require(details.Content == rows[0] && Walk(details).OfType<PasswordBox>().Single().IsVisible &&
                Walk(details).OfType<TextBox>().Any(box => box.IsVisible && !box.IsReadOnly && box.Text == "First"),
                "the SSH button did not open the matching editable record");
            Click((Button)panel.FindName("BackToVps"));
            Click((Button)panel.FindName("BackToVps"));
            rows[1].Ssh!.ServerIp = hosts[2];
            Require(list.Items.Count == 5 && !rows[1].HasSeparateVpn && !rows[2].HasSeparateVpn,
                "multiple SSH entries at one address must stay independent");
            rows[1].Ssh!.ServerIp = "VPN.EXAMPLE.";
            Require(list.Items.Count == 3, "restoring an address did not restore the row");
            var firstVpn = rows[0].VpnAtSameHost!;
            panel.ChooseRemoval = (_, records, grants) => false;
            await panel.RemoveCardAsync(rows[0]);
            Require(list.Items.Contains(rows[0]) && rows[0].HasSeparateVpn && (await config.LoadAsync()).Count == 3,
                "cancel changed a local record");
            panel.ChooseRemoval = (_, records, grants) => { grants.Clear(); return true; };
            await panel.RemoveCardAsync(rows[0]);
            Require(list.Items.Contains(firstVpn) && !list.Items.Contains(rows[0]) && (await config.LoadAsync()).Count == 2,
                "removing the SSH record removed the VPN card");
            Require(await panel.OpenProfileCardAsync(firstVpn.Profiles.Single().Profile), "could not reopen VPN profile");
            await RenderAsync(window);
            VerifyVpnView(details);
            panel.ChooseRemoval = (_, records, grants) => { records.Clear(); return true; };
            await panel.RemoveCardAsync(rows[1].VpnAtSameHost!);
            Require(list.Items.Contains(rows[1]) && !rows[1].HasSeparateVpn && (await config.LoadAsync()).Count == 2 &&
                (await tunnel.LoadAsync()).Servers.Count == 3, "removing the VPN card changed SSH or routing");
        }
        finally { window.Close(); }
    }

    public class ConnectionDialogs : UnifiedServersTests.TestDialogs
    {
        internal string Warning { get; private set; } = "";
        internal string? Input { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IDialogService.ShowInputDialog)) return Input;
            if (method?.Name == nameof(IDialogService.ShowWarning)) Warning = (string)args![0]!;
            return base.Invoke(method, args);
        }
    }

    private static async Task VerifyDirectConnectionMessagesAsync()
    {
        await DirectServerAdminSession.WaitForReadyAsync(new StringReader("ready\n"), CancellationToken.None);
        foreach (var (reply, cancelled, expected) in new[]
        {
            ("", false, "Не удалось открыть сеанс"),
            ("unexpected", false, "Не удалось открыть сеанс"),
            ("", true, "Истекло время")
        })
        {
            try
            {
                await DirectServerAdminSession.WaitForReadyAsync(new StringReader(reply), new CancellationToken(cancelled));
                throw new InvalidOperationException("unexpected direct session success");
            }
            catch (ServerAdminAccessException error)
            {
                var message = SshCommandErrors.UserMessage(error, useSshFallback: false);
                Require(message.Contains(expected) && message.Contains("MIGA") && !message.Contains("SSH"),
                    "direct connection warning lost the MIGA failure reason");
            }
        }
        var failure = new IOException("private diagnostic");
        var fallback = SshCommandErrors.UserMessage(failure, useSshFallback: false);
        Require(!fallback.Contains("SSH") && !fallback.Contains(failure.Message) &&
            SshCommandErrors.UserMessage(failure).Contains("SSH"), "connection warning used the wrong fallback");
    }

    private static void VerifyVpnView(ContentControl details)
    {
        var card = (ServerAdministrationCard)details.Content;
        var labels = Walk(details).OfType<TextBlock>().Where(text => text.IsVisible).Select(text => text.Text).ToArray();
        Require(labels.Contains(card.DisplayName) && labels.Contains(card.ServerIp) && labels.Contains(card.ShowDashboard ? card.ServiceStatus : card.VpnStatus) &&
            !labels.Contains("••••••••") &&
            !Walk(details).OfType<TextBox>().Any(box => box.IsVisible) &&
            !Walk(details).OfType<PasswordBox>().Any(box => box.IsVisible) &&
            !Walk(details).OfType<Button>().Any(button => button.IsVisible &&
                button.Content is "Сохранить сервер" or "Переустановить службу…" or "Изменить"),
            "VPN view omitted its status or displayed unbound SSH controls: " + string.Join(" / ", labels));
    }

    private static void VerifySharingForm(MainViewModel model, AdminCardProfile route, AdminCardProfile hidden)
    {
        var owner = new Window { ShowActivated = false };
        object[] Actions(PackageExchangeWindow dialog)
        {
            dialog.Show();
            try
            {
                dialog.UpdateLayout();
                Require(dialog.SizeToContent == SizeToContent.Height && dialog.ActualHeight < 240,
                    "the sharing dialog should fit its information and actions without reserving a preview");
                return Buttons(dialog).Where(button => button.IsVisible && button.IsEnabled).Select(button => button.Content).ToArray();
            }
            finally { dialog.Close(); }
        }

        owner.Show();
        try
        {
            var routeForm = PackageExchangeWindow.ShareAccess(owner, model, route.Profile.ToServerEntry(), () => { });
            var hiddenForm = PackageExchangeWindow.ShareAccess(owner, model, hidden.Profile.ToServerEntry(), () => { },
                () => model.ReadHiddenAdminInvitationAsync(hidden));
            var actions = Actions(hiddenForm);
            Require(routeForm.Title == hiddenForm.Title && Actions(routeForm).SequenceEqual(actions) &&
                new object[] { "Показать QR-код", "Скопировать приглашение", "Сохранить файл…" }.All(actions.Contains),
                "hidden and route profiles must expose the same sharing form and actions");
        }
        finally { owner.Close(); }
    }

    private static async Task VerifyProfileRefreshRemainsResponsiveAsync(AdminPanel panel, LocalInvitations access)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        access.BeforeExport = async () =>
        {
            started.TrySetResult();
            await release.Task;
        };
        var first = panel.RefreshQuickProfilesAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var navigation = panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input).Task;
            await navigation.WaitAsync(TimeSpan.FromSeconds(3));
            Require(!first.IsCompleted && ReferenceEquals(first, panel.RefreshQuickProfilesAsync()),
                "a slow invitation read blocked the dispatcher or started a second profile refresh");
        }
        finally
        {
            access.BeforeExport = null;
            release.TrySetResult();
            await first;
        }
    }

    private static async Task VerifyCardRemovalAsync(string directory, byte[] originalDirectory, MainViewModel model,
        ClientConfigService tunnel, LocalInvitations access, IDialogService dialogs, string key, string pin,
        string primary, string profileOnly, string adminOnly)
    {
        var config = new AdminConfigService(Path.Combine(directory, "ssh-admin-card-removal.json"));
        await File.WriteAllBytesAsync(config.FilePath, originalDirectory);
        var expected = (await tunnel.ReadSnapshotAsync()).Config;
        expected.Servers.RemoveAll(row => row.ProfileId == adminOnly);
        var retainedInvitations = access.Values.Where(pair => pair.Key != adminOnly).ToArray();
        var primaryProfile = model.SavedClientProfiles.Single(row => row.ProfileId == primary);
        var otherProfile = model.SavedClientProfiles.Single(row => row.ProfileId == profileOnly);
        AdminPanel OpenPanel() => new(dialogs, _ => Task.FromResult(false), config)
        {
            AdminModel = model,
            CardPinCheck = (_, _, fingerprint) => fingerprint == pin
        };

        using (var first = OpenPanel())
        {
            await SeedLegacyAccessAsync(first, access, primary, adminOnly, new string('e', 32));
            await first.ActivateAsync();
            var card = ((ListView)first.FindName("VpsTable")).Items.Cast<ServerAdministrationCard>()
                .Single(item => string.Equals(item.Fingerprint, key, StringComparison.OrdinalIgnoreCase));
            var hidden = card.Profiles.Single(item => item.Id == adminOnly);
            await first.UnlinkInvitationAsync(card, hidden);
            Require(!first.HasAdministrativeProfile(hidden.Profile) && access.Values.ContainsKey(adminOnly),
                "MIGA-30 unlink did not exclude a hidden administration invitation");
        }
        using (var panel = OpenPanel())
        {
            await panel.ActivateAsync();
            Require(!panel.HasAdministrativeProfile(model.SavedClientProfiles.Single(item => item.ProfileId == adminOnly)),
                "MIGA-30 restart restored the excluded invitation");
            await panel.RestoreAdministrativeProfileAsync(adminOnly);
            await panel.ActivateAsync();
            var list = (ListView)panel.FindName("VpsTable");
            var details = (ContentControl)panel.FindName("VpsDetails");
            Require(await panel.OpenProfileCardAsync(primaryProfile), "could not open the grouped VPS before removal");
            var grouped = (ServerAdministrationCard)details.Content;
            Require(grouped.SshRecords.Count == 2, "removal fixture did not have both SSH records");
            var before = JsonSerializer.Serialize((await tunnel.ReadSnapshotAsync()).Config);
            Require(grouped.CanUnlinkInvitation && !grouped.CanConnectDevice, "MIGA-30 saved SSH + visible VPN state");
            await panel.UnlinkInvitationAsync(grouped, grouped.Profiles.Single(item => item.Id == primary));
            await panel.RefreshQuickProfilesAsync();
            Require(!panel.HasAdministrativeProfile(primaryProfile) && grouped.SshRecords.Count == 2 &&
                (await config.ReadDirectoryAsync())!.RemovedProfileIds.Contains(primary) &&
                before == JsonSerializer.Serialize((await tunnel.ReadSnapshotAsync()).Config) && access.Values.ContainsKey(primary),
                "MIGA-30 unlink altered VPN, credentials or SSH");
            await panel.RestoreAdministrativeProfileAsync(primary);
            panel.ChooseRemoval = (_, _, _) => true;
            await panel.RemoveCardAsync(grouped);
            Require(!list.Items.Contains(grouped) && details.Content == null && (await config.LoadAsync()).Count == 4,
                "grouped card or its SSH records survived removal");
            Require(await panel.OpenProfileCardAsync(otherProfile), "independent invitation-backed card disappeared");
            var vpnOnly = (ServerAdministrationCard)details.Content!;
            await panel.RemoveCardAsync(vpnOnly);
            Require(!list.Items.Contains(vpnOnly), "invitation-backed card survived removal");
            var remaining = list.Items.Cast<ServerAdministrationCard>().First(card => card.HasSsh).Ssh!;
            remaining.ConnectionName = "Renamed SSH record";
            Require(await panel.ConfirmServerAsync(remaining), "could not save a remaining SSH record");
        }

        using var reopened = OpenPanel();
        await reopened.ActivateAsync();
        var cards = ((ListView)reopened.FindName("VpsTable")).Items.Cast<ServerAdministrationCard>().ToArray();
        Require(cards.Length == 4 && cards.All(card => card.Fingerprint != key) &&
            !await reopened.OpenProfileCardAsync(primaryProfile) && !await reopened.OpenProfileCardAsync(otherProfile),
            "a removed VPS reappeared after reopening administration");
        Require(JsonSerializer.Serialize(expected) == JsonSerializer.Serialize((await tunnel.ReadSnapshotAsync()).Config) &&
            retainedInvitations.SequenceEqual(access.Values) && model.SavedClientProfiles.All(row => row.ProfileId != adminOnly),
            "removal did not delete just the admin-only invitation and preserve routing");
        Require(await reopened.ImportAdministrativeProfileAsync(model, access.Values[primary], "Reimport") &&
            reopened.HasAdministrativeProfile(primaryProfile), "explicit import did not restore the existing profile");
        reopened.Dispose();
        using var restored = OpenPanel();
        await restored.ActivateAsync();
        Require(restored.HasAdministrativeProfile(primaryProfile) && !restored.HasAdministrativeProfile(otherProfile) &&
            JsonSerializer.Serialize(expected) == JsonSerializer.Serialize((await tunnel.ReadSnapshotAsync()).Config) &&
            retainedInvitations.SequenceEqual(access.Values), "reimport changed routing or restored the wrong profile");
    }

    private static async Task VerifyUnknownOutcomeAsync()
    {
        var journal = new ServerAdminOperations();
        var features = JsonSerializer.SerializeToElement(new { management = 1, add_request_id = true, client_roles = true, admin_claim = true });
        var writeId = Guid.NewGuid();
        bool dnsPending = true;
        int writes = 0;
        int reads = 0;
        var first = new ServerAdminChannel("SSH", "ssh", "host", features, (id, _, _, _) =>
        {
            Require(id == writeId, "write changed the original operation ID");
            writes++;
            throw new IOException("Reply lost");
        });
        var second = new ServerAdminChannel("MIGA", "vpn:fixture", "host", features, (id, scope, operation, _) =>
        {
            Require(id == Guid.Empty && scope == "settings" && operation == "get", "reconciliation replayed a write through VPN");
            reads++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { revision = 5, dns_server = "192.0.2.53", dns_reconcile_pending = dnsPending }));
        });
        var changes = new Dictionary<string, object?> { ["revision"] = 4, ["dns_server"] = "192.0.2.53" };
        await ExpectUnknown(() => journal.ExecuteAsync(first, writeId, "settings", "set", changes));
        await ExpectUnknown(() => journal.ExecuteAsync(second, Guid.NewGuid(), "settings", "set", changes));
        await ExpectUnknown(() => journal.CheckAsync(second, false));
        dnsPending = false;
        await journal.CheckAsync(second, false);
        Require(!journal.HasPending && reads == 2 && writes == 1, "outcome cleared early or generated a duplicate write");

        var issuedId = Guid.NewGuid();
        int issuanceCalls = 0;
        var issuing = first with
        {
            Request = (id, scope, operation, options) =>
            {
                Require(options?.GetValueOrDefault("one_time") is true, "admin invitation must be single-use");
                Require(id == issuedId && scope == "client" && operation == "add", "recovery changed the request ID or command");
                if (++issuanceCalls == 1) throw new IOException("Reply lost");
                return Task.FromResult(JsonSerializer.SerializeToElement(new { invitation = AdministrationTransportTests.SingleUse() }));
            }
        };
        await ExpectUnknown(() => journal.ExecuteAsync(issuing, issuedId, "client", "add", new Dictionary<string, object?> { ["role"] = "admin" }));
        await ExpectUnknown(() => journal.CheckAsync(second, true));
        var recovered = await journal.CheckAsync(issuing, true);
        var confirmed = await journal.CheckAsync(second, false);
        Require(issuanceCalls == 2 && recovered.Invitation is { AdminRole: true } receipt && receipt.Id == issuedId &&
            confirmed.Invitation == recovered.Invitation && journal.HasPending,
            "explicit recovery lost the original issuer, operation ID, role or undisplayed receipt");
        journal.AcknowledgeInvitation(issuedId);
        Require(!journal.HasPending, "displayed receipt remained pending");

        var session = new Dictionary<string, object?> { ["id"] = "fixture-session" };
        var timedOut = first with { Request = (_, _, _, _) => throw new SshCommandFailure("""{"error":"admin_timeout"}""", 1) };
        var noPermission = second with { Request = (_, _, _, _) => throw new SshCommandFailure("""{"error":"permission_denied"}""", 1) };
        await ExpectUnknown(() => journal.ExecuteAsync(timedOut, Guid.NewGuid(), "session", "disconnect", session));
        await ExpectUnknown(() => journal.CheckAsync(noPermission, false));
        Require(journal.HasPending, "permission denial erased a possibly committed disconnect");
    }

    private static async Task VerifyAdminMirrorRouteAsync(string directory)
    {
        string a = new('a', 32), b = new('b', 32);
        var config = new ClientConfigService(Path.Combine(directory, "admin-mirror-lag.json"));
        var direct = new ClientConfig { PrimaryProfileId = a, Servers = [
            new() { ProfileId = a, ServerIp = "192.0.2.1", LocalAdminOnly = true },
            new() { ProfileId = b, ServerIp = "192.0.2.2" }] };
        await config.SaveAsync(direct);
        NetworkAppliedState.Save(config.ConfigFilePath, direct);
        var service = new TestLocalService();
        var dialogs = DispatchProxy.Create<IDialogService, ConnectionDialogs>();
        var access = new LocalInvitations(new() {
            [a] = QuickVpsTests.MakeInvitation("192.0.2.1", 1, 1),
            [b] = QuickVpsTests.MakeInvitation("192.0.2.2", 2, 2) })
        {
            Session = new("ready") { Protocol = "3.0", AdminReady = true, MirrorProfileId = "" },
            Reply = () => Json("""{"management":1}""")
        };
        async Task<(MainViewModel Model, AdminCardProfile Grant)> OpenAsync()
        {
            service.Status = ServiceControllerStatus.Stopped;
            var model = new MainViewModel(service, config, dialogs, access);
            await model.Initialization;
            var grant = (await model.ReadAdminCardProfilesAsync()).Single(p => p.Id == a);
            service.Status = ServiceControllerStatus.Running;
            return (model, grant);
        }
        static async Task Blocked(ServerAdminRequest request)
        {
            try { await request(Guid.Empty, "client", "capabilities", null); }
            catch (IOException) { return; }
            throw new Exception("mismatched VPN was used for administration");
        }

        var (model, grant) = await OpenAsync();
        async Task TestRouterAsync()
        {
            using var routerPanel = new AdminPanel(dialogs, _ => Task.FromResult(false),
                new AdminConfigService(Path.Combine(directory, "router-offline.json"))) { AdminModel = model };
            var routerCard = new ServerAdministrationCard(grant.Fingerprint);
            routerCard.Update([], [grant]);
            var ready = access.Session!;
            var original = access.Reply;
            access.Reply = () => Json("""{"management":1,"access_v1":true}""");
            var source = await routerPanel.FindChannelAsync(routerCard, requiredInitiator: "vpn:" + grant.ClientId);
            await VerifyRouterTransportAsync(routerPanel.BindRouterRequest(routerCard, source),
                reply => access.SectionReply = (_, _, operation, _) => Task.FromResult(reply(operation)),
                connected => access.Session = connected ? ready : ready with { State = "recovering", AdminReady = false },
                () => access.Session = ready with { MirrorProfileId = ready.MirrorProfileId == "" ? b : "" });
            access.Session = ready;
            access.Reply = () =>
            {
                service.Status = ServiceControllerStatus.Stopped;
                return Json("""{"management":1,"access_v1":false}""");
            };
            await RequireRouterDenialAsync(routerPanel.BindRouterRequest(routerCard, source));
            service.Status = ServiceControllerStatus.Running;
            access.Reply = original;
            access.SectionReply = null;

        }
        await TestRouterAsync();
        var beforeCached = access.CapabilityReads;
        var cached = model.AdminCardRequest(grant);
        await cached(Guid.Empty, "client", "capabilities", null);
        Require(access.CapabilityReads == beforeCached + 1 && access.ExpectedMirror == "", "direct route was not bound");
        await model.SaveAdministrativeMirrorAsync(grant, b);
        grant.Profile.MirrorProfileId = b; // local VPN editor, no apply
        await Blocked(cached);
        using var panel = new AdminPanel(dialogs, _ => Task.FromResult(false),
            new AdminConfigService(Path.Combine(directory, "admin-mirror-ssh.json"))) { AdminModel = model };
        var card = new ServerAdministrationCard(grant.Fingerprint);
        card.Update([], [grant]);
        await panel.ProbeCardAccessAsync(card, vpnOnly: true);
        Require(!card.ShowOperations && access.CapabilityReads == beforeCached + 1, "timer probed stale direct VPN");

        var saved = (await config.ReadSnapshotAsync()).Config;
        saved.Servers.Single(s => s.ProfileId == a).MirrorProfileId = b;
        await config.SaveAsync(saved);
        (model, grant) = await OpenAsync();
        access.Session = access.Session! with { MirrorProfileId = b };
        await Blocked(model.AdminCardRequest(grant)); // applied snapshot still direct
        NetworkAppliedState.Save(config.ConfigFilePath, saved);
        (model, grant) = await OpenAsync();
        var mirrored = model.AdminCardRequest(grant);
        access.Session = access.Session! with { MirrorProfileId = "" };
        await Blocked(mirrored);
        access.Session = access.Session! with { MirrorProfileId = null };
        await Blocked(mirrored);
        access.Session = access.Session! with { MirrorProfileId = b };
        await mirrored(Guid.Empty, "client", "capabilities", null);
        Require(access.CapabilityReads == beforeCached + 2 && access.ExpectedMirror == b, "mirror binding missing or crossed paths");
        await TestRouterAsync();
    }

    private static async Task RequireRouterDenialAsync(ServerAdminRequest request)
    {
        try { await request(Guid.Empty, "access", "inspect", null); }
        catch (ServerAdminAccessException)
        {
            Console.WriteLine("MIGA-41: denied capabilities take precedence over a simultaneous transport loss");
            return;
        }
        throw new Exception("missing permission denial");
    }

    private static async Task VerifyRouterTransportAsync(ServerAdminRequest request, Action<Func<string, JsonElement>> respond,
        Action<bool> connected, Action changeRoute)
    {
        var id = new string('c', 32);
        const string ip = "10.1.2.3";
        var target = new RouterTarget(new string('d', 32), "awg2", "192.0.2.2", 25000, new string('A',64), false);
        bool revoked = false, interrupt = false;
        int prompts = 0, mutations = 0;
        respond(operation =>
        {
            // Drop the real simulated transport while the successful inspect reply is in flight.
            if (interrupt && operation == "inspect") connected(false);
            if (operation == "inspect") return JsonSerializer.SerializeToElement(new { id = target.Id, mode = "target",
                target_ip = target.Host, entry_ip = target.Host, entry_port = target.Port, protocol = target.Protocol,
                mirror_ip = (string?)null, certificate_sha256 = target.Certificate, found = true, issued = true });
            if (operation != "devices") { mutations++; throw new Exception("unexpected mutation"); }
            if (revoked) connected(false);
            return JsonSerializer.SerializeToElement(new { rows = new[] { new { id, kind = "router", address = ip, revoked = revoked ? 1 : 0 } }, next = (string?)null });
        });
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(RouterExport);
        var export = new RouterExport(target, request, "fixture", "admin", "Keenetic", null)
        {
            Confirmation = text => { Require(text.Contains("Нет связи"), "unexpected confirmation"); prompts++; return false; }
        };
        void Set(string key, object value) => type.GetField(key, flags)!.SetValue(export, value);
        object? Get(string key) => type.GetField(key, flags)!.GetValue(export);
        Task<bool> Verify() => (Task<bool>)type.GetMethod("VerifyAsync", flags)!.Invoke(export,null)!;
        Set("selected", true);
        Set("config","fixture");
        Set("device",id);
        Set("address",ip);
        Require(await Verify() && Get("offline") is false, "router verification unavailable");
        connected(false);
        foreach (string format in new[] { "file", "text", "qr" })
            await (Task)type.GetMethod("FormatAsync", flags)!.Invoke(export,[format])!;
        Require(prompts == 3 && Get("offline") is true && Get("config") is string, "lost verified router copy");
        connected(true);
        interrupt = true;
        Require(await Verify() && Get("offline") is true, "lost in-flight copy");
        interrupt = false;
        connected(true);
        Require(await Verify() && Get("offline") is false && (string?)Get("device") == id, "failed to recover router");
        revoked = true;
        Require(!await Verify() && Get("config") == null, "revoked copy retained");
        connected(false);
        Require(!await Verify() && Get("config") == null && mutations == 0, "offline restored revoked copy");
        connected(true);
        Set("blocked",false);
        Set("config","fixture");
        revoked = false;
        changeRoute();
        Require(!await Verify() && Get("config") == null && Get("offline") is false, "route mismatch treated as offline");
        Console.WriteLine("MIGA-41: bound transport, three offline format prompts, in-flight loss, recovery, revocation and route mismatch passed");
    }

    private static async Task VerifyCardAccessAsync(AdminPanel panel, ServerAdministrationCard card,
        TestLocalService service, LocalInvitations access)
    {
        service.Status = ServiceControllerStatus.Running;
        access.Session = new("ready") { Protocol = "2.1", AdminReady = true };
        access.Reply = () => Json("""{"error":"permission_denied"}""");
        await panel.ProbeCardAccessAsync(card);
        Require(!card.ShowOperations && card.VpnStatus.Contains("недостаточно прав"), "ordinary VPN invitation exposed management");

        int previous = access.CapabilityReads;
        access.Session = new("ready") { Protocol = "2.0" };
        await panel.ProbeCardAccessAsync(card);
        Require(!card.ShowOperations && access.CapabilityReads == previous && card.VpnStatus.Contains("2.0"),
            "a 2.0 session triggered administration");

        access.Session = new("ready");
        await panel.ProbeCardAccessAsync(card);
        Require(!card.ShowOperations && access.CapabilityReads == previous && card.VpnStatus.Contains("версия недоступна"),
            "old status IPC triggered administration");

        access.Session = new("ready") { Protocol = "2.1", AdminReady = true };
        access.Reply = () => throw new IOException("Older IPC rejected the bound request");
        await panel.ProbeCardAccessAsync(card);
        Require(!card.ShowOperations && card.VpnStatus.Contains("не удалось подтвердить"), "unsupported bound IPC exposed management");

        access.Reply = () => Json("""{"management":1,"client_roles":true}""");
        await panel.ProbeCardAccessAsync(card);
        Require(card.ShowOperations && card.VpnStatus.Contains("Администратор сервера"), "admin 2.1 did not enable actions");
        service.Status = ServiceControllerStatus.Stopped;
        previous = access.StatusReads;
        await panel.ProbeCardAccessAsync(card);
        Require(!card.ShowOperations && access.StatusReads == previous && card.VpnStatus.Contains("отключена"),
            "the stopped service retained an old administrative proof");
    }

    private static async Task VerifyServiceControlAsync()
    {
        int sends = 0;
        var current = "old";
        var restartCard = new ServerAdministrationCard(null);
        var journal = restartCard.Operations;
        var channel = new ServerAdminChannel("MIGA", "vpn:fixture", "server.example",
            Json("""{"management":1,"server_restart":true,"vpn_control":true}"""), (_, _, operation, _) =>
            {
                if (operation == "status")
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { running = true, instance_id = current, vpn_paused = true }));
                sends++;
                if (operation == "pause") throw new IOException();
                return Task.FromResult(Json("""{"accepted":true,"instance_id":"old"}"""));
            });
        await journal.ExecuteAsync(channel, Guid.NewGuid(), "server", "restart", null, current);
        Require(journal.HasPending, "restart acceptance is not completion");
        try { await journal.CheckAsync(channel, false); }
        catch (ServerAdminOutcomeUnknownException) { }
        Require(journal.HasPending && sends == 1, "restart was repeated or confirmed without a new instance");
        var restart = journal.SelectedRestart!.Value;
        var late = new TaskCompletionSource<ServerAdminChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await journal.CheckRestartAsync(restart, () => late.Task, TimeSpan.FromMilliseconds(20)); }
        catch (ServerAdminOutcomeUnknownException) { }
        Require(journal.SelectedRestart == restart, "connection timeout lost restart outcome");
        var staleStatus = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offline = channel with { Request = (_, _, operation, _) =>
            operation == "status" ? staleStatus.Task : throw new InvalidOperationException() };
        try { await journal.CheckRestartAsync(restart, () => Task.FromResult(offline), TimeSpan.FromMilliseconds(20)); }
        catch (ServerAdminOutcomeUnknownException) { }
        Require(journal.SelectedRestart == restart, "status timeout lost restart outcome");
        var delayed = new TaskCompletionSource<ServerAdminChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var automatic = journal.CheckRestartAsync(restart, () => delayed.Task, TimeSpan.FromSeconds(5));
        var manual = journal.CheckRestartAsync(restart, () => throw new InvalidOperationException(), TimeSpan.FromSeconds(5));
        Require(ReferenceEquals(automatic, manual), "manual and automatic restart checks raced");
        current = "new";
        staleStatus.SetResult(Json("""{"running":true,"instance_id":"late"}"""));
        late.SetResult(channel);
        await Task.Yield();
        Require(journal.SelectedRestart == restart, "late response completed a different check");
        delayed.SetResult(channel);
        await Task.WhenAll(automatic, manual);
        var confirmed = (await manual).Message;
        restartCard.AccessNotice = confirmed;
        Require(!AdminPanel.BeginDelayedRestartCheck(restartCard, restart) && restartCard.AccessNotice == confirmed,
            "delayed restart handler overwrote manual confirmation");
        Require(!journal.HasPending && sends == 1, "restart was not confirmed by the new instance");
        try { await journal.ExecuteAsync(channel, Guid.NewGuid(), "server", "pause", null); }
        catch (ServerAdminOutcomeUnknownException) { }
        Require(journal.HasPending, "lost pause response did not leave a check");
        await journal.CheckAsync(channel, false);
        Require(!journal.HasPending && sends == 2, "pause outcome check repeated a mutation");
    }

    private static async Task CheckUdpReportAsync()
    {
        foreach (var theme in new[] { "Light", "Dark" })
        {
            ThemePreference.Apply(Application.Current, theme);
            using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
            var key = RandomNumberGenerator.GetBytes(32);
            var id = RandomNumberGenerator.GetBytes(16);
            string Enc(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var capabilities = Json("""{"management":1,"control_ports":1,"udp_probe_report":true,"udp_probe_port":true}""");
            int prepares = 0, checks = 0;
            string scenario = "";
            var blocked = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            ServerAdminRequest request = (_, scope, operation, fields) =>
            {
                if (operation == "capabilities") return Task.FromResult(capabilities);
                if (scope == "server") return Task.FromResult(Json("""{"running":true,"version":"1.4.2","sessions":1,"max_sessions":64}"""));
                Require(scope == "udp_probe", "wrong scope");
                if (operation == "prepare")
                {
                    Require(fields!["report"] is true, "not requesting server report");
                    if (scenario is "server" or "auto")
                    {
                        int expected = scenario == "server" ? port : 0;
                        Require((int)fields["server_low"]! == Math.Max(0, expected - 1) &&
                            (int)fields["server_high"]! == expected, "server range not transmitted");
                    }
                    else Require(fields.Count == 1, "local range must stay local");
                    if (scenario == "cancel") return blocked.Task;
                    if (scenario == "timeout") throw new System.TimeoutException();
                    prepares++;
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { id = Enc(id), key = Enc(key), port }));
                }
                Require(operation == "status" && fields!["id"] as string == Enc(id), "wrong UDP report id");
                checks++;
                return Task.FromResult(Json("""{"received":1,"sent":1}"""));
            };
            var host = "127.0.0.1";
            var panel = new ServerManagementWindow(request, host, "Стенд", section: ServerManagementSection.Diagnostics);
            AdminPanel.AddSectionNavigation(panel, "Стенд", "diagnostics",
                new ServerAdminChannel("MIGA 2.1", "vpn:fixture", host, capabilities, request), _ => { });
            panel.Height = 790;
            panel.Width = 800;
            panel.Show();
            try
            {
                await RenderAsync(panel);
                var inputs = Walk(panel).OfType<TextBox>().Where(input => input.IsVisible).ToArray();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                int expected = 0;
                foreach (var run in new[] { "probe", "quick", "server", "auto", "cancel", "timeout" })
                {
                    scenario = run;
                    inputs[0].Text = run switch { "quick" => "1023", "server" => (port - 1).ToString(), _ => "0" };
                    inputs[1].Text = run == "server" ? port.ToString() : "";
                    string label = run is "server" or "auto" ? "Проверить с сервера" :
                        run == "probe" ? "Проверить из Windows" : "Проверить UDP";
                    var start = Buttons(panel).Single(button => Equals(button.Content, label) && button.IsVisible);
                    Click(start);
                    if (run == "cancel") Click(Buttons(panel).Single(button => Equals(button.Content, "Отменить") && button.IsVisible));
                    if (run is "cancel" or "timeout")
                    {
                        while (!start.IsEnabled) await Task.Delay(10, timeout.Token);
                        await RenderAsync(panel);
                        Require(Walk(panel).OfType<TextBlock>().Any(t =>
                            t.Text.Contains(run == "cancel" ? "Проверка отменена" : "Нет подтверждённых данных") && !t.Text.Contains("1 из 1")),
                            "stale UDP results on " + run);
                        UnifiedServersTests.Capture(panel, $"miga16-{run}-{theme}.png");
                        continue;
                    }
                    expected++;
                    var packet = await server.ReceiveAsync(timeout.Token);
                    Require(packet.Buffer.Length == 384 && packet.Buffer.Take(16).SequenceEqual(id), "bad probe id");
                    var reply = new byte[384];
                    id.CopyTo(reply, 0);
                    var input = new byte[385];
                    input[0] = 1;
                    packet.Buffer.AsSpan(352).CopyTo(input.AsSpan(1));
                    reply.AsSpan(0, 352).CopyTo(input.AsSpan(33));
                    HMACSHA256.HashData(key, input).CopyTo(reply, 352);
                    await server.SendAsync(reply, packet.RemoteEndPoint);
                    while (!start.IsEnabled) await Task.Delay(10, timeout.Token);
                    await RenderAsync(panel);
                    Require(checks == expected && prepares == expected && Walk(panel).OfType<TextBlock>().Any(t =>
                        t.Text.Contains(packet.RemoteEndPoint.Port.ToString()) && t.Text.Contains("Сервер → клиент · 1 из 1")),
                        "missing real UDP delivery counts or actual port");
                    UnifiedServersTests.Capture(panel, $"miga16-{scenario}-{theme}.png");
                }
                blocked.TrySetCanceled();
            }
            finally { panel.Close(); }
        }
        Console.WriteLine("UDP range: real loopback, reported outgoing and authenticated return, automatic port passed");
    }

    private static async Task CaptureAdminViewsAsync(Window window, AdminPanel panel, LocalInvitations access)
    {
        bool paused = false;
        var capabilities = Json("""{"management":1,"control_ports":1,"client_expiry":true,"client_roles":true,"vpn_control":true}""");
        ServerAdminRequest request = (_, scope, operation, _) => Task.FromResult((scope, operation) switch
        {
            ("client", "capabilities") => capabilities,
            ("server", "network") => Json("""{"interface":"tun0","udp_receive_errors":1,"udp_send_errors":0,"tun_read_errors":0,"tun_write_errors":2,"udp_sent":245,"tun_written":196}"""),
            ("server", "time") => Json("""{"unix_time":1800000000,"ntp_synchronized":true,"sync_request":"requested"}"""),
            ("session", "list") => Json("""{"sessions":[{"client_id":"AAAAAAAAAAAAAAAAAAAAAA","id":"fixture","protocol":"2.1","state":"active","self":true}],"next":null}"""),
            ("server", "pause" or "start") => Json(JsonSerializer.Serialize(new { vpn_paused = paused = operation == "pause" })),
            ("server", "status") => Json(JsonSerializer.Serialize(new { running = true, vpn_paused = paused, version = "1.4.2", sessions = 1, max_sessions = 64 })),
            ("control_ports", "get") => Json("""{"control_ports":[2048,4096],"revision":1}"""),
            ("settings", "get") => Json("""{"dns_server":"192.0.2.1","log_level":"info","max_sessions":64,"revision":1}"""),
            ("client", "list") => Json("""
                {"clients":[
                  {"id":"AAAAAAAAAAAAAAAAAAAAAA","name":"Домашний ноутбук","limit":2,"sessions":1,"role":"user","revision":1,"expires_at":0},
                  {"id":"AQEBAQEBAQEBAQEBAQEBAQ","name":"Елена","limit":3,"sessions":2,"role":"admin","revision":2,"expires_at":0},
                  {"id":"TUlHQTE2MDEyMzQ1Njc4OQ","name":"Новый доступ","limit":1,"sessions":0,"role":"admin","revision":1,"one_time":true,"expires_at":1893456000},
                  {"id":"AgICAgICAgICAgICAgICAg","name":"Планшет","limit":1,"sessions":0,"role":"user","revision":3,"expires_at":1893456000}
                ],"next":null}
                """),
            _ => throw new InvalidOperationException(operation)
        });
        access.SectionReply = request;
        var details = (ContentControl)panel.FindName("VpsDetails");
        var editor = (ContentControl)panel.FindName("SectionHost");
        foreach (var theme in new[] { "Light", "Dark" })
        {
            window.Height = 800;
            ThemePreference.Apply(Application.Current, theme);
            await RenderAsync(window);
            UnifiedServersTests.Capture(window, $"miga16-card-{theme}.png");
            foreach (var state in new[] { false, true })
            {
                paused = state;
                Click(Buttons(details).Single(b => b.IsVisible && Equals(b.Content, "Служба MIGA")));
                await RenderAsync(window);
                await RenderAsync(window);
                var labels = Buttons(editor).Where(b => b.IsVisible).Select(b => b.Content).OfType<string>().ToArray();
                Require(editor.IsVisible && labels.Contains(state ? "Возобновить VPN" : "Остановить VPN") &&
                    !labels.Contains(state ? "Остановить VPN" : "Возобновить VPN") &&
                    labels.Contains("Проверить состояние") && !labels.Contains("Настройки") &&
                    Buttons(editor).Where(b => b.Content is "Запустить службу" or "Остановить службу").All(b => !b.IsEnabled),
                    "incorrect VPN commands for invitation: " + string.Join(", ", labels));
                UnifiedServersTests.Capture(window, $"miga18-vpn-{state}-{theme}.png");
                Click(Buttons(editor).Single(b => b.IsVisible && Equals(b.Content, state ? "Возобновить VPN" : "Остановить VPN")));
                await RenderAsync(window);
                Require(editor.IsVisible && paused != state &&
                    Buttons(editor).Any(b => b.IsVisible && Equals(b.Content, paused ? "Возобновить VPN" : "Остановить VPN")) &&
                    Walk(editor).OfType<TextBlock>().Any(t => t.Text.StartsWith(paused ? "VPN остановлен" : "VPN работает")),
                    "VPN operation did not refresh both status and action in place");
                Require(panel.NavigateBack(), "VPN back");
                await RenderAsync(window);
            }
            paused = false;
            var viewport = Walk(details).OfType<ScrollViewer>().First();
            viewport.ScrollToEnd();
            await RenderAsync(window);
            UnifiedServersTests.Capture(window, $"miga16-device-{theme}.png");
            viewport.ScrollToHome();
            window.Width = 610;
            await RenderAsync(window);
            UnifiedServersTests.Capture(window, $"miga16-card-narrow-{theme}.png");
            window.Width = 800;
            await RenderAsync(window);
            Click(Buttons(details).Single(b => b.IsVisible && Equals(b.Content, "Приглашения и настройки")));
            await RenderAsync(window);
            Require(editor.IsVisible && !details.IsVisible, "management is not embedded");
            Require(Walk(editor).OfType<RadioButton>().Count(b => b.Tag is string) == 5, "missing tabs");
            UnifiedServersTests.Capture(window, $"miga16-clients-{theme}.png");
            var rows = Walk(editor).OfType<ListBox>().Single();
            Require(Walk(editor).OfType<TextBlock>().Any(t => t.Text.Contains("Сеансов 2 / 3")), "missing occupied/limit");
            foreach (var (index, page) in new[] { (0, "promote"), (2, "pending") })
            {
                rows.SelectedIndex = index;
                await RenderAsync(window);
                var role = Walk(editor).OfType<CheckBox>().Single();
                bool old = role.IsChecked == true;
                role.IsChecked = !old;
                await RenderAsync(window);
                Require(Buttons(editor).Any(b => b.IsVisible && Equals(b.Content,
                    index == 0 ? "Новое приглашение администратора…" : "Удалить приглашение")), "unsafe role change " + page);
                if (page == "pending")
                    Require(Buttons(editor).Count(b => b.IsVisible && Equals(b.Content, "Удалить приглашение")) == 1 &&
                        Buttons(editor).Any(b => b.IsVisible && Equals(b.Content, "Сохранить изменения") && !b.IsEnabled),
                        "pending invitation must use the single deletion action");
                UnifiedServersTests.Capture(window, $"miga16-{page}-{theme}.png");
                role.IsChecked = old;
                Click(Buttons(editor).Single(b => Equals(b.Content, "‹ К приглашениям")));
                await RenderAsync(window);
            }
            Click(Walk(editor).OfType<Button>().Single(button => Equals(button.Content, "Создать приглашение")));
            await RenderAsync(window);
            var extra = Walk(editor).OfType<Expander>().Single(x => Equals(x.Header, "Дополнительно"));
            Require(!extra.IsExpanded, "advanced options must be collapsed");
            extra.IsExpanded = true;
            await RenderAsync(window);
            var duration = (System.Windows.Controls.Primitives.ToggleButton)Walk(editor).OfType<Label>()
                .Single(l => Equals(l.Content, "Ограничить срок приглашения")).Target;
            Require(duration.IsChecked == false, "invitation must default to unlimited duration");
            duration.IsChecked = true;
            await RenderAsync(window);
            Require(Walk(editor).OfType<TextBox>().Any(t => t.IsVisible && t.Text == "7"), "limited invitation must default to seven days");
            UnifiedServersTests.Capture(window, $"miga16-create-{theme}.png");
            var clients = (ServerClientsWindow)typeof(AdminPanel).GetField("sectionEditor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
            var fields = Walk(editor).OfType<TextBox>().Where(t => t.IsVisible).ToArray();
            var expiration = fields.Single(t => t.Text == "7");
            var title = fields.Single(t => t.Text == "");
            title.Text = "Тест";
            var options = typeof(ServerClientsWindow).GetMethod("Options", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (var invalid in new[] { "", "0", "-1" })
            {
                expiration.Text = invalid;
                try { options.Invoke(clients, [null]); throw new Exception("invalid duration was accepted"); }
                catch (TargetInvocationException failure) when (failure.InnerException is InvalidDataException) { }
            }
            expiration.Text = "7";
            var saved = (Dictionary<string, object?>)options.Invoke(clients, [null])!;
            Require(Math.Abs((long)saved["expires_at"]! - DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds()) <= 2, "incorrect expiry");
            title.Clear();
            duration.IsChecked = false;
            foreach (string tab in new[] { "sessions", "diagnostics", "settings", "ports" })
            {
                var choice = Walk(editor).OfType<RadioButton>().Single(b => Equals(b.Tag, tab));
                bool menuShown = false;
                int frame = 0;
                bool record = Environment.GetEnvironmentVariable("MIGA_TRANSITION_FRAMES") == "1";
                void CaptureFrame(object? sender, EventArgs args)
                {
                    menuShown |= details.IsVisible;
                    UnifiedServersTests.Capture(window, $"transition-{theme}-{tab}-{frame++:D4}.png");
                }
                var reply = access.ReplyAsync;
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (theme == "Dark")
                    access.ReplyAsync = async () => { await gate.Task; return access.Reply!(); };
                if (record) CompositionTarget.Rendering += CaptureFrame;
                void Observe(object sender, DependencyPropertyChangedEventArgs args) => menuShown |= details.IsVisible;
                details.IsVisibleChanged += Observe;
                try
                {
                    if (record) await Task.Delay(140);
                    choice.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    if (theme == "Dark")
                    {
                        await Task.Delay(record ? 380 : 80);
                        Require(editor.IsVisible && !details.IsVisible, "lost section during slow request");
                        gate.TrySetResult();
                    }
                    for (int tick = 0; tick < 100 && !editor.IsEnabled; tick++) await Task.Delay(20);
                    if (record) await Task.Delay(260);
                    await RenderAsync(window);
                    await RenderAsync(window);
                    Require(!menuShown && editor.IsVisible, "VPS menu flashed entering " + tab);
                }
                finally
                {
                    gate.TrySetResult();
                    access.ReplyAsync = reply;
                    if (record) CompositionTarget.Rendering -= CaptureFrame;
                    details.IsVisibleChanged -= Observe;
                }
                Require(Walk(editor).OfType<RadioButton>().Any(b => Equals(b.Tag, tab) && b.IsChecked == true), "missing " + tab);
                if (tab == "diagnostics")
                {
                    foreach (var label in new[] { "Проверить сеть", "Проверить время" })
                    {
                        Click(Buttons(editor).Single(b => Equals(b.Content, label)));
                        await RenderAsync(window);
                    }
                }
                if (tab == "sessions")
                {
                    Walk(editor).OfType<ListBox>().Single().SelectedIndex = 0;
                    await RenderAsync(window);
                    Require(!Buttons(editor).Any(b => b.IsVisible && Equals(b.Content, "Отключить сеанс…")), "self disconnect visible");
                }
                UnifiedServersTests.Capture(window, $"miga16-{tab}-{theme}.png");
            }
            Require(panel.NavigateBack(), "embedded back");
            await RenderAsync(window);
            Require(details.IsVisible && !editor.IsVisible, "back did not restore server card");
        }
        access.SectionReply = null;
    }

    private static async Task VerifyLiveAccessRefreshAsync(AdminPanel panel, ServerAdministrationCard card, ServerTabViewModel other,
        TestLocalService service, LocalInvitations access)
    {
        var window = new Window { Content = panel, Width = 800, Height = 600 };
        window.Show();
        try
        {
            service.Status = ServiceControllerStatus.Running;
            access.Session = new("ready") { Protocol = "2.1", AdminReady = true };
            access.Reply = () => Json("""{"management":1}""");
            await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
            Require(card.ShowOperations, "periodic refresh did not show confirmed access");
            window.UpdateLayout();
            var details = (ContentControl)panel.FindName("VpsDetails");
            var table = (ListView)panel.FindName("VpsTable");
            void OpenRow() => Click(Buttons(table).Single(b => b.DataContext == card && Equals(b.Content, card.DisplayName)));
            ThemePreference.Apply(Application.Current, "Light");
            Require(panel.NavigateBack(), "back before delayed probe");
            await RenderAsync(window);
            var gate = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            access.ReplyAsync = () => gate.Task;
            OpenRow();
            await RenderAsync(window);
            Require(details.Tag as string == "Подключение…" && !Buttons(details).Any(b => b.IsVisible),
                "card flashed during delayed access check");
            UnifiedServersTests.Capture(window, "miga20-01-opening.png");
            await Task.Delay(220);
            await RenderAsync(window);
            UnifiedServersTests.Capture(window, "miga20-02-waiting.png");
            Require(panel.NavigateBack(), "spinner did not allow back");
            await RenderAsync(window);
            access.ReplyAsync = null;
            access.SectionReply = (_, _, _, _) => Task.FromResult(Json("""{"running":true,"sessions":2,"version":"1.4.2"}"""));
            OpenRow();
            await RenderAsync(window);
            gate.SetResult(Json("""{"error":"permission_denied"}"""));
            await RenderAsync(window);
            Require(details.Tag == null && card.ShowDashboard, "late response changed the reopened card");
            UnifiedServersTests.Capture(window, "miga20-03-connected.png");
            Require(panel.NavigateBack(), "back before timeout");
            await RenderAsync(window);
            var late = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            access.ReplyAsync = () => late.Task;
            panel.AccessTimeout = TimeSpan.FromMilliseconds(100);
            OpenRow();
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                while (details.Tag != null) await Task.Delay(20, limit.Token);
            await RenderAsync(window);
            Require(card.TimedOut && !card.ShowDashboard && card.OfferNextAction, "timeout exposed a stale session");
            UnifiedServersTests.Capture(window, "miga20-04-timeout.png");
            panel.AccessTimeout = TimeSpan.FromSeconds(45);
            access.ReplyAsync = null;
            Click(Buttons(details).Single(b => b.IsVisible && Equals(b.Content, "Повторить")));
            await RenderAsync(window);
            late.SetResult(Json("""{"error":"permission_denied"}"""));
            await RenderAsync(window);
            Require(!card.TimedOut && card.ShowDashboard && card.AccessNotice.Length == 0, "retry failed after timeout");
            UnifiedServersTests.Capture(window, "miga20-05-retry.png");
            access.SectionReply = null;
            foreach (var caption in new[] { "Приглашения и настройки", "Служба MIGA", "Сайт загрузок" })
                Require(Buttons(details).Count(b => b.IsVisible && Equals(b.Content, caption)) == 1,
                    $"expected one visible action {caption}");
            var sectionHost = (ContentControl)panel.FindName("SectionHost");
            Button SiteButton() => Buttons(details).Single(b => b.IsVisible && Equals(b.Content, "Сайт загрузок"));
            Require(!SiteButton().IsEnabled && Walk(details).OfType<TextBlock>().Any(text => text.IsVisible &&
                text.Text == "Эта команда не поддерживается сервером."), "unsupported site opened without an available channel");
            Click(SiteButton());
            Require(!sectionHost.IsVisible, "site handler ignored unavailable access");
            int siteReads = 0;
            access.SectionReply = (_, scope, operation, _) =>
            {
                Require(scope == "site" && operation == "status", "read-only site opened a write channel");
                siteReads++;
                return Task.FromResult(Json("""{"enabled":true,"origin":"https://fixture.invalid","mode":"read","channel":"stable","revision":1}"""));
            };
            access.Reply = () => Json("""{"management":1,"site_status":true}""");
            await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
            await RenderAsync(window);
            Require(SiteButton().IsEnabled && card.SiteUnavailableReason == "", "restored read-only site access stayed disabled");
            card.TimedOut = true;
            Require(!SiteButton().IsEnabled && card.SiteUnavailableReason.Contains("временно недоступен"),
                "stale site capabilities opened a timed-out route");
            card.TimedOut = false;
            Click(SiteButton());
            await RenderAsync(window);
            Require(sectionHost.IsVisible && siteReads == 1 && Walk(sectionHost).OfType<TextBlock>().Any(text =>
                text.Text.Contains("https://fixture.invalid")), "restored site access did not open its read-only summary");
            Require(panel.NavigateBack(), "site summary back");
            await RenderAsync(window);
            access.SectionReply = null;
            if (Environment.GetEnvironmentVariable("MIGA_UNIFIED_SNAPSHOT_DIRECTORY") != null)
            {
                access.Reply = () => Json("""{"management":1,"control_ports":1,"udp_probe_report":true,"udp_probe_port":true,"client_expiry":true,"client_roles":true,"admin_claim":true,"site_status":true,"removal_preview":true,"removal_receipt":true,"server_restart":true,"vpn_control":true}""");
                await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
                card.ServiceStatus = "VPN работает · версия 1.4.2 · сеансов 2";
                await CaptureAdminViewsAsync(window, panel, access);
            }
            access.Session = new("recovering") { Protocol = "2.1" };
            await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
            Require(!card.ShowOperations && card.VpnStatus.Contains("не готов"),
                $"a lost remote session left administrative access enabled: {card.ShowOperations}, {card.VpnStatus}");
            access.Session = new("ready") { Protocol = "2.1", AdminReady = true };
            await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
            access.Reply = () => Json("""{"error":"permission_denied"}""");
            await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
            Require(!card.ShowOperations && card.VpnStatus.Contains("недостаточно прав"),
                "role demotion was not detected while the local service was running");
            Require(!SiteButton().IsEnabled && card.SiteUnavailableReason.Contains("недостаточно прав"),
                "VPN role demotion kept access to the site");
            Click(Buttons(details).Single(b => b.IsVisible && Equals(b.Content, "Служба MIGA")));
            await RenderAsync(window);
            var lifecycle = new[] { "Перезапустить MIGA", "Запустить службу", "Остановить службу" };
            Require(sectionHost.IsVisible && lifecycle.All(label => Buttons(sectionHost).Count(b => b.IsVisible &&
                Equals(b.Content, label) && !b.IsEnabled) == 1) && Walk(sectionHost).OfType<TextBlock>().Any(text =>
                text.IsVisible && text.Text.Contains("недостаточно прав")), "denied service commands were missing or enabled");
            Require(panel.NavigateBack(), "denied service back");
            await RenderAsync(window);

            access.Reply = () => Json("""{"management":1}""");
            await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
            var delayed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            access.ReplyAsync = () => delayed.Task;
            int reads = access.CapabilityReads;
            var check = panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
            await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
            Require(access.CapabilityReads == reads + 1 && !check.IsCompleted, "periodic entitlement probes overlapped");
            access.ReplyAsync = null;
            Require(await panel.OpenProfileCardAsync(other) && access.CapabilityReads == reads + 2,
                "new selection waited for a delayed response from another card");
            delayed.SetResult(Json("""{"error":"permission_denied"}"""));
            await check;
            await RenderAsync(window);
            var selected = (ServerAdministrationCard)((ContentControl)panel.FindName("VpsDetails")).Content;
            Require(card.ShowOperations, "a late result changed the previously open card");
            Require(selected != card && selected.ShowOperations,
                $"the newly opened card did not obtain a read-only proof: {selected.VpnStatus}");
            if (Environment.GetEnvironmentVariable("MIGA_UNIFIED_SNAPSHOT_DIRECTORY") != null)
            {
                Require(await panel.OpenProfileCardAsync(card.Profiles.Single().Profile), "original VPS did not reopen");
                await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
                var local = card.Profiles.Single().Profile;
                var enabled = local.Enabled;
                var hidden = local.HiddenFromRoutes;
                local.Enabled = false;
                local.HiddenFromRoutes = true;
                card.Notify();
                ServerAdminRequest? directProbe = null;
                int launches = 0;
                panel.OpenDirectSession = target =>
                {
                    Require(target.Profile == local, "direct session changed credential");
                    launches++;
                    var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        Path.Combine(AppContext.BaseDirectory, "ClientUiTests.exe"), "--direct-card-fixture")
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
                    })!;
                    return Task.FromResult(new DirectServerAdminSession(process));
                };
                try
                {
                    await panel.RefreshSelectedAdminAccessAsync(vpnOnly: true);
                    foreach (var theme in new[] { "Light", "Dark" })
                    {
                        ThemePreference.Apply(Application.Current, theme);
                        foreach (bool connect in new[] { true, false, true, false })
                        {
                            await RenderAsync(window);
                            var label = connect ? "Подключиться по MIGA" : "Отключить MIGA";
                            Click(Buttons(details).Single(b => b.IsVisible && Equals(b.Content, label)));
                            for (int i = 0; i < 300 && (card.Busy || card.IsDirectConnected != connect); i++)
                                await Task.Delay(10);
                            await RenderAsync(window);
                            Require(card.IsDirectConnected == connect && card.ShowDashboard == connect, "direct connect or disconnect failed");
                            if (connect)
                            {
                                var source = await panel.FindChannelAsync(card, requiredInitiator: "vpn:" + card.DirectProfile!.ClientId);
                                Require(source.Direct, "MIGA-41 direct transport was replaced");
                                directProbe = panel.BindRouterRequest(card, source);
                            }
                            if (!connect)
                            {
                                try
                                {
                                    await directProbe!(Guid.Empty, "access", "inspect", null);
                                    throw new Exception("closed direct transport reused");
                                }
                                catch (AdminTransportUnavailableException) { }
                                var commands = Buttons(details).Where(b => b.IsVisible).Select(b => b.Content as string).ToArray();
                                Require(commands.Contains("Повторить") && !commands.Contains("Поделиться") &&
                                    !commands.Contains("Подключить это устройство"), "offline actions");
                                Require(Walk(details).OfType<TextBlock>().Count(t => t.IsVisible && t.Text.Contains("Сеанс управления MIGA не открыт")) == 1,
                                    "duplicate status after disconnect");
                            }
                            UnifiedServersTests.Capture(window, $"miga16-direct-{(connect ? "online" : "offline")}-{theme}.png");
                        }
                    }
                    Require(launches == 4, "unexpected direct session count");
                }
                finally
                {
                    panel.OpenDirectSession = null;
                    local.HiddenFromRoutes = hidden;
                    local.Enabled = enabled;
                    card.Notify();
                }
            }
        }
        finally
        {
            access.ReplyAsync = null;
            window.Close();
            window.Content = null;
            service.Status = ServiceControllerStatus.Stopped;
        }
    }

    private static async Task VerifyCompatibleSshAsync(AdminPanel panel, IDialogService dialogs, string host,
        IReadOnlyList<AdminCardProfile> profiles)
    {
        using var ssh = DispatchProxy.Create<ISshManager, UnifiedServersTests.SimulatedSsh>();
        var fixture = (UnifiedServersTests.SimulatedSsh)(object)ssh;
        fixture.InstalledVersion = "1.4.4";
        fixture.Capabilities = """{"add_request_id":true}""";
        fixture.ManagedDns = "192.0.2.53";
        fixture.ManagedLog = "info";
        fixture.LegacyConfig = """{"protocol":2,"dns_server":"192.0.2.53","log_level":"info"}""";
        var fingerprint = new string('A', 64);
        var binding = new VerifiedVpsManagement(host, fingerprint, host, 22, "root", fixture.Fingerprint!);
        var server = new ManagedServerViewModel(dialogs, ssh, _ => Task.FromResult(false))
        {
            ConnectionName = "Legacy", ServerIp = host, ServerSshUser = "root", ServerSshPassword = "synthetic",
            VerifyCardPin = (_, _, pin) => pin == fixture.Fingerprint
        };
        server.LoadManagementBinding(new("Legacy", host, "root", binding, AcceptedManagement: binding));
        await server.ToggleSshCommand.ExecuteAsync(null);
        var card = new ServerAdministrationCard(fingerprint);
        card.Update([server], []);
        await panel.ProbeCardAccessAsync(card);
        Require(card.ShowOperations && card.ShowLegacySshSettings && !card.ShowModernSettings && server.CanManageInstalled,
            "the legacy installation lost its confirmed SSH editor");
        Require(card.CanConnectDevice && !card.CanUnlinkInvitation, "MIGA-30 SSH-only empty list");
        CaptureDeviceActions(panel, card, "ssh");
        card.Update([server], profiles.Where(profile => profile.Profile.HiddenFromRoutes).ToArray());
        Require(card.CanConnectDevice && card.CanUnlinkInvitation, "MIGA-30 SSH + hidden grant");
        CaptureDeviceActions(panel, card, "both");
        card.Update([server], profiles);
        CaptureDeviceActions(panel, card, "vpn");
        var otherLogin = new ManagedServerViewModel(dialogs, ssh, _ => Task.FromResult(false));
        card.Update([server, otherLogin], profiles);
        card.Ssh = otherLogin;
        Require(card.HasHiddenRouteProfiles && !card.ShowDirectSession && card.ShowSshSession &&
            ReferenceEquals(card.SshActionServer, server) && card.SshActionServer.CardSshButtonText == "Отключить SSH",
            "publishing the hidden invitation while any SSH login is active must only offer disconnecting that login");
        VerifySshCardControls(panel, card, fixture);
        var originalFeatures = fixture.Capabilities;
        fixture.Capabilities = """{"management":1,"access_v1":true}""";
        foreach (var mirror in new string?[] { null, new string('b',32) })
        {
            server.AdminMirrorId = mirror;
            var source = await panel.FindChannelAsync(card, requiredInitiator: "ssh");
            await VerifyRouterTransportAsync(panel.BindRouterRequest(card, source),
                reply => fixture.AccessRequest = operation => Task.FromResult(reply(operation).GetRawText()),
                connected =>
                {
                    if (connected) ssh.ConnectAsync(host, 22, "root", "synthetic").GetAwaiter().GetResult();
                    else ssh.Disconnect();
                }, () => server.AdminMirrorId = "other");
            server.AdminMirrorId = mirror;
            var features = fixture.Capabilities;
            fixture.Capabilities = """{"management":1,"access_v1":false}""";
            fixture.BeforeCapabilitiesReply = ssh.Disconnect;
            await RequireRouterDenialAsync(panel.BindRouterRequest(card, source));
            fixture.BeforeCapabilitiesReply = null;
            fixture.Capabilities = features;
            await ssh.ConnectAsync(host, 22, "root", "synthetic");
        }
        server.AdminMirrorId = null;
        fixture.AccessRequest = null;
        fixture.Capabilities = originalFeatures;
        var legacy = await server.ReadLiveCardChannelAsync(fingerprint) ?? throw new InvalidOperationException("Missing old SSH route");
        await VerifyPagedInvitationsAsync(legacy, fixture);
        server.DnsServer = "192.0.2.54";
        server.ServerLogLevel = "debug";
        await server.ApplyServerSettingsCommand.ExecuteAsync(null);
        Require(fixture.LegacyConfigWrite is { } command && command.Contains("192.0.2.54") && command.Contains("debug"),
            "the legacy SSH route did not apply the DNS and log edits");

        fixture.Capabilities = """{"management":1,"control_ports":1,"client_roles":true}""";
        fixture.ServerRunning = false;
        var stopped = await server.ReadLiveCardChannelAsync(fingerprint) ?? throw new InvalidOperationException("SSH lost after legacy settings");
        Require(stopped.SshServiceActive == false && stopped.Supports("client_roles") &&
            stopped.ClientRoleRestriction?.Contains("запущенной службе") == true &&
            !await AdminPanel.IsOnlinePortsAvailableAsync(stopped), "stopped 2.1 exposed online ports or role changes");
        fixture.ServerRunning = true;
        Require(await AdminPanel.IsOnlinePortsAvailableAsync(stopped), "running 2.1 did not expose online ports");
        fixture.Capabilities = """{"management":true,"add_request_id":true,"control_ports":1,"client_roles":true,"vpn_control":true,"server_restart":true}""";
        fixture.StatusReply = """{"running":true,"version":"1.4.4","sessions":2,"vpn_paused":false}""";
        server.ConnectionName = "Север";
        card.Update([server], []);
        await panel.ProbeCardAccessAsync(card);
        card.ServiceStatus = "VPN работает · Сеансов 2";
        CaptureDeviceActions(panel, card, "modern-ssh");
        card.Update([server], profiles.Where(profile => profile.Profile.HiddenFromRoutes).ToArray());
        CaptureDeviceActions(panel, card, "modern-both");
        card.Update([server], profiles);
        CaptureDeviceActions(panel, card, "modern-vpn");
        card.Update([server], []);
        var view = (ContentControl)panel.FindName("VpsDetails");
        var previous = view.Content;
        var previousVisibility = view.Visibility;
        var hostWindow = new Window { Content = panel, Width = 826, Height = 802, ShowActivated = false };
        try
        {
            view.Content = card;
            view.Visibility = Visibility.Visible;
            hostWindow.Show();
            foreach (var theme in new[] { "Light", "Dark" })
            {
                ThemePreference.Apply(Application.Current, theme);
                await RenderAsync(hostWindow);
                Require(card.ShowDashboard && view.IsVisible, "SSH dashboard unavailable");
                Click(Buttons(view).Single(b => b.IsVisible && Equals(b.Content, "Служба MIGA")));
                await RenderAsync(hostWindow);
                await RenderAsync(hostWindow);
                var editor = (ContentControl)panel.FindName("SectionHost");
                var labels = Buttons(editor).Where(b => b.IsVisible).Select(b => b.Content).OfType<string>().ToArray();
                UnifiedServersTests.Capture(hostWindow, $"ssh-vpn-{theme}.png");
                Require(editor.IsVisible && labels.Contains("Остановить VPN") && labels.Contains("Остановить службу") &&
                    labels.Contains("Обновить MIGA") && labels.Contains("Переустановить с сохранением данных") &&
                    labels.Contains("Перезапустить MIGA") && !labels.Contains("Настройки") && labels.Contains("Проверить состояние") &&
                    Buttons(editor).Single(b => b.IsVisible && Equals(b.Content, "Перезапустить MIGA")).IsEnabled &&
                    Buttons(editor).Single(b => b.IsVisible && Equals(b.Content, "Остановить службу")).IsEnabled &&
                    !Buttons(editor).Single(b => b.IsVisible && Equals(b.Content, "Запустить службу")).IsEnabled,
                    "SSH commands: " + string.Join(", ", labels));
                Require(panel.NavigateBack(), "SSH VPN back");
                await RenderAsync(hostWindow);
                UnifiedServersTests.Capture(hostWindow, $"ssh-card-{theme}.png");
                Click(Buttons(view).Single(b => b.IsVisible && Equals(b.Content, "Приглашения и настройки")));
                await RenderAsync(hostWindow);
                Walk(editor).OfType<RadioButton>().Single(item => Equals(item.Tag, "settings"))
                    .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await RenderAsync(hostWindow);
                await RenderAsync(hostWindow);
                var fields = Walk(editor).OfType<TextBox>().Where(item => item.IsVisible).Select(item => item.Text).ToArray();
                Require(fields.Contains(fixture.ManagedDns) && fields.Contains("64") &&
                    Walk(editor).OfType<ComboBox>().Any(item => item.IsVisible) &&
                    Buttons(editor).Any(item => item.IsVisible && Equals(item.Content, "Сохранить")) &&
                    Buttons(editor).Any(item => item.IsVisible && Equals(item.Content, "Обновить настройки")),
                    "modern settings fields " + string.Join(", ", fields));
                UnifiedServersTests.Capture(hostWindow, $"miga30-modern-settings-{theme}.png");
                Console.WriteLine($"MIGA-30 modern settings {theme}: DNS, log, max sessions, save and refresh present");
                Require(panel.NavigateBack(), "SSH settings back");
                await RenderAsync(hostWindow);
            }
        }
        finally
        {
            hostWindow.Content = null;
            hostWindow.Close();
            view.Content = previous;
            view.Visibility = previousVisibility;
            fixture.StatusReply = null;
            card.Update([server, otherLogin], profiles);
            card.Ssh = server;
        }
        server.DisconnectSsh();
        Require(card.ShowSshSession && card.ShowDirectSession,
            "disconnecting SSH must make both connection options available again");
        card.ObserveVpnAccess(card.BeginVpnCheck(), profiles[0], "MIGA");
        Require(!card.ShowSshSession && !card.ShowDirectSession,
            "an already confirmed MIGA channel must suppress additional connections");
        card.ObserveVpnAccess(card.BeginVpnCheck(), null, "");
        Require(card.ShowSshSession && card.ShowDirectSession,
            "after losing the MIGA channel both connection options must be restored");
        Require(!card.ShowOperations, "a disconnected SSH route retained management access");
    }

    private static void CaptureDeviceActions(AdminPanel panel, ServerAdministrationCard card, string state)
    {
        bool modern = state.StartsWith("modern-");
        var details = (ContentControl)panel.FindName("VpsDetails");
        var view = new ContentControl { Content = card, ContentTemplate = details.ContentTemplate };
        var window = new Window { Content = view, Width = 984, Height = 562, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            window.UpdateLayout();
            var extras = Walk(view).OfType<Expander>().Single(item => Equals(item.Header, "Дополнительные действия"));
            extras.IsExpanded = true;
            window.UpdateLayout();
            extras.BringIntoView();
            window.UpdateLayout();
            var expected = new[] { "Приглашения и настройки", "Служба MIGA", "Сайт загрузок" };
            var sections = Buttons(view).Where(button => button.IsVisible && expected.Contains(button.Content as string)).ToArray();
            Require(sections.Select(button => (string)button.Content).SequenceEqual(expected) &&
                sections.Select(button => button.TranslatePoint(new Point(), view).Y)
                    .Zip(sections.Skip(1).Select(button => button.TranslatePoint(new Point(), view).Y)).All(pair => pair.First < pair.Second) &&
                !Buttons(view).Any(button => button.IsVisible && Equals(button.Content, "Сайт загрузок…")),
                "VPS sections moved or were duplicated for " + state);
            if (state == "ssh") Require(sections[^1].IsEnabled && card.SiteUnavailableReason == "",
                "legacy owner SSH lost access to download site management");
            if (modern)
            {
                Require(card.ShowDashboard && !card.ShowLegacySshSettings && card.ShowModernSettings &&
                    !Walk(view).OfType<GroupBox>().Any(group => group.IsVisible && Equals(group.Header, "Настройки службы")),
                    "legacy settings on modern dashboard " + state);
                int Count(string label) => Buttons(view).Count(button => button.IsVisible && Equals(button.Content, label));
                Require(!card.ShowFallbackSite && Count("Сайт загрузок…") == 0 && Count("Сайт загрузок") == 1 &&
                    Buttons(view).Single(item => item.IsVisible && Equals(item.Content, "Сайт загрузок"))
                        .TranslatePoint(new Point(), view).Y >
                    Buttons(view).Single(item => item.IsVisible && Equals(item.Content, "Служба MIGA"))
                        .TranslatePoint(new Point(), view).Y, "modern download site position " + state);
                Require(Count("Приглашения и настройки") == 1 &&
                    Count("Подключить это устройство") == (state == "modern-vpn" ? 0 : 1) &&
                    Count("Удалить приглашение") == (state == "modern-ssh" ? 0 : 1), "MIGA-30 modern actions: " + state);
                Console.WriteLine($"MIGA-30 1.4.4 management=true {state}: device actions, download site below VPN and hidden legacy settings passed");
            }
            UnifiedServersTests.Capture(window, $"miga30-{state}.png");
        }
        finally { window.Close(); }
    }

    private static void VerifySshCardControls(AdminPanel panel, ServerAdministrationCard card,
        UnifiedServersTests.SimulatedSsh ssh)
    {
        var details = (ContentControl)panel.FindName("VpsDetails");
        var view = new ContentControl { Content = card, ContentTemplate = details.ContentTemplate };
        var window = new Window { Content = view, Width = 900, Height = 780, ShowActivated = false };
        window.Show();
        try
        {
            window.Hide();
            window.Show();
            window.UpdateLayout();
            Walk(view).OfType<Expander>().Single(p => Equals(p.Header, "Дополнительные действия")).IsExpanded = true;
            window.UpdateLayout();
            var buttons = Buttons(view).Where(button => button.IsVisible).ToArray();
            Require(card.HasRouteProfile && !buttons.Any(button => Equals(button.Content, "Подключить это устройство")),
                "MIGA-30 must not offer another access when a visible VPN already exists");
            var device = buttons.Single(button => Equals(button.Content, "Удалить приглашение"));
            var share = buttons.Single(button => Equals(button.Content, "Поделиться"));
            var devicePosition = device.TranslatePoint(new Point(), view);
            var sharePosition = share.TranslatePoint(new Point(), view);
            Require(devicePosition.X < sharePosition.X && Math.Abs(devicePosition.Y - sharePosition.Y) < 2 &&
                sharePosition.X + share.ActualWidth <= view.ActualWidth,
                "invitation actions must be visible side by side in additional actions");
            var disconnect = buttons.Single(button => Equals(button.Content, "Отключить SSH"));
            Require(disconnect.IsVisible &&
                buttons.All(button => !Equals(button.Content, "Подключиться по MIGA") &&
                    !Equals(button.Content, "Подключиться по SSH")) && ssh.ConnectCalls == 1,
                "restoring the card must preserve the same SSH login and display its disconnect action");
            card.Ssh = card.SshActionServer;
            window.UpdateLayout();
            var actions = Buttons(view).Where(button => button.IsVisible).ToArray();
            double Top(string caption) => actions.Single(button => Equals(button.Content, caption))
                .TranslatePoint(new Point(), view).Y;
            Require(Top("Приглашения и настройки") < Top("Служба MIGA") && Top("Служба MIGA") < Top("Сайт загрузок") &&
                !actions.Any(button => button.Content is "Полностью удалить MIGA с VPS" or "Сайт загрузок…" or "Проверка" or "Приглашения"),
                "server removal and legacy commands must use the corresponding VPS section");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<Button> Buttons(DependencyObject root)
    {
        if (root is Button button) yield return button;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Buttons(VisualTreeHelper.GetChild(root, index)))
                yield return child;
    }

    private static async Task VerifyPagedInvitationsAsync(ServerAdminChannel channel, UnifiedServersTests.SimulatedSsh fixture)
    {
        const int pageSize = 192;
        var rows = Enumerable.Range(0, 768).Select(index => new
        {
            id = index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
            name = new string('x', 240), limit = 1, sessions = 0
        }).ToArray();
        string whole = JsonSerializer.Serialize(rows);
        Require(whole.Length > 128 * 1024, "pagination fixture must exceed a single bounded response");
        var commands = new List<string>();
        fixture.InvitationListReply = command =>
        {
            commands.Add(command);
            Require(command.StartsWith("miga-server client list --page --json", StringComparison.Ordinal),
                "old SSH capabilities disabled supported pagination");
            var index = commands.Count - 1;
            if (index > 0) Require(command.EndsWith($"--after '{index * pageSize - 1:D4}'"), "page cursor was not passed");
            return JsonSerializer.Serialize(new
            {
                clients = rows.Skip(index * pageSize).Take(pageSize),
                next = (index + 1) * pageSize < rows.Length ? rows[(index + 1) * pageSize - 1].id : null
            });
        };
        var window = new ServerClientsWindow(channel.Request, _ => Task.CompletedTask, managedByCard: true);
        window.Show();
        try
        {
            await RenderAsync(window);
            Require(Walk(window).OfType<ListBox>().Single().Items.Count == rows.Length && commands.Count == rows.Length / pageSize,
                "the editor did not load every invitation beyond 128 KiB");
        }
        finally { window.Close(); }

        var unsupported = new SshCommandFailure("""{"error":"unknown_option","option":"--page"}""", 1);
        foreach (var rejection in new[]
        {
            unsupported,
            new SshCommandFailure("""{"error":"pagination_unavailable"}""", 1),
            new SshCommandFailure("", 1, "miga-server: unrecognized option '--page'")
        })
        {
            commands.Clear();
            fixture.InvitationListReply = command =>
            {
                commands.Add(command);
                if (command.Contains(" --page")) throw rejection;
                return whole;
            };
            var result = await channel.Request(Guid.Empty, "client", "list", null);
            Require(result.GetArrayLength() == rows.Length && commands.SequenceEqual([
                "miga-server client list --page --json", "miga-server client list --json"]),
                "explicit rejection of pagination did not allow the bounded compatibility fallback");
        }

        fixture.InvitationListReply = _ => whole;
        Require((await channel.Request(Guid.Empty, "client", "list", null)).GetArrayLength() == rows.Length,
            "a bounded legacy array from the first page was rejected");

        fixture.InvitationListReply = command => command.Contains(" --page") ? throw unsupported :
            "[" + new string(' ', 1024 * 1024) + "]";
        try
        {
            await channel.Request(Guid.Empty, "client", "list", null);
            throw new InvalidOperationException("oversized legacy response reached the editor");
        }
        catch (InvalidDataException error) when (error.Message.Contains("размер")) { }

        foreach (var rejection in new[]
        {
            new SshCommandFailure("", 1, "admin_command_failed"),
            new SshCommandFailure("", 1),
            new SshCommandFailure("""{"error":"permission_denied"}""", 1),
            new SshCommandFailure("""{"error":"unknown_option"}""", 1),
            new SshCommandFailure("""{"error":"unknown_option","option":"--json"}""", 1),
        })
        {
            commands.Clear();
            fixture.InvitationListReply = command =>
            {
                commands.Add(command);
                if (command.Contains(" --page")) throw rejection;
                return whole;
            };
            try
            {
                await channel.Request(Guid.Empty, "client", "list", null);
                throw new InvalidOperationException("an unrelated CLI error became a successful unpaged read");
            }
            catch (SshCommandFailure error) when (ReferenceEquals(error, rejection)) { }
            Require(commands.SequenceEqual(["miga-server client list --page --json"]),
                "an unrelated CLI error triggered an unpaged command");
        }

        fixture.InvitationListReply = command => command.Contains(" --page")
            ? """{"error":"unknown_option","option":"--page"}"""
            : """{"clients":[],"next":"partial"}""";
        try
        {
            await channel.Request(Guid.Empty, "client", "list", null);
            throw new InvalidOperationException("a page was accepted as the complete legacy list");
        }
        catch (InvalidDataException error) when (error.Message.Contains("полный список")) { }

        fixture.InvitationListReply = _ => whole;
        try
        {
            await channel.Request(Guid.Empty, "client", "list", new Dictionary<string, object?> { ["after"] = "191" });
            throw new InvalidOperationException("a legacy array was accepted after a pagination cursor");
        }
        catch (InvalidDataException) { }
        fixture.InvitationListReply = null;
    }

    private static async Task VerifyClientCommandRestrictionsAsync()
    {
        var token = QuickVpsTests.MakeInvitation("server.example", 1, 2);
        var parsed = ProtocolInvitation.Parse(token);
        string encodedId = Convert.ToBase64String(Convert.FromHexString(parsed.ClientId!)).TrimEnd('=');
        var features = Json("""{"management":1,"client_roles":true,"add_request_id":true}""");
        int sent = 0;
        var journal = new ServerAdminOperations();
        var vpn = new ServerAdminChannel("M.I.G.A.", "vpn:" + parsed.ClientId, "server.example", features,
            (_, _, operation, _) =>
            {
                ++sent;
                return Task.FromResult(operation == "add" ? JsonSerializer.SerializeToElement(new { invitation = token }) : Json("{}"));
            });
        var fields = new Dictionary<string, object?> { ["id"] = encodedId };
        foreach (string operation in new[] { "disconnect", "revoke" })
            await ExpectBlocked(() => journal.ExecuteAsync(vpn, Guid.NewGuid(), "client", operation, fields), "собственного приглашения");
        var roleEdit = new Dictionary<string, object?>(fields) { ["role"] = "user" };
        await ExpectBlocked(() => journal.ExecuteAsync(vpn, Guid.NewGuid(), "client", "update", roleEdit), "собственного приглашения");
        Require(sent == 0 && !journal.HasPending, "a known forbidden client mutation entered the journal or reached the wire");

        var ssh = vpn with { Label = "SSH", Initiator = "ssh", SshServiceActive = true };
        await ExpectBlocked(() => journal.ExecuteAsync(ssh, Guid.NewGuid(), "client", "update",
            new Dictionary<string, object?>(fields) { ["role"] = "admin" }), "одноразовое");
        await journal.ExecuteAsync(ssh, Guid.NewGuid(), "client", "update", roleEdit);
        await journal.ExecuteAsync(ssh, Guid.NewGuid(), "client", "disconnect", fields);
        await journal.ExecuteAsync(ssh, Guid.NewGuid(), "client", "revoke", fields);
        Require(sent == 3 && !journal.HasPending, "a compatible live SSH channel rejected valid operations");

        var stopped = ssh with { SshServiceActive = false };
        await ExpectBlocked(() => journal.ExecuteAsync(stopped, Guid.NewGuid(), "client", "update", roleEdit), "запущенной службе");
        var ordinary = new Dictionary<string, object?> { ["name"] = "Устройство", ["limit"] = 1 };
        var window = new ServerClientsWindow((_, scope, operation, _) => Task.FromResult((scope, operation) switch
        {
            ("client", "capabilities") => features,
            ("client", "list") => Json("""{"clients":[],"next":null}"""),
            ("settings", "get") => Json("""{"revision":0,"max_sessions":64}"""),
            _ => throw new InvalidOperationException("Unexpected offline role UI request")
        }), _ => Task.CompletedTask, managedByCard: true);
        window.ObserveChannel(stopped);
        window.Show();
        try
        {
            await RenderAsync(window);
            Click(Walk(window).OfType<Button>().Single(button => Equals(button.Content, "Создать приглашение")));
            await RenderAsync(window);
            Walk(window).OfType<Expander>().Single(x => Equals(x.Header, "Дополнительно")).IsExpanded = true;
            await RenderAsync(window);
            Require(!Walk(window).OfType<CheckBox>().Single().IsEnabled &&
                Walk(window).OfType<TextBlock>().Any(text => text.IsVisible && text.Text.Contains("запущенной службе")),
                "offline SSH did not disable and explain the role field");
            await ExpectBlocked(() => journal.ExecuteAsync(stopped, Guid.NewGuid(), "client", "add",
                new Dictionary<string, object?>(ordinary) { ["role"] = "admin" }), "запущенной службе");
            Guid issueId = Guid.NewGuid();
            await journal.ExecuteAsync(stopped, issueId, "client", "add", ordinary);
            Require(sent == 4 && journal.SelectedInvitation?.Id == issueId,
                "ordinary issuance on the stopped server no longer works");
            journal.AcknowledgeInvitation(issueId);
        }
        finally { window.Close(); }
    }

    private static async Task VerifyTimeSyncAsync()
    {
        var journal = new ServerAdminOperations();
        var features = Json("""{"management":1}""");
        int sent = 0;
        int read = 0;
        string outcome = "admin_busy";
        string sync = "running";
        var ssh = new ServerAdminChannel("SSH", "ssh", "server.example", features, (_, scope, operation, _) =>
        {
            Require(scope == "server", "unexpected time reconciliation scope");
            if (operation == "time")
            {
                ++read;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { sync_request = sync }));
            }
            Require(operation == "sync_time", "unexpected time reconciliation command");
            ++sent;
            throw new SshCommandFailure(JsonSerializer.Serialize(new { error = outcome }), 1);
        });
        try
        {
            await journal.ExecuteAsync(ssh, Guid.NewGuid(), "server", "sync_time", null);
            throw new InvalidOperationException("acknowledged SSH busy response returned success");
        }
        catch (SshCommandFailure error) when (error.ServerErrorCode == "admin_busy") { }
        Require(!journal.HasPending, "acknowledged SSH busy was treated as unknown");

        var vpn = ssh with { Initiator = "vpn:fixture" };
        Guid vpnId = Guid.NewGuid();
        await ExpectUnknown(() => journal.ExecuteAsync(vpn, vpnId, "server", "sync_time", null));
        Require((await journal.CheckAsync(ssh, false)).ReviewedTimeSync == null, "running sync allowed another write");
        journal.AcknowledgeReviewedTimeSync(vpnId);
        Require(journal.HasPending, "running sync lost its pending record");
        sync = "requested";
        var result = await journal.CheckAsync(ssh, false);
        Require(result.ReviewedTimeSync == vpnId && result.Message.Contains("не подтверждён") && journal.HasPending &&
            sent == 2 && read == 2, "reconciliation replayed sync_time or claimed a global result belonged to the request");
        journal.AcknowledgeReviewedTimeSync(vpnId);
        Require(!journal.HasPending && sent == 2, "acknowledgement sent another synchronization");

        outcome = "admin_timeout";
        Guid sshId = Guid.NewGuid();
        await ExpectUnknown(() => journal.ExecuteAsync(ssh, sshId, "server", "sync_time", null));
        sync = "failed";
        Require((await journal.CheckAsync(ssh, false)).ReviewedTimeSync == sshId && journal.HasPending && sent == 3,
            "lost SSH reply was cleared or blindly retried");
    }

    private static async Task ExpectBlocked(Func<Task> execute, string reason)
    {
        try
        {
            await execute();
            throw new InvalidOperationException("expected a local command restriction");
        }
        catch (ServerAdminAccessException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { }
    }

    private static async Task VerifyInvitationRevisionAsync()
    {
        int writes = 0;
        ServerAdminRequest request = (_, scope, operation, fields) =>
        {
            if (operation == "update")
            {
                writes++;
                Require((ulong)fields!["revision"]! == (ulong)writes &&
                    fields["name"] as string == "Моя правка" && !fields.ContainsKey("role") && !fields.ContainsKey("limit"),
                    "retry was sent with a stale revision or overwrote unrelated fields");
                if (writes == 1) throw new SshCommandFailure("""{"error":"revision_conflict"}""", 1);
                return Task.FromResult(Json("{}"));
            }
            var result = (scope, operation) switch
            {
                ("client", "capabilities") => """{"management":1,"client_roles":true}""",
                ("client", "list") when writes == 0 => """{"clients":[{"id":"reduced","name_unavailable":true},{"id":"client","name":"Старое имя","limit":1,"sessions":0,"role":"user","revision":1}],"next":null}""",
                ("client", "list") => """{"clients":[{"id":"client","name":"Имя на сервере","limit":4,"sessions":0,"role":"admin","revision":2}],"next":null}""",
                ("settings", "get") => """{"max_sessions":64,"revision":0}""",
                _ => throw new InvalidOperationException("Unexpected invitation request")
            };
            return Task.FromResult(Json(result));
        };
        var window = new ServerClientsWindow(request, _ => Task.CompletedTask);
        window.Show();
        try
        {
            await RenderAsync(window);
            var controls = Walk(window).OfType<FrameworkElement>().ToArray();
            var clients = controls.OfType<ListBox>().Single();
            Require(clients.Items.Count == 2, "reduced invitation is missing");
            clients.SelectedIndex = 0;
            await RenderAsync(window);
            controls = Walk(window).OfType<FrameworkElement>().ToArray();
            var name = (TextBox)controls.OfType<Label>().Single(label => Equals(label.Content, "Имя")).Target;
            var limit = (TextBox)controls.OfType<Label>().Single(label => Equals(label.Content, "Количество")).Target;
            var role = controls.OfType<CheckBox>().Single();
            var save = controls.OfType<Button>().Single(button => Equals(button.Content, "Сохранить изменения"));
            Require(!name.IsEnabled && !limit.IsEnabled && !role.IsEnabled && !save.IsEnabled &&
                controls.OfType<TextBlock>().Any(text => text.Text == "ID reduced"), "reduced invitation exposed editable fields or lost its ID");
            clients.SelectedIndex = 1;
            name.Text = "Моя правка";
            Click(save);
            await RenderAsync(window);
            Require(writes == 1 && name.Text == "Моя правка" && limit.Text == "4" && role.IsChecked == true &&
                Walk(window).OfType<NotificationHost>().Single().Center.Items.Any(item =>
                    item.Kind == NotificationKind.Warning && item.Message.Contains("Актуальная ревизия 2") &&
                    item.Message.Contains("Имя на сервере") && item.Message.Contains("Администратор сервера")),
                "revision conflict did not reread the role and fields while preserving the draft");
            Click(save);
            await RenderAsync(window);
            Require(writes == 2, "the updated revision was not retried explicitly");
        }
        finally { window.Close(); }
    }

    private static async Task VerifyIssuanceWindowLifetimeAsync()
    {
        var delayed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = new ServerAdminOperations();
        var features = Json("""{"management":1,"client_roles":true,"add_request_id":true}""");
        var channel = new ServerAdminChannel("SSH", "ssh", "server.example", features,
            (_, scope, operation, _) => (scope, operation) switch
            {
                ("client", "capabilities") => Task.FromResult(features),
                ("client", "add") => delayed.Task,
                ("client", "list") => Task.FromResult(Json("""{"clients":[],"next":null}""")),
                ("settings", "get") => Task.FromResult(Json("""{"max_sessions":64,"revision":0}""")),
                _ => throw new InvalidOperationException("Unexpected issuance request")
            });
        var window = new ServerClientsWindow((id, scope, operation, fields) =>
            journal.ExecuteAsync(channel, id, scope, operation, fields), _ => Task.CompletedTask,
            managedByCard: true, invitationDisplayed: journal.AcknowledgeInvitation);
        var shown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid issuedId = Guid.Empty;
        window.Show();
        try
        {
            await RenderAsync(window);
            Click(Walk(window).OfType<Button>().Single(button => Equals(button.Content, "Создать приглашение")));
            await RenderAsync(window);
            var name = (TextBox)Walk(window).OfType<Label>().Single(label => Equals(label.Content, "Имя")).Target;
            name.Text = "Ноутбук";
            Click(Walk(window).OfType<Button>().Single(button => Equals(button.Content, "Создать")));
            window.Close();
            Require(window.IsVisible && journal.HasPending, "the owner closed during an in-flight issuance");
            journal.Changed += OnJournalChanged;
            delayed.SetResult(JsonSerializer.SerializeToElement(new { invitation = QuickVpsTests.MakeInvitation("server.example", 1, 2) }));
            Require(await shown.Task.WaitAsync(TimeSpan.FromSeconds(5)) && issuedId != Guid.Empty && !journal.HasPending,
                "a late successful issuance was not shown and acknowledged");

            void OnJournalChanged()
            {
                if (journal.SelectedInvitation is not { } receipt) return;
                issuedId = receipt.Id;
                _ = window.Dispatcher.InvokeAsync(() =>
                {
                    var issued = Application.Current.Windows.OfType<InvitationWindow>().SingleOrDefault();
                    shown.TrySetResult(issued?.Owner == window);
                    issued?.Close();
                }, DispatcherPriority.ApplicationIdle);
            }
        }
        finally
        {
            delayed.TrySetException(new IOException("Synthetic issuance discarded"));
            await RenderAsync(window);
            if (window.IsVisible) window.Close();
        }
    }

    private static async Task VerifyOwnSessionAsync()
    {
        var own = Convert.ToBase64String(new byte[16]).TrimEnd('=');
        var other = Convert.ToBase64String(Enumerable.Repeat((byte)1, 16).ToArray()).TrimEnd('=');
        var data = JsonSerializer.SerializeToElement(new
        {
            sessions = new[] { new { id = own, client_id = own, protocol = "2.1", state = "active" },
                new { id = other, client_id = other, protocol = "2.1", state = "active" } },
            next = (string?)null
        });
        int disconnects = 0;
        var window = new ServerManagementWindow((_, scope, operation, _) => Task.FromResult((scope, operation) switch
        {
            ("client", "capabilities") => Json("""{"management":1}"""),
            ("server", "status") => Json("""{"running":true,"version":"2.1","sessions":2,"max_sessions":64}"""),
            ("session", "list") => data,
            _ => throw new InvalidOperationException("Unexpected session request")
        }), "server.example", "Сервер", section: ServerManagementSection.Diagnostics,
            canDisconnectClient: client => client != ProtocolInvitation.ParseClientId(own),
            disconnectSession: (_, _, _) =>
            {
                disconnects++;
                return Task.FromResult(Json("{}"));
            });
        window.Show();
        try
        {
            await RenderAsync(window);
            var all = Walk(window).OfType<Button>().ToArray();
            Click(all.Single(button => Equals(button.Content, "Обновить сеансы")));
            await RenderAsync(window);
            var sessions = Walk(window).OfType<ListBox>().Single();
            var disconnect = all.Single(button => Equals(button.Content, "Отключить сеанс…"));
            sessions.SelectedIndex = 0;
            Require(!disconnect.IsEnabled && disconnect.Visibility == Visibility.Collapsed, "the initiating VPN invitation offered its own session disconnect");
            Click(disconnect);
            Require(disconnects == 0, "the known rejection was dispatched");
            sessions.SelectedIndex = 1;
            Require(disconnect.IsEnabled, "the admin could not select another invitation's session");
        }
        finally { window.Close(); }
    }

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private static Task RenderAsync(Window window) =>
        window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle).Task;

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Walk(child)) yield return descendant;
        }
    }

    private static async Task ExpectUnknown(Func<Task> execute)
    {
        try
        {
            await execute();
            throw new InvalidOperationException("expected unknown outcome");
        }
        catch (ServerAdminOutcomeUnknownException) { }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class LocalInvitations(Dictionary<string, string> values) : IClientProfileAccess
    {
        internal Dictionary<string, string> Values { get; } = values;
        internal int StatusReads { get; private set; }
        internal int CapabilityReads { get; private set; }
        internal string? ExpectedMirror { get; private set; }
        internal ProfileSessionStatus? Session { get; set; }
        internal Func<JsonElement>? Reply { get; set; }
        internal Func<Task<JsonElement>>? ReplyAsync { get; set; }
        internal Func<Task>? BeforeExport { get; set; }

        public async Task<string> GetStatusAsync(string profileId) => (await GetSessionStatusAsync(profileId)).State;
        public Task<ProfileSessionStatus> GetSessionStatusAsync(string profileId)
        {
            StatusReads++;
            return Task.FromResult(Session ?? throw new InvalidOperationException("Stopped VPN service must not be queried"));
        }
        public ServerAdminRequest? SectionReply { get; set; }
        public Task<JsonElement> RunBoundServerAdminAsync(string profileId, Guid operationId, JsonElement command,
            string expectedFingerprint, string expectedClientId, string? expectedMirrorProfileId = null)
        {
            ExpectedMirror = expectedMirrorProfileId;
            var invitation = ProtocolInvitation.Parse(Values[profileId]);
            var operation = command.GetProperty("operation").GetString()!;
            if (operation != "capabilities" && SectionReply != null)
                return SectionReply(operationId, command.TryGetProperty("scope", out var scope) ? scope.GetString()! : "client", operation, null);
            Require(operationId != Guid.Empty && operation == "capabilities" &&
                invitation.ServerKeyFingerprint == expectedFingerprint && invitation.ClientId == expectedClientId,
                "the admin probe was not bound to the profile's server key and initiator");
            CapabilityReads++;
            return ReplyAsync?.Invoke() ?? Task.FromResult(Reply?.Invoke() ?? throw new InvalidOperationException("Missing capability fixture"));
        }

        public Task<string> ImportNewAsync(string invitation, IReadOnlyList<string> existingProfiles) => throw new InvalidOperationException();
        public async Task<string> ExportAccessAsync(string profileId)
        {
            if (BeforeExport is { } wait) await wait();
            return Values[profileId];
        }
        public Task RemoveUnreferencedAccessAsync(string profileId)
        {
            Require(Values.Remove(profileId), "removed a missing invitation");
            return Task.CompletedTask;
        }
    }

    private sealed class TestLocalService : ILocalServiceManager
    {
        internal ServiceControllerStatus Status { get; set; } = ServiceControllerStatus.Stopped;
        public ServiceControllerStatus? GetStatus() => Status;
        public void Start() => throw new InvalidOperationException("Opening a card must not start the service");
        public void Stop() => throw new InvalidOperationException();
        public void ReloadConfig() => throw new InvalidOperationException();
        public Task ReloadAndWaitForAppliedConfigurationAsync(string path, string revision, CancellationToken token) =>
            throw new InvalidOperationException();
    }
}
