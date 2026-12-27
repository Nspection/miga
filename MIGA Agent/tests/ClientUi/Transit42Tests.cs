using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MIGA_Agent.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Views.Dialogs;

internal static class Transit42Tests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string B64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static Task<JsonElement> Reply(object data) => Task.FromResult(JsonSerializer.SerializeToElement(data));

    internal static async Task RunAsync()
    {
        var plus = new MirrorTransport.Capabilities(MirrorTransport.Modes, true, true);
        Assert(MirrorTransport.Plan("auto", plus, null) is { TargetV2: true, MirrorV2: false, Managed: false }, "Mixed target plan");
        Assert(MirrorTransport.Plan("auto", null, plus) is { TargetV2: false, MirrorV2: true, Managed: false }, "Mixed mirror plan");
        Assert(MirrorTransport.Plan("https", plus, plus).Managed, "Managed HTTPS plan");
        Assert(MirrorTransport.Plan("tls", null, plus) is { TargetV2: false, MirrorV2: false }, "Legacy TLS plan");
        try { MirrorTransport.Plan("auto", null, null); throw new InvalidOperationException(); }
        catch (ServerAdminAccessException error) { Assert(error.Message.Contains("TLS 1.3"), "Explicit TLS required"); }
        try
        {
            await MirrorTransport.DiscoverAsync((_, _, _, _) => throw new TimeoutException());
            throw new InvalidOperationException();
        }
        catch (TimeoutException) { }

        var data = JsonSerializer.SerializeToElement(new
        {
            version = 2, mode = "auto", path = "https_h2", state = "fallback", revision = 3,
            measurements = new { https_h2 = new { age_ms = 300, p50_ms = 41, loss = .1, samples = 20, window_seconds = 25 } }
        });
        var snapshot = new MirrorTransport.Detail(data, Stopwatch.GetTimestamp());
        var live = snapshot.Diagnostics(false, false);
        Assert(live[0] == "Работа на резерве" && live[2].EndsWith("H2") && live[3] == "41 мс" &&
            live[4] == "10 %" && live[5].Contains("20 за 25"), "Confirmed telemetry");
        var stale = (snapshot with { Observed = snapshot.Observed - Stopwatch.Frequency * 6 }).Diagnostics(false, false);
        Assert(stale[0] == "Нет данных" && stale[2] == "—" && stale[3] == "—" && stale[4] == "—", "Stale telemetry hidden");
        var paused = snapshot.Diagnostics(false, true);
        Assert(paused[0] == "VPN на паузе" && paused[2] == "—", "Paused data gate");
        Assert(snapshot.Diagnostics(true, false)[0] == "Доступ закрыт", "Denied data gate");

        await IssuanceAsync();
        await ChangeAsync();
        await MixedPreferenceAsync(upgradeReady: false);
        await MixedPreferenceAsync(upgradeReady: true);
        await MixedPreferenceAsync(upgradeReady: true, targetAuto: true);
        await DelegatedRecoveryAsync();
        await ModeConfirmationAsync();
        await DirectFormSpacingAsync();
        MirrorEditorScrollbarSpacing();
    }

    private static async Task IssuanceAsync()
    {
        const string host = "192.0.2.15";
        const int port = 24123;
        var mirror = new MirrorOption("finland", "Finland", host);
        var secret = B64(new byte[32]);
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 2, host, ports = new[] { 12000, 12003 }, protocol = "2.1", client_id = B64(new byte[16]),
            client_secret = secret, server_key = secret, server_secret = secret
        }));
        var token = AccessInvitation.Encode(new JsonObject
            { ["protocol"] = "miga", ["mirror_port"] = port, ["invitation"] = "miga2:" + payload });

        string? route = null, commit = null;
        var calls = new List<(bool Mirror, string Name)>();
        Task<JsonElement> Server(bool peer, Guid request, string scope, string operation, IReadOnlyDictionary<string, object?>? fields)
        {
            Assert(scope == "access", "Access scope");
            calls.Add((peer, operation));
            switch (operation)
            {
                case "status":
                    return Reply(new { preflight_v1 = true, max_sessions = 32, paused = false });
                case "preflight":
                    return Reply(new { ok = true, effective_limit = 1, max_sessions = 32, server_time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                case "transport_capabilities":
                    return Reply(new { version = 2, managed_modes = MirrorTransport.Modes, automatic_intent = true });
                case "inspect":
                    Assert(!peer && Equals(fields?["id"], route), "Inspect issued target");
                    return Reply(new { id = route, mode = "target", found = true, issued = true, revoked = 0, mirror_ip = host, entry_ip = host, entry_port = port });
            }
            Assert(operation == "transport_v2" && Equals(fields?["version"], 2), "Versioned RPC");
            switch (fields!["action"])
            {
                case "create":
                    Assert(!peer && route == null && Equals(fields["mode"], "auto"), "Create once with automatic selection");
                    route = request.ToString("N");
                    return Reply(new { version = 2, phase = "created", mode = "auto", managed = true, offer = new { route_id = route } });
                case "reserve":
                    Assert(peer && Equals(fields["mode"], "auto") && Equals(fields["managed"], true), "Reserve managed peer");
                    return Reply(new { version = 2, phase = "reserved", mode = "auto", managed = true, reservation = new { route_id = route, entry_ip = host, entry_port = port } });
                case "commit":
                    Assert(!peer && commit == null && Equals(fields["managed"], true), "Commit once");
                    commit = request.ToString("N");
                    throw new TimeoutException();
                case "status":
                    Assert(!peer && Equals(fields["id"], route) && commit != null, "Recover by route id");
                    return fields.TryGetValue("recover", out var recover) && Equals(recover, true)
                        ? Reply(new { version = 2, id = route, phase = "peer_issued", request_id = commit, versioned_invitation = token })
                        : Reply(new { version = 2, id = route, phase = "peer_issued", request_id = commit });
                default:
                    throw new InvalidOperationException("Unexpected route operation");
            }
        }

        string identity = Guid.NewGuid().ToString("N");
        ServerClientsWindow Open() => new((req, scope, op, fields) => Server(false, req, scope, op, fields),
            _ => Task.CompletedTask, server: "NewYork")
        {
            TargetIdentity = identity, Mirrors = [mirror],
            MirrorChannel = _ => Task.FromResult<ServerAdminRequest>((req, scope, op, fields) => Server(true, req, scope, op, fields))
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ServerClientsWindow);
        T Field<T>(ServerClientsWindow window, string field) => (T)type.GetField(field, flags)!.GetValue(window)!;
        Task<JsonElement> Issue(ServerClientsWindow window) =>
            (Task<JsonElement>)type.GetMethod("CreateRouteAsync", flags)!.Invoke(window,
                [new Dictionary<string, object?> { ["name"] = "Work", ["limit"] = 1 }])!;
        void Prepare(ServerClientsWindow window) => type.GetField("supportsAccess", flags)!.SetValue(window, true);

        var original = Open();
        Prepare(original);
        Field<Action>(original, "showNew")();
        Field<TextBox>(original, "name").Text = "Work";
        Field<MirrorPicker>(original, "via").Configure([mirror], mirror.Id);
        type.GetMethod("UpdateTransitPicker", flags)!.Invoke(original, null);
        Assert(Field<TextBlock>(original, "transitPath").Text == "Зеркало Finland → Сервер NewYork", "Approved route line");
        try { await Issue(original); throw new InvalidOperationException(); }
        catch (ServerAdminAccessException error) { Assert(error.Message == MirrorTransport.CheckResult, "Unknown commit"); }
        original.Close();

        var reopened = Open();
        Prepare(reopened);
        await (Task)type.GetMethod("RestoreAttemptAsync", flags)!.Invoke(reopened, null)!;
        calls.Clear();
        var result = await Issue(reopened);
        Assert(result.GetProperty("versioned_invitation").GetString() == token, "No duplicate invite on retry");
        Assert(calls.SequenceEqual(new[] { (false, "transport_v2"), (false, "inspect"), (false, "transport_v2") }), "Receipt checked before mutation");
        type.GetMethod("ForgetAttempt", flags)!.Invoke(reopened, null);
        reopened.Close();
    }

    private static async Task ChangeAsync()
    {
        const string host = "192.0.2.15";
        const string route = "0123456789abcdef0123456789abcdef";
        string mode = "auto";
        ulong revision = 8;
        Guid submitted = Guid.Empty;
        bool conflict = false;
        var mirror = new MirrorOption("finland", "Finland", host);
        ServerAdminRequest fake = (key, scope, op, fields) =>
        {
            if (scope == "client" && op == "list") return Reply(Array.Empty<object>());
            if (op == "status") return Reply(new { max_sessions = 32 });
            if (op == "list") return Reply(new
            {
                rows = new[] { new { id = route, protocol = "miga", name = "Work", role = "user", disabled = 0,
                    issued = true, pending = 0, mirror_ip = host, entry_port = 24123, revision = 5, limit = 1, expires_at = 0 } },
                next = (string?)null
            });
            if (op == "transport_capabilities")
                return Reply(new { version = 2, managed_modes = MirrorTransport.Modes, automatic_intent = true });
            Assert(op == "transport_v2" && Equals(fields?["id"], route), "Change uses current route only");
            switch (fields!["action"])
            {
                case "inspect":
                    return Reply(new { version = 2, id = route, mode, managed = true, revision });
                case "set_mode":
                    if (conflict) throw new SshCommandFailure("""{"error":"transport_revision_conflict"}""");
                    Assert(submitted == Guid.Empty && Equals(fields["revision"], revision) && Equals(fields["mode"], "https"),
                        "Save once with transport revision");
                    submitted = key;
                    throw new TimeoutException();
                case "status":
                    Assert(Equals(fields["request"], submitted.ToString("N")), "Read the original change receipt");
                    mode = "https";
                    revision = 9;
                    return Reply(new { version = 2, id = route, mode, revision, request_id = submitted.ToString("N"), phase = "peer_committed" });
                default:
                    throw new InvalidOperationException("Unexpected change command");
            }
        };

        var identity = Guid.NewGuid().ToString("N");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ServerClientsWindow);
        async Task<ServerClientsWindow> Open()
        {
            var view = new ServerClientsWindow(fake, _ => Task.CompletedTask, server: "NewYork")
                { TargetIdentity = identity, Mirrors = [mirror] };
            type.GetField("supportsAccess", flags)!.SetValue(view, true);
            await (Task)type.GetMethod("RefreshClientsOnlyAsync", flags)!.Invoke(view, null)!;
            ((ListBox)type.GetField("clients", flags)!.GetValue(view)!).SelectedIndex = 0;
            return view;
        }
        Task Save(ServerClientsWindow view) => (Task)type.GetMethod("UpdateAsync", flags)!.Invoke(view, null)!;
        string Notice(ServerClientsWindow view) => ((TextBlock)type.GetField("transitNotice", flags)!.GetValue(view)!).Text;
        string Mode(ServerClientsWindow view) => (string)type.GetProperty("SelectedTransitMode", flags)!.GetValue(view)!;
        void Pick(ServerClientsWindow view, string requested) => type.GetMethod("SelectTransitMode", flags)!.Invoke(view, [requested]);

        var original = await Open();
        Pick(original, "https");
        await Save(original);
        Assert(Notice(original) == MirrorTransport.CheckResult && submitted != Guid.Empty, "Unknown edit reported");
        original.Close();
        var reopened = await Open();
        Assert(Mode(reopened) == "https" && Notice(reopened) == MirrorTransport.CheckResult, "Recovered attempted selection");
        await Save(reopened);
        Assert(Notice(reopened).Contains("HTTPS (MASQUE)"), "Confirmed edit displayed");

        conflict = true;
        Pick(reopened, "miga");
        await Save(reopened);
        Assert(Notice(reopened).Contains("Сверьте данные серверов"), "Revision conflict reported");
        await (Task)type.GetMethod("RetryTransitChangeAsync", flags)!.Invoke(reopened, null)!;
        Assert(Mode(reopened) == "miga" && Notice(reopened).Contains("HTTPS (MASQUE)"), "Conflict restores draft against confirmed mode");
        reopened.Close();
    }

    private static async Task ModeConfirmationAsync()
    {
        const string id = "abcdefabcdef01234567890123456789";
        const string entry = "192.0.2.15";
        var firstInspect = new TaskCompletionSource<JsonElement>();
        bool legacy = false;
        ServerAdminRequest handle = (_, scope, op, _) => (scope, op) switch
        {
            ("client", "list") => Reply(Array.Empty<object>()),
            ("access", "status") => Reply(new { max_sessions = 16 }),
            ("access", "list") => Reply(new
            {
                rows = new[] { new { id, protocol = "miga", name = "Work", role = "user", disabled = 0,
                    issued = true, pending = 0, mirror_ip = entry, entry_port = 24123, revision = 5, limit = 1, expires_at = 0 } },
                next = (string?)null
            }),
            ("access", "transport_capabilities") => legacy ? throw new SshCommandFailure("""{"error":"unknown_operation"}""")
                : Reply(new { version = 2, managed_modes = MirrorTransport.Modes }),
            ("access", "transport_v2") => !firstInspect.Task.IsCompleted ? firstInspect.Task
                : Reply(new { version = 2, id, mode = "tls", path = "tls", state = "ready", managed = true, revision = 3 }),
            _ => throw new InvalidOperationException(op)
        };
        var view = new ServerClientsWindow(handle, _ => Task.CompletedTask, server: "NewYork")
            { Mirrors = [new("finland", "Finland", entry)] };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ServerClientsWindow);
        T Field<T>(string key) => (T)type.GetField(key, flags)!.GetValue(view)!;
        type.GetField("supportsAccess", flags)!.SetValue(view, true);
        await (Task)type.GetMethod("RefreshClientsOnlyAsync", flags)!.Invoke(view, null)!;
        var routes = Field<ListBox>("clients");
        var picker = Field<ComboBox>("transitPicker");
        var hint = Field<TextBlock>("transitHint");
        var retry = Field<Button>("transitRetry");
        routes.SelectedIndex = 0;
        Assert(hint.Text == "Проверяем…" && picker.Visibility == Visibility.Collapsed && picker.SelectedItem == null,
            "No TLS selection before inspect reply");
        firstInspect.SetException(new TimeoutException());
        await Task.Yield();
        Assert(hint.Text == "Режим не подтверждён" && picker.SelectedItem == null &&
            Equals(retry.Content, "Обновить данные") && retry.Visibility == Visibility.Visible, "Failed inspect can be retried");
        await (Task)type.GetMethod("RetryTransitChangeAsync", flags)!.Invoke(view, null)!;
        bool TlsSelected() => picker.SelectedItem is ComboBoxItem { Tag: "tls" };
        Assert(TlsSelected() && picker.Visibility == Visibility.Visible, "Confirmed TLS selected after retry");
        Field<Button>("transitDetailsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert((bool)type.GetProperty("TransitDetailsOpen", flags)!.GetValue(view)!, "Opened details for TLS");
        type.GetMethod("CloseTransitDetails", flags)!.Invoke(view, null);
        Assert(TlsSelected() && picker.Visibility == Visibility.Visible, "Returning from details preserves confirmed TLS");
        legacy = true;
        routes.SelectedIndex = -1;
        routes.SelectedIndex = 0;
        Assert(TlsSelected() && hint.Text.Contains("поддерживает TLS 1.3"), "Explicitly confirmed legacy TLS remains visible");
        view.Close();
    }

    private static async Task DirectFormSpacingAsync()
    {
        ServerAdminRequest handle = (_, scope, operation, _) => (scope, operation) switch
        {
            ("client", "list") => Reply(new[]
            {
                new { id = "MIGA-direct", name = "Work", limit = 1, sessions = 0, role = "user", revision = 1 }
            }),
            _ => throw new InvalidOperationException("Unexpected direct route request")
        };
        var view = new ServerClientsWindow(handle, _ => Task.CompletedTask, server: "NewYork");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ServerClientsWindow);
        T Field<T>(string key) => (T)type.GetField(key, flags)!.GetValue(view)!;
        void Check(string context)
        {
            foreach (var container in new FrameworkElement[]
                { Field<WrapPanel>("transitHeading"), Field<TextBlock>("transitNotice"), Field<WrapPanel>("transitRetryActions") })
            {
                container.Measure(new Size(840, double.PositiveInfinity));
                Assert(container.Visibility == Visibility.Collapsed && container.DesiredSize.Height == 0,
                    $"{context}: collapsed transit controls must take no vertical space");
            }
        }

        Field<Action>("showNew")();
        Field<Expander>("extra").IsExpanded = true;
        Check("Direct create with expanded settings");
        await (Task)type.GetMethod("RefreshClientsOnlyAsync", flags)!.Invoke(view, null)!;
        Field<ListBox>("clients").SelectedIndex = 0;
        Check("Direct edit");
        view.Close();
    }

    private static void MirrorEditorScrollbarSpacing()
    {
        var mirror = new MirrorOption("finland", "Finland", "192.0.2.42");
        var view = new ServerClientsWindow((_, _, _, _) => throw new InvalidOperationException("Unexpected route request"),
            _ => Task.CompletedTask, server: "NewYork") { Mirrors = [mirror] };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ServerClientsWindow);
        T Field<T>(string key) => (T)type.GetField(key, flags)!.GetValue(view)!;
        var scroll = Field<ScrollViewer>("transitScroll");
        var editor = Field<StackPanel>("transitEditor");
        var transport = Field<StackPanel>("transitFields");

        void Check(double height, Visibility bar, double margin)
        {
            scroll.Measure(new Size(840, height));
            scroll.Arrange(new Rect(0, 0, 840, height));
            scroll.UpdateLayout();
            Assert(scroll.ComputedVerticalScrollBarVisibility == bar && editor.Margin == new Thickness(0, 0, margin, 0),
                $"Editor gutter must follow the actual scrollbar only when transport is visible (height {height})");
        }

        Field<Action>("showNew")();
        Field<Expander>("extra").IsExpanded = true;
        Assert(transport.Visibility == Visibility.Collapsed, "Direct editor starts with transport hidden");
        Check(100, Visibility.Visible, 0);
        Field<MirrorPicker>("via").Configure([mirror], mirror.Id);
        type.GetMethod("UpdateTransitPicker", flags)!.Invoke(view, null);
        Assert(transport.Visibility == Visibility.Visible, "Mirror selection shows transport controls");
        Check(100, Visibility.Visible, SystemParameters.VerticalScrollBarWidth);
        Check(1000, Visibility.Collapsed, 0);
        view.Close();
    }

    private static async Task MixedPreferenceAsync(bool upgradeReady, bool targetAuto = false)
    {
        const string id = "abcdefabcdef01234567890123456789";
        const string entry = "192.0.2.15";
        string name = "Work";
        uint limit = 1;
        ulong policyRevision = 5;
        bool mirrorAdminAvailable = true, managed = false, automatic = targetAuto;
        int modeRevision = 0;
        Guid upgradeId = Guid.Empty;
        var writes = new List<string>();
        Task<JsonElement> Handle(bool peer, Guid request, string scope, string op, IReadOnlyDictionary<string, object?>? fields)
        {
            if (scope == "client" && op == "capabilities") return Reply(new { access_v1 = true });
            if (scope == "client") return Reply(Array.Empty<object>());
            if (op == "status") return Reply(new { max_sessions = 16 });
            if (op == "list") return Reply(new
            {
                rows = new[] { new { id, protocol = "miga", name, role = "user", disabled = 0,
                    issued = true, pending = 0, mirror_ip = entry, entry_port = 24123, revision = policyRevision, limit, expires_at = 0 } },
                next = (string?)null
            });
            if (op == "transport_capabilities")
                return Reply(new { version = 2, managed_modes = MirrorTransport.Modes, legacy_upgrade = upgradeReady });
            if (op == "update")
            {
                Assert(!peer && fields!.Count == 4 && Equals(fields["id"], id) &&
                    Equals(fields["revision"], policyRevision) && Equals(fields["name"], "Renamed") &&
                    Equals(fields["limit"], 2U), "Ordinary update retains policy CAS and carries no transport fields");
                name = "Renamed";
                limit = 2;
                policyRevision++;
                writes.Add("update");
                return Reply(new { ok = true });
            }
            if (Equals(fields?["action"], "inspect"))
                return Reply(new { version = 2, id, mode = peer || automatic ? "auto" : "tls",
                    path = managed && automatic ? "miga" : "tls", managed, revision = modeRevision });
            if (Equals(fields?["action"], "upgrade"))
            {
                Assert(!peer && upgradeReady && upgradeId == Guid.Empty && Equals(fields!["revision"], 0UL) &&
                    !fields.ContainsKey("mode"), "Upgrade the existing TLS route first");
                upgradeId = request;
                writes.Add("upgrade");
                return Reply(new { version = 2, id, mode = "tls", phase = "prepared", revision = 0, request_id = request.ToString("N") });
            }
            if (Equals(fields?["action"], "status"))
            {
                Assert(!peer && upgradeReady && upgradeId != Guid.Empty && Equals(fields!["request"], upgradeId.ToString("N")),
                    "Poll the same upgrade until managed is confirmed");
                managed = true;
                return Reply(new { version = 2, id, mode = "tls", phase = "managed", revision = 0, request_id = upgradeId.ToString("N") });
            }
            Assert(!peer && Equals(fields?["action"], "set_mode") && Equals(fields?["mode"], "auto"),
                "Apply the explicit Auto selection");
            Assert(managed == upgradeReady && request != upgradeId && Equals(fields!["revision"], 0UL),
                "Use a new operation after confirmation or preserve legacy on a mixed pair");
            writes.Add("set_mode");
            automatic = true;
            modeRevision++;
            return Reply(new { version = 2, id, mode = "auto", phase = managed ? "peer_committed" : "legacy_committed",
                revision = 1, request_id = request.ToString("N") });
        }

        var view = new ServerClientsWindow((req, scope, op, fields) => Handle(false, req, scope, op, fields),
            _ => Task.CompletedTask, server: "NewYork")
        {
            Mirrors = [new("finland", "Finland", entry)],
            MirrorChannel = _ => mirrorAdminAvailable
                ? Task.FromResult<ServerAdminRequest>((req, scope, op, fields) => Handle(true, req, scope, op, fields))
                : throw new TimeoutException()
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ServerClientsWindow);
        type.GetField("supportsAccess", flags)!.SetValue(view, true);
        if (targetAuto)
        {
            view.ShowActivated = false;
            view.Opacity = 0;
            view.Show();
            await view.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        await (Task)type.GetMethod("RefreshClientsOnlyAsync", flags)!.Invoke(view, null)!;
        var routes = (ListBox)type.GetField("clients", flags)!.GetValue(view)!;
        routes.SelectedIndex = 0;
        var hint = (TextBlock)type.GetField("transitHint", flags)!.GetValue(view)!;
        Assert(writes.Count == 0 && (targetAuto ? hint.Text.Contains("Сейчас работает TLS 1.3")
                : hint.Text.Contains("Зеркало — Автоматически") && hint.Text.Contains("Сервер — TLS 1.3")),
            "Different saved preferences shown without changing either side");
        mirrorAdminAvailable = false;
        ((TextBox)type.GetField("name", flags)!.GetValue(view)!).Text = "Renamed";
        ((TextBox)type.GetField("limit", flags)!.GetValue(view)!).Text = "2";
        await (Task)type.GetMethod("UpdateAsync", flags)!.Invoke(view, null)!;
        Assert(writes.SequenceEqual(["update"]) && !managed && automatic == targetAuto && name == "Renamed" && limit == 2,
            "Ordinary edits work despite the legacy mismatch and inaccessible mirror management");

        mirrorAdminAvailable = true;
        routes.SelectedIndex = 0;
        type.GetMethod("SelectTransitMode", flags)!.Invoke(view, ["auto"]);
        if (targetAuto)
        {
            var picker = (ComboBox)type.GetField("transitPicker", flags)!.GetValue(view)!;
            Assert(!(bool)type.GetProperty("HasTransitDraft", flags)!.GetValue(view)!, "Loaded Auto is not a draft");
            picker.IsDropDownOpen = true;
            ((ComboBoxItem)picker.SelectedItem).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseUpEvent });
            picker.IsDropDownOpen = false;
            Assert((bool)type.GetProperty("HasTransitDraft", flags)!.GetValue(view)!, "Click confirms the already selected Auto");
        }
        bool lockedDraft = false;
        await (Task)type.GetMethod("RunAsync", flags)!.Invoke(view, [new Func<Task>(() =>
        {
            var picker = (ComboBox)type.GetField("transitPicker", flags)!.GetValue(view)!;
            var root = (Grid)type.GetField("root", flags)!.GetValue(view)!;
            // The offscreen fixture has no presenter to propagate the ancestor's disabled state.
            picker.IsEnabled = root.IsEnabled;
            lockedDraft = !picker.IsEnabled && (bool)type.GetProperty("HasTransitDraft", flags)!.GetValue(view)!;
            return (Task)type.GetMethod("UpdateAsync", flags)!.Invoke(view, null)!;
        })])!;
        Assert(lockedDraft, "Saving disables the picker but retains the transport draft");
        var notice = (TextBlock)type.GetField("transitNotice", flags)!.GetValue(view)!;
        Assert(automatic && managed == upgradeReady &&
            writes.SequenceEqual(targetAuto ? ["update", "upgrade"] :
                upgradeReady ? ["update", "upgrade", "set_mode"] : ["update", "set_mode"]),
            $"Only the ready pair upgrades before applying Auto. Writes: {string.Join(", ", writes)}. Notice: {notice.Text}");
        Assert(hint.Text.Contains("Выбор «Автоматически» сохранён") != upgradeReady,
            "Mixed pair displays saved Auto explicitly alongside actual TLS");
        view.Close();
    }

    private static async Task DelegatedRecoveryAsync()
    {
        const string id = "abcdefabcdef01234567890123456789";
        const string entry = "192.0.2.15";
        Guid upgrade = Guid.Empty, change = Guid.Empty;
        int upgradeSends = 0, changeSends = 0, recoveries = 0;
        bool managed = false, applied = false, denied = false;
        ServerAdminRequest handle = (key, scope, op, fields) =>
        {
            if (scope == "client") return Reply(Array.Empty<object>());
            if (op == "status") return Reply(new { max_sessions = 16 });
            if (op == "list") return Reply(new
            {
                rows = new[] { new { id, protocol = "miga", name = "Work", role = "user", disabled = 0,
                    issued = true, pending = 0, mirror_ip = entry, entry_port = 24123, revision = 5, limit = 1, expires_at = 0 } },
                next = (string?)null
            });
            if (op == "transport_capabilities")
                return Reply(new { version = 2, managed_modes = MirrorTransport.Modes, legacy_upgrade = !managed });
            switch (fields!["action"])
            {
                case "inspect":
                    return Reply(new { version = 2, id, mode = applied ? "auto" : "tls", managed, revision = applied ? 1 : 0 });
                case "status":
                    if (applied && Equals(fields["request"], change.ToString("N")))
                        return Reply(new { version = 2, id, mode = "auto", phase = "peer_committed", revision = 1, request_id = change.ToString("N") });
                    Assert(Equals(fields["request"], (managed ? change : upgrade).ToString("N")), "Check the original phase ID");
                    recoveries++;
                    throw new SshCommandFailure("""{"error":"permission_denied"}""");
                case "upgrade":
                    Assert(Equals(fields["revision"], 0UL), "Upgrade replays its original CAS");
                    if (++upgradeSends == 1) { upgrade = key; throw new TimeoutException(); }
                    Assert(upgradeSends == 2 && key == upgrade, "Replay the undelivered upgrade with its original ID");
                    managed = true;
                    return Reply(new { version = 2, id, mode = "tls", phase = "managed", revision = 0, request_id = upgrade.ToString("N") });
                case "set_mode":
                    Assert(managed && Equals(fields["revision"], 0UL) && Equals(fields["mode"], "auto"), "Set mode after upgrade with original CAS");
                    if (++changeSends == 1) { change = key; throw new TimeoutException(); }
                    Assert(key == change && change != upgrade && !applied, "Reuse the second phase ID without duplicate application");
                    if (denied) throw new SshCommandFailure("""{"error":"permission_denied"}""");
                    applied = true;
                    throw new TimeoutException();
                default:
                    throw new InvalidOperationException(op);
            }
        };
        var view = new ServerClientsWindow(handle, _ => Task.CompletedTask, server: "NewYork")
            { TargetIdentity = Guid.NewGuid().ToString("N"), Mirrors = [new("finland", "Finland", entry)] };
        view.ObserveChannel(new("VPN", "vpn:delegated-admin", "192.0.2.16",
            JsonSerializer.SerializeToElement(new { access_v1 = true }), handle));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ServerClientsWindow);
        await (Task)type.GetMethod("RefreshClientsOnlyAsync", flags)!.Invoke(view, null)!;
        ((ListBox)type.GetField("clients", flags)!.GetValue(view)!).SelectedIndex = 0;
        var notice = (TextBlock)type.GetField("transitNotice", flags)!.GetValue(view)!;
        Task Retry() => (Task)type.GetMethod("RetryTransitChangeAsync", flags)!.Invoke(view, null)!;
        type.GetMethod("SelectTransitMode", flags)!.Invoke(view, ["auto"]);
        await (Task)type.GetMethod("UpdateAsync", flags)!.Invoke(view, null)!;
        Assert(!managed && notice.Text == MirrorTransport.CheckResult, "First request lost before delivery");
        await Retry();
        Assert(managed && !applied && notice.Text == MirrorTransport.CheckResult, "Upgrade replay succeeded, next request lost before delivery");
        denied = true;
        await Retry();
        Assert(!applied && notice.Text.Contains("отказал в доступе"), "Actual mutation denial is visible");
        denied = false;
        await Retry();
        Assert(applied && notice.Text == MirrorTransport.CheckResult, "Mode applied once, response lost");
        await Retry();
        Assert(applied && recoveries == 3 && upgradeSends == 2 && changeSends == 3 &&
            notice.Text.Contains("Автоматически"), "Committed mode recovered without replay");
        view.Close();
    }
}
