using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using MIGA_Agent.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;

internal static class InvitationMirrorRetryTests
{
    internal static void Run()
    {
        var runtime = DispatchProxy.Create<ILocalServiceManager, UnifiedServersTests.TestDialogs>();
        var dialogs = DispatchProxy.Create<IDialogService, UnifiedServersTests.TestDialogs>();
        var config = new ClientConfig();
        var servers = new List<ServerTabViewModel>();
        void Add(string id, string host, string? via = null)
        {
            config.Servers.Add(new ServerEntry { ProfileId = id, ServerIp = host, MirrorProfileId = via });
            servers.Add(new ServerTabViewModel(runtime, dialogs, (_, _) => Task.CompletedTask,
                _ => Task.CompletedTask, (_, _) => Task.CompletedTask)
            {
                ProfileId = id, ConnectionName = id, ServerIp = host, MirrorProfileId = via, RequiresInvitation = false
            });
        }
        Add("target", "old.invalid");
        Add("alias", "TARGET.invalid.");
        Add("chain", "chain.invalid", "available");
        Add("available", "192.0.2.9");
        var plan = new InvitationImportPlan(new ClientConfigSnapshot(config, null, false),
            new ProtocolInvitation("target.invalid", 10000, 10001), "Target", true, true, 0, false, false, []);
        var pending = new PendingInvitation("id", "value", "Target", InvitationImportSource.MyServers,
            null, null, plan.Effects, SetMirror: true, MirrorId: "removed");
        if (MainWindow.InvitationMirrors(plan, servers, null).Single().ProfileId != "available")
            throw new Exception("Target or chained mirror allowed during recovery");

        if (MainWindow.InvitationMirrors(plan, servers, "SSH").Any() ||
            MainWindow.InvitationMirrors(plan with { AddVpn = false }, servers, "SSH").Single().ProfileId != "available")
            throw new Exception("SSH dependency must block VPN changes only");

        var owner = new Window { ShowInTaskbar = false, Width = 300, Height = 200 };
        owner.Show();
        try
        {
            foreach (Exception error in new Exception[] { new IOException("Disconnected"), new UnconfirmedInvitationClaimException() })
            {
                Exception? failure = null;
                _ = owner.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = owner.OwnedWindows.OfType<MessageDialog>().Single();
                    try
                    {
                        var text = (TextBlock)dialog.FindName("MessageTextBlock");
                        var picker = ((StackPanel)text.Parent).Children.OfType<MirrorPicker>().Single();
                        var accept = (Button)dialog.FindName("AcceptButton");
                        if (!picker.MirrorEnabled || picker.SelectedId != "removed" || picker.ValidateChoice())
                            throw new Exception("Missing mirror silently reverted to direct access");
                        accept.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        if (!dialog.IsVisible) throw new Exception("Invalid mirror accepted");
                        picker.Choose(new MirrorOption("available", "available", "192.0.2.9"));
                        accept.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                var result = MainWindow.RetryInvitation(owner, plan, servers, pending, error, null);
                if (failure != null) throw failure;
                if (result is not { Explicit: true, Id: "available" })
                    throw new Exception("Retry lost the replacement mirror");
            }
            Exception? blockedFailure = null;
            _ = owner.Dispatcher.InvokeAsync(() =>
            {
                var dialog = owner.OwnedWindows.OfType<MessageDialog>().Single();
                try
                {
                    var text = (TextBlock)dialog.FindName("MessageTextBlock");
                    var picker = ((StackPanel)text.Parent).Children.OfType<MirrorPicker>().Single();
                    if (!picker.MirrorEnabled || picker.SelectedId != "available" ||
                        !((TextBlock)picker.FindName("Error")).Text.Contains("SSH") || picker.ValidateChoice())
                        throw new Exception("Retry allowed a previously valid mirror after an SSH dependency appeared");
                }
                catch (Exception ex) { blockedFailure = ex; }
                finally { dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            if (MainWindow.RetryInvitation(owner, plan, servers, pending with { MirrorId = "available" },
                new IOException("Disconnected"), "Зеркало SSH") != null)
                throw new Exception("Cancelling retry changed the mirror");
            if (blockedFailure != null) throw blockedFailure;

            config.Servers[1].AdminMirrorProfileId = "target";
            if (MainWindow.InvitationMirrors(plan, servers, null).Any())
                throw new Exception("Reverse dependency allowed during recovery");
        }
        finally { owner.Close(); }
    }
}
