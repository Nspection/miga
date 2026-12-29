using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;
using Miga.UpdateManifest;

/// <summary>
/// MIGA-22 review 8 regression: the real install confirmation of the in-app card and of
/// «Версия и обновления», in isolated OFF-SCREEN WPF windows of this test process.
///
/// Input is PROGRAMMATIC only: button clicks / routed Click, WPF focus traversal
/// (TraversalRequest) and WM_KEYDOWN/WM_KEYUP posted to the test window's own HWND (never
/// SendInput / the desktop keyboard). Physical keyboard input was not tested.
///
/// Covered: initial Keyboard and Logical focus, IsDefault/IsCancel, visual order, Tab and
/// Shift+Tab, Enter immediately and repeatedly, Esc, closing the dialog, no second operation,
/// context change while the dialog is open, cached / missing / invalid cache texts and the
/// cached-install consent when the cache disappears before the operation.
/// </summary>
internal static class UpdateDialogUiTests
{
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    public static async Task RunAsync(string workDirectory, string screenshotDirectory, string logDirectory)
    {
        Directory.CreateDirectory(workDirectory);
        Directory.CreateDirectory(screenshotDirectory);
        Directory.CreateDirectory(logDirectory);
        var lines = new List<string>();
        void Say(string line)
        {
            lines.Add(line);
            Console.WriteLine("UPDATE-DIALOG-UI: " + line);
        }

        ThemePreference.Apply(Application.Current, "Light");
        RuleCatalog.FileName = Path.Combine(workDirectory, "rules-source");
        var service = (ILocalServiceManager)Activator.CreateInstance(
            typeof(Program).Assembly.GetType("Program+DelayedService")!, true)!;
        var model = new MainViewModel(service, new ClientConfigService(Path.Combine(workDirectory, "config.json")),
            DispatchProxy.Create<IDialogService, TestDialogs>());
        await model.Initialization;
        Say("mode=off-screen WPF test windows at (-12000,-12000); input=programmatic clicks + WPF focus traversal + " +
            "WM_KEYDOWN/WM_KEYUP posted to own HWND; physical keyboard=NOT TESTED; desktop/SendInput=not used");

        try
        {
            await GenericDialogUnchangedAsync(workDirectory, screenshotDirectory, Say);
            await CardCachedScenarioAsync(workDirectory, screenshotDirectory, model, Say);
            await CardDownloadDialogAsync(workDirectory, screenshotDirectory, model, Say, "card-missing", invalidCache: false);
            await CardDownloadDialogAsync(workDirectory, screenshotDirectory, model, Say, "card-invalid-cache", invalidCache: true);
            await CardCacheLostScenarioAsync(workDirectory, screenshotDirectory, model, Say);
            await ManualDownloadScenarioAsync(workDirectory, screenshotDirectory, model, Say);
            await ManualCachedScenarioAsync(workDirectory, screenshotDirectory, model, Say);
            await ManualCacheLostScenarioAsync(workDirectory, screenshotDirectory, model, Say);
            // review 9: L-1 lifecycle of the closed window, R-1 retry during the cache probe,
            // second consent after the cache was lost.
            await ManualCacheLostAcceptDownloadsOnceAsync(workDirectory, screenshotDirectory, model, Say);
            await ManualProbeCloseLifecycleAsync(workDirectory, screenshotDirectory, model, Say);
            await CacheLostCloseLifecycleAsync(workDirectory, screenshotDirectory, model, Say);
            await CardProbeCloseLifecycleAsync(workDirectory, screenshotDirectory, model, Say);
            await CancelledCloseKeepsLifetimeAsync(workDirectory, screenshotDirectory, model, Say);
            await RetryDuringProbeRefusedAsync(workDirectory, screenshotDirectory, model, Say);
            await RetryContextChangeRefusedAsync(workDirectory, screenshotDirectory, model, Say);
            await RetryCheckCancellationAsync(workDirectory, model, Say, changePreference: false);
            await RetryCheckCancellationAsync(workDirectory, model, Say, changePreference: true);
            await RetryCheckCancellationAsync(workDirectory, model, Say, changePreference: true, expireAttempt: true);
            foreach (var blockHistoryWrite in new[] { false, true })
            {
                await RetryCheckResultDisplayedOnceAsync(workDirectory, model, Say, HttpStatusCode.NotFound,
                    UpdateTexts.NoManifest, UpdateTexts.CheckNowButton, blockHistoryWrite);
                await RetryCheckResultDisplayedOnceAsync(workDirectory, model, Say, HttpStatusCode.Gone,
                    UpdateTexts.NoManifest, UpdateTexts.CheckNowButton, blockHistoryWrite);
                await RetryCheckResultDisplayedOnceAsync(workDirectory, model, Say, HttpStatusCode.ServiceUnavailable,
                    UpdateTexts.SourceBusy, UpdateTexts.SourceRetryButton, blockHistoryWrite);
            }
            await GitHubPreferenceCancellationAsync(workDirectory, model, Say);
        }
        finally
        {
            File.WriteAllLines(Path.Combine(logDirectory, "update-dialog.log"), lines);
        }
        Say("update dialog regression: PASS (" + lines.Count + " lines)");
        File.WriteAllLines(Path.Combine(logDirectory, "update-dialog.log"), lines);
    }

