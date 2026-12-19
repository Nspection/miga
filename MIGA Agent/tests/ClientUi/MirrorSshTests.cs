using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using MIGA_Agent;
using MIGA_Agent.Controls;
using MIGA_Agent.Services;

internal static class MirrorSshTests
{
    private static void Check(bool value, string detail)
    {
        if (!value) throw new Exception(detail);
    }

    internal static async Task RunAsync(string folder)
    {
        InvitationMirrorRetryTests.Run();
        var config = new AdminConfigService(Path.Combine(folder, "servers.json"));
        await File.WriteAllTextAsync(config.FilePath, """
            [{"Name":"Target","Host":"target.invalid","User":"owner"},
             {"Name":"Finland","Host":"192.0.2.12","User":"root"},
             {"Name":"Germany","Host":"198.51.100.7","User":"owner"}]
            """);
        var legacy = await config.LoadAsync();
        Check(legacy.All(item => item.AdminMirrorId == null), "legacy profiles must connect directly");
        var dialogs = DispatchProxy.Create<IDialogService, UnifiedServersTests.TestDialogs>();
        using var panel = new AdminPanel(dialogs, _ => Task.FromResult(false), config);
        panel.MirrorOptionsOverride = () => [new MirrorOption("vpn1", "Finland", "192.0.2.12"), new MirrorOption("vpn2", "Germany", "198.51.100.7")];
        var window = new Window { Content = panel, Width = 720, Height = 610, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            await panel.ActivateAsync();
            var list = (ListView)panel.FindName("VpsTable");
            var card = (ServerAdministrationCard)list.Items[0];
            var details = (ContentControl)panel.FindName("VpsDetails");
            typeof(AdminPanel).GetMethod("ShowDetails", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(panel, [card, false]);
            await Layout();
            var picker = Visible(details).OfType<MirrorPicker>().Single();
            var height = picker.ActualHeight;
            Toggle(picker);
            await Layout();
            Check(picker.ActualHeight == height && !picker.ValidateChoice(), "toggle changed height or allowed empty choice");
            var search = (TextBox)picker.FindName("Search");
            var results = (ListBox)picker.FindName("Results");
            search.Text = "192.0.";
            Check(results.Items.Count == 1, "IP filter");
            var first = (MirrorOption)results.Items[0];
            search.Text = "ger";
            Check(results.Items.Count == 1, "name filter");
            var second = (MirrorOption)results.Items[0];
            search.Text = "";
            Check(results.Items.Count == 2, "self exclusion");
            picker.Choose(first);
            await Layout();
            var records = await config.LoadAsync();
            Check(records[0].AdminMirrorId == "vpn1" && records[1].AdminMirrorId == null,
                "first choice not persisted independently");
            picker = Visible(details).OfType<MirrorPicker>().Single();
            int applies = 0;
            picker.SelectionApplied += (_, _) => applies++;
            picker.ConfirmChange = _ => false;
            picker.Choose(first);
            picker.Choose(second);
            Check(applies == 0 && picker.SelectedId == first.Id, "same ID or cancelled switch applied");
            picker.ConfirmChange = _ => true;
            picker.Choose(second);
            await Layout();
            records = await config.LoadAsync();
            Check(applies == 1 && records[0].AdminMirrorId == "vpn2", "switch was not committed");
            picker = Visible(details).OfType<MirrorPicker>().Single();
            Toggle(picker);
            await Layout();
            Check((await config.LoadAsync())[0].AdminMirrorId == null, "off did not restore direct mode");
            picker.IsEligible = null;
            picker.Configure([], first.Id);
            Check(picker.MirrorEnabled && !picker.ValidateChoice(), "removed mirror fell back to direct");
            panel.NavigateBack();
            panel.NavigateBack();
            panel.AddVpsServer();
            await Layout();
            picker = Visible(details).OfType<MirrorPicker>().Single();
            Toggle(picker);
            picker.Choose(first);
            Check(((ServerAdministrationCard)details.Content).Ssh!.AdminMirrorId == "vpn1" &&
                (await config.LoadAsync()).Count == 3, "draft lost mirror or was saved before login");
            ((TextBox)picker.FindName("Search")).Text = "Germany";
            var draft = ((ServerAdministrationCard)details.Content).Ssh!;
            Check(draft is { AdminMirrorId: null, MirrorChoiceRequired: true } && !picker.ValidateChoice(),
                "editing a draft left the previous SSH mirror active");
            picker.Choose(second);
            Check(draft is { AdminMirrorId: "vpn2", MirrorChoiceRequired: false }, "replacement mirror not applied");
            ((TextBox)picker.FindName("Search")).Clear();
            Check(draft is { AdminMirrorId: null, MirrorChoiceRequired: true }, "clearing draft allowed stale SSH");
            Toggle(picker);
            Check(((ServerAdministrationCard)details.Content).Ssh is { AdminMirrorId: null, MirrorChoiceRequired: false },
                "typing before switching off left a stale draft mirror");
            Console.WriteLine("PASS Windows mirror picker, filters, draft, rename-safe IDs, cancel, switch, direct and removed");
        }
        finally { window.Close(); }

        async Task Layout()
        {
            for (int i = 0; i < 100 && panel.IsBusy; i++) await Task.Delay(10);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }
    }

    private static void Toggle(MirrorPicker picker)
    {
        var toggle = (ToggleButton)picker.FindName("Switch");
        toggle.IsChecked = !toggle.IsChecked;
        toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static IEnumerable<DependencyObject> Visible(DependencyObject root)
    {
        if (root is UIElement { IsVisible: false }) yield break;
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var item in Visible(VisualTreeHelper.GetChild(root, i))) yield return item;
    }
}