    private static async Task GitHubPreferenceCancellationAsync(string workDirectory, MainViewModel model,
        Action<string> say)
    {
        using var authority = new DialogAuthority();
        var options = NewOptions(Path.Combine(workDirectory, "github-preference-cancellation"), authority);
        var lastCheckPath = Path.Combine(options.UpdatesRoot, "last-check.json");
        var store = new FileUpdateStateStore(options, hardenAcl: false, useDpapi: false, useRegistry: false);
        using var handler = new HeldManifestHandler(authority.Manifest);
        using var coordinator = new UpdateCoordinator(options, store, handler,
            new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(lastCheckPath),
            gitHubHandler: handler);
        var nextStarted = new TaskCompletionSource<Task<UpdateCheckResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void StartNext()
        {
            if (!handler.Release[1].Task.IsCompleted) return;
            coordinator.CheckReleased -= StartNext;
            nextStarted.TrySetResult(coordinator.CheckAsync(CancellationToken.None));
        }
        coordinator.CheckReleased += StartNext;
        var timeout = TimeSpan.FromSeconds(5);
        var first = coordinator.CheckAsync(CancellationToken.None);
        await handler.Entered[0].Task.WaitAsync(timeout);
        var window = await ShowUpdateWindowAsync(model, coordinator);
        try
        {
            var preference = (CheckBox)window.FindName("GitHubPreference");
            var check = (Button)window.FindName("CheckButton");
            var change = (Button)window.FindName("ChangeSourceButton");
            var reset = (Button)window.FindName("ResetSourceButton");
            var checkedAt = (TextBlock)window.FindName("CheckedText");
            var lastResult = (TextBlock)window.FindName("LastResultText");
            var commands = new[] { check, change, reset };
            void ToggleGitHub()
            {
                preference.IsChecked = preference.IsChecked != true;
                preference.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            if (lastResult.Text != UpdateTexts.Checking || commands.Any(button => button.IsEnabled))
                throw new Exception("R8: opening the window during a background check must show the busy state");
            ToggleGitHub();
            if (checkedAt.Text != "" || lastResult.Text != UpdateTexts.SourceCheckNotRun)
                throw new Exception("R7: the source block must display the never-checked status once");
            if (commands.Any(button => button.IsEnabled))
                throw new Exception("R8: commands must remain disabled until the cancelled check releases its gate");

            handler.Release[0].TrySetResult();
            if ((await first.WaitAsync(timeout)).Status != UpdateCheckStatus.Busy)
                throw new Exception("R8: a check superseded by GitHub preference must not complete as a regular outcome");
            await Drain(window.Dispatcher);
            if (commands.Any(button => !button.IsEnabled) || lastResult.Text != UpdateTexts.SourceCheckNotRun ||
                coordinator.CurrentOffer != null || File.Exists(lastCheckPath))
                throw new Exception("R8: releasing the gate must restore commands and preserve the new source status");

            ToggleGitHub();
            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await handler.Entered[1].Task.WaitAsync(timeout);
            ToggleGitHub();
            ToggleGitHub();
            // Start another check after the gate is released but before the UI processes the
            // release notification. The next check is held until its disabled state is verified.
            handler.Release[1].TrySetResult();
            var next = await nextStarted.Task.WaitAsync(timeout);
            await handler.Entered[2].Task.WaitAsync(timeout);
            await Drain(window.Dispatcher);
            if (commands.Any(button => button.IsEnabled) || File.Exists(lastCheckPath))
                throw new Exception("R8: the cancelled manual check must leave a newer check in control of the commands");

            handler.Release[2].TrySetResult();
            if ((await next.WaitAsync(timeout)).Status != UpdateCheckStatus.UpdateAvailable)
                throw new Exception("R8: the next real check must publish its offer");
            await Drain(window.Dispatcher);
            if (commands.Any(button => !button.IsEnabled) ||
                lastResult.Text == UpdateTexts.SourceCheckNotRun || coordinator.CurrentOffer == null)
                throw new Exception("R8: the same window must display the next check and restore its commands");
            say("MIGA-57 R7/R8: статус до первой проверки показан один раз, команды восстановлены после отмены; " +
                "повторные переключения и параллельная попытка не публикуют старый результат");
        }
        finally
        {
            coordinator.CheckReleased -= StartNext;
            window.Close();
            foreach (var release in handler.Release) release.TrySetResult();
        }
    }

    // ------------------------------------------------------------------------------------
    // Generic Confirm stays exactly as before: accept first/default/focused, cancel IsCancel
    // ------------------------------------------------------------------------------------
    private static async Task GenericDialogUnchangedAsync(string workDirectory, string screenshotDirectory, Action<string> say)
    {
        var owner = NewOwnerWindow("miga22-dev8-generic-owner");
        owner.Show();
        await Drain(owner.Dispatcher);
        try
        {
            _ = owner.Dispatcher.BeginInvoke(new Action(() =>
            {
                _ = UpdateDialog.Confirm(owner, "MIGA-22 dev8 generic",
                    "Проверка неизменного общего диалога.", "Принять", "Отмена");
            }));
            var dialog = await WaitForOwnedAsync(owner, "MIGA-22 dev8 generic", 10, "generic: dialog not shown");
            var buttons = DialogButtons(dialog);
            if (buttons.Count != 2 || !Equals(buttons[0].Content, "Принять") || !Equals(buttons[1].Content, "Отмена"))
                throw new Exception("generic Confirm changed its button order: " + Contents(buttons));
            var accept = buttons[0];
            var cancel = buttons[1];
            if (!accept.IsDefault || accept.IsCancel || !cancel.IsCancel || cancel.IsDefault)
                throw new Exception("generic Confirm changed IsDefault/IsCancel");
            if (!ReferenceEquals(Keyboard.FocusedElement, accept))
                throw new Exception("generic Confirm initial keyboard focus changed: " + FocusName(Keyboard.FocusedElement));
            if (!ReferenceEquals(FocusManager.GetFocusedElement(dialog), accept))
                throw new Exception("generic Confirm initial logical focus changed");
            SaveScreenshot(dialog, screenshotDirectory, "dialog-generic-confirm.png");
            say("generic Confirm(defaultAccept=true): порядок Принять|Отмена, IsDefault только accept, IsCancel только cancel, " +
                "начальный keyboard+logical focus=accept — прежнее поведение не изменено");
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(owner.Dispatcher, () => !dialog.IsVisible, 5, "generic: cancel click did not close the dialog");
            await Task.Delay(60);
            await Drain(owner.Dispatcher);
        }
        finally
        {
            owner.Close();
            await Drain(owner.Dispatcher);
        }
    }

    // ------------------------------------------------------------------------------------
    // Card path, cached package: Enter immediately, repeated Enter, Esc, Tab+Enter consent
    // ------------------------------------------------------------------------------------
    private static async Task CardCachedScenarioAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "card-cached");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev8 cached package fixture; deliberately not an MSI");
        using var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        using (coordinator)
        {
            var window = NewNoticeWindow(model, coordinator);
            window.Show();
            await WaitUntilAsync(window.Dispatcher, () => coordinator.CurrentOffer != null, 20, "card-cached: no offer");
            var card = (Border)window.FindName("UpdateNoticeCard");
            await WaitUntilAsync(window.Dispatcher, () => card.IsVisible, 15, "card-cached: card not visible");
            var markPath = options.LastShownPath;
            await WaitUntilAsync(window.Dispatcher, () => File.Exists(markPath), 5, "card-cached: no first mark");
            var originalMark = File.ReadAllText(markPath);
            var candidate = coordinator.CurrentOffer!.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            if (!UpdatePackageCache.IsUsable(candidate, options))
                throw new Exception("card-cached fixture: cache is not usable");
            var install = (Button)window.FindName("UpdateNoticeInstallButton");
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            await FocusInstallAsync(window, install);

            // (1) Enter immediately -> the initially focused cancel button wins.
            _ = window.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var dialog = await WaitForOwnedAsync(window, title, 10, "card-cached: first dialog not shown");
            var state = AssertDialogState(dialog, "Установить", cached: true);
            SaveScreenshot(dialog, screenshotDirectory, "dialog-card-cached.png");
            say("card cached: message=\"" + OneLine(state.Text) + "\"; buttons=[Отмена, Установить] " +
                "(cancel.Left < accept.Left); focus=cancel (Keyboard+Logical); IsDefault(cancel=true,accept=false); " +
                "IsCancel(cancel=true,accept=false)");
            await PressKeyAndWaitClosedAsync(dialog, Key.Enter, window.Dispatcher,
                "card-cached: Enter on the initial focus did not close the dialog");
            await Task.Delay(120);
            await Drain(window.Dispatcher);
            AssertCardUntouched(window, card, markPath, originalMark, coordinator, handler,
                "card-cached after Enter");
            say("card cached/Enter сразу: сработала «Отмена»; карточка «Доступна MIGA 1.4.11», её отметка и экран сохранены; " +
                "окна обновления нет; операция не начата; HTTP пакета=0");

            // (2) A repeated Enter must not accept. Focus returns (or is placed, as after a
            // pointer click) on the card action; Enter re-opens the SAME safe dialog.
            say("card cached: после отмены Keyboard.FocusedElement=" + FocusName(Keyboard.FocusedElement));
            if (!ReferenceEquals(Keyboard.FocusedElement, install))
                await FocusInstallAsync(window, install);
            PostKey(window, Key.Enter);
            var reopened = await WaitForOwnedAsync(window, title, 10, "card-cached: repeated Enter did not reopen the dialog");
            AssertDialogState(reopened, "Установить", cached: true);
            say("card cached/Enter повторно: открылся тот же диалог подтверждения с фокусом и default снова на «Отмена» " +
                "(не на «Установить»); согласие не выдано");
            await PressKeyAndWaitClosedAsync(reopened, Key.Enter, window.Dispatcher,
                "card-cached: Enter on the reopened dialog did not cancel it");
            await Task.Delay(120);
            await Drain(window.Dispatcher);
            AssertCardUntouched(window, card, markPath, originalMark, coordinator, handler,
                "card-cached after repeated Enter");
            say("card cached/Enter повторно→Enter: снова «Отмена»; ни загрузки, ни окна обновления, ни второй операции; " +
                "карточка и отметка прежние");

            // (3) Esc cancels and keeps everything.
            _ = window.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var escDialog = await WaitForOwnedAsync(window, title, 10, "card-cached: Esc dialog not shown");
            AssertDialogState(escDialog, "Установить", cached: true);
            var escClosed = await TryPressKeyAndWaitClosedAsync(escDialog, Key.Escape, 1500);
            if (escClosed)
                say("card cached/Esc: WM_KEYDOWN VK_ESCAPE закрыл диалог как отмена (IsCancel=true)");
            else
            {
                ClickButton(escDialog, "Отмена");
                await WaitUntilAsync(window.Dispatcher, () => !escDialog.IsVisible, 5, "card-cached: Esc fallback click did not close");
                say("card cached/Esc: WM_KEYDOWN VK_ESCAPE в этом off-screen harness не закрыл окно; " +
                    "IsCancel-кнопка «Отмена» нажата программно (физический Esc не проверялся)");
            }
            await Task.Delay(120);
            await Drain(window.Dispatcher);
            AssertCardUntouched(window, card, markPath, originalMark, coordinator, handler,
                "card-cached after Esc");
            say("card cached/Esc: окно закрыто без согласия; карточка, отметка и экран сохранены; HTTP пакета=0, операции нет");

            // (3b) Closing the dialog window is cancel too.
            _ = window.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var closeDialog = await WaitForOwnedAsync(window, title, 10, "card-cached: close dialog not shown");
            AssertDialogState(closeDialog, "Установить", cached: true);
            closeDialog.Close();
            await Task.Delay(120);
            await Drain(window.Dispatcher);
            AssertCardUntouched(window, card, markPath, originalMark, coordinator, handler,
                "card-cached after closing the dialog");
            say("card cached/закрытие окна диалога (Window.Close): отмена без загрузки; карточка, отметка и экран сохранены");

            // (4) Tab (or the same WPF traversal programmatically), Shift+Tab, then Enter on the
            // explicitly focused accept action -> one operation, cache reused, no download.
            await FocusInstallAsync(window, install);
            _ = window.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var acceptDialog = await WaitForOwnedAsync(window, title, 10, "card-cached: Tab dialog not shown");
            var acceptState = AssertDialogState(acceptDialog, "Установить", cached: true);
            // A repeated activation while the confirmation is already open must not open a
            // second prompt (the card's re-entrancy guard).
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (window.OwnedWindows.OfType<Window>().Count(w => w.IsVisible && w.Title == title) != 1)
                throw new Exception("card-cached: a repeated activation opened a second confirmation");
            var tabWorked = await TryKeyToFocusAsync(acceptDialog, Key.Tab, acceptState.Accept);
            if (!tabWorked)
            {
                acceptState.Cancel.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                await Drain(acceptDialog.Dispatcher);
                tabWorked = ReferenceEquals(Keyboard.FocusedElement, acceptState.Accept);
                if (tabWorked)
                    say("card cached/Tab: WM_KEYDOWN VK_TAB не изменил фокус в off-screen harness; " +
                        "переход cancel→accept выполнен WPF TraversalRequest.Next (программно, не физический Tab)");
            }
            else
                say("card cached/Tab: WM_KEYDOWN VK_TAB перевёл фокус с «Отмена» на «Установить»");
            if (!tabWorked || !ReferenceEquals(Keyboard.FocusedElement, acceptState.Accept))
                throw new Exception("card-cached: Tab did not move focus from cancel to accept");
            if (acceptState.Accept.IsDefault || acceptState.Cancel.IsDefault == false)
                throw new Exception("card-cached: IsDefault changed while accept has focus");
            acceptState.Accept.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            await Drain(acceptDialog.Dispatcher);
            var shiftTabWorked = ReferenceEquals(Keyboard.FocusedElement, acceptState.Cancel);
            if (!shiftTabWorked)
                throw new Exception("card-cached: reverse traversal did not return focus from accept to cancel");
            say("card cached/Shift+Tab: WPF TraversalRequest.Previous с «Установить» вернул фокус на «Отмена» " +
                "(программная проверка обратного порядка; физический Shift+Tab не проверялся)");
            acceptState.Cancel.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            await Drain(acceptDialog.Dispatcher);
            if (!ReferenceEquals(Keyboard.FocusedElement, acceptState.Accept))
                throw new Exception("card-cached: forward traversal after Shift+Tab did not focus accept again");
            PostKey(acceptDialog, Key.Enter);
            await WaitUntilAsync(window.Dispatcher, () => !acceptDialog.IsVisible, 5,
                "card-cached: Enter on accept did not close the dialog");
            await WaitUntilAsync(window.Dispatcher, () => window.OwnedWindows.OfType<UpdateWindow>().Any(), 10,
                "card-cached: consent did not open the standard update window");
            var updateWindow = window.OwnedWindows.OfType<UpdateWindow>().Single();
            await WaitUntilAsync(window.Dispatcher, () => updateWindow.ErrorCard.IsVisible, 20,
                "card-cached: cached-install operation did not settle at package identity verification");
            await WaitUntilAsync(window.Dispatcher, () => !coordinator.IsInstallOperationInProgress, 15,
                "card-cached: cached-install operation did not finish");
            if (handler.ArtifactCalls != 0)
                throw new Exception("card-cached: cached install issued an artifact HTTP request: " + handler.ArtifactUris);
            if (card.IsVisible) throw new Exception("card-cached: card stayed visible after consent");
            var errorText = ((TextBlock)updateWindow.FindName("ErrorText")).Text;
            if (!string.Equals(errorText, UpdateTexts.WrongPackage + "\n" + UpdateTexts.VpnUpdateWarning, StringComparison.Ordinal))
                throw new Exception("card-cached: unexpected stop after cached install: " + errorText);
            if (updateWindow.OwnedWindows.OfType<Window>().Count(w => w.IsVisible && w.Title == title) != 0)
                throw new Exception("card-cached: a second confirmation dialog is open");
            if (window.OwnedWindows.OfType<UpdateWindow>().Count() != 1)
                throw new Exception("card-cached: more than one update window was opened");
            say("card cached/Tab+Enter: согласие выдано только явным выбором «Установить»; открыто ровно одно окно " +
                "обновления, одна операция; DownloadAsync(allowNetworkDownload:false) взял проверенный кэш (HTTP пакета=0) и " +
                "остановился на MSI identity фикстуры («" + errorText + "»), установщик не запускался; " +
                "повторное нажатие при открытом диалоге не открыло второй диалог");
            updateWindow.Close();
            await Drain(window.Dispatcher);
            window.Close();
            await Drain(window.Dispatcher);
        }
    }

    // ------------------------------------------------------------------------------------
    // Card path, missing / invalid cache: download text and explicit download action
    // ------------------------------------------------------------------------------------
    private static async Task CardDownloadDialogAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say, string label, bool invalidCache)
    {
        var dir = Path.Combine(workDirectory, label);
        Directory.CreateDirectory(dir);
        using var authority = new DialogAuthority();
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        using (coordinator)
        {
            var window = NewNoticeWindow(model, coordinator);
            window.Show();
            await WaitUntilAsync(window.Dispatcher, () => coordinator.CurrentOffer != null, 20, label + ": no offer");
            var card = (Border)window.FindName("UpdateNoticeCard");
            await WaitUntilAsync(window.Dispatcher, () => card.IsVisible, 15, label + ": card not visible");
            var markPath = options.LastShownPath;
            await WaitUntilAsync(window.Dispatcher, () => File.Exists(markPath), 5, label + ": no first mark");
            var originalMark = File.ReadAllText(markPath);
            var candidate = coordinator.CurrentOffer!.Candidate;
            if (invalidCache)
            {
                var target = UpdatePackageCache.TargetPath(candidate, options);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var wrong = new byte[candidate.Artifact.Size];
                Array.Fill(wrong, (byte)0x5a);
                File.WriteAllBytes(target, wrong);
                if (UpdatePackageCache.IsUsable(candidate, options) ||
                    !UpdatePackageCache.HasExpectedFileSize(candidate, options))
                    throw new Exception(label + ": fixture did not create a same-size wrong-hash cache file");
            }
            var install = (Button)window.FindName("UpdateNoticeInstallButton");
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            _ = window.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var dialog = await WaitForOwnedAsync(window, title, 10, label + ": dialog not shown");
            var state = AssertDialogState(dialog, UpdateTexts.ConfirmAccept, cached: false);
            if (!state.Text.StartsWith("Скачается ", StringComparison.Ordinal) ||
                state.Text.Contains("Пакет уже скачан.", StringComparison.Ordinal))
                throw new Exception(label + ": dialog promised the wrong thing: " + state.Text);
            if (label == "card-missing")
                SaveScreenshot(dialog, screenshotDirectory, "dialog-card-download.png");
            if (handler.ArtifactCalls != 0)
                throw new Exception(label + ": package was requested before consent");
            say("card " + (invalidCache ? "invalid cache (same size, wrong SHA256)" : "missing cache") +
                ": message=\"" + OneLine(state.Text) + "\"; buttons=[Отмена, Скачать и установить]; focus=cancel; " +
                "IsDefault(cancel=true,accept=false); IsCancel(cancel=true,accept=false); HTTP пакета до согласия=0");
            ClickButton(dialog, "Отмена");
            await WaitUntilAsync(window.Dispatcher, () => !dialog.IsVisible, 5, label + ": cancel click did not close");
            await Task.Delay(100);
            await Drain(window.Dispatcher);
            AssertCardUntouched(window, card, markPath, originalMark, coordinator, handler, label + " after cancel");
            say("card " + (invalidCache ? "invalid cache" : "missing cache") +
                "/Отмена: карточка, текст, отметка и экран сохранены; окна обновления и загрузки нет; HTTP пакета=0");
            window.Close();
            await Drain(window.Dispatcher);
        }
    }

    // ------------------------------------------------------------------------------------
    // Card path: consent only for cached install, cache disappears -> second confirmation
    // ------------------------------------------------------------------------------------
    private static async Task CardCacheLostScenarioAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "card-cache-lost");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev8 cache-lost-after-consent fixture bytes");
        using var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        using (coordinator)
        {
            var window = NewNoticeWindow(model, coordinator);
            window.Show();
            await WaitUntilAsync(window.Dispatcher, () => coordinator.CurrentOffer != null, 20, "card-cache-lost: no offer");
            var card = (Border)window.FindName("UpdateNoticeCard");
            await WaitUntilAsync(window.Dispatcher, () => card.IsVisible, 15, "card-cache-lost: card not visible");
            var markPath = options.LastShownPath;
            await WaitUntilAsync(window.Dispatcher, () => File.Exists(markPath), 5, "card-cache-lost: no first mark");
            var originalMark = File.ReadAllText(markPath);
            var candidate = coordinator.CurrentOffer!.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            var install = (Button)window.FindName("UpdateNoticeInstallButton");
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            _ = window.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var dialog = await WaitForOwnedAsync(window, title, 10, "card-cache-lost: first dialog not shown");
            AssertDialogState(dialog, "Установить", cached: true);
            File.Delete(target);
            if (UpdatePackageCache.IsUsable(candidate, options))
                throw new Exception("card-cache-lost: fixture cache still usable after delete");
            ClickButton(dialog, "Установить");
            await WaitUntilAsync(window.Dispatcher, () => !dialog.IsVisible, 5, "card-cache-lost: accept click did not close");
            await WaitUntilAsync(window.Dispatcher, () => window.OwnedWindows.OfType<UpdateWindow>().Any(), 10,
                "card-cache-lost: no UpdateWindow after cached consent");
            var updateWindow = window.OwnedWindows.OfType<UpdateWindow>().Single();
            var second = await WaitForOwnedAsync(updateWindow, title, 15,
                "card-cache-lost: no second confirmation for the lost cache");
            var secondState = AssertDialogState(second, UpdateTexts.ConfirmAccept, cached: false);
            SaveScreenshot(second, screenshotDirectory, "dialog-card-reconfirm-download.png");
            if (handler.ArtifactCalls != 0)
                throw new Exception("card-cache-lost: package was downloaded without the second consent");
            say("card cached→кэш утрачен после согласия «Установить»: показано повторное подтверждение " +
                "\"" + OneLine(secondState.Text) + "\" с [Отмена, Скачать и установить]; фокус/default=Отмена; " +
                "HTTP пакета до нового согласия=0");
            await PressKeyAndWaitClosedAsync(second, Key.Enter, window.Dispatcher,
                "card-cache-lost: Enter on the re-confirmation did not cancel it");
            await WaitUntilAsync(window.Dispatcher, () => !coordinator.IsInstallOperationInProgress, 15,
                "card-cache-lost: operation did not finish after declining the download");
            await Task.Delay(120);
            await Drain(window.Dispatcher);
            if (handler.ArtifactCalls != 0)
                throw new Exception("card-cache-lost: artifact was requested after declining the re-confirmation");
            if (!updateWindow.IsVisible) throw new Exception("card-cache-lost: update window closed on cancel");
            if (updateWindow.ErrorCard.IsVisible) throw new Exception("card-cache-lost: error card shown instead of a clean decline");
            var status = ((TextBlock)updateWindow.FindName("StatusText")).Text;
            if (!string.Equals(status, UpdateTexts.PackageCacheLost, StringComparison.Ordinal))
                throw new Exception("card-cache-lost: unexpected status after decline: " + status);
            if (!updateWindow.InstallButton.IsVisible) throw new Exception("card-cache-lost: install action not restored");
            if (File.ReadAllText(markPath) != originalMark)
                throw new Exception("card-cache-lost: the card's original mark changed");
            say("card cached→cache lost/отказ: Enter (default «Отмена») отменил только загрузку; HTTP пакета=0; " +
                "операция снята; окно «Версия и обновления» осталось открытым с восстановленной кнопкой; " +
                "StatusText=\"" + status + "\"; установка не начиналась");
            updateWindow.Close();
            await Drain(window.Dispatcher);
            window.Close();
            await Drain(window.Dispatcher);
        }
    }

    // ------------------------------------------------------------------------------------
    // Manual path («Версия и обновления»): Enter, repeated Enter, Tab, Shift+Tab, accept,
    // Esc, close, context change while the dialog is open
    // ------------------------------------------------------------------------------------
    private static async Task ManualDownloadScenarioAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "manual-download");
        Directory.CreateDirectory(dir);
        using var authority = new DialogAuthority();
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        using (coordinator)
        {
            var check = await coordinator.CheckAsync(CancellationToken.None);
            if (check.Status != UpdateCheckStatus.UpdateAvailable || coordinator.CurrentOffer == null)
                throw new Exception("manual-download: no verified offer");
            var uw = await ShowUpdateWindowAsync(model, coordinator);
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            var install = (Button)uw.FindName("InstallButton");
            if (!install.IsVisible) throw new Exception("manual-download: install button not visible");
            await FocusInstallAsync(uw, install);
            var originalButton = install.Content;
            var originalDetails = ((Button)uw.FindName("DetailsButton")).IsEnabled;

            // (1) Enter immediately -> cancel; the update window stays open.
            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var d1 = await WaitForOwnedAsync(uw, title, 10, "manual-download: first dialog not shown");
            var s1 = AssertDialogState(d1, UpdateTexts.ConfirmAccept, cached: false);
            SaveScreenshot(d1, screenshotDirectory, "dialog-manual-download.png");
            say("manual download: message=\"" + OneLine(s1.Text) + "\"; buttons=[Отмена, Скачать и установить] " +
                "(cancel.Left < accept.Left); focus=cancel (Keyboard+Logical); IsDefault(cancel=true,accept=false); " +
                "IsCancel(cancel=true,accept=false)");
            await PressKeyAndWaitClosedAsync(d1, Key.Enter, uw.Dispatcher,
                "manual-download: Enter on the initial focus did not close the dialog");
            await Task.Delay(120);
            await Drain(uw.Dispatcher);
            AssertManualIdle(uw, install, coordinator, handler, "manual-download after Enter");
            if (!Equals(install.Content, originalButton) || !install.IsVisible ||
                ((Button)uw.FindName("DetailsButton")).IsEnabled != originalDetails)
                throw new Exception("manual-download: the update action changed after cancelling");
            say("manual/Enter сразу: сработала «Отмена»; окно «Версия и обновления» НЕ закрыто, карточка предложения " +
                "и кнопка обновления сохранены; операция не начата; HTTP пакета=0");

            // (2) Repeated Enter re-opens the same safe dialog; focus is still not the accept.
            say("manual: после отмены Keyboard.FocusedElement=" + FocusName(Keyboard.FocusedElement));
            if (!ReferenceEquals(Keyboard.FocusedElement, install))
                await FocusInstallAsync(uw, install);
            PostKey(uw, Key.Enter);
            var d2 = await WaitForOwnedAsync(uw, title, 10, "manual-download: repeated Enter did not reopen the dialog");
            var s2 = AssertDialogState(d2, UpdateTexts.ConfirmAccept, cached: false);
            // A repeated activation of the update action while the confirmation is already
            // open must not open a second prompt or start an operation.
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (uw.OwnedWindows.OfType<Window>().Count(w => w.IsVisible && w.Title == title) != 1)
                throw new Exception("manual-download: a repeated activation opened a second confirmation");
            say("manual/Enter повторно: открылся тот же безопасный диалог, focus/default снова «Отмена»; согласие не выдано");

            // (3) Tab -> accept; reverse traversal -> cancel; forward again -> accept.
            var tabWorked = await TryKeyToFocusAsync(d2, Key.Tab, s2.Accept);
            if (!tabWorked)
            {
                s2.Cancel.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                await Drain(d2.Dispatcher);
                tabWorked = ReferenceEquals(Keyboard.FocusedElement, s2.Accept);
                if (tabWorked)
                    say("manual/Tab: WM_KEYDOWN VK_TAB не изменил фокус в off-screen harness; " +
                        "переход cancel→accept выполнен WPF TraversalRequest.Next (программно, не физический Tab)");
            }
            else
                say("manual/Tab: WM_KEYDOWN VK_TAB перевёл фокус с «Отмена» на «Скачать и установить»");
            if (!tabWorked || !ReferenceEquals(Keyboard.FocusedElement, s2.Accept))
                throw new Exception("manual-download: Tab did not move focus to accept");
            if (s2.Accept.IsDefault || !s2.Cancel.IsDefault)
                throw new Exception("manual-download: IsDefault changed while accept has focus");
            s2.Accept.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            await Drain(d2.Dispatcher);
            if (!ReferenceEquals(Keyboard.FocusedElement, s2.Cancel))
                throw new Exception("manual-download: reverse traversal did not focus cancel");
            say("manual/Shift+Tab: WPF TraversalRequest.Previous с «Скачать и установить» вернул фокус на «Отмена» " +
                "(программная проверка обратного порядка; физический Shift+Tab не проверялся)");
            s2.Cancel.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            await Drain(d2.Dispatcher);
            if (!ReferenceEquals(Keyboard.FocusedElement, s2.Accept))
                throw new Exception("manual-download: forward traversal did not focus accept again");

            // (4) Enter on the explicitly focused accept -> exactly one download operation.
            var callsBefore = handler.ArtifactCalls;
            PostKey(d2, Key.Enter);
            await WaitUntilAsync(uw.Dispatcher, () => !d2.IsVisible, 5,
                "manual-download: Enter on accept did not close the dialog");
            await WaitUntilAsync(uw.Dispatcher, () => uw.ErrorCard.IsVisible, 25,
                "manual-download: the download operation did not reach its error state");
            await WaitUntilAsync(uw.Dispatcher, () => !coordinator.IsInstallOperationInProgress, 15,
                "manual-download: the operation did not finish");
            if (handler.ArtifactCalls != callsBefore + 1)
                throw new Exception("manual-download: artifact requests expected " + (callsBefore + 1) +
                    ", got " + handler.ArtifactCalls);
            if (!uw.IsVisible) throw new Exception("manual-download: update window closed after consent");
            if (!install.IsVisible || !install.IsEnabled)
                throw new Exception("manual-download: the install action was not restored after the failed download");
            if (uw.OwnedWindows.OfType<Window>().Count(w => w.IsVisible && w.Title == title) != 0)
                throw new Exception("manual-download: a confirmation dialog is still open after the operation");
            var err1 = ((TextBlock)uw.FindName("ErrorText")).Text;
            say("manual/Tab+Enter: согласие выдано только явным выбором «Скачать и установить»; ровно 1 HTTP-запрос пакета " +
                "(до согласия=0), одна операция; фикстурный пакет неверного размера остановлен («" + OneLine(err1) + "»), " +
                "установщик не запускался, окно осталось открытым; повторное нажатие при открытом диалоге не открыло второй диалог");

            // (5) Esc cancels and starts no new operation.
            await FocusInstallAsync(uw, install);
            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var d3 = await WaitForOwnedAsync(uw, title, 10, "manual-download: Esc dialog not shown");
            AssertDialogState(d3, UpdateTexts.ConfirmAccept, cached: false);
            var callsBeforeEsc = handler.ArtifactCalls;
            var escClosed = await TryPressKeyAndWaitClosedAsync(d3, Key.Escape, 1500);
            if (escClosed)
                say("manual/Esc: WM_KEYDOWN VK_ESCAPE закрыл диалог как отмена (IsCancel=true)");
            else
            {
                ClickButton(d3, "Отмена");
                await WaitUntilAsync(uw.Dispatcher, () => !d3.IsVisible, 5, "manual-download: Esc fallback click did not close");
                say("manual/Esc: WM_KEYDOWN VK_ESCAPE в этом off-screen harness не закрыл окно; IsCancel-кнопка «Отмена» " +
                    "нажата программно (физический Esc не проверялся)");
            }
            await Task.Delay(120);
            await Drain(uw.Dispatcher);
            if (handler.ArtifactCalls != callsBeforeEsc)
                throw new Exception("manual-download: Esc started a download");
            if (!uw.IsVisible || coordinator.CurrentOffer is not { } remaining || !remaining.IsFreshAt(DateTimeOffset.UtcNow))
                throw new Exception("manual-download: Esc closed the update window or lost the offer");
            if (coordinator.IsInstallOperationInProgress)
                throw new Exception("manual-download: Esc left an operation in progress");
            say("manual/Esc: загрузка не начата (HTTP пакета без изменений), окно «Версия и обновления» открыто, предложение на месте");

            // (6) Closing the dialog is cancel too.
            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var d4 = await WaitForOwnedAsync(uw, title, 10, "manual-download: close dialog not shown");
            AssertDialogState(d4, UpdateTexts.ConfirmAccept, cached: false);
            d4.Close();
            await Task.Delay(120);
            await Drain(uw.Dispatcher);
            if (handler.ArtifactCalls != callsBeforeEsc || coordinator.IsInstallOperationInProgress || !uw.IsVisible)
                throw new Exception("manual-download: closing the dialog did not behave as cancel");
            say("manual/закрытие окна диалога (Window.Close): отмена без загрузки; окно обновлений открыто");

            // (7) Context changes while the dialog is open: consent is refused.
            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var d5 = await WaitForOwnedAsync(uw, title, 10, "manual-download: context-change dialog not shown");
            var s5 = AssertDialogState(d5, UpdateTexts.ConfirmAccept, cached: false);
            coordinator.SaveSiteSource("https://changed.example.org");
            if (coordinator.CurrentOffer != null) throw new Exception("manual-download: context-change fixture kept the offer");
            ClickButton(d5, UpdateTexts.ConfirmAccept);
            await WaitUntilAsync(uw.Dispatcher, () => !d5.IsVisible, 5, "manual-download: context-change dialog did not close");
            await Task.Delay(200);
            await Drain(uw.Dispatcher);
            var status = ((TextBlock)uw.FindName("StatusText")).Text;
            if (!string.Equals(status, UpdateTexts.OfferChanged, StringComparison.Ordinal))
                throw new Exception("manual-download: stale consent was not refused: StatusText=" + status);
            if (handler.ArtifactCalls != callsBeforeEsc || coordinator.IsInstallOperationInProgress)
                throw new Exception("manual-download: stale consent started a download/operation");
            if (!uw.IsVisible) throw new Exception("manual-download: update window closed after a refused stale consent");
            say("manual/смена контекста при открытом диалоге: после согласия контекст перепроверен, StatusText=\"" +
                status + "\"; HTTP пакета не вырос, операция не начата, окно открыто");
            uw.Close();
            await Drain(uw.Dispatcher);
        }
    }

    // ------------------------------------------------------------------------------------
    // Manual path, cached package
    // ------------------------------------------------------------------------------------
    private static async Task ManualCachedScenarioAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "manual-cached");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev8 manual cached package fixture; not an MSI");
        using var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        using (coordinator)
        {
            var check = await coordinator.CheckAsync(CancellationToken.None);
            if (check.Status != UpdateCheckStatus.UpdateAvailable || coordinator.CurrentOffer == null)
                throw new Exception("manual-cached: no verified offer");
            var candidate = coordinator.CurrentOffer.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            var uw = await ShowUpdateWindowAsync(model, coordinator);
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            var install = (Button)uw.FindName("InstallButton");
            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var dialog = await WaitForOwnedAsync(uw, title, 10, "manual-cached: dialog not shown");
            var state = AssertDialogState(dialog, "Установить", cached: true);
            SaveScreenshot(dialog, screenshotDirectory, "dialog-manual-cached.png");
            say("manual cached: message=\"" + OneLine(state.Text) + "\"; buttons=[Отмена, Установить]; focus=cancel; " +
                "IsDefault(cancel=true,accept=false); IsCancel(cancel=true,accept=false); HTTP пакета до согласия=0");
            ClickButton(dialog, "Установить");
            await WaitUntilAsync(uw.Dispatcher, () => !dialog.IsVisible, 5, "manual-cached: accept click did not close");
            await WaitUntilAsync(uw.Dispatcher, () => uw.ErrorCard.IsVisible, 20,
                "manual-cached: cached-install operation did not settle at package identity verification");
            await WaitUntilAsync(uw.Dispatcher, () => !coordinator.IsInstallOperationInProgress, 15,
                "manual-cached: operation did not finish");
            if (handler.ArtifactCalls != 0)
                throw new Exception("manual-cached: cached install issued an artifact HTTP request: " + handler.ArtifactUris);
            var errorText = ((TextBlock)uw.FindName("ErrorText")).Text;
            if (!string.Equals(errorText, UpdateTexts.WrongPackage + "\n" + UpdateTexts.VpnUpdateWarning, StringComparison.Ordinal))
                throw new Exception("manual-cached: unexpected stop: " + errorText);
            if (!uw.IsVisible) throw new Exception("manual-cached: update window disappeared");
            if (uw.OwnedWindows.OfType<Window>().Count(w => w.IsVisible && w.Title == title) != 0)
                throw new Exception("manual-cached: a second confirmation is open");
            say("manual cached/«Установить»: одна операция; кэш использован без HTTP пакета (ArtifactCalls=0); " +
                "проверка MSI identity остановила фикстуру («" + errorText + "»), установщик не запускался");
            uw.Close();
            await Drain(uw.Dispatcher);
        }
    }

    // ------------------------------------------------------------------------------------
    // Manual path: cached-install consent, cache disappears -> re-confirm, decline -> no HTTP
    // ------------------------------------------------------------------------------------
    private static async Task ManualCacheLostScenarioAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "manual-cache-lost");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev8 manual cache-lost fixture bytes");
        using var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        using (coordinator)
        {
            var check = await coordinator.CheckAsync(CancellationToken.None);
            if (check.Status != UpdateCheckStatus.UpdateAvailable || coordinator.CurrentOffer == null)
                throw new Exception("manual-cache-lost: no verified offer");
            var candidate = coordinator.CurrentOffer.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            var uw = await ShowUpdateWindowAsync(model, coordinator);
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            var install = (Button)uw.FindName("InstallButton");
            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var dialog = await WaitForOwnedAsync(uw, title, 10, "manual-cache-lost: first dialog not shown");
            AssertDialogState(dialog, "Установить", cached: true);
            File.Delete(target);
            ClickButton(dialog, "Установить");
            await WaitUntilAsync(uw.Dispatcher, () => !dialog.IsVisible, 5, "manual-cache-lost: accept click did not close");
            var second = await WaitForOwnedAsync(uw, title, 15,
                "manual-cache-lost: no second confirmation for the lost cache");
            var secondState = AssertDialogState(second, UpdateTexts.ConfirmAccept, cached: false);
            SaveScreenshot(second, screenshotDirectory, "dialog-manual-reconfirm-download.png");
            if (handler.ArtifactCalls != 0)
                throw new Exception("manual-cache-lost: package downloaded without the second consent");
            say("manual cached→кэш утрачен после согласия «Установить»: повторное подтверждение \"" +
                OneLine(secondState.Text) + "\" с [Отмена, Скачать и установить]; focus/default=Отмена; HTTP пакета до согласия=0");
            await PressKeyAndWaitClosedAsync(second, Key.Enter, uw.Dispatcher,
                "manual-cache-lost: Enter on the re-confirmation did not cancel it");
            await WaitUntilAsync(uw.Dispatcher, () => !coordinator.IsInstallOperationInProgress, 15,
                "manual-cache-lost: operation did not finish after declining the download");
            await Task.Delay(120);
            await Drain(uw.Dispatcher);
            if (handler.ArtifactCalls != 0)
                throw new Exception("manual-cache-lost: artifact requested after declining the re-confirmation");
            if (!uw.IsVisible) throw new Exception("manual-cache-lost: update window closed on cancel");
            if (uw.ErrorCard.IsVisible) throw new Exception("manual-cache-lost: an error card appeared instead of a clean decline");
            var status = ((TextBlock)uw.FindName("StatusText")).Text;
            if (!string.Equals(status, UpdateTexts.PackageCacheLost, StringComparison.Ordinal))
                throw new Exception("manual-cache-lost: unexpected status: " + status);
            if (!uw.InstallButton.IsVisible) throw new Exception("manual-cache-lost: install action not restored");
            say("manual cached→cache lost/отказ: Enter (default «Отмена») отменил загрузку; HTTP пакета=0; операция снята; " +
                "окно «Версия и обновления» открыто с восстановленной кнопкой; StatusText=\"" + status + "\"");
            uw.Close();
            await Drain(uw.Dispatcher);
        }
    }

    // ------------------------------------------------------------------------------------
    // Review 9, second consent after cache loss: accepting the re-confirmation performs
    // exactly ONE artifact download (real downloader path, stops at MSI identity).
    // ------------------------------------------------------------------------------------
    private static async Task ManualCacheLostAcceptDownloadsOnceAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "manual-cache-lost-accept");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev9 cache-lost-accept fixture; downloaded exactly once, not an MSI");
        var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority, cachedBytes);
        try
        {
            var check = await coordinator.CheckAsync(CancellationToken.None);
            if (check.Status != UpdateCheckStatus.UpdateAvailable || coordinator.CurrentOffer == null)
                throw new Exception("cache-lost-accept: no verified offer");
            var candidate = coordinator.CurrentOffer!.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            var uw = await ShowUpdateWindowAsync(model, coordinator);
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            var install = (Button)uw.FindName("InstallButton");
            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var first = await WaitForOwnedAsync(uw, title, 10, "cache-lost-accept: first confirmation not shown");
            AssertDialogState(first, "Установить", cached: true);
            File.Delete(target);
            if (UpdatePackageCache.IsUsable(candidate, options))
                throw new Exception("cache-lost-accept: fixture cache is still usable after delete");
            ClickButton(first, "Установить");
            await WaitUntilAsync(uw.Dispatcher, () => !first.IsVisible, 5,
                "cache-lost-accept: cached confirmation did not close");
            var second = await WaitForOwnedAsync(uw, title, 15,
                "cache-lost-accept: second confirmation for the lost cache not shown");
            var secondState = AssertDialogState(second, UpdateTexts.ConfirmAccept, cached: false);
            if (handler.ArtifactCalls != 0)
                throw new Exception("cache-lost-accept: the package was downloaded before the second consent");
            if (uw.OwnedWindows.OfType<Window>().Count(w => w.IsVisible && w.Title == title) != 1)
                throw new Exception("cache-lost-accept: the second confirmation is not the only dialog");
            say("L-1/повторное согласие: после утраты кэша показано второе подтверждение \"" +
                OneLine(secondState.Text) + "\" с [Отмена, Скачать и установить]; focus/default=Отмена; HTTP пакета до согласия=0");

            // Accept the re-confirmation explicitly ("Скачать и установить").
            ClickButton(second, UpdateTexts.ConfirmAccept);
            await WaitUntilAsync(uw.Dispatcher, () => !second.IsVisible, 5,
                "cache-lost-accept: accepting the re-confirmation did not close it");
            await WaitUntilAsync(uw.Dispatcher,
                () => uw.ErrorCard.IsVisible && !coordinator.IsInstallOperationInProgress && !uw.IsInstallFlowActive, 30,
                "cache-lost-accept: the download did not settle at MSI identity verification");
            await Drain(uw.Dispatcher);
            if (handler.ArtifactCalls != 1)
                throw new Exception("cache-lost-accept: expected exactly one artifact download, got " + handler.ArtifactCalls);
            if (uw.OwnedWindows.OfType<Window>().Any(w => w.IsVisible && w.Title == title))
                throw new Exception("cache-lost-accept: a further confirmation dialog is open after the download");
            var errorText = ((TextBlock)uw.FindName("ErrorText")).Text;
            if (!string.Equals(errorText, UpdateTexts.WrongPackage + "\n" + UpdateTexts.VpnUpdateWarning, StringComparison.Ordinal))
                throw new Exception("cache-lost-accept: unexpected stop after the download: " + errorText);
            if (!uw.InstallButton.IsVisible) throw new Exception("cache-lost-accept: install action not restored");
            if (!UpdatePackageCache.IsUsable(candidate, options))
                throw new Exception("cache-lost-accept: the downloaded fixture was not published to the cache");
            say("L-1/повторное согласие→«Скачать и установить»: ровно одна загрузка пакета (ArtifactCalls=1); " +
                "второй/третий диалог не появился, фикстура остановлена MSI identity («" + errorText + "»), " +
                "операция снята, кнопка установки восстановлена; установщик не запускался");
            uw.Close();
            await Drain(uw.Dispatcher);
        }
        finally
        {
            coordinator.Dispose();
            authority.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------
    // Review 9 / L-1: close «Версия и обновления» while the cached-file SHA-256 is running
    // ------------------------------------------------------------------------------------
    private static async Task ManualProbeCloseLifecycleAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "manual-probe-close");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev9 manual probe-close fixture; cached bytes, not an MSI");
        var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        try
        {
            var check = await coordinator.CheckAsync(CancellationToken.None);
            if (check.Status != UpdateCheckStatus.UpdateAvailable || coordinator.CurrentOffer == null)
                throw new Exception("manual-probe-close: no verified offer");
            var candidate = coordinator.CurrentOffer!.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            if (!UpdatePackageCache.HasExpectedFileSize(candidate, options) ||
                !UpdatePackageCache.IsUsable(candidate, options))
                throw new Exception("manual-probe-close: fixture cache is not the exact signed package");

            var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            UpdatePackageCache.IsUsableAsyncOverride = async (c, o, ct) =>
            {
                probeEntered.TrySetResult();
                await releaseProbe.Task.ConfigureAwait(false);
                // The real SHA-256 runs only after the gate is released.
                return UpdatePackageCache.IsUsable(c, o);
            };
            try
            {
                var uw = await ShowUpdateWindowAsync(model, coordinator);
                var title = UpdateTexts.ConfirmTitle("1.4.11");
                var install = (Button)uw.FindName("InstallButton");
                if (!install.IsVisible) throw new Exception("manual-probe-close: install button is not visible");
                install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!uw.IsInstallFlowActive) throw new Exception("manual-probe-close: install flow did not start");
                await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var flow = uw.InstallFlowTask ?? throw new Exception("manual-probe-close: the install task is not tracked");
                var manifestCalls = handler.ManifestCalls;

                // The window is closed while the real path awaits the off-thread SHA-256.
                uw.Close();
                await Drain(uw.Dispatcher);
                if (uw.IsVisible) throw new Exception("manual-probe-close: the window did not close");
                if (!uw.IsWindowClosed) throw new Exception("manual-probe-close: OnClosed did not set the lifecycle flag");
                if (coordinator.IsInstallOperationInProgress)
                    throw new Exception("manual-probe-close: operation started while hashing");
                if (HasVisibleDialog(title))
                    throw new Exception("manual-probe-close: a dialog exists before the hash released");

                releaseProbe.TrySetResult();
                await AwaitTaskWithoutDialogAsync(uw.Dispatcher, flow, 20, "manual-probe-close", title);
                await Drain(uw.Dispatcher);
                if (flow.Status != TaskStatus.RanToCompletion)
                    throw new Exception("manual-probe-close: the stale task did not complete normally: " + flow.Status);
                if (HasVisibleDialog(title))
                    throw new Exception("manual-probe-close: a confirmation dialog was opened for the closed window");
                if (handler.ArtifactCalls != 0)
                    throw new Exception("manual-probe-close: an artifact was requested");
                if (handler.ManifestCalls != manifestCalls)
                    throw new Exception("manual-probe-close: an HTTP request was issued after the close");
                if (coordinator.IsInstallOperationInProgress)
                    throw new Exception("manual-probe-close: an operation is still in progress");
                if (uw.IsInstallFlowActive)
                    throw new Exception("manual-probe-close: installFlowActive stayed set");
                say("L-1 manual/probe: окно «Версия и обновления» закрыто во время SHA-256 файла подписанного размера; " +
                    "после освобождения хеша реальный BeginInstallFlowAsync завершился RanToCompletion без Faulted, " +
                    "диалога, HTTP пакета/манифеста и операции; OnClosed выставил windowClosed (IsLoaded не использован)");
            }
            finally
            {
                UpdatePackageCache.IsUsableAsyncOverride = null;
                releaseProbe.TrySetResult();
            }

            // Reopening must be a completely fresh, working window.
            var reopened = await ShowUpdateWindowAsync(model, coordinator);
            var reopenTitle = UpdateTexts.ConfirmTitle("1.4.11");
            if (!reopened.IsVisible || reopened.IsWindowClosed)
                throw new Exception("manual-probe-close: reopened window is not alive");
            if (!reopened.InstallButton.IsVisible || reopened.InstallButton.Visibility != Visibility.Visible)
                throw new Exception("manual-probe-close: reopened window does not offer the install action");
            if (!((Border)reopened.FindName("AvailableCard")).IsVisible)
                throw new Exception("manual-probe-close: reopened window does not show the offer card");
            _ = reopened.Dispatcher.BeginInvoke(new Action(() =>
                reopened.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var dialog = await WaitForOwnedAsync(reopened, reopenTitle, 10,
                "manual-probe-close: confirmation did not open after reopening");
            AssertDialogState(dialog, "Установить", cached: true);
            ClickButton(dialog, "Отмена");
            await WaitUntilAsync(reopened.Dispatcher, () => !reopened.IsInstallFlowActive, 10,
                "manual-probe-close: reopened install flow did not finish after cancel");
            if (handler.ArtifactCalls != 0 || coordinator.IsInstallOperationInProgress)
                throw new Exception("manual-probe-close: reopening after cancel started a download/operation");
            say("L-1 manual/повторное открытие: новое окно «Версия и обновления» снова показывает предложение и кнопку; " +
                "нажатие открывает безопасный кэшированный диалог, «Отмена» его закрывает без HTTP и операции; " +
                "закрытие старого окна не отравило lifecycle нового");
            reopened.Close();
            await Drain(reopened.Dispatcher);
        }
        finally
        {
            UpdatePackageCache.IsUsableAsyncOverride = null;
            coordinator.Dispose();
            authority.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------
    // Review 9 / L-1 second await: window closed while the downloader re-hashes the cache,
    // the cache is gone -> UPD_CACHE_LOST must not open the re-confirmation on a closed owner
    // ------------------------------------------------------------------------------------
    private static async Task CacheLostCloseLifecycleAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "manual-cache-lost-close");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev9 cache-lost-close fixture bytes; not an MSI");
        var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        try
        {
            var check = await coordinator.CheckAsync(CancellationToken.None);
            if (check.Status != UpdateCheckStatus.UpdateAvailable || coordinator.CurrentOffer == null)
                throw new Exception("cache-lost-close: no verified offer");
            var candidate = coordinator.CurrentOffer!.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);

            var calls = 0;
            var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            UpdatePackageCache.IsUsableAsyncOverride = async (c, o, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    secondEntered.TrySetResult();
                    await releaseSecond.Task.ConfigureAwait(false);
                }
                return UpdatePackageCache.IsUsable(c, o);
            };
            try
            {
                var uw = await ShowUpdateWindowAsync(model, coordinator);
                var title = UpdateTexts.ConfirmTitle("1.4.11");
                var install = (Button)uw.FindName("InstallButton");
                _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
                var dialog = await WaitForOwnedAsync(uw, title, 10, "cache-lost-close: first confirmation not shown");
                AssertDialogState(dialog, "Установить", cached: true);
                ClickButton(dialog, "Установить");
                await Drain(uw.Dispatcher);
                await WaitUntilAsync(uw.Dispatcher, () => secondEntered.Task.IsCompleted, 10,
                    "cache-lost-close: the downloader's cache re-check did not start");
                var flow = uw.InstallFlowTask ?? throw new Exception("cache-lost-close: the install task is not tracked");
                if (handler.ArtifactCalls != 0)
                    throw new Exception("cache-lost-close: an artifact was requested before the cache check finished");

                // The cache disappears while the operation re-hashes it, and the window closes.
                File.Delete(target);
                uw.Close();
                await Drain(uw.Dispatcher);
                if (uw.IsVisible || !uw.IsWindowClosed)
                    throw new Exception("cache-lost-close: the window did not actually close");

                releaseSecond.TrySetResult();
                await AwaitTaskWithoutDialogAsync(uw.Dispatcher, flow, 20, "cache-lost-close", title);
                await Drain(uw.Dispatcher);
                if (flow.Status != TaskStatus.RanToCompletion)
                    throw new Exception("cache-lost-close: the stale task did not complete normally: " + flow.Status);
                if (HasVisibleDialog(title))
                    throw new Exception("cache-lost-close: UPD_CACHE_LOST re-opened a dialog on the closed owner");
                if (handler.ArtifactCalls != 0)
                    throw new Exception("cache-lost-close: an artifact was downloaded after the close");
                if (coordinator.IsInstallOperationInProgress)
                    throw new Exception("cache-lost-close: the operation was not released");
                if (uw.IsInstallFlowActive)
                    throw new Exception("cache-lost-close: installFlowActive stayed set");
                say("L-1 manual/потеря кэша: после согласия «Установить» файл удалён и окно закрыто, пока downloader " +
                    "перепроверял SHA-256; после освобождения UPD_CACHE_LOST завершил задачу RanToCompletion " +
                    "без повторного диалога на закрытом Owner, без Faulted, HTTP пакета и операции");
            }
            finally
            {
                UpdatePackageCache.IsUsableAsyncOverride = null;
                releaseSecond.TrySetResult();
            }
        }
        finally
        {
            coordinator.Dispose();
            authority.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------
    // Review 9 / L-1 card path: close MainWindow while the in-app card's cache probe runs
    // ------------------------------------------------------------------------------------
    private static async Task CardProbeCloseLifecycleAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "card-probe-close");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev9 card probe-close fixture; cached bytes, not an MSI");
        var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        var unhandled = new List<Exception>();
        DispatcherUnhandledExceptionEventHandler hook = (_, args) =>
        {
            unhandled.Add(args.Exception);
            args.Handled = true;
        };
        Application.Current.DispatcherUnhandledException += hook;
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var window = NewNoticeWindow(model, coordinator);
            window.Show();
            await WaitUntilAsync(window.Dispatcher, () => coordinator.CurrentOffer != null, 20,
                "card-probe-close: no offer");
            var card = (Border)window.FindName("UpdateNoticeCard");
            await WaitUntilAsync(window.Dispatcher, () => card.IsVisible, 15,
                "card-probe-close: card not visible");
            var candidate = coordinator.CurrentOffer!.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            if (!UpdatePackageCache.HasExpectedFileSize(candidate, options) ||
                !UpdatePackageCache.IsUsable(candidate, options))
                throw new Exception("card-probe-close: fixture cache is not the exact signed package");
            UpdatePackageCache.IsUsableAsyncOverride = async (c, o, ct) =>
            {
                probeEntered.TrySetResult();
                await releaseProbe.Task.ConfigureAwait(false);
                return UpdatePackageCache.IsUsable(c, o);
            };
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            var install = (Button)window.FindName("UpdateNoticeInstallButton");
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!window.UpdateNoticePromptActive)
                throw new Exception("card-probe-close: the card install flow did not start");
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var manifestCalls = handler.ManifestCalls;

            window.Close();
            await Drain(window.Dispatcher);
            if (window.IsVisible)
                throw new Exception("card-probe-close: MainWindow did not close");
            if (!window.UpdateCardClosed)
                throw new Exception("card-probe-close: the Closed handler did not set the card lifecycle flag");
            if (coordinator.IsInstallOperationInProgress)
                throw new Exception("card-probe-close: operation started while hashing");

            releaseProbe.TrySetResult();
            await WaitUntilAsync(Application.Current.Dispatcher, () => !window.UpdateNoticePromptActive, 10,
                "card-probe-close: the async-void card flow did not finish after the window closed");
            await Drain(Application.Current.Dispatcher);
            if (unhandled.Count > 0)
                throw new Exception("card-probe-close: unhandled exception from the stale card continuation: " +
                                    unhandled[0]);
            if (HasVisibleDialog(title))
                throw new Exception("card-probe-close: a confirmation dialog was opened for the closed MainWindow");
            if (window.OwnedWindows.OfType<UpdateWindow>().Any())
                throw new Exception("card-probe-close: a standard update window was opened for the closed MainWindow");
            if (handler.ArtifactCalls != 0)
                throw new Exception("card-probe-close: an artifact was requested");
            if (handler.ManifestCalls != manifestCalls)
                throw new Exception("card-probe-close: an HTTP request was issued after the close");
            if (coordinator.IsInstallOperationInProgress)
                throw new Exception("card-probe-close: an operation is still in progress");
            say("L-1 card/probe: MainWindow закрыт во время SHA-256 кэша, запущенного «Установить» на карточке; " +
                "после освобождения хеша async-void продолжение завершилось без unhandled-исключения, диалога, " +
                "окна обновления, HTTP пакета и операции; Closed выставил _updateCardClosed");
        }
        finally
        {
            Application.Current.DispatcherUnhandledException -= hook;
            UpdatePackageCache.IsUsableAsyncOverride = null;
            releaseProbe.TrySetResult();
            coordinator.Dispose();
            authority.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------
    // Review 9 / L-1: a close cancelled by the installing guard must NOT set the closed flag.
    // ------------------------------------------------------------------------------------
    private static async Task CancelledCloseKeepsLifetimeAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "cancelled-close-installing");
        Directory.CreateDirectory(dir);
        var authority = new DialogAuthority();
        var (_, coordinator, _) = CreateCoordinator(dir, authority);
        try
        {
            var uw = await ShowUpdateWindowAsync(model, coordinator);
            var installingField = typeof(UpdateWindow).GetField("installing",
                BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("cancelled-close: installing field not found");
            installingField.SetValue(uw, true);
            if (!uw.IsInstalling) throw new Exception("cancelled-close: the installing guard did not engage");
            uw.Close();
            await Drain(uw.Dispatcher);
            if (!uw.IsVisible || uw.IsWindowClosed)
                throw new Exception("cancelled-close: a close cancelled by the installing guard ended the lifetime");
            if (uw.IsInstallFlowActive)
                throw new Exception("cancelled-close: the installing guard did not cancel the close");
            // The window is still alive: the installing protection only cancelled this Close().
            installingField.SetValue(uw, false);
            uw.Close();
            await Drain(uw.Dispatcher);
            if (uw.IsVisible || !uw.IsWindowClosed)
                throw new Exception("cancelled-close: the real close did not set the lifecycle flag");
            say("L-1/отменённое закрытие: при installing=true Close() отменён защитой установки — окно осталось открытым, " +
                "windowClosed=false (OnClosed не вызван); после снятия installing реальное закрытие выставило windowClosed=true");
        }
        finally
        {
            coordinator.Dispose();
            authority.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------
    // Review 9 / R-1: competing «Повторить обновление» while «Обновить» hashes the cache
    // ------------------------------------------------------------------------------------
    private static async Task RetryDuringProbeRefusedAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "retry-during-probe");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev9 retry-during-probe fixture; not an MSI");
        var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        try
        {
            var check = await coordinator.CheckAsync(CancellationToken.None);
            if (check.Status != UpdateCheckStatus.UpdateAvailable || coordinator.CurrentOffer == null)
                throw new Exception("retry-during-probe: no verified offer");
            var candidate = coordinator.CurrentOffer!.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            var uw = await ShowUpdateWindowAsync(model, coordinator);
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            var install = (Button)uw.FindName("InstallButton");
            var retry = (Button)uw.FindName("RetryButton");

            // Prepare the retained failure state: the cached fixture install stops at MSI
            // identity, which restores both «Обновить до 1.4.11» and «Повторить обновление».
            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var dialog = await WaitForOwnedAsync(uw, title, 10, "retry-during-probe: cached confirmation not shown");
            AssertDialogState(dialog, "Установить", cached: true);
            ClickButton(dialog, "Установить");
            await WaitUntilAsync(uw.Dispatcher,
                () => uw.ErrorCard.IsVisible && !coordinator.IsInstallOperationInProgress && !uw.IsInstallFlowActive, 25,
                "retry-during-probe: the cached fixture install did not fail at MSI identity");
            await Drain(uw.Dispatcher);
            if (!retry.IsVisible) throw new Exception("retry-during-probe: RetryButton is not visible after the failure");
            if (!install.IsVisible) throw new Exception("retry-during-probe: InstallButton is not visible after the failure");
            var errorBefore = ((TextBlock)uw.FindName("ErrorText")).Text;
            if (errorBefore != UpdateTexts.WrongPackage + "\n" + UpdateTexts.VpnUpdateWarning)
                throw new Exception("retry-during-probe: unexpected failure state: " + errorBefore);
            var manifestCalls = handler.ManifestCalls;

            // Gate the next cache probe (the one started by «Обновить до 1.4.11»).
            var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            UpdatePackageCache.IsUsableAsyncOverride = async (c, o, ct) =>
            {
                probeEntered.TrySetResult();
                await releaseProbe.Task.ConfigureAwait(false);
                return UpdatePackageCache.IsUsable(c, o);
            };
            try
            {
                install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!uw.IsInstallFlowActive) throw new Exception("retry-during-probe: install flow did not start");
                await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // R-1: a competing «Повторить обновление» while the install flow is hashing.
                retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(120);
                await Drain(uw.Dispatcher);
                if (coordinator.IsInstallOperationInProgress)
                    throw new Exception("R-1: retry during the cache probe took the install operation");
                if (!uw.ErrorCard.IsVisible)
                    throw new Exception("R-1: retry during the cache probe cleared the error card");
                if (!retry.IsEnabled)
                    throw new Exception("R-1: retry during the cache probe changed the retry button");
                if (handler.ManifestCalls != manifestCalls)
                    throw new Exception("R-1: retry during the cache probe issued a manifest request");
                if (HasVisibleDialog(title))
                    throw new Exception("R-1: retry during the cache probe opened a dialog");

                releaseProbe.TrySetResult();
                var one = await WaitForOwnedAsync(uw, title, 10,
                    "retry-during-probe: the original flow's confirmation was not shown");
                AssertDialogState(one, "Установить", cached: true);
                if (uw.OwnedWindows.OfType<Window>().Count(w => w.IsVisible && w.Title == title) != 1)
                    throw new Exception("retry-during-probe: more than one confirmation dialog is open");
                if (handler.ManifestCalls != manifestCalls || handler.ArtifactCalls != 0)
                    throw new Exception("retry-during-probe: a competing retry issued HTTP requests");
                say("R-1: «Повторить обновление» во время SHA-256 кэша, запущенного кнопкой установки, отклонён: " +
                    "installFlowActive/операция не захвачены, карточка ошибки и RetryButton не изменены, HTTP и диалога нет; " +
                    "после освобождения хеша продолжается ровно один исходный диалог");
                ClickButton(one, "Отмена");
                await WaitUntilAsync(uw.Dispatcher, () => !uw.IsInstallFlowActive, 10,
                    "retry-during-probe: the install flow did not finish after cancelling");
                if (coordinator.IsInstallOperationInProgress || handler.ArtifactCalls != 0)
                    throw new Exception("retry-during-probe: cancel started an operation/download");
                say("R-1/после отмены: исходный поток завершён, операция не начата, HTTP пакета=0");
            }
            finally
            {
                UpdatePackageCache.IsUsableAsyncOverride = null;
                releaseProbe.TrySetResult();
            }
            uw.Close();
            await Drain(uw.Dispatcher);
        }
        finally
        {
            coordinator.Dispose();
            authority.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------
    // Review 9 / R-1: context changed while the retry awaited its manifest re-check
    // ------------------------------------------------------------------------------------
    private static async Task RetryContextChangeRefusedAsync(string workDirectory, string screenshotDirectory,
        MainViewModel model, Action<string> say)
    {
        var dir = Path.Combine(workDirectory, "retry-context-change");
        Directory.CreateDirectory(dir);
        var cachedBytes = Encoding.UTF8.GetBytes("MIGA-22 dev9 retry-context-change fixture; not an MSI");
        var authority = new DialogAuthority(cachedBytes);
        var (options, coordinator, handler) = CreateCoordinator(dir, authority);
        try
        {
            var check = await coordinator.CheckAsync(CancellationToken.None);
            if (check.Status != UpdateCheckStatus.UpdateAvailable || coordinator.CurrentOffer == null)
                throw new Exception("retry-context-change: no verified offer");
            var candidate = coordinator.CurrentOffer!.Candidate;
            var target = UpdatePackageCache.TargetPath(candidate, options);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, cachedBytes);
            var uw = await ShowUpdateWindowAsync(model, coordinator);
            var title = UpdateTexts.ConfirmTitle("1.4.11");
            var install = (Button)uw.FindName("InstallButton");
            var retry = (Button)uw.FindName("RetryButton");

            _ = uw.Dispatcher.BeginInvoke(new Action(() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            var dialog = await WaitForOwnedAsync(uw, title, 10, "retry-context-change: cached confirmation not shown");
            AssertDialogState(dialog, "Установить", cached: true);
            ClickButton(dialog, "Установить");
            await WaitUntilAsync(uw.Dispatcher,
                () => uw.ErrorCard.IsVisible && !coordinator.IsInstallOperationInProgress && !uw.IsInstallFlowActive, 25,
                "retry-context-change: the cached fixture install did not fail at MSI identity");
            await Drain(uw.Dispatcher);
            var manifestCalls = handler.ManifestCalls;

            // The source changes while the retry is awaiting its manifest re-check (the check
            // itself still finishes as UpdateAvailable for the old source).
            Action<UpdateCheckResult> changeSource = result =>
            {
                if (result.Status == UpdateCheckStatus.UpdateAvailable)
                    coordinator.SaveSiteSource("https://changed.example.net");
            };
            coordinator.CheckFinished += changeSource;
            try
            {
                retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(uw.Dispatcher,
                    () => !uw.IsInstallFlowActive && !coordinator.IsInstallOperationInProgress, 15,
                    "retry-context-change: the retry flow did not stop after the context changed");
                if (coordinator.CurrentOffer != null)
                    throw new Exception("retry-context-change: fixture did not withdraw the offer");
                var errorText = ((TextBlock)uw.FindName("ErrorText")).Text;
                if (!string.Equals(errorText, UpdateTexts.OfferChanged, StringComparison.Ordinal))
                    throw new Exception("retry-context-change: the stale retry consent was not refused: " + errorText);
                if (handler.ArtifactCalls != 0)
                    throw new Exception("retry-context-change: the stale retry downloaded the package");
                if (handler.ManifestCalls != manifestCalls + 1)
                    throw new Exception("retry-context-change: expected exactly one manifest re-check, got " +
                                        (handler.ManifestCalls - manifestCalls));
                if (HasVisibleDialog(title))
                    throw new Exception("retry-context-change: a dialog is open");
                say("R-1/контекст после await: источник изменён в CheckFinished во время повторной проверки манифеста; " +
                    "после await retry перепроверил контекст и отказался: ErrorText=\"" + OneLine(errorText) + "\", " +
                    "HTTP пакета=0, операция снята, диалога нет");
            }
            finally
            {
                coordinator.CheckFinished -= changeSource;
            }
            uw.Close();
            await Drain(uw.Dispatcher);
        }
        finally
        {
            coordinator.Dispose();
            authority.Dispose();
        }
    }

    private static bool HasVisibleDialog(string title) =>
        Application.Current.Windows.OfType<Window>()
            .Any(w => w.IsVisible && string.Equals(w.Title, title, StringComparison.Ordinal));

    private static async Task RetryCheckCancellationAsync(string workDirectory, MainViewModel model,
        Action<string> say, bool changePreference, bool expireAttempt = false)
    {
        var scenario = expireAttempt ? "expired-marker" : changePreference ? "github" : "button";
        using var authority = new DialogAuthority();
        var options = NewOptions(Path.Combine(workDirectory, "retry-check-cancel-" + scenario), authority);
        var marker = new UpdateMarker
        {
            From = "1.4.9",
            To = "1.4.11",
            // The newly checked offer carries a different package and needs explicit consent.
            PackageSha256 = new string('f', 64),
            InstallerExitCode = 1602,
            Outcome = UpdateOutcomes.Cancelled
        };
        UpdateMarkerStore.Write(options, marker);
        using var site = new HeldManifestHandler(authority.Manifest);
        using var github = new HeldManifestHandler(authority.Manifest, serveGitHubCatalog: true);
        var store = new FileUpdateStateStore(options, hardenAcl: false, useDpapi: false, useRegistry: false);
        using var coordinator = new UpdateCoordinator(options, store, site,
            new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
            new UpdateLastCheckStore(Path.Combine(options.UpdatesRoot, "last-check.json")), gitHubHandler: github);
        var window = await ShowUpdateWindowAsync(model, coordinator);
        try
        {
            var retry = (Button)window.FindName("RetryButton");
            var openLog = (Button)window.FindName("OpenLogButton");
            var cancel = (Button)window.FindName("CancelDownloadButton");
            var install = (Button)window.FindName("InstallButton");
            var check = (Button)window.FindName("CheckButton");
            var preference = (CheckBox)window.FindName("GitHubPreference");
            var error = (TextBlock)window.FindName("ErrorText");
            var status = (TextBlock)window.FindName("StatusText");
            var originalError = error.Text;
            if (!window.ErrorCard.IsVisible || !retry.IsVisible || !openLog.IsVisible)
                throw new Exception(scenario + ": missing retained attempt before retry");

            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var timeout = TimeSpan.FromSeconds(5);
            await site.Entered[0].Task.WaitAsync(timeout);
            if (!cancel.IsVisible || retry.IsVisible || openLog.IsVisible || install.IsVisible || check.IsEnabled)
                throw new Exception(scenario + ": retry check did not own the commands");

            if (expireAttempt)
            {
                marker.StartedAt = DateTimeOffset.UtcNow.AddDays(-8);
                UpdateMarkerStore.Write(options, marker);
            }
            if (changePreference)
            {
                preference.IsChecked = true;
                preference.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else
            {
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            site.Release[0].TrySetResult();
            await WaitUntilAsync(window.Dispatcher,
                () => !window.IsInstallFlowActive && !coordinator.IsInstallOperationInProgress, 10,
                scenario + ": cancelled retry did not release the install operation");
            await Drain(window.Dispatcher);
            if (!window.IsVisible || coordinator.CheckGate.IsBusy || !check.IsEnabled || install.IsVisible ||
                cancel.IsVisible || coordinator.CurrentOffer != null || status.Text != UpdateTexts.RetryCancelled)
                throw new Exception(scenario + ": cancel left stale offer or operation state");

            if (expireAttempt)
            {
                if (window.ErrorCard.IsVisible || retry.IsVisible || openLog.IsVisible)
                    throw new Exception(scenario + ": expired attempt was restored");
                say("MIGA-57 R15: просроченная попытка после смены GitHub не восстановлена");
                return;
            }

            if (!window.ErrorCard.IsVisible || !retry.IsVisible || !retry.IsEnabled || !openLog.IsVisible ||
                !openLog.IsEnabled || error.Text != originalError)
                throw new Exception(scenario + ": cancel did not restore retry and journal in the same window");

            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var manifestHandler = changePreference ? github : site;
            if (changePreference)
            {
                await github.Entered[0].Task.WaitAsync(timeout);
                github.Release[0].TrySetResult();
            }
            await manifestHandler.Entered[1].Task.WaitAsync(timeout);
            if (install.IsVisible || coordinator.CurrentOffer != null)
                throw new Exception(scenario + ": retry restored an offer before the new manifest was verified");
            manifestHandler.Release[1].TrySetResult();
            await WaitUntilAsync(window.Dispatcher,
                () => !window.IsInstallFlowActive && !coordinator.IsInstallOperationInProgress, 10,
                scenario + ": fresh retry did not release the install operation");
            var source = changePreference ? UpdateDeliverySource.GitHub : UpdateDeliverySource.Site;
            if (coordinator.CurrentOffer?.Candidate.FoundAt != source || !install.IsVisible || !install.IsEnabled ||
                window.ErrorCard.IsVisible || HasVisibleDialog(UpdateTexts.ConfirmTitle("1.4.11")) ||
                manifestHandler.Entered[2].Task.IsCompleted || (changePreference && site.Entered[1].Task.IsCompleted))
                throw new Exception(scenario + ": fresh retry did not leave the checked offer for explicit consent");
            say("MIGA-57 R15 " + scenario + ": отмена вернула повтор и журнал, свежая проверка показала новое предложение");
        }
        finally
        {
            window.Close();
            foreach (var release in site.Release.Concat(github.Release)) release.TrySetResult();
        }
    }

    private static async Task RetryCheckResultDisplayedOnceAsync(string workDirectory, MainViewModel model,
        Action<string> say, HttpStatusCode manifestStatus, string message, string checkLabel, bool blockHistoryWrite)
    {
        var scenario = $"retry-manifest-{(int)manifestStatus}";
        if (blockHistoryWrite) scenario += "-history-write-failed";
        using var authority = new DialogAuthority();
        var options = NewOptions(Path.Combine(workDirectory, scenario), authority);
        UpdateMarkerStore.Write(options, new UpdateMarker
        {
            From = "1.4.9",
            To = "1.4.11",
            PackageSha256 = new string('f', 64),
            InstallerExitCode = 1602,
            Outcome = UpdateOutcomes.Cancelled
        });
        using var handler = new CountingHandler(authority.Manifest, firstManifestStatus: manifestStatus);
        var store = new FileUpdateStateStore(options, hardenAcl: false, useDpapi: false, useRegistry: false);
        var history = new UpdateLastCheckStore(options.LastCheckPath);
        using var coordinator = new UpdateCoordinator(options, store, handler,
            new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), history);
        var persistedHistory = new UpdateLastCheckStore(options.LastCheckPath);
        var temporaryHistoryPath = options.LastCheckPath + ".tmp";
        if (blockHistoryWrite)
        {
            var source = coordinator.CurrentSource;
            history.Record(new UpdateLastCheck(DateTimeOffset.UtcNow.AddDays(-1), UpdateLastCheck.OutcomeUpToDate,
                null, coordinator.Installed.ReleaseVersion, source.Origin, source.Channel,
                PreferGitHub: source.PreferGitHub));
            if (persistedHistory.Read()?.Outcome != UpdateLastCheck.OutcomeUpToDate)
                throw new Exception(scenario + ": failed to seed the previous on-disk check");
            Directory.CreateDirectory(temporaryHistoryPath);
        }
        var window = await ShowUpdateWindowAsync(model, coordinator);
        try
        {
            var retry = (Button)window.FindName("RetryButton");
            var check = (Button)window.FindName("CheckButton");
            var install = (Button)window.FindName("InstallButton");
            var cancel = (Button)window.FindName("CancelDownloadButton");
            var result = (TextBlock)window.FindName("LastResultText");
            var error = (TextBlock)window.FindName("ErrorText");
            var status = (TextBlock)window.FindName("StatusText");
            if (!retry.IsVisible || !retry.IsEnabled)
                throw new Exception(scenario + ": missing retained retry action");

            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(window.Dispatcher,
                () => !window.IsInstallFlowActive && !coordinator.IsInstallOperationInProgress, 10,
                scenario + ": retry did not release the install operation");
            var messageLines = result.Text.Split('\n').Count(line => line == message);
            if (!result.IsVisible || messageLines != 1 || window.ErrorCard.IsVisible || error.Text != "" ||
                status.Text != "" || !check.IsVisible || !check.IsEnabled || !Equals(check.Content, checkLabel) ||
                cancel.IsVisible || install.IsVisible || coordinator.CurrentOffer != null ||
                handler.ManifestCalls != 1 || handler.ArtifactCalls != 0)
                throw new Exception(scenario + ": expected one result in the source block and an enabled check");

            if (blockHistoryWrite)
            {
                if (persistedHistory.Read()?.Outcome != UpdateLastCheck.OutcomeUpToDate)
                    throw new Exception(scenario + ": the blocked write changed the on-disk check");

                coordinator.SaveSiteSource("https://other-updates.example");
                if (coordinator.LastCheck != null)
                    throw new Exception(scenario + ": a different source received the unsaved result");
                coordinator.SaveOfficialSource();

                var preference = (CheckBox)window.FindName("GitHubPreference");
                var checkedAt = (TextBlock)window.FindName("CheckedText");
                preference.IsChecked = true;
                preference.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (checkedAt.Text != "" || result.Text != UpdateTexts.SourceCheckNotRun ||
                    !Equals(check.Content, UpdateTexts.CheckNowButton))
                    throw new Exception(scenario + ": changed source policy must hide the previous check result");
                preference.IsChecked = false;
                preference.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!result.Text.Split('\n').Contains(message) || !Equals(check.Content, checkLabel))
                    throw new Exception(scenario + ": returning to the original source policy lost the check result");

                Directory.Delete(temporaryHistoryPath);
            }

            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(window.Dispatcher, () => check.IsEnabled && install.IsVisible, 10,
                scenario + ": fresh check did not recover the update offer");
            if (coordinator.CurrentOffer?.Candidate.Windows.ProductVersion != "1.4.11" ||
                window.ErrorCard.IsVisible || !install.IsEnabled || handler.ManifestCalls != 2 || handler.ArtifactCalls != 0)
                throw new Exception(scenario + ": fresh check did not recover the offer for explicit consent");
            var saved = persistedHistory.Read();
            if (saved?.Outcome != UpdateLastCheck.OutcomeAvailable || coordinator.LastCheck != saved ||
                !result.Text.Split('\n').Contains(UpdateTexts.Available("1.4.11")) ||
                !Equals(check.Content, UpdateTexts.CheckNowButton))
                throw new Exception(scenario + ": the fresh check result did not replace the previous error");
            say($"MIGA-57 R16 {scenario}: один результат в блоке источника, повторная проверка доступна");
        }
        finally
        {
            window.Close();
            if (blockHistoryWrite && Directory.Exists(temporaryHistoryPath)) Directory.Delete(temporaryHistoryPath);
        }
    }

    /// <summary>
    /// Waits for the stale install-flow Task while pumping the dispatcher. An unexpected
    /// confirmation dialog is closed and reported as a failure; a Faulted task rethrows.
    /// </summary>
    private static async Task AwaitTaskWithoutDialogAsync(Dispatcher dispatcher, Task task, double seconds,
        string what, string dialogTitle)
    {
        Window? unexpected = null;
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!task.IsCompleted)
        {
            unexpected ??= Application.Current.Windows.OfType<Window>()
                .FirstOrDefault(w => w.IsVisible && string.Equals(w.Title, dialogTitle, StringComparison.Ordinal));
            if (unexpected != null) break;
            if (DateTime.UtcNow > deadline)
                throw new Exception("timeout: " + what + " task=" + task.Status);
            await Task.Delay(25);
            await Drain(dispatcher);
        }
        if (unexpected != null)
        {
            try { unexpected.Close(); } catch { }
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            throw new Exception(what + ": a confirmation dialog was opened for the closed window");
        }
        await task;
        if (task.Status != TaskStatus.RanToCompletion)
            throw new Exception(what + ": task status " + task.Status);
    }

    // ------------------------------------------------------------------------------------
    // Fixtures and helpers
    // ------------------------------------------------------------------------------------
    private static UpdateOptions NewOptions(string directory, DialogAuthority authority) => new()
    {
        Channel = "qa",
        TrustKeyringJson = authority.Keyring,
        UpdatesRoot = Path.Combine(directory, "updates"),
        BackupRoot = Path.Combine(directory, "backup"),
        RecoveryRoot = Path.Combine(directory, "recovery"),
        InstallDirectory = Path.Combine(directory, "install"),
        InstalledVersionOverride = "1.4.9",
        HardenDownloadStaging = false,
        PendingRebootOverride = false,
        AllowNonStandardHttpsPort = false,
        LastShownPath = Path.Combine(directory, "user", "update-notification", "last-shown.json")
    };

    private static (UpdateOptions Options, UpdateCoordinator Coordinator, CountingHandler Handler) CreateCoordinator(
        string directory, DialogAuthority authority, byte[]? artifactBytes = null)
    {
        var options = NewOptions(directory, authority);
        var handler = new CountingHandler(authority.Manifest, artifactBytes);
        var store = new FileUpdateStateStore(options, hardenAcl: false, useDpapi: false, useRegistry: false);
        var coordinator = new UpdateCoordinator(options, store, handler, new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
            new UpdateLastCheckStore(Path.Combine(options.UpdatesRoot, "last-check.json")));
        return (options, coordinator, handler);
    }

    private static MainWindow NewNoticeWindow(MainViewModel model, UpdateCoordinator coordinator) =>
        new(model, new NotificationCenter(), DispatchProxy.Create<IDialogService, TestDialogs>(), null, coordinator)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -12000,
            Top = -12000,
            Width = 1000,
            Height = 570
        };

    private static Window NewOwnerWindow(string title) => new()
    {
        Title = title,
        Width = 460,
        Height = 260,
        ShowActivated = false,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -12000,
        Top = -12000
    };

    private static async Task<UpdateWindow> ShowUpdateWindowAsync(MainViewModel model, UpdateCoordinator coordinator)
    {
        var window = new UpdateWindow(coordinator, model)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -12000,
            Top = -12000
        };
        window.Show();
        await Drain(window.Dispatcher);
        return window;
    }

    private static async Task FocusInstallAsync(Window window, Button install)
    {
        // A real Tab/click puts focus on the action before it is activated; use the same
        // starting point programmatically. This is still WPF input, not SendInput.
        window.Activate();
        await Drain(window.Dispatcher);
        install.Focus();
        Keyboard.Focus(install);
        await Drain(window.Dispatcher);
    }

    private static void AssertCardUntouched(Window window, Border card, string markPath, string originalMark,
        UpdateCoordinator coordinator, CountingHandler handler, string what)
    {
        if (!window.IsVisible) throw new Exception(what + ": MainWindow was closed");
        if (!card.IsVisible) throw new Exception(what + ": the update card is not visible");
        if (!Equals(((Button)window.FindName("UpdateNoticeInstallButton")).Content, "Установить"))
            throw new Exception(what + ": the card action label changed");
        if (((TextBlock)window.FindName("UpdateNoticeText")).Text != "Доступна MIGA 1.4.11")
            throw new Exception(what + ": the card text changed");
        if (File.ReadAllText(markPath) != originalMark)
            throw new Exception(what + ": the last-shown mark changed");
        if (window.OwnedWindows.OfType<UpdateWindow>().Any())
            throw new Exception(what + ": the standard update window was opened");
        if (coordinator.IsInstallOperationInProgress) throw new Exception(what + ": an operation is in progress");
        if (handler.ArtifactCalls != 0) throw new Exception(what + ": an artifact was requested");
        if (window.OwnedWindows.OfType<Window>().Any(w => w.IsVisible && w.Title.StartsWith("Обновить MIGA до ", StringComparison.Ordinal)))
            throw new Exception(what + ": a confirmation dialog is still open");
    }

    private static void AssertManualIdle(UpdateWindow window, Button install, UpdateCoordinator coordinator,
        CountingHandler handler, string what)
    {
        if (!window.IsVisible) throw new Exception(what + ": the update window was closed");
        if (!install.IsVisible || !install.IsEnabled) throw new Exception(what + ": the install action is not available");
        if (!((Border)window.FindName("AvailableCard")).IsVisible)
            throw new Exception(what + ": the offer card disappeared");
        if (coordinator.IsInstallOperationInProgress) throw new Exception(what + ": an operation is in progress");
        if (handler.ArtifactCalls != 0) throw new Exception(what + ": an artifact was requested");
        if (((TextBlock)window.FindName("ErrorText")).Text is { Length: > 0 } &&
            window.ErrorCard.IsVisible)
            throw new Exception(what + ": an error card appeared after cancel");
    }

    private static DialogState AssertDialogState(Window dialog, string expectedAccept, bool cached) =>
        ReadDialogState(dialog, expectedAccept, cached);

    private static DialogState ReadDialogState(Window dialog, string expectedAccept, bool cached)
    {
        var buttons = DialogButtons(dialog);
        if (buttons.Count != 2) throw new Exception("dialog buttons: " + Contents(buttons));
        var cancel = buttons.SingleOrDefault(b => Equals(b.Content, "Отмена"))
            ?? throw new Exception("dialog has no «Отмена»: " + Contents(buttons));
        var accept = buttons.SingleOrDefault(b => Equals(b.Content, expectedAccept))
            ?? throw new Exception("dialog has no «" + expectedAccept + "»: " + Contents(buttons));
        if (!ReferenceEquals(buttons[0], cancel) || !ReferenceEquals(buttons[1], accept))
            throw new Exception("dialog button order is " + Contents(buttons) + ", expected Отмена | " + expectedAccept);
        if (!cancel.IsDefault || !cancel.IsCancel)
            throw new Exception("cancel must be IsDefault=true and IsCancel=true");
        if (accept.IsDefault || accept.IsCancel)
            throw new Exception("accept must not be IsDefault/IsCancel");
        dialog.UpdateLayout();
        var cancelX = cancel.TranslatePoint(new Point(0, 0), dialog).X;
        var acceptX = accept.TranslatePoint(new Point(0, 0), dialog).X;
        if (!(cancelX < acceptX))
            throw new Exception($"dialog geometry: cancel.X={cancelX:F1} is not left of accept.X={acceptX:F1}");
        var text = MessageText(dialog);
        if (cached)
        {
            if (!text.StartsWith("Пакет уже скачан.\n", StringComparison.Ordinal) ||
                text.Contains("Скачается ", StringComparison.Ordinal))
                throw new Exception("cached confirmation has the wrong text: " + OneLine(text));
            if (!text.Contains("MIGA закроется на 1–2 минуты.\n", StringComparison.Ordinal) ||
                !text.Contains("Настройки, приглашения и маршруты сохранятся.", StringComparison.Ordinal))
                throw new Exception("cached confirmation lost its warnings: " + OneLine(text));
        }
        else
        {
            if (!text.StartsWith("Скачается ", StringComparison.Ordinal) ||
                text.Contains("Пакет уже скачан.", StringComparison.Ordinal))
                throw new Exception("download confirmation has the wrong text: " + OneLine(text));
            if (!text.Contains("MIGA закроется на 1–2 минуты.\n", StringComparison.Ordinal) ||
                !text.Contains("Настройки, приглашения и маршруты сохранятся.", StringComparison.Ordinal))
                throw new Exception("download confirmation lost its warnings: " + OneLine(text));
        }
        var logical = FocusManager.GetFocusedElement(dialog);
        if (!ReferenceEquals(logical, cancel))
            throw new Exception("initial logical focus is " + FocusName(logical) + ", expected cancel");
        if (!ReferenceEquals(Keyboard.FocusedElement, cancel))
            throw new Exception("initial keyboard focus is " + FocusName(Keyboard.FocusedElement) + ", expected cancel");
        if (!cancel.IsKeyboardFocused || accept.IsKeyboardFocused)
            throw new Exception("IsKeyboardFocused is wrong: cancel=" + cancel.IsKeyboardFocused +
                                " accept=" + accept.IsKeyboardFocused);
        return new DialogState(dialog, cancel, accept, text);
    }

    private static string MessageText(Window dialog)
    {
        var scroll = Descendants((DependencyObject)dialog.Content).OfType<ScrollViewer>().FirstOrDefault();
        if (scroll?.Content is TextBlock text) return text.Text;
        return Descendants(dialog).OfType<TextBlock>()
                   .FirstOrDefault(t => !DialogButtons(dialog).Any(b => IsInSubtree(t, b)))?.Text
               ?? throw new Exception("dialog message text block was not found");
    }

    private static List<Button> DialogButtons(Window dialog) =>
        Descendants((DependencyObject)dialog.Content).OfType<Button>().ToList();

    private static string Contents(IEnumerable<Button> buttons) =>
        string.Join(" | ", buttons.Select(b => b.Content?.ToString() ?? "null"));

    private static string OneLine(string text) => text.Replace("\r", "").Replace("\n", "\\n");

    private static string FocusName(IInputElement? element) => element switch
    {
        null => "null",
        Button button => "Button:" + button.Content,
        FrameworkElement framework => framework.GetType().Name + ":" + (framework.Name ?? ""),
        _ => element.GetType().Name
    };

    private static void ClickButton(Window dialog, string content)
    {
        var button = DialogButtons(dialog).SingleOrDefault(b => Equals(b.Content, content))
            ?? throw new Exception("dialog button not found: " + content);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void PostKey(Window window, Key key)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("window has no HWND: " + window.Title);
        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        var scan = MapVirtualKey(virtualKey, 0) & 0xff;
        var down = (IntPtr)(1 | (scan << 16));
        var up = (IntPtr)(1 | (scan << 16) | (1u << 30) | (1u << 31));
        if (!PostMessage(hwnd, WmKeyDown, (IntPtr)virtualKey, down))
            throw new InvalidOperationException("PostMessage(WM_KEYDOWN) failed: " + Marshal.GetLastWin32Error());
        if (!PostMessage(hwnd, WmKeyUp, (IntPtr)virtualKey, up))
            throw new InvalidOperationException("PostMessage(WM_KEYUP) failed: " + Marshal.GetLastWin32Error());
    }

    private static async Task PressKeyAndWaitClosedAsync(Window window, Key key, Dispatcher dispatcher, string what)
    {
        PostKey(window, key);
        await WaitUntilAsync(dispatcher, () => !window.IsVisible, 5, what);
    }

    private static async Task<bool> TryPressKeyAndWaitClosedAsync(Window window, Key key, int milliseconds)
    {
        PostKey(window, key);
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            if (!window.IsVisible) return true;
        }
        return !window.IsVisible;
    }

    private static async Task<bool> TryKeyToFocusAsync(Window window, Key key, IInputElement expected)
    {
        PostKey(window, key);
        var deadline = DateTime.UtcNow.AddMilliseconds(600);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            if (ReferenceEquals(Keyboard.FocusedElement, expected)) return true;
        }
        return ReferenceEquals(Keyboard.FocusedElement, expected);
    }

    private static async Task<Window> WaitForOwnedAsync(Window owner, string title, double seconds, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var dialog = owner.OwnedWindows.OfType<Window>()
                .FirstOrDefault(w => w.IsVisible && string.Equals(w.Title, title, StringComparison.Ordinal));
            if (dialog != null)
            {
                // Let Loaded/focus handlers and the first layout pass finish.
                await Task.Delay(60);
                await Drain(dialog.Dispatcher);
                dialog.UpdateLayout();
                return dialog;
            }
            if (DateTime.UtcNow > deadline) throw new Exception("timeout: " + what);
            await Task.Delay(25);
        }
    }

    private static async Task WaitUntilAsync(Dispatcher dispatcher, Func<bool> condition, double seconds, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new Exception("timeout: " + what);
            await Task.Delay(30);
            await Drain(dispatcher);
        }
    }

    private static async Task Drain(Dispatcher dispatcher) =>
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

    private static void SaveScreenshot(Window window, string outputDirectory, string fileName)
    {
        var root = (FrameworkElement)window.Content;
        root.UpdateLayout();
        // The dialog's root StackPanel has a 20 px Margin. RenderTargetBitmap draws the visual
        // with that margin offset, while ActualWidth/ActualHeight exclude it: add both margins
        // to the bitmap so the buttons at the edges are not clipped out of the screenshot.
        var width = (int)Math.Ceiling(root.ActualWidth + root.Margin.Left + root.Margin.Right);
        var height = (int)Math.Ceiling(root.ActualHeight + root.Margin.Top + root.Margin.Bottom);
        if (width <= 0 || height <= 0)
            throw new Exception("dialog has no rendered size for the screenshot: " + fileName);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(outputDirectory, fileName));
        png.Save(stream);
    }

    private static bool IsInSubtree(DependencyObject node, DependencyObject subtreeRoot)
    {
        for (var current = node; current != null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, subtreeRoot)) return true;
        return false;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private sealed record DialogState(Window Dialog, Button Cancel, Button Accept, string Text);

    private sealed class HeldManifestHandler(byte[] manifest, bool serveGitHubCatalog = false) : HttpMessageHandler
    {
        private int count;
        public TaskCompletionSource[] Entered { get; } = NewSignals();
        public TaskCompletionSource[] Release { get; } = NewSignals();

        private static TaskCompletionSource[] NewSignals() =>
            Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref count) - 1;
            Entered[index].TrySetResult();
            await Release[index].Task.ConfigureAwait(false);
            HttpContent content = serveGitHubCatalog && request.RequestUri?.Host == "api.github.com"
                ? new StringContent($$"""
                    [{"id":1,"tag_name":"v1.4.11","draft":false,"prerelease":true,
                      "url":"https://api.github.com/repos/{{GitHubUpdates.Repository}}/releases/1",
                      "html_url":"https://github.com/{{GitHubUpdates.Repository}}/releases/tag/v1.4.11",
                      "assets":[{"id":2,"name":"manifest.json",
                        "url":"https://api.github.com/repos/{{GitHubUpdates.Repository}}/releases/assets/2",
                        "browser_download_url":"https://github.com/{{GitHubUpdates.Repository}}/releases/download/v1.4.11/manifest.json"}]}]
                    """)
                : new ByteArrayContent(manifest);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class CountingHandler(byte[] manifest, byte[]? artifactBytes = null,
        HttpStatusCode firstManifestStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        private int manifestCalls;
        private int artifactCalls;
        private readonly List<string> artifactUris = new();

        public int ArtifactCalls => Volatile.Read(ref artifactCalls);
        public int ManifestCalls => Volatile.Read(ref manifestCalls);
        public string ArtifactUris
        {
            get { lock (artifactUris) return string.Join(";", artifactUris); }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("request without URI");
            var artifact = uri.AbsolutePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
                           uri.AbsolutePath.EndsWith(".msp", StringComparison.OrdinalIgnoreCase);
            if (artifact)
            {
                Interlocked.Increment(ref artifactCalls);
                lock (artifactUris) artifactUris.Add(uri.ToString());
            }
            else if (Interlocked.Increment(ref manifestCalls) == 1 && firstManifestStatus != HttpStatusCode.OK)
            {
                return Task.FromResult(new HttpResponseMessage(firstManifestStatus));
            }
            // Review 9: the artifact endpoint can serve the exact bytes the signed manifest
            // describes, so the accepted second consent really reaches one completed download.
            var body = artifact && artifactBytes != null ? artifactBytes : manifest;
            var content = new ByteArrayContent(body);
            content.Headers.ContentLength = body.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>
    /// Throw-away ECDSA P-256 key and one signed QA manifest, valid around "now". Without
    /// artifactBytes the artifact is the usual wrong fixture (1024 bytes, SHA-256 "aaa…");
    /// with artifactBytes the signed size/hash match those exact bytes.
    /// </summary>
    private sealed class DialogAuthority : IDisposable
    {
        private const string KeyId = "stage1-client-test-2026a";
        private readonly ECDsa key = KeyMaterial.GeneratePrivate();
        public string Keyring { get; }
        public byte[] Manifest { get; }

        public DialogAuthority(byte[]? artifactBytes = null)
        {
            var now = DateTimeOffset.UtcNow;
            Keyring = KeyMaterial.WriteKeyring(new (string, ECDsa, DateTimeOffset?, DateTimeOffset?)[]
            {
                (KeyId, key, now.AddYears(-1), now.AddYears(5))
            });
            var windows = new WindowsReleaseV2(
                ProductVersion: "1.4.11",
                Path: "/update/releases/1.4.11/MIGA-1.4.11-x64.msi",
                Size: artifactBytes?.Length ?? 1024,
                Sha256: artifactBytes == null
                    ? new string('a', 64)
                    : Convert.ToHexString(SHA256.HashData(artifactBytes)).ToLowerInvariant(),
                AppSha256: new string('b', 64),
                ServiceSha256: new string('c', 64),
                WindivertSha256: new string('d', 64),
                MinOsBuild: 19041,
                MinSupported: "1.4.0",
                NotesRu: "Исправления обновления.",
                Msp: null);
            var payload = new UpdatePayloadV2(
                Schema: 2,
                Purpose: PayloadV2Codec.Purpose,
                Product: PayloadV2Codec.Product,
                Channel: "qa",
                KeyId: KeyId,
                Sequence: 42,
                GeneratedAt: now.AddMinutes(-5),
                NotBefore: now.AddDays(-1),
                NotAfter: now.AddDays(30),
                Revoked: false,
                RevokedReleases: Array.Empty<string>(),
                RevokedKeys: Array.Empty<string>(),
                RevocationSequence: 0,
                Windows: windows,
                Android: null);
            var bytes = PayloadV2Codec.Write(payload);
            Manifest = EnvelopeCodec.Create(bytes, new[] { ManifestSigner.Sign(bytes, KeyId, key) });
        }

        public void Dispose()
        {
            key.Dispose();
        }
    }
}
