using Amplifier.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Interop;
using WorkspaceBrowser = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;

namespace Amplifier.Windows;

/// Disposable loopback pages and a unique user directory. Never connects to a saved computer.
internal static class WorkspaceChecks
{
    private static void Require(bool value, string name) { if (!value) throw new InvalidDataException(name); }
    private static async Task Until(Func<bool> complete, [CallerArgumentExpression("complete")] string condition = "")
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (!complete()) { if (DateTime.UtcNow > end) throw new TimeoutException("Workspace check timed out: " + condition); await Task.Delay(50); }
    }
    private static Task UntilScript(WorkspaceBrowser browser, string script, string expected)
        => UntilScript(browser.CoreWebView2, script, expected);
    private static async Task UntilScript(Microsoft.Web.WebView2.Core.CoreWebView2 core, string script, string expected)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (await core.ExecuteScriptAsync(script) != expected)
        { if (DateTime.UtcNow > end) throw new TimeoutException("Native header state did not settle: " + script); await Task.Delay(50); }
    }
    private static T? Descendant<T>(DependencyObject node, bool visibleOnly = true, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        if (visibleOnly && node is UIElement element && element.Visibility != Visibility.Visible) return null;
        if (node is T match && (predicate == null || predicate(match))) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (Descendant<T>(VisualTreeHelper.GetChild(node, i), visibleOnly, predicate) is { } child) return child;
        return null;
    }
    private static WorkspaceWindow[] Windows() => Application.Current.Windows.OfType<WorkspaceWindow>().ToArray();
    private static long Hit(Window window, Point point)
    {
        var packed = unchecked((nint)(((int)point.Y << 16) | ((int)point.X & 0xffff)));
        return (long)SendMessage(new WindowInteropHelper(window).Handle, 0x84, 0, packed);
    }
    private static bool NativeCaption(WorkspaceWindow window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (DwmGetWindowAttribute(hwnd, 5, out var buttons, Marshal.SizeOf<NativeRect>()) != 0 || !GetWindowRect(hwnd, out var outer)) return false;
        return Hit(window, new Point(outer.Left + (buttons.Left + buttons.Right) / 2, outer.Top + (buttons.Top + buttons.Bottom) / 2)) == 9;
    }
    private static async Task<WorkspaceBrowser> Ready(WorkspaceWindow window)
    {
        WorkspaceBrowser? view = null;
        await Until(() => (view = Descendant<WorkspaceBrowser>(window))?.CoreWebView2 != null);
        var end = DateTime.UtcNow.AddSeconds(30);
        while (await view!.CoreWebView2.ExecuteScriptAsync("Boolean(document.getElementById('workspace-check'))") != "true")
        { if (DateTime.UtcNow > end) throw new TimeoutException("Synthetic workspace did not render."); await Task.Delay(50); }
        return view;
    }
    public static async Task RunAsync(string resultDirectory)
    {
        Directory.CreateDirectory(resultDirectory);
        var state = Path.Combine(Path.GetTempPath(), "Amplifier-workspace-check-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        var server = new TcpListener(IPAddress.Loopback, 0); server.Start();
        var entryPage = new SyntheticEntryPage();
        var serving = Serve(server, entryPage, stop.Token);
        var origin = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port;
        var first = new Registration(Guid.NewGuid().ToString("N"), origin, "First account");
        var other = new Registration(Guid.NewGuid().ToString("N"), origin, "Other account");
        ClientController? owner = null;
        // The fake owner deliberately uses this HTTP fixture origin. Production
        // HTTPS/pipe validation is covered separately, never disabled for a trial.
        var local = new SyntheticInstalledService { Origin = origin, EntryPage = entryPage };
        Exception? failure = null;
        var cleaned = false;
        try
        {
            owner = new ClientController(state, localService: local);
            Require(owner.Preferences.HideTempo, "New user Tempo must be hidden.");
            Require(SettingsContent.Summary(new string('a', 498) + "🌍 detail") == new string('a', 498) + "…"
                && SettingsContent.Summary(new string('a', 500)).Length == 500, "Settings summary exceeded its label limit or split a character.");
            owner.OpenSettings();
            var initialSettings = Windows().Single();
            await Until(() => initialSettings.LocalSettings.Browser?.CoreWebView2 != null);
            await UntilScript(initialSettings.LocalSettings.Browser!.CoreWebView2,
                "document.querySelectorAll('[data-settings-section]').length", "6");
            Require(initialSettings.Empty && initialSettings.OfflineSettings && initialSettings.ShowingLocalSettings
                && Descendant<WorkspaceBrowser>(initialSettings, visibleOnly: false) == null
                && local.Changes == 0 && local.Observations == 0,
                "No-host Settings created a browser, started a service or lost its native groups.");
            owner.OpenSettings(); Require(Windows().Length == 1, "Repeated no-host Settings created another window.");
            initialSettings.Close();
            owner.Preferences.Services.AddRange([first, other]); owner.Preferences.PreferredId = first.Id; owner.Save();
            owner.OpenDefault(); await Until(() => Windows().Length == 1);
            var firstWindow = Windows().Single(); var firstView = await Ready(firstWindow);
            await Until(() => firstWindow.IntegratedHeader);
            await Until(() => Hit(firstWindow, ((FrameworkElement)firstWindow.Content).PointToScreen(new Point(220, 15))) == 2);
            Require(Hit(firstWindow, ((FrameworkElement)firstWindow.Content).PointToScreen(new Point(60, 15))) == 1,
                "Interactive web header was treated as draggable native caption.");
            Require(NativeCaption(firstWindow), "The native maximize caption region was lost.");
            await CaptionVisuals(firstWindow, firstView, resultDirectory);
            Require(await firstView.CoreWebView2.ExecuteScriptAsync("window.amplifierWindow.getState().computerName") == "\"First account\"", "Native header lost its captured computer.");
            Require(await firstView.CoreWebView2.ExecuteScriptAsync("amplifierWindow.version === 3 && amplifierWindow.getState().localMaintenance === false") == "true",
                "A remote workspace claimed this PC's update controls.");
            Require(Descendant<System.Windows.Controls.Menu>(firstWindow) == null, "The extra native menu row remains.");
            firstView.ZoomFactor = 2;
            await Until(() => firstWindow.IntegratedHeader);
            await UntilScript(firstView, "window.amplifierWindow.getState().scale", "2");
            await Until(() => Hit(firstWindow, ((FrameworkElement)firstWindow.Content).PointToScreen(new Point(220, 15))) == 2);
            Require(Hit(firstWindow, ((FrameworkElement)firstWindow.Content).PointToScreen(new Point(60, 15))) == 1,
                "Zoom moved the web controls into the native drag area.");
            firstView.ZoomFactor = 1;
            await UntilScript(firstView, "window.amplifierWindow.getState().scale", "1");
            firstWindow.Width -= 80; firstWindow.Height -= 40;
            await Until(() => firstWindow.IntegratedHeader
                && Hit(firstWindow, ((FrameworkElement)firstWindow.Content).PointToScreen(new Point(220, 15))) == 2);
            firstWindow.ToggleFullScreen();
            await Until(() => !firstWindow.IntegratedHeader);
            await UntilScript(firstView, "window.amplifierWindow.getState().visible", "false");
            firstWindow.ToggleFullScreen();
            await Until(() => firstWindow.IntegratedHeader);
            await firstView.CoreWebView2.ExecuteScriptAsync("document.body.append(Object.assign(document.createElement('iframe'), {src: '/frame'}))");
            await UntilScript(firstView, "Boolean(document.querySelector('iframe')?.contentWindow.document.getElementById('workspace-check'))", "true");
            Require(await firstView.CoreWebView2.ExecuteScriptAsync("Boolean(document.querySelector('iframe').contentWindow.amplifierWindow)") == "false", "A subframe gained the native adapter.");
            await firstView.CoreWebView2.ExecuteScriptAsync("localStorage.setItem('account', 'one'); window.unsentDraft = 'kept';");
            owner.OpenDefault(); Require(Windows().Length == 1, "Repeated opening should reuse the window.");
            Require(await firstView.CoreWebView2.ExecuteScriptAsync("window.unsentDraft") == "\"kept\"", "Reopening reloaded a draft.");
            owner.Prefer(other); owner.OpenDefault();
            Require(Windows().Length == 1 && firstWindow.RegistrationId == first.Id,
                "Ordinary reopening followed a changed preference instead of the current window.");
            owner.Activate(new(NewWindow: true)); await Until(() => Windows().Length == 2);
            var otherWindow = Windows().Single(x => x.RegistrationId == other.Id); var otherView = await Ready(otherWindow);
            Require(await otherView.CoreWebView2.ExecuteScriptAsync("localStorage.getItem('account')") == "null", "Computer sessions leaked.");
            await owner.SwitchComputer(firstWindow, other.Id);
            var switched = await Ready(firstWindow);
            Require(Windows().Length == 2 && firstWindow.RegistrationId == other.Id, "Computer switch created another window.");
            Require(await switched.CoreWebView2.ExecuteScriptAsync("localStorage.getItem('account')") == "null", "Switched view reused another account's session.");
            await switched.CoreWebView2.ExecuteScriptAsync("window.unsentDraft = 'other draft';");
            await owner.SwitchComputer(firstWindow, first.Id);
            Require(await firstView.CoreWebView2.ExecuteScriptAsync("window.unsentDraft") == "\"kept\"", "Switching computers discarded the first draft.");
            await owner.SwitchComputer(firstWindow, other.Id);
            Require(await switched.CoreWebView2.ExecuteScriptAsync("window.unsentDraft") == "\"other draft\"", "Switching back reloaded the second draft.");
            await owner.SwitchComputer(firstWindow, first.Id);
            firstWindow.BringForward(); await Until(() => firstWindow.IsActive);
            await owner.ActivateNative(new(new()));
            Require(Windows().Length == 2 && firstWindow.RegistrationId == first.Id && firstWindow.IsActive
                && ReferenceEquals(await Ready(firstWindow), firstView),
                "Warm activation retargeted the current window to its hidden preferred view.");
            Require(await firstView.CoreWebView2.ExecuteScriptAsync("window.unsentDraft") == "\"kept\""
                && await switched.CoreWebView2.ExecuteScriptAsync("window.unsentDraft") == "\"other draft\"",
                "Warm activation reloaded a retained view or lost a draft.");
            owner.OpenComputer(first.Id, newWindow: true); await Until(() => Windows().Length == 3);
            var secondFirst = Windows().Single(x => x != firstWindow && x.RegistrationId == first.Id); var secondView = await Ready(secondFirst);
            Require(await secondView.CoreWebView2.ExecuteScriptAsync("localStorage.getItem('account')") == "\"one\"", "Same connection lost sign-in storage.");
            secondFirst.BringForward(); await Until(() => secondFirst.IsActive);
            await secondView.CoreWebView2.ExecuteScriptAsync("window.unsentDraft = 'second draft'; window.documentMarker = {}; window.savedMarker = documentMarker;");
            owner.Activate(new(first.Id, "exact&chat"));
            await UntilScript(secondView, "window.selectedChat", "\"exact&chat\"");
            Require(Windows().Length == 3 && ReferenceEquals(await Ready(secondFirst), secondView)
                && await secondView.CoreWebView2.ExecuteScriptAsync("documentMarker === savedMarker && unsentDraft === 'second draft'") == "true",
                "Warm chat activation replaced its window, document or draft.");
            owner.Activate(new(first.Id, "other-chat"));
            await UntilScript(secondView, "window.selectedChat", "\"other-chat\"");
            Require(Windows().Length == 3, "A different chat duplicated the matching computer window.");
            Require(await firstView.CoreWebView2.ExecuteScriptAsync("window.unsentDraft") == "\"kept\"", "Targeted navigation replaced the first draft.");
            await ChatLaunchChecks(owner, first, other, secondFirst, secondView, entryPage);
            ClientActivation? received = null;
            var pipeName = ActivationPipe.Name(preview: true) + ".Check." + Guid.NewGuid().ToString("N");
            using (var pipe = new ActivationPipe(pipeName, command => { received = command; return Task.CompletedTask; }))
            {
                var intent = new ClientActivation(new(first.Id, "exact&chat"));
                await ActivationPipe.Forward(pipeName, intent); Require(received == intent, "Second-launch destination changed.");
            }
            firstWindow.Close(); Require(Windows().Length == 2, "Closing one workspace affected another.");
            owner.OpenComputer(first.Id, newWindow: true); await Until(() => Windows().Length == 3);
            var reopened = await Ready(Windows().Last());
            Require(await reopened.CoreWebView2.ExecuteScriptAsync("localStorage.getItem('account')") == "\"one\"", "Closing a window lost persistent sign-in storage.");
            Require(local.Observations == 0 && local.Changes == 0 && local.Entries == 0,
                "Loopback web registrations inferred local service or sign-in ownership.");
            local.Available = true;
            var beforeCount = owner.Preferences.Services.Count;
            var preferred = owner.Preferences.PreferredId;
            var setup = ClientActivation.Parse(["--register-installation", "AmplifierUnified-0123456789abcdef"]);
            var acceptSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var setupReceived = false;
            using (var pipe = new ActivationPipe(pipeName + ".Setup", async command => {
                setupReceived = true;
                await acceptSetup.Task;
                await owner.ActivateNative(command);
            }))
            {
                var registering = ActivationPipe.Forward(pipeName + ".Setup", setup);
                await Until(() => setupReceived);
                Require(!registering.IsCompleted, "Setup acknowledged registration before the saved result.");
                acceptSetup.SetResult();
                await registering;
            }
            var managed = owner.Preferences.LocalInstallation!;
            Require(owner.Preferences.Services.Count == beforeCount + 1 && owner.Preferences.PreferredId == preferred
                && managed.Root == @"C:\Owned-fixture" && local.Changes == 0, "Setup changed preferences or started a service during registration.");
            await owner.ActivateNative(setup);
            Require(owner.Preferences.Services.Count == beforeCount + 1 && owner.Preferences.LocalInstallation == managed, "Repeated setup duplicated or rewrote the installed registration.");
            local.Root = @"C:\Different-fixture";
            var refusedReplacement = false;
            try { await owner.ActivateNative(setup); } catch (InvalidOperationException) { refusedReplacement = true; }
            Require(refusedReplacement && owner.Preferences.LocalInstallation == managed && local.Changes == 0, "Setup retargeted an existing local binding.");
            local.Root = managed.Root;
            owner.Activate(new(Background: true));
            await Until(() => owner.LocalServiceMessage != null);
            Require(local.Changes == 0, "Background launch restarted a deliberately stopped service.");
            var windowCount = Windows().Length;
            await owner.ActivateNative(ClientActivation.Parse(["--background-installation", managed.RegistryKey]));
            Require(local.Changes == 0 && Windows().Length == windowCount,
                "The installed background entry opened a window or changed the stopped service.");
            owner.Prefer(owner.Preferences.Services.Single(x => x.Id == managed.RegistrationId));
            var observations = local.Observations;
            var currentWindow = Windows().First();
            currentWindow.BringForward(); await Until(() => currentWindow.IsActive);
            var currentComputer = currentWindow.RegistrationId;
            owner.OpenDefault();
            Require(local.Observations == observations && local.Changes == 0 && local.Entries == 0
                && Windows().Length == windowCount && currentWindow.RegistrationId == currentComputer,
                "Warm activation checked or started the preferred local service.");
            owner.Prefer(owner.Preferences.Services.Single(x => x.Id == preferred));
            await StartupVisuals(owner, local, managed, resultDirectory);
            Require(await owner.EnsureLocalRunning(), "Managed service did not start through its owner.");
            Require(local.Changes == 1 && owner.Preferences.LocalInstallation!.PendingAction == null, "Start did not settle from observed health.");
            var localComputer = owner.Preferences.Services.Single(x => x.Id == managed.RegistrationId);
            var localDestination = new Uri(managed.Origin + "/?chat=owned%26chat#message-two");
            var entry = await owner.LocalWorkspaceEntry(localComputer, localDestination);
            Require(entry != null && LocalBrowserEntry.HasTicket(entry) && local.Entries == 1
                && local.LastDestination == localDestination && local.Changes == 1,
                "Local entry did not use its exact installed owner and captured destination.");
            Require(await owner.LocalWorkspaceEntry(first, new Endpoint(first.Address).Origin) == null && local.Entries == 1,
                "A remote registration requested local owner sign-in.");
            local.PendingEntry = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            var issued = owner.LocalWorkspaceEntry(localComputer, localDestination);
            var bound = owner.Preferences.LocalInstallation;
            owner.Preferences.LocalInstallation = bound! with { PendingAction = "stop" };
            local.PendingEntry.SetResult(entry!);
            var entryRefused = false;
            try { await issued; } catch (InvalidOperationException) { entryRefused = true; }
            owner.Preferences.LocalInstallation = bound; local.PendingEntry = null;
            Require(entryRefused && local.Entries == 2, "A late sign-in entry survived a changed local binding.");
            await LocalEntryWorkspace(owner, local, localComputer, first, state, entryPage);
            var asked = false;
            Require(!await owner.PrepareQuit(() => { asked = true; return false; }) && asked && local.Changes == 1, "Quit ignored the person's choice.");
            Require(await owner.PrepareQuit(() => true) && local.Changes == 2, "Confirmed Quit did not use normal service stop.");
            local.LoseNextReply = true;
            Require(!await owner.EnsureLocalRunning() && local.Changes == 3 && owner.Preferences.LocalInstallation!.PendingAction == "start", "Uncertain start was not retained.");
            var uncertain = owner.Preferences.LocalInstallation;
            await owner.ActivateNative(setup);
            Require(owner.Preferences.LocalInstallation == uncertain && local.Changes == 3 && owner.Preferences.PreferredId == preferred,
                "Repeated setup changed an uncertain operation or the preferred computer.");
            await owner.CheckLocalStatus();
            Require(owner.Preferences.LocalInstallation == uncertain && local.Changes == 3,
                "Passive status check replayed or cleared an uncertain start.");
            local.FailNextCommandStart = true;
            Require(!await owner.EnsureLocalRunning() && local.Changes == 3 && owner.Preferences.LocalInstallation == uncertain,
                "An unstarted Start command did not restore the prior unconfirmed action.");
            owner.Dispose(); owner = new ClientController(state, localService: local);
            Require(await owner.EnsureLocalRunning() && local.Changes == 4
                && owner.Preferences.LocalInstallation!.PendingAction == null
                && owner.Preferences.LocalInstallation.LastUnconfirmedAction == "start",
                "Explicit opening after an unconfirmed start did not start the stopped service or preserve LastUnconfirmedAction.");
            local.LoseReplyAfterEffect = true;
            Require(!await owner.RunLocalAction("restart", () => true) && local.Changes == 5
                && owner.Preferences.LocalInstallation!.PendingAction == "restart", "An unknown restart was not retained.");
            await owner.CheckLocalStatus();
            localComputer = owner.Preferences.Services.Single(x => x.Id == managed.RegistrationId);
            Require(owner.Preferences.LocalInstallation!.PendingAction == "restart" && owner.CanChangeLocal("restart")
                && owner.CanOpenHostSettings(localComputer) && owner.LocalTrayStatus == "This PC · Running"
                && !owner.LocalStatus.Contains("unconfirmed", StringComparison.OrdinalIgnoreCase) && local.Changes == 5,
                "Historical uncertainty fenced current verified health or was replayed by Check status.");
            var entriesAfterFailure = local.Entries;
            Require(await owner.LocalWorkspaceEntry(localComputer, localDestination) != null && local.Entries == entriesAfterFailure + 1,
                "An unknown service outcome blocked fresh owner sign-in to a healthy installation.");
            owner.Dispose(); owner = new ClientController(state, localService: local);
            Require(await owner.EnsureLocalRunning() && local.Changes == 5 && owner.Preferences.LocalInstallation!.PendingAction == "restart",
                "Reload replayed or reported success for an unknown restart.");
            Require(await owner.RunLocalAction("stop", () => true) && local.Changes == 6
                && owner.Preferences.LocalInstallation!.PendingAction == null && owner.Preferences.LocalInstallation.LastUnconfirmedAction == "restart",
                "A new explicit Stop could not use current health independently of the earlier restart.");

            local.PendingChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = owner.RunLocalAction("start", () => true);
            await Until(() => local.Changes == 7);
            localComputer = owner.Preferences.Services.Single(x => x.Id == managed.RegistrationId);
            observations = local.Observations;
            await owner.CheckLocalStatus();
            Require(!delayed.IsCompleted && !owner.CanChangeLocal("start") && !owner.CanOpenHostSettings(localComputer)
                && !await owner.RunLocalAction("stop", () => true) && !await owner.EnsureLocalRunning()
                && local.Observations == observations && local.Changes == 7, "An active command released local admission before completion.");
            local.PendingChange.SetResult();
            Require(await delayed && local.Changes == 7 && owner.CanChangeLocal("stop"), "Actual delayed completion did not restore admission.");
            local.PendingChange = null;

            local.LoseReplyAfterEffect = true;
            Require(!await owner.RunLocalAction("stop", () => true) && local.State == "stopped" && local.Changes == 8
                && owner.Preferences.LocalInstallation!.PendingAction == "stop",
                "The failed-after-effect case did not preserve its unknown outcome.");
            await owner.CheckLocalStatus();
            Require(owner.CanChangeLocal("start") && local.Changes == 8 && owner.Preferences.LocalInstallation!.PendingAction == "stop",
                "Passive check mutated the stopped service or cleared PendingAction.");
            owner.Dispose(); owner = new ClientController(state, localService: local);
            Require(await owner.EnsureLocalRunning() && local.Changes == 9
                && owner.Preferences.LocalInstallation!.PendingAction == null
                && owner.Preferences.LocalInstallation.LastUnconfirmedAction == "stop",
                "Explicit opening did not start the stopped service after an unconfirmed stop.");

            local.AfterChange = () => owner.Dispose();
            Require(!await owner.RunLocalAction("restart", () => true) && local.Changes == 10,
                "Client exit before outcome persistence was incorrectly reported successful.");
            local.AfterChange = null;
            owner = new ClientController(state, localService: local);
            Require(await owner.EnsureLocalRunning() && local.Changes == 10 && owner.Preferences.LocalInstallation!.PendingAction == "restart",
                "Client recreation replayed or rewrote the unsaved command outcome.");
            local.State = "stopped";
            Require(await owner.EnsureLocalRunning() && local.Changes == 11
                && owner.Preferences.LocalInstallation!.PendingAction == null
                && owner.Preferences.LocalInstallation.LastUnconfirmedAction == "restart",
                "Explicit opening did not start a stopped service after an unconfirmed restart.");

            var cleanBinding = owner.Preferences.LocalInstallation!;
            owner.Preferences.LocalInstallation = cleanBinding with { PendingAction = "start" };
            foreach (var unavailable in new[] { "unknown", "starting", "stopping", "failed" })
            {
                local.State = unavailable; await owner.CheckLocalStatus();
                Require(!await owner.EnsureLocalRunning() && local.Changes == 11
                    && owner.Preferences.LocalInstallation!.PendingAction == "start",
                    "Non-stopped service state admitted EnsureLocalRunning.");
                foreach (var action in new[] { "start", "stop", "restart" })
                    Require(!owner.CanChangeLocal(action) && !await owner.RunLocalAction(action, () => true), "Unknown current state admitted a service action.");
            }
            owner.Preferences.LocalInstallation = cleanBinding;
            local.State = "running"; local.Origin = "https://replacement.example";
            await owner.CheckLocalStatus();
            Require(!owner.CanChangeLocal("stop") && !await owner.RunLocalAction("stop", () => true) && local.Changes == 11,
                "A changed installation origin authorized a service action.");
            var changesBeforeSettings = local.Changes;
            local.Origin = managed.Origin; await owner.CheckLocalStatus();
            localComputer = owner.Preferences.Services.Single(x => x.Id == managed.RegistrationId);
            owner.Prefer(localComputer);
            Require(Windows().Length == 0 && owner.CanOpenHostSettings(localComputer),
                "Empty-window Settings needs no workspace windows and a ready preferred host.");
            owner.OpenSettings();
            var freshSettings = Windows().Single();
            Require(!freshSettings.Empty && !freshSettings.OfflineSettings
                && freshSettings.RegistrationId == owner.Preferences.PreferredId
                && freshSettings.RetainedViews.Single().Registration == localComputer,
                "Settings without an open window chose Offline Settings or lost the preferred host view.");
            WorkspaceBrowser? freshSettingsView = null;
            await Until(() => (freshSettingsView = Descendant<WorkspaceBrowser>(freshSettings))?.CoreWebView2 != null);
            await UntilScript(freshSettingsView!, "window.syntheticEntryReady", "true");
            await freshSettingsView!.CoreWebView2.ExecuteScriptAsync("completeSyntheticEntry()");
            await Ready(freshSettings);
            await Until(() => freshSettings.ShowingLocalSettings && !freshSettings.OfflineSettings);
            await UntilScript(freshSettingsView, "window.lastRequestedSettings === '' && window.settingsOpen === true", "true");
            Require(local.Changes == changesBeforeSettings, "Empty-window Settings changed the service.");
            freshSettings.Close();
            local.State = "stopped"; await owner.CheckLocalStatus();
            owner.OpenSettings();
            var settingsWindow = Windows().Single(); var settings = settingsWindow.LocalSettings;
            Require(settingsWindow.Empty && settingsWindow.OfflineSettings && settingsWindow.HasSeparatePane
                && Descendant<WorkspaceBrowser>(settingsWindow, visibleOnly: false) == null,
                "Stopped Settings created a host view or lost its native-only surface.");
            await Until(() => settings.Browser?.CoreWebView2 != null);
            var offline = settings.Browser!.CoreWebView2;
            await UntilScript(offline, "document.querySelectorAll('[data-settings-section]').length", "6");
            foreach (var section in Enum.GetValues<WorkspaceSettingsSection>())
            {
                var group = section.ToString().ToLowerInvariant();
                await offline.ExecuteScriptAsync($"document.querySelector('[data-settings-section={group}]').click()");
                await Until(() => settings.Section == section);
                if (section == WorkspaceSettingsSection.Appearance)
                {
                    await UntilScript(offline, "!!document.querySelector('.a-native-settings-block')", "true");
                    await UntilScript(offline, "document.querySelector('select[aria-label=\"Notice size\"]')?.options.length", "3");
                    await offline.ExecuteScriptAsync("""
                        const size = document.querySelector('select[aria-label="Notice size"]');
                        const oldSize = size.value;
                        size.value = oldSize === 'large' ? 'compact' : 'large';
                        window.expectedNoticeSize = size.value;
                        size.dispatchEvent(new Event('change', {bubbles:true}));
                        """);
                    await UntilScript(offline, "document.querySelector('select[aria-label=\"Notice size\"]').value === expectedNoticeSize && !document.querySelector('select[aria-label=\"Notice size\"]').disabled", "true");
                    var expectedSize = await offline.ExecuteScriptAsync("expectedNoticeSize");
                    await Until(() => JsonSerializer.Serialize(owner.Preferences.NoticeSize.ToString().ToLowerInvariant()) == expectedSize);
                    await offline.ExecuteScriptAsync("""
                        (async () => {
                          const api = window.amplifierSettings;
                          const before = await api.read();
                          const key = 'tempoOngoingWork', value = !before.preferences[key];
                          const args = {revision:before.revision, key, value};
                          const after = await api.perform('preference', args);
                          const refused = await api.perform('preference', args).then(()=>false,()=>true);
                          await api.perform('preference', {...args, revision:after.revision, value:!value});
                          window.settingsPreferenceChecked = refused && after.preferences[key] === value;
                        })(); void 0
                        """);
                    await UntilScript(offline, "window.settingsPreferenceChecked", "true");
                }
            }
            Require(local.Changes == changesBeforeSettings && owner.DesktopVersion.Length > 0 && owner.CanChangeLocal("start"),
                "Opening stopped Settings changed the service or lost Start.");
            local.State = "unknown"; await owner.CheckLocalStatus();
            Require(!owner.CanChangeLocal("start") && !owner.CanChangeLocal("stop") && !owner.CanChangeLocal("restart"),
                "Native Settings relaxed unknown service state.");
            await settingsWindow.ReconnectSettings();
            Require(settingsWindow.Empty && settingsWindow.OfflineSettings && local.Changes == changesBeforeSettings,
                "Reconnect started an unavailable service.");
            local.State = "stopped"; await owner.CheckLocalStatus();
            owner.RequestLocalAction("start");
            await Until(() => local.Changes == changesBeforeSettings + 1 && owner.CanChangeLocal("stop"));
            Require(settingsWindow.Empty && settingsWindow.OfflineSettings, "Start implicitly navigated or recreated Settings.");
            await settingsWindow.ReconnectSettings();
            WorkspaceBrowser? settingsView = null;
            await Until(() => (settingsView = Descendant<WorkspaceBrowser>(settingsWindow))?.CoreWebView2 != null);
            await UntilScript(settingsView!, "window.syntheticEntryReady", "true");
            await settingsView!.CoreWebView2.ExecuteScriptAsync("completeSyntheticEntry()");
            await Ready(settingsWindow);
            await Until(() => settingsWindow.ShowingLocalSettings && !settingsWindow.OfflineSettings);
            Require(Windows().Length == 1 && settingsWindow.RegistrationId == localComputer.Id
                && settings.Section == WorkspaceSettingsSection.Privacy && local.Changes == changesBeforeSettings + 1,
                "Reconnect did not retain the current window, captured computer or chosen Settings group.");
            var settingsEntries = local.Entries;
            await settingsView.CoreWebView2.ExecuteScriptAsync("window.settingsDocument = {}; window.savedSettingsDocument = settingsDocument;");
            Require(owner.HasLocalMaintenance(localComputer) && !owner.HasLocalMaintenance(first)
                && !owner.HasLocalMaintenance(localComputer with { Id = Guid.NewGuid().ToString("N") }),
                "Local maintenance matched an origin without its current installed registration.");
            settingsWindow.OpenSettings(WorkspaceSettingsSection.Updates);
            await UntilScript(settingsView, "amplifierWindow.getState().localMaintenance", "true");
            await settingsView.CoreWebView2.ExecuteScriptAsync("amplifierSettings.read().then(s=>window.readLocal=s.connectedHost.isLocal); void 0");
            await UntilScript(settingsView, "window.readLocal", "true");
            Require(settings.Section == WorkspaceSettingsSection.Updates
                && await settingsView.CoreWebView2.ExecuteScriptAsync("settingsDocument === savedSettingsDocument") == "true",
                "Local update presentation reloaded the document or omitted its mounted native controls.");
            settingsWindow.OpenSettings(WorkspaceSettingsSection.Privacy);
            await UntilScript(settingsView, "amplifierWindow.getState().localMaintenance", "false");
            local.State = "stopped"; await owner.CheckLocalStatus();
            await UntilScript(settingsView, "window.amplifierWindow === null", "true");
            Require(settingsWindow.OfflineSettings && local.Changes == changesBeforeSettings + 1,
                "Native-only Settings left the hidden page's presentation receiver active or started its service.");
            local.State = "running"; await owner.CheckLocalStatus();
            await settingsWindow.ReconnectSettings();
            await Until(() => !settingsWindow.OfflineSettings && settingsWindow.ShowingLocalSettings);
            Require(ReferenceEquals(await Ready(settingsWindow), settingsView) && local.Entries == settingsEntries
                && await settingsView.CoreWebView2.ExecuteScriptAsync("settingsDocument === savedSettingsDocument") == "true",
                "Reconnecting a retained workspace reloaded its document or reissued private sign-in.");
            settingsWindow.Close();
            await LocalStaleRecoveryNative(owner, local, localComputer, first);
            await SelectionRacesNative(owner, local, localComputer, first);
            await StartupRecoveryRegressions(owner, local, localComputer, first, state, resultDirectory);
            await ChatAdapterNative(owner, first, state);
            owner = await RestartWorkspaceNative(owner, first, other, state, local);
            await NativeUpdateWorkspace(owner, first, state, local);
        }
        catch (Exception error)
        {
            failure = error;
            // These windows contain only this check's disposable loopback document.
            // Retain geometry and its bounded presentation message, never page content.
            var window = Windows().FirstOrDefault();
            if (window != null)
            {
                var view = Descendant<WorkspaceBrowser>(window);
                var handle = new WindowInteropHelper(window).Handle;
                var captionResult = DwmGetWindowAttribute(handle, 5, out var buttons, Marshal.SizeOf<NativeRect>());
                var measured = GetWindowRect(handle, out var outer);
                string? page = null;
                string? engineViewport = null;
                if (view?.CoreWebView2 != null)
                    try
                    {
                        page = await view.CoreWebView2.ExecuteScriptAsync("JSON.stringify({state:window.amplifierWindow?.getState?.(),lastLayout:window.lastHeaderLayout,width:innerWidth,height:innerHeight})");
                        engineViewport = await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.getLayoutMetrics", "{}");
                    }
                    catch (Exception diagnosis) { page = diagnosis.GetType().Name; }
                File.WriteAllText(Path.Combine(resultDirectory, "workspace-presentation.txt"), JsonSerializer.Serialize(new {
                    integrated = window.IntegratedHeader, window.IsVisible, window.WindowState,
                    captionResult, buttons = new { buttons.Left, buttons.Top, buttons.Right, buttons.Bottom },
                    measured, outer = new { outer.Left, outer.Top, outer.Right, outer.Bottom },
                    workArea = new { SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height },
                    view = view == null ? null : new { view.ActualWidth, view.ActualHeight, view.IsLoaded, view.ZoomFactor }, page, engineViewport
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        finally
        {
            owner?.Dispose(); stop.Cancel(); server.Stop(); await serving;
            var end = DateTime.UtcNow.AddSeconds(20);
            do
            {
                try { if (Directory.Exists(state)) Directory.Delete(state, recursive: true); cleaned = true; break; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await Task.Delay(200); }
            } while (DateTime.UtcNow < end);
            File.WriteAllText(Path.Combine(resultDirectory, "workspace.json"), JsonSerializer.Serialize(new {
                passed = failure == null && cleaned, realWebView2 = true, serverStopped = true, windowsClosed = Windows().Length == 0,
                privateProfileRemoved = cleaned, failureType = failure?.GetType().Name,
                syntheticLocalLifecycle = failure == null,
                syntheticLocalEntryNavigation = failure == null,
                warmChatWindowReuse = failure == null, nativeLaunchQueueDelegation = failure == null,
                singleProcessRestartMetadata = failure == null, restartPreparationCancellation = failure == null,
                syntheticNativeUpdateCorrelation = failure == null, nativeUpdatePrecommitRefusal = failure == null,
                syntheticNativeReadCommandAdmission = failure == null,
                selectionGenerationRaces = failure == null, pendingBrowserEntryFenced = failure == null,
                startupRecoveryWindowReuse = failure == null, captionCaptureTransactions = failure == null,
                staleRegistrationTerminal = failure == null, observeOnlyStartupRetry = failure == null,
                stalledStartupOfflineSettings = failure == null, sameComputerPendingEntryPreserved = failure == null,
                emptyWindowHostSettings = failure == null,
                integratedHeader = failure == null, realZoom = failure == null,
                scope = "Real WebView2 and HTTP loopback pages; fake local owner, update helper and synthetic login/redemption for navigation/uncertainty. No actual HTTPS, CLI grant, installation, account, managed service, native update COMMIT or two-process restart acceptance"
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        Require(cleaned, "Private workspace profiles remain; preserve this failed cleanup result.");
    }
    private static async Task<ClientController> RestartWorkspaceNative(ClientController owner, Registration first,
        Registration other, string state, SyntheticInstalledService local)
    {
        foreach (var window in Windows()) window.Close();
        var serviceChanges = local.Changes;
        var localBinding = owner.Preferences.LocalInstallation;
        owner.OpenComputer(first.Id, newWindow: true); await Until(() => Windows().Length == 1);
        var firstWindow = Windows().Single(); await Ready(firstWindow);
        await owner.SwitchComputer(firstWindow, other.Id); await Ready(firstWindow);
        await owner.SwitchComputer(firstWindow, first.Id);
        owner.OpenComputer(first.Id, newWindow: true); await Until(() => Windows().Length == 2);
        await Ready(Windows().Single(x => x != firstWindow));
        var retained = Windows().SelectMany(x => x.RetainedViews).ToArray();
        Require(retained.Length == 3 && retained.Select(x => x.ViewId).Distinct().Count() == 3,
            "Independent windows or hidden views shared their restart identity.");
        foreach (var view in retained)
        {
            var browser = Descendant<WorkspaceBrowser>(view.Root, visibleOnly: false)!;
            Require(await browser.CoreWebView2.ExecuteScriptAsync("window.amplifierView.id") == JsonSerializer.Serialize(view.ViewId),
                "Document-start metadata did not bind the retained view.");
            await browser.CoreWebView2.ExecuteScriptAsync("""
                window.restartCancels = 0;
                window.amplifierViewLifecycle = {
                  prepareRestart: async requestId => ({version:1,viewId:amplifierView.id,requestId,
                    ready:!window.restartRefuse,...(window.restartRefuse ? {reason:'unsaved-editor'} : {})}),
                  cancelRestart: () => { window.restartCancels++; }
                };
                """);
        }
        var hidden = retained.Single(x => x.Registration.Id == other.Id);
        var hiddenBrowser = Descendant<WorkspaceBrowser>(hidden.Root, visibleOnly: false)!;
        await hiddenBrowser.CoreWebView2.ExecuteScriptAsync("localStorage.setItem('workspace-check-recovery:' + amplifierView.id, 'kept')");
        await hiddenBrowser.CoreWebView2.ExecuteScriptAsync("window.restartRefuse = true");
        Require(!await owner.PrepareAppRestart(default) && Windows().All(x => x.IsEnabled)
            && owner.Preferences.WorkspaceRestart == null && local.Changes == serviceChanges,
            "A hidden refusal closed windows, saved readiness or affected the service.");
        await hiddenBrowser.CoreWebView2.ExecuteScriptAsync("window.restartRefuse = false");
        Require(await owner.PrepareAppRestart(default) && owner.AppRestartReady && Windows().All(x => !x.IsEnabled),
            "All-view preparation did not preserve native input fencing through readiness.");
        firstWindow.Close();
        Require(Windows().Length == 2 && !await owner.PrepareQuit(() => true) && local.Changes == serviceChanges,
            "Prepared restart entered normal Quit or allowed a window to close early.");
        await owner.CancelAppRestart();
        Require(Windows().All(x => x.IsEnabled) && owner.Preferences.WorkspaceRestart == null && !owner.AppRestartReady,
            "Restart cancellation left native windows disabled or exit authorized.");
        Require(await owner.PrepareAppRestart(default), "A new explicit preparation did not resume after cancellation.");
        var targetWindow = Windows().Single(x => x != firstWindow);
        var targetBrowser = await Ready(targetWindow);
        owner.Activate(new(first.Id, "after-restart-cancel"));
        await Until(() => Windows().All(x => x.IsEnabled) && !owner.AppRestartReady);
        await UntilScript(targetBrowser, "window.selectedChat", "\"after-restart-cancel\"");
        Require(Windows().Length == 2 && owner.Preferences.WorkspaceRestart == null && local.Changes == serviceChanges,
            "New native intent failed to cancel restart, replayed it or changed service state.");
        firstWindow.ToggleFullScreen();
        Require(await owner.PrepareAppRestart(default), "A new explicit preparation did not resume after cancellation.");
        var snapshot = owner.Preferences.WorkspaceRestart!;
        owner.Dispose();
        var restored = new ClientController(state, localService: local);
        try
        {
            await restored.RestoreAppRestart();
            Require(Windows().Length == 2 && restored.Preferences.WorkspaceRestart == null
                && restored.Preferences.LocalInstallation == localBinding && local.Changes == serviceChanges,
                "Native metadata restoration changed lifecycle state or replayed an action.");
            foreach (var window in Windows()) await Ready(window);
            var ids = Windows().SelectMany(x => x.RetainedViews).Select(x => x.ViewId).Order().ToArray();
            Require(ids.SequenceEqual(snapshot.Windows.SelectMany(x => x.Views).Select(x => x.Id).Order()),
                "Native recreation lost hidden or independent retained-view identities.");
            Require(Windows().Select(x => x.RestartState().ActiveViewId).Order().SequenceEqual(snapshot.Windows.Select(x => x.ActiveViewId).Order()),
                "Native recreation changed a window's selected computer view.");
            Require(Windows().Count(x => x.RestartState().FullScreen) == 1,
                "Native recreation discarded the window's fullscreen presentation.");
            restored.OpenComputer(first.Id, newWindow: true); await Until(() => Windows().Length == 3);
            Require(Windows().SelectMany(x => x.RetainedViews).Select(x => x.ViewId).Distinct().Count() == 4,
                "An unrelated new window reused a recovered view ID.");
            return restored;
        }
        catch { restored.Dispose(); throw; }
    }
    private static void Capture(Window window, string directory, string name)
    {
        window.UpdateLayout();
        DwmFlush();
        var hwnd = new WindowInteropHelper(window).Handle;
        Require(GetWindowRect(hwnd, out var bounds), "Could not measure the synthetic window.");
        using var bitmap = new System.Drawing.Bitmap(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bitmap.Size);
        bitmap.Save(Path.Combine(directory, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
    }
    private static async Task CaptionVisuals(WorkspaceWindow window, WorkspaceBrowser view, string directory)
    {
        GetCursorPos(out var previousCursor);
        try
        {
        foreach (var dark in new[] { false, true })
        foreach (var maximized in new[] { false, true })
        {
            window.WindowState = maximized ? WindowState.Maximized : WindowState.Normal;
            window.BringForward();
            await view.CoreWebView2.ExecuteScriptAsync(dark
                ? "window.headerBackground='#202020'; document.body.style.background='#202020'; document.body.style.color='white'; header()"
                : "window.headerBackground='#F3F3F3'; document.body.style.background='#F3F3F3'; document.body.style.color='black'; header()");
            await Until(() => window.IntegratedHeader);
            var inside = ((FrameworkElement)window.Content).PointToScreen(new Point(100, 100));
            SetCursorPos((int)inside.X, (int)inside.Y);
            await Settled(window); // Stable native geometry and DWM transition, no hover/pressed pixels.
            var caption = Descendant<CaptionButtons>(window) ?? throw new InvalidDataException("Caption visual is missing.");
            Require(caption.Bounds.Width >= 120 && caption.Bounds.Height == 36,
                "Visible caption strip was not laid out.");
            var area = caption.Bounds;
            Require(caption.Hit(new Point(area.Left, area.Bottom)) == 0
                && caption.Hit(new Point(area.Right, area.Top)) == 0, "Caption bounds included web row 36 or its right edge.");
            for (var i = 0; i < 3; i++)
                Require(Hit(window, caption.PointToScreen(new Point(area.Left + area.Width * (i + .5) / 3, area.Top + 18)))
                    == (i == 0 ? 8 : i == 1 ? 9 : 20), "Caption pixels and native hit targets disagree.");
            var prefix = "caption-" + (dark ? "dark-" : "light-") + (maximized ? "maximized" : "restored");
            if (maximized)
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                Require(GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor), "Could not measure the monitor work area.");
                var topLeft = caption.PointToScreen(area.TopLeft);
                var bottomRight = caption.PointToScreen(area.BottomRight);
                var contentTop = view.PointToScreen(new Point()).Y;
                Require(Math.Abs(topLeft.Y - monitor.Work.Top) < .01 && Math.Abs(bottomRight.X - monitor.Work.Right) < .01
                    && Math.Abs(contentTop - monitor.Work.Top) < .01, "Maximized caption or web header is clipped by the invisible frame.");
                Require(Hit(window, new Point(monitor.Work.Right - 1, monitor.Work.Top)) == 20,
                    "The top-right screen corner lost its Close target.");
                var widths = Enumerable.Range(0, 3).Select(i => {
                    var left = topLeft.X + i * (bottomRight.X - topLeft.X) / 3;
                    var right = left + (bottomRight.X - topLeft.X) / 3;
                    return Math.Min(monitor.Work.Right, right) - Math.Max(monitor.Work.Left, left);
                }).ToArray();
                Require(widths.Max() - widths.Min() < .01, "The visible Close width differs from Minimize/Maximize.");
                File.WriteAllText(Path.Combine(directory, prefix + "-geometry.json"), JsonSerializer.Serialize(new {
                    dpi = VisualTreeHelper.GetDpi(window).PixelsPerDip,
                    margin = ((FrameworkElement)window.Content).Margin,
                    visibleWidths = widths, visibleHeight = bottomRight.Y - topLeft.Y,
                    headerTopOffset = contentTop - monitor.Work.Top, captionTopOffset = topLeft.Y - monitor.Work.Top,
                    rightClipping = bottomRight.X - monitor.Work.Right
                }));
            }
            Capture(window, directory, prefix);
            // Deactivate with another owned synthetic window, never a user's app.
            var inactive = new Window { Width = 100, Height = 100, Left = window.Left + 80, Top = window.Top + 120,
                WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false };
            inactive.Show(); inactive.Activate(); await Settled(window);
            Require(!window.IsActive, "Inactive caption capture remained active.");
            Capture(window, directory, prefix + "-inactive");
            inactive.Close(); window.BringForward(); await Settled(window);
            var close = caption.PointToScreen(new Point(area.Right - area.Width / 6, 18));
            SetCursorPos((int)close.X, (int)close.Y); await Task.Delay(250);
            Capture(window, directory, prefix + "-close-hover");
            OwnedMouse(window, 0x2); await Task.Delay(100);
            Capture(window, directory, prefix + "-close-pressed");
            // Leave the target before release; do not close the test window.
            var center = caption.PointToScreen(new Point(100, 100));
            SetCursorPos((int)center.X, (int)center.Y); OwnedMouse(window, 0x4);
            Require(await view.CoreWebView2.ExecuteScriptAsync("amplifierWindow.getState().rect.height") == "36",
                "Reported header height differs from caption pixels.");
        }
        window.WindowState = WindowState.Normal;
        await view.CoreWebView2.ExecuteScriptAsync("window.headerBackground='#18202A'; header()");
        await Settled(window);
        var controls = Descendant<CaptionButtons>(window)!;
        var maximize = controls.PointToScreen(new Point(controls.Bounds.Left + controls.Bounds.Width / 2, 18));
        SetCursorPos((int)maximize.X, (int)maximize.Y); await Task.Delay(1500);
        Capture(window, directory, "caption-snap-hover");
        OwnedMouse(window, 0x2); OwnedMouse(window, 0x4);
        await Until(() => window.WindowState == WindowState.Maximized);
        await Settled(window);
        Capture(window, directory, "caption-click-maximized");
        var minimize = controls.PointToScreen(new Point(controls.Bounds.Left + controls.Bounds.Width / 6, 18));
        SetCursorPos((int)minimize.X, (int)minimize.Y);
        OwnedMouse(window, 0x2); OwnedMouse(window, 0x4);
        await Until(() => window.WindowState == WindowState.Minimized);
        window.BringForward();
        await Until(() => window.WindowState != WindowState.Minimized);
        SystemCommands.RestoreWindow(window);
        await Until(() => window.WindowState == WindowState.Normal);
        await Settled(window);
        // Exercise the real per-monitor DPI values already configured on this
        // machine, without changing display settings or moving anyone else's UI.
        var handle = new WindowInteropHelper(window).Handle;
        Require(GetWindowRect(handle, out var originalBounds), "Could not retain test-window placement.");
        var monitorIndex = 0;
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            window.WindowState = WindowState.Normal;
            Require(SetWindowPos(handle, 0, screen.WorkingArea.Left + 50, screen.WorkingArea.Top + 50, 900, 600, 0x14),
                "Could not place the owned test window on its monitor.");
            await Settled(window);
            window.WindowState = WindowState.Maximized;
            await Until(() => window.IntegratedHeader);
            await Settled(window);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            Require(GetMonitorInfo(MonitorFromWindow(handle, 2), ref info), "Could not measure the selected monitor.");
            var firstPixel = controls.PointToScreen(controls.Bounds.TopLeft);
            var lastPixel = controls.PointToScreen(controls.Bounds.BottomRight);
            var width = (lastPixel.X - firstPixel.X) / 3;
            var headerTop = view.PointToScreen(new Point()).Y - info.Work.Top;
            Require(Math.Abs(firstPixel.Y - info.Work.Top) < .01 && Math.Abs(lastPixel.X - info.Work.Right) < .01
                && Math.Abs(headerTop) < .01 && Math.Abs(width - Math.Round(width)) < .01
                && Hit(window, new Point(info.Work.Right - 1, info.Work.Top)) == 20,
                "Per-monitor maximized frame or caption geometry is clipped.");
            var prefix = "caption-monitor-" + monitorIndex++;
            var dpi = VisualTreeHelper.GetDpi(window);
            File.WriteAllText(Path.Combine(directory, prefix + "-geometry.json"), JsonSerializer.Serialize(new {
                dpi = dpi.DpiScaleX, margin = ((FrameworkElement)window.Content).Margin,
                visibleWidths = new[] { width, width, width }, visibleHeight = lastPixel.Y - firstPixel.Y,
                headerTopOffset = headerTop, captionTopOffset = firstPixel.Y - info.Work.Top,
                rightClipping = lastPixel.X - info.Work.Right
            }));
            Capture(window, directory, prefix);
        }
        window.WindowState = WindowState.Normal;
        Require(SetWindowPos(handle, 0, originalBounds.Left, originalBounds.Top,
            originalBounds.Right - originalBounds.Left, originalBounds.Bottom - originalBounds.Top, 0x14),
            "Could not restore the owned test-window placement.");
        await Settled(window);
        await Until(() => window.WindowState == WindowState.Normal);
        await Settled(window);
        Require(window.IntegratedHeader && window.WindowState == WindowState.Normal,
            "Caption transaction test did not restore integrated normal chrome.");
        // Native message transactions: release coordinates belong to the input
        // message even when the global pointer has since moved elsewhere.
        SendMessage(handle, 0xA1, 8, 0);
        Require(GetCapture() == handle, "Caption press failed to acquire capture.");
        SendMessage(handle, 0x1F, 0, 0);
        Require(GetCapture() != handle && !controls.Pressed, "Cancel mode retained caption capture.");
        SendMessage(handle, 0xA1, 8, 0); SendMessage(handle, 0x6, 0, 0);
        Require(GetCapture() != handle && !controls.Pressed, "Deactivation retained caption capture.");
        var thief = new Window { Width = 100, Height = 100, ShowInTaskbar = false };
        thief.Show(); window.BringForward();
        var thiefHandle = new WindowInteropHelper(thief).Handle;
        SendMessage(handle, 0xA1, 8, 0); SetCapture(thiefHandle);
        SendMessage(handle, 0x1F, 0, 0);
        Require(GetCapture() == thiefHandle && !controls.Pressed, "Caption cancellation released another owner's capture.");
        ReleaseCapture(); thief.Close();
        await Until(() => window.IntegratedHeader && window.WindowState == WindowState.Normal);
        // Signed negative client coordinates cancel even while the pointer is
        // physically over the same Minimize control.
        minimize = controls.PointToScreen(new Point(controls.Bounds.Left + controls.Bounds.Width / 6, 18));
        SetCursorPos((int)minimize.X, (int)minimize.Y);
        SendMessage(handle, 0xA1, 8, 0);
        Require(GetCapture() == handle && controls.Pressed, "Signed-coordinate test did not enter our caption transaction.");
        SendMessage(handle, 0x202, 0, unchecked((nint)((uint)(ushort)-2 | ((uint)(ushort)-3 << 16))));
        await Task.Delay(100);
        Require(window.WindowState == WindowState.Normal, "Caption release used cursor position instead of signed message coordinates: "
            + window.WindowState + ", integrated=" + window.IntegratedHeader + ", captured=" + (GetCapture() == handle) + ", hot=" + controls.Hot);
        var release = new CursorPoint { X = (int)minimize.X, Y = (int)minimize.Y };
        Require(ScreenToClient(handle, ref release), "Could not measure client release coordinates.");
        var outside = controls.PointToScreen(new Point(100, 100));
        SetCursorPos((int)outside.X, (int)outside.Y);
        SendMessage(handle, 0xA1, 8, 0);
        SendMessage(handle, 0x202, 0, (nint)((uint)(ushort)release.X | ((uint)(ushort)release.Y << 16)));
        await Until(() => window.WindowState == WindowState.Minimized);
        window.BringForward();
        }
        finally
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (GetCapture() == hwnd) SendMessage(hwnd, 0x1F, 0, 0);
            SetCursorPos(previousCursor.X, previousCursor.Y);
        }
    }
    private static async Task Settled(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        GetWindowRect(hwnd, out var previous);
        var stable = 0;
        while (stable < 4)
        {
            await Task.Delay(100); GetWindowRect(hwnd, out var current);
            stable = current.Equals(previous) ? stable + 1 : 0; previous = current;
        }
        DwmFlush();
    }
    private static void OwnedMouse(Window window, uint flags)
    {
        Require(GetCursorPos(out var point)
            && GetAncestor(WindowFromPoint(point), 2) == new WindowInteropHelper(window).Handle,
            "Refused global input: our synthetic window is not under the cursor.");
        mouse_event(flags, 0, 0, 0, 0);
    }
    private static async Task StartupVisuals(ClientController owner, SyntheticInstalledService local,
        LocalInstallation managed, string directory)
    {
        var selected = owner.Preferences.Services.Single(x => x.Id == managed.RegistrationId);
        var before = Windows();
        var previousFinish = owner.Preferences.Finish;
        // Change only THIS synthetic test process, never Windows/user settings.
#pragma warning disable WPF0001
        var previousTheme = Application.Current.ThemeMode;
#pragma warning restore WPF0001
        // Block a read, not a command. Cold/reopen must paint before this resolves.
        foreach (var reopen in new[] { false, true })
        {
            owner.Preferences.Finish = reopen ? "dark" : "clear";
#pragma warning disable WPF0001
            // Deliberately oppose Tempo Finish to prove it has no theme authority.
            Application.Current.ThemeMode = reopen ? ThemeMode.Light : ThemeMode.Dark;
#pragma warning restore WPF0001
            local.PendingObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var startingCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveFirstFrame()
            {
                var opening = Windows().Single(x => !before.Contains(x));
                opening.StartupPainted += async () => {
                    Require(opening.StartupState == StartupStage.Starting, "Service observation preceded the first Starting frame.");
                    // Only this fixture holds the initial milestone while DWM's
                    // opening animation settles; production has no subscriber
                    // and gains no delay or fabricated progress timer.
                    await Settled(opening);
                    Require(opening.StartupState == StartupStage.Starting, "The initial capture advanced to Connecting before it settled.");
                    Capture(opening, directory, reopen ? "startup-reopen-starting" : "startup-cold-starting");
                    startingCaptured.TrySetResult();
                };
            }
            if (!reopen) { owner.OpenComputer(selected.Id); ObserveFirstFrame(); }
            else
            {
                var name = ActivationPipe.Name(true) + ".Startup." + Guid.NewGuid().ToString("N");
                using var pipe = new ActivationPipe(name, command => Application.Current.Dispatcher.InvokeAsync(async () => {
                    await owner.ActivateNative(command); ObserveFirstFrame();
                }).Task.Unwrap());
                await ActivationPipe.Forward(name, new(new(selected.Id)));
            }
            var window = Windows().Single(x => !before.Contains(x));
            Require(window.IsVisible && window.StartupState is StartupStage.Starting or StartupStage.ConnectingLocal,
                "Launch waited for the service before showing Starting Amplifier.");
            await startingCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(200);
            Require(window.StartupState == StartupStage.ConnectingLocal, "The real observation milestone was not displayed.");
            Capture(window, directory, reopen ? "startup-reopen-connecting" : "startup-cold-connecting");
            var panel = Descendant<StartupPanel>(window)!;
            Require(panel.Dark == !reopen, "Startup panel followed Tempo Finish instead of the actual app theme.");
            File.WriteAllText(Path.Combine(directory, reopen ? "startup-reopen-theme.json" : "startup-cold-theme.json"),
                JsonSerializer.Serialize(new { appTheme = reopen ? "light" : "dark", tempoFinish = owner.Preferences.Finish,
                    panelDark = panel.Dark, background = ((SolidColorBrush)panel.Background).Color.ToString() }));
            panel.State.CheckElapsed(WorkspaceStartup.StallAfter);
            panel.Advance(StartupStage.ConnectingLocal);
            Require(panel.State.Stage == StartupStage.Stalled, "A late milestone restarted a stalled spinner.");
            await Task.Delay(100); // Present the changed text before the physical screenshot.
            Capture(window, directory, reopen ? "startup-reopen-stalled" : "startup-cold-stalled");
            window.Close();
            local.PendingObservation.SetResult(new(managed.Home, managed.Origin, "running", true));
            local.PendingObservation = null;
            await Task.Delay(100);
            Require(Windows().SequenceEqual(before), "A closed startup reopened after a late observation.");
        }
        owner.Preferences.Finish = previousFinish;
#pragma warning disable WPF0001
        Application.Current.ThemeMode = previousTheme;
#pragma warning restore WPF0001
    }
    private static async Task NativeUpdateWorkspace(ClientController owner, Registration registration,
        string state, SyntheticInstalledService local)
    {
        var windows = Windows();
        var serviceChanges = local.Changes;
        var originalBinding = owner.Preferences.LocalInstallation!;
        Require(local.State == "running" && originalBinding != null,
            "Native update checks need the fixture's already running installed service.");
        foreach (var window in windows) await Ready(window);
        var entryCount = local.Entries;
        var retained = windows.SelectMany(x => x.RetainedViews).ToArray();
        var metadata = windows.Select(x => x.RestartState()).ToArray();
        bool SameMetadata(WorkspaceWindowState[] current) => current.Length == metadata.Length
            && metadata.All(before => current.Any(after => after.ActiveViewId == before.ActiveViewId
                && after.Views.SequenceEqual(before.Views)));
        var hidden = retained.Single(x => !metadata.Any(window => window.ActiveViewId == x.ViewId));
        var hiddenWindow = windows.Single(x => x.RetainedViews.Contains(hidden));
        var hiddenBrowser = Descendant<WorkspaceBrowser>(hidden.Root, visibleOnly: false)!;
        Require(hidden.Dormant && hiddenBrowser.CoreWebView2 == null,
            "Restoring a hidden view opened a document before the person selected it.");
        static async Task InstallRestartReceiver(WorkspaceView view)
        {
            var browser = Descendant<WorkspaceBrowser>(view.Root, visibleOnly: false)!;
            await UntilScript(browser, "Boolean(document.getElementById('workspace-check'))", "true");
            Require(await browser.CoreWebView2.ExecuteScriptAsync("window.amplifierView.id") == JsonSerializer.Serialize(view.ViewId),
                "A restored document lost its browser-recovery view identity.");
            await browser.CoreWebView2.ExecuteScriptAsync("""
                window.nativeUpdateDraft = 'kept'; window.nativeUpdateCancels = 0;
                window.amplifierViewLifecycle = {
                  prepareRestart: async requestId => ({version:1,viewId:amplifierView.id,requestId,
                    ready:!window.nativeUpdateRefuse,...(window.nativeUpdateRefuse ? {reason:'unsaved-editor'} : {})}),
                  cancelRestart: () => { window.nativeUpdateCancels++; }
                };
                """);
        }
        var activeWithoutReceiver = retained.First(x => windows.Any(window => window.IsCurrent(x)));
        foreach (var view in retained.Where(x => x != hidden && x != activeWithoutReceiver))
            await InstallRestartReceiver(view);
        var activeBrowser = Descendant<WorkspaceBrowser>(activeWithoutReceiver.Root, visibleOnly: false)!;
        Require(await activeBrowser.CoreWebView2.ExecuteScriptAsync("typeof window.amplifierViewLifecycle") == "\"undefined\"",
            "The missing active receiver check already had a lifecycle owner.");
        Require(!await owner.PrepareAppRestart(default) && !owner.AppRestartReady
            && owner.Preferences.WorkspaceRestart == null && windows.SequenceEqual(Windows()) && windows.All(x => x.IsEnabled)
            && hidden.Dormant && hiddenBrowser.CoreWebView2 == null
            && SameMetadata(windows.Select(x => x.RestartState()).ToArray())
            && local.Changes == serviceChanges && local.Entries == entryCount,
            "A missing active receiver authorized exit or changed restored workspaces or the service.");
        await InstallRestartReceiver(activeWithoutReceiver);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Require(await owner.PrepareAppRestart(default) && owner.AppRestartReady && windows.All(x => !x.IsEnabled)
                && owner.Preferences.WorkspaceRestart is { } snapshot && SameMetadata(snapshot.Windows.ToArray())
                && hidden.Dormant && hiddenBrowser.CoreWebView2 == null
                && local.Changes == serviceChanges && local.Entries == entryCount,
                "Repeated restart preparation required visiting a dormant computer or changed its recovery metadata.");
            await owner.CancelAppRestart();
            Require(!owner.AppRestartReady && owner.Preferences.WorkspaceRestart == null
                && windows.SequenceEqual(Windows()) && windows.All(x => x.IsEnabled)
                && SameMetadata(windows.Select(x => x.RestartState()).ToArray())
                && hidden.Dormant && hiddenBrowser.CoreWebView2 == null
                && local.Changes == serviceChanges && local.Entries == entryCount,
                "Restart cancellation activated a dormant computer or lost retained workspace metadata.");
        }
        var commands = local.NativeCommands;
        var checkedBeforeLaunch = 0;
        local.BeforeNativeCommand = (binding, intent) => {
            var saved = AtomicFile.Read(Path.Combine(state, "preferences.json"), Preferences.ForNewUser);
            Require(intent.IsValid && binding.NativeRequest == intent && saved.LocalInstallation?.NativeRequest == intent
                && owner.Preferences.LocalInstallation?.NativeRequest == intent,
                "The exact native command ID/action was not persisted before invoking the installed owner.");
            checkedBeforeLaunch++;
        };
        await owner.CheckNativeStatus();
        var observation = owner.NativeMaintenance;
        Require(owner.CanCheckNative && owner.CanUpdateNative && !owner.CanFinishNative
            && local.NativeCommands == commands && local.Changes == serviceChanges,
            "Reading native update availability sent a command or inferred a ready helper.");
        async Task CommandDuringObservation(string action)
        {
            var before = local.NativeCommands;
            var reads = local.NativeObservations;
            var current = owner.NativeMaintenance!;
            var read = new TaskCompletionSource<NativeMaintenance>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingMaintenance = read; local.PendingNativeReply = reply;
            var observing = owner.CheckNativeStatus();
            Task command = Task.CompletedTask;
            try
            {
                Require(!observing.IsCompleted && owner.CanCheckNative && owner.CanUpdateNative,
                    "A passive read disabled an otherwise available explicit native command.");
                await owner.CheckNativeStatus();
                Require(local.NativeObservations == reads + 1, "A passive read spawned a second observer.");
                command = owner.RunNativeCommand(action);
                var intent = owner.Preferences.LocalInstallation!.NativeRequest;
                var saved = AtomicFile.Read(Path.Combine(state, "preferences.json"), Preferences.ForNewUser);
                Require(!command.IsCompleted && owner.NativeUpdateBusy && intent?.Action == action
                    && saved.LocalInstallation?.NativeRequest == intent && local.NativeCommands == before,
                    "An explicit command was dropped or sent before its saved intent and shared read completed.");
                await owner.RunNativeCommand("updates.check");
                await owner.RunNativeCommand("updates.install");
                Require(local.NativeCommands == before && local.NativeObservations == reads + 2,
                    "A busy native command admitted another command or observation.");
                local.PendingMaintenance = null;
                read.SetResult(current with { LastCheck = current.LastCheck + 1 });
                await observing;
                Require(ReferenceEquals(owner.NativeMaintenance, current)
                    && owner.Preferences.LocalInstallation!.NativeRequest == intent && owner.NativeUpdateBusy,
                    "A stale passive result replaced the explicit command's state or saved intent.");
                reply.SetResult(); await command;
                Require(local.NativeCommands == before + 1 && local.LastNativeCommand == intent,
                    "The shared read did not lead to exactly one command with its original intent.");
            }
            finally
            {
                local.PendingMaintenance = null; local.PendingNativeReply = null;
                read.TrySetResult(current); reply.TrySetResult();
                await Task.WhenAll(observing, command);
            }
        }
        await CommandDuringObservation("updates.check");
        var checkIntent = owner.Preferences.LocalInstallation!.NativeRequest!;
        Require(checkIntent is { Action: "updates.check" } && checkIntent == local.LastNativeCommand
            && local.NativeCommands == commands + 1 && checkedBeforeLaunch == 1
            && ReferenceEquals(owner.NativeMaintenance, observation)
            && owner.NativeUpdateMessage?.StartsWith("Check requested.", StringComparison.Ordinal) == true
            && !owner.CanFinishNative,
            "Accepted Check claimed completion, changed the observation, or lost the saved request.");
        await owner.CheckNativeStatus();
        Require(owner.Preferences.LocalInstallation!.NativeRequest == checkIntent
            && owner.NativeMaintenance?.LastCheck == observation!.LastCheck,
            "A passive unchanged observation manufactured completion of an accepted Check.");
        await CommandDuringObservation("updates.install");
        var installIntent = owner.Preferences.LocalInstallation!.NativeRequest!;
        Require(installIntent is { Action: "updates.install" } && installIntent.Id != checkIntent.Id
            && local.NativeCommands == commands + 2 && checkedBeforeLaunch == 2
            && !owner.CanCheckNative && !owner.CanUpdateNative && !owner.CanFinishNative,
            "Accepted Update was mistaken for completion or allowed another unobserved preparation.");
        await owner.RunNativeCommand("updates.install");
        await owner.RunNativeCommand("updates.check");
        await owner.CheckNativeStatus();
        Require(local.NativeCommands == commands + 2 && owner.Preferences.LocalInstallation!.NativeRequest == installIntent
            && !owner.CanUpdateNative && !owner.CanFinishNative,
            "Missing native projection replayed or restaged the saved Update.");

        var operation = Guid.NewGuid().ToString("N");
        var ready = new NativeUpdateRequest(installIntent.Id, operation, "native-ready", true,
            new string('a', 64), "recommended", "Reopen to finish the app update.");
        local.NativeState = local.NativeState with { NativeUpdate = ready with { RequestId = Guid.NewGuid().ToString("N") } };
        await owner.CheckNativeStatus();
        Require(owner.Preferences.LocalInstallation!.NativeRequest == installIntent && !owner.CanFinishNative && !owner.CanUpdateNative,
            "Another request's ready projection authorized finishing this Update.");
        await owner.ReopenForNativeUpdate();
        Require(local.NativeFinishes == 0, "A mismatched request launched the native finish helper.");
        local.NativeState = local.NativeState with { NativeUpdate = ready with {
            Status = "waiting-for-service", ReadyToExit = false, RequestSha256 = null, Message = "Updating the service." } };
        await owner.CheckNativeStatus();
        local.LoseMaintenanceReply = true;
        await owner.CheckNativeStatus();
        Require(owner.NativeMaintenance == null && local.NativeFinishes == 0 && local.NativeCommands == commands + 2,
            "A temporary service restart observation replayed the accepted Update.");
        local.NativeState = local.NativeState with { NativeUpdate = ready with {
            Status = "preparing", ReadyToExit = false, RequestSha256 = null, Message = "Preparing the app." } };
        await owner.CheckNativeStatus();
        Require(owner.Preferences.LocalInstallation!.NativeRequest == null && !owner.CanUpdateNative && !owner.CanFinishNative
            && AtomicFile.Read(Path.Combine(state, "preferences.json"), Preferences.ForNewUser).LocalInstallation?.NativeRequest == null,
            "A correlated preparation either retained the duplicate request fence or authorized early finish/restaging.");
        var refused = new SyntheticNativeFinish { RefuseReady = true };
        local.NextNativeFinish = refused;
        local.NativeState = local.NativeState with { NativeUpdate = ready };
        // No second click, visible Settings pane or another install command:
        // the original Update action carries through to its exact ready result.
        await owner.CheckNativeStatus();
        Require(refused.ReadyCalls == 1 && refused.Commits == 0 && refused.Disposed
            && !owner.NativeUpdateBusy && !owner.AppRestartReady && owner.Preferences.WorkspaceRestart == null
            && windows.SequenceEqual(Windows()) && windows.All(x => x.IsEnabled) && local.Changes == serviceChanges
            && local.NativeFinishes == 1 && local.NativeCommands == commands + 2
            && owner.CanFinishNative && !owner.CanUpdateNative,
            "One Update did not enter its exact finish once, or refusal changed workspaces or the service.");
        await owner.CheckNativeStatus();
        Require(local.NativeFinishes == 1 && refused.ReadyCalls == 1 && owner.CanFinishNative,
            "A later observation retried the refused automatic finish instead of offering explicit recovery.");

        foreach (var changed in new[] {
            ready with { RequestId = Guid.NewGuid().ToString("N") },
            ready with { Operation = Guid.NewGuid().ToString("N") },
            ready with { RequestSha256 = new string('b', 64) } })
        {
            await owner.CheckNativeStatus();
            var read = new TaskCompletionSource<NativeMaintenance>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingMaintenance = read;
            var unexpected = new SyntheticNativeFinish { RefuseReady = true };
            local.NextNativeFinish = unexpected;
            var observing = owner.CheckNativeStatus();
            var reopeningChanged = owner.ReopenForNativeUpdate();
            try
            {
                Require(!observing.IsCompleted && !reopeningChanged.IsCompleted && owner.NativeUpdateBusy,
                    "Explicit Reopen did not await the existing observation.");
                local.PendingMaintenance = null;
                read.SetResult(local.NativeState with { NativeUpdate = changed });
                await Task.WhenAll(observing, reopeningChanged);
                Require(local.NativeFinishes == 1 && unexpected.ReadyCalls == 0 && unexpected.Commits == 0
                    && !owner.NativeUpdateBusy && windows.All(x => x.IsEnabled),
                    "Changed readiness launched a helper or left the native command busy.");
            }
            finally
            {
                local.PendingMaintenance = null; read.TrySetResult(local.NativeState with { NativeUpdate = changed });
                await Task.WhenAll(observing, reopeningChanged);
                local.NextNativeFinish = null;
            }
        }
        await owner.CheckNativeStatus();

        var waiting = new SyntheticNativeFinish { WaitForCancellation = true };
        local.NextNativeFinish = waiting;
        var target = windows.First(x => x.RegistrationId == registration.Id);
        target.BringForward(); await Until(() => target.IsActive);
        var targetBrowser = await Ready(target);
        var finishRead = new TaskCompletionSource<NativeMaintenance>(TaskCreationOptions.RunContinuationsAsynchronously);
        local.PendingMaintenance = finishRead;
        var finishingObservation = owner.CheckNativeStatus();
        var reopening = owner.ReopenForNativeUpdate();
        try
        {
            Require(!finishingObservation.IsCompleted && !reopening.IsCompleted && owner.NativeUpdateBusy,
                "Explicit Reopen was dropped during a passive observation.");
            await owner.ReopenForNativeUpdate();
            Require(local.NativeFinishes == 1, "A held read launched a helper or admitted a second Reopen.");
            local.PendingMaintenance = null; finishRead.SetResult(local.NativeState);
            await finishingObservation; await waiting.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Require(owner.NativeUpdateBusy && local.NativeFinishes == 2 && waiting.ReadyCalls == 1 && waiting.Commits == 0,
                "The shared read did not enter exactly one blocked helper attempt.");
            owner.Activate(new(registration.Id, "after-native-update-cancel"));
            await reopening;
        }
        finally
        {
            local.PendingMaintenance = null; finishRead.TrySetResult(local.NativeState);
            await owner.CancelAppRestart();
            await Task.WhenAll(finishingObservation, reopening);
        }
        await UntilScript(targetBrowser, "window.selectedChat", "\"after-native-update-cancel\"");
        Require(waiting.Cancelled && waiting.Commits == 0 && waiting.Disposed && !owner.NativeUpdateBusy
            && windows.SequenceEqual(Windows()) && windows.All(x => x.IsEnabled)
            && owner.Preferences.WorkspaceRestart == null && local.Changes == serviceChanges,
            "New explicit navigation did not cancel helper readiness or left the workspaces unusable.");

        // Only this separate live-hidden case visits the restored computer.
        // Once initialization starts it must never inherit dormant readiness.
        var previousComputer = hiddenWindow.RegistrationId!;
        var dormantRequest = Guid.NewGuid().ToString("N");
        Require(await hidden.PrepareRestart(dormantRequest, default) && hidden.RestartReady(dormantRequest),
            "The still-unvisited view lost its dormant preparation boundary.");
        await owner.SwitchComputer(hiddenWindow, hidden.Registration.Id);
        Require(!hidden.Dormant && !hidden.RestartReady(dormantRequest),
            "Initialization inherited readiness from a dormant view.");
        await hidden.CancelRestart(dormantRequest);
        Require(ReferenceEquals(await Ready(hiddenWindow), hiddenBrowser),
            "Selecting a restored computer replaced its retained view.");
        var hiddenCore = hiddenBrowser.CoreWebView2!;
        Require(await hiddenCore.ExecuteScriptAsync("localStorage.getItem('workspace-check-recovery:' + amplifierView.id)") == "\"kept\"",
            "Repeated unopened-view preparation lost browser-owned recovery storage.");
        await InstallRestartReceiver(hidden);
        await owner.SwitchComputer(hiddenWindow, previousComputer); await Ready(hiddenWindow);
        Require(!hidden.Dormant && SameMetadata(windows.Select(x => x.RestartState()).ToArray())
            && local.Changes == serviceChanges && local.Entries == entryCount,
            "Returning to the active computer changed hidden-view identity or lifecycle state.");
        await hiddenCore.ExecuteScriptAsync("window.nativeUpdateRefuse = true");
        var viewRefusal = new SyntheticNativeFinish();
        local.NextNativeFinish = viewRefusal;
        await owner.ReopenForNativeUpdate();
        Require(viewRefusal.ReadyCalls == 1 && viewRefusal.Commits == 0 && viewRefusal.Disposed
            && windows.All(x => x.IsEnabled) && !owner.AppRestartReady && owner.Preferences.WorkspaceRestart == null
            && local.Changes == serviceChanges,
            "A ready helper overrode a hidden document's refusal or changed the service.");
        await hiddenCore.ExecuteScriptAsync("window.nativeUpdateRefuse = false");
        foreach (var view in retained)
        {
            var browser = Descendant<WorkspaceBrowser>(view.Root, visibleOnly: false)!;
            Require(await browser.CoreWebView2.ExecuteScriptAsync("window.nativeUpdateDraft") == "\"kept\"",
                "Native update refusal/cancellation discarded a retained draft.");
        }

        // A later explicit command can lose its response. Its saved identity must
        // still fence duplicate preparation even when the earlier request failed.
        local.NativeState = local.NativeState with { NativeUpdate = ready with {
            Status = "failed", ReadyToExit = false, RequestSha256 = null, Message = "The preparation failed." } };
        await owner.CheckNativeStatus();
        Require(owner.CanUpdateNative, "An observed terminal request prevented a new explicit Update.");
        local.LoseNativeReply = true;
        await owner.RunNativeCommand("updates.install");
        var unknown = owner.Preferences.LocalInstallation!.NativeRequest!;
        local.NativeState = local.NativeState with { NativeUpdate = null, Phase = "staging", CanInstall = false,
            CurrentStatus = new("working", "Updating Amplifier", "The installed owner is preparing the update.") };
        await owner.CheckNativeStatus();
        await owner.RunNativeCommand("updates.install");
        Require(unknown is { Action: "updates.install" } && unknown.Id != installIntent.Id
            && owner.Preferences.LocalInstallation!.NativeRequest == unknown
            && AtomicFile.Read(Path.Combine(state, "preferences.json"), Preferences.ForNewUser).LocalInstallation?.NativeRequest == unknown
            && local.NativeCommands == commands + 3 && checkedBeforeLaunch == 3
            && !owner.CanUpdateNative && !owner.CanFinishNative && local.NativeFinishes == 3
            && local.Changes == serviceChanges && local.Entries == entryCount
            && (owner.Preferences.LocalInstallation with { NativeRequest = null }) == originalBinding,
            "Unknown Update was replayed, lost its identity, changed installation authority or touched the service.");
        local.NativeState = local.NativeState with { Phase = "idle", CanInstall = true,
            CurrentStatus = observation!.CurrentStatus, NativeUpdate = ready with { RequestId = unknown.Id } };
        await owner.CheckNativeStatus();
        Require(owner.CanFinishNative && local.NativeFinishes == 3 && local.NativeCommands == commands + 3,
            "A later ready receipt automatically reopened an Update whose original acceptance was uncertain.");
        using (var reopened = new ClientController(state, localService: local))
        {
            await reopened.CheckNativeStatus();
            Require(reopened.CanFinishNative && local.NativeFinishes == 3 && local.NativeCommands == commands + 3,
                "Reading a saved preparation after app startup replayed the previous process's continuation.");
        }
        local.NativeState = local.NativeState with { NativeUpdate = ready with {
            Status = "failed", ReadyToExit = false, RequestSha256 = null, Message = "The preparation failed." } };
        await owner.CheckNativeStatus();
        await owner.RunNativeCommand("updates.install");
        var unobserved = owner.Preferences.LocalInstallation!.NativeRequest!;
        local.LoseMaintenanceReply = true;
        await owner.CheckNativeStatus();
        Require(owner.NativeMaintenance == null && local.NativeFinishes == 3,
            "Unavailable status was treated as permission to finish the accepted Update.");
        local.NativeState = local.NativeState with { NativeUpdate = ready with { RequestId = unobserved.Id } };
        var recovered = new SyntheticNativeFinish { RefuseReady = true };
        local.NextNativeFinish = recovered;
        await owner.CheckNativeStatus();
        Require(owner.CanFinishNative && local.NativeFinishes == 4 && local.NativeCommands == commands + 4
            && recovered.ReadyCalls == 1 && recovered.Commits == 0,
            "The accepted Update did not continue once after its service status recovered.");
        await owner.CheckNativeStatus();
        Require(local.NativeFinishes == 4, "A refused continuation repeated after status recovery.");
        local.NativeState = local.NativeState with { NativeApplication = null, NativeUpdate = null, CanInstall = true };
        await owner.CheckNativeStatus();
        await owner.RunNativeCommand("updates.install");
        Require(owner.Preferences.LocalInstallation!.NativeRequest == null && owner.NativeMaintenance == null
            && local.NativeCommands == commands + 5 && local.NativeFinishes == 4,
            "A service-only Update waited for or attempted a desktop finish.");
        await owner.CheckNativeStatus();
        Require(local.NativeFinishes == 4, "Service-only status manufactured a desktop continuation.");

        // A lost reply is transport uncertainty, not an indefinite service-wide
        // lock. The current authenticated owner can permit a new explicit action
        // without reporting the earlier request successful or sending it again.
        foreach (var desktop in new[] { false, true })
        foreach (var outcome in new[] { "current", "available" })
        {
            local.NativeState = observation! with { NativeApplication = desktop ? observation.NativeApplication : null,
                NativeUpdate = null, CanInstall = true };
            await owner.CheckNativeStatus();
            var commandsBefore = local.NativeCommands;
            var finishesBefore = local.NativeFinishes;
            local.LoseNativeReply = true;
            await owner.RunNativeCommand("updates.install");
            var lost = owner.Preferences.LocalInstallation!.NativeRequest!;
            Require(lost is { Action: "updates.install" } && local.NativeCommands == commandsBefore + 1,
                "The lost command was not retained as one original intent.");
            local.LoseMaintenanceReply = true;
            await owner.CheckNativeStatus();
            Require(owner.NativeMaintenance == null && owner.Preferences.LocalInstallation!.NativeRequest == lost
                && !owner.CanUpdateNative && local.NativeCommands == commandsBefore + 1,
                "Unavailable owner status cleared or replayed an uncertain command.");
            foreach (var phase in new[] { "checking", "staging", "validating", "activating" })
            {
                local.NativeState = local.NativeState with { Phase = phase, CanInstall = false,
                    CurrentStatus = new("working", "Updating Amplifier", "Work is still active.") };
                await owner.CheckNativeStatus();
                Require(owner.Preferences.LocalInstallation!.NativeRequest == lost && !owner.CanUpdateNative,
                    "An active service operation lost its original transport intent.");
            }
            foreach (var phase in new[] { "waiting-for-service", "preparing", "ready", "native-ready", "unknown" })
            {
                var pending = ready with { RequestId = Guid.NewGuid().ToString("N"), Status = phase,
                    ReadyToExit = phase == "native-ready" };
                local.NativeState = local.NativeState with { Phase = "idle", CanInstall = true,
                    CurrentStatus = observation.CurrentStatus, NativeUpdate = pending };
                await owner.CheckNativeStatus();
                Require(owner.Preferences.LocalInstallation!.NativeRequest == lost && !owner.CanUpdateNative
                    && !owner.CanFinishNative && owner.NativeMaintenance?.NativeUpdate == pending
                    && local.NativeFinishes == finishesBefore && local.NativeCommands == commandsBefore + 1,
                    "Current availability discarded a different active or unknown native operation.");
            }
            var retainedFailure = outcome == "available" ? ready with {
                Status = "failed", ReadyToExit = false, RequestSha256 = null,
                Message = "The original preparation failed; this evidence remains." } : null;
            local.NativeState = local.NativeState with { Phase = outcome == "current" ? "idle" : "available",
                CurrentStatus = new(outcome, outcome == "current" ? "You're up to date" : "Updates available", "Current owner result."),
                CanInstall = outcome == "available", NativeUpdate = retainedFailure };
            // A real app restart has no accepted in-process continuation. Its
            // ordinary status read must recover the same saved transport intent.
            using (var restarted = new ClientController(state, localService: local))
            {
                await restarted.CheckNativeStatus();
                Require(restarted.Preferences.LocalInstallation!.NativeRequest == null && restarted.CanCheckNative
                    && restarted.CanUpdateNative == (outcome == "available")
                    && restarted.NativeMaintenance?.NativeUpdate == retainedFailure
                    && local.NativeCommands == commandsBefore + 1 && local.NativeFinishes == finishesBefore,
                    "Restart kept an obsolete transport fence or replayed its command instead of observing current eligibility.");
            }
            await owner.CheckNativeStatus();
            Require(owner.Preferences.LocalInstallation!.NativeRequest == null && owner.CanCheckNative
                && owner.CanUpdateNative == (outcome == "available") && !owner.CanFinishNative
                && owner.NativeMaintenance?.NativeUpdate == retainedFailure
                && AtomicFile.Read(Path.Combine(state, "preferences.json"), Preferences.ForNewUser).LocalInstallation?.NativeRequest == null
                && local.NativeCommands == commandsBefore + 1 && local.NativeFinishes == finishesBefore
                && local.Changes == serviceChanges && local.Entries == entryCount
                && owner.Preferences.LocalInstallation == originalBinding,
                "Current owner eligibility did not retire only the obsolete transport record.");
            if (outcome == "available")
            {
                local.LoseNativeReply = true;
                await owner.RunNativeCommand("updates.install");
                Require(local.NativeCommands == commandsBefore + 2 && local.LastNativeCommand is { } fresh
                    && fresh.Id != lost.Id && owner.Preferences.LocalInstallation!.NativeRequest == fresh,
                    "A new explicit Update reused or replayed the earlier uncertain intent.");
                await owner.CheckNativeStatus();
                Require(local.NativeCommands == commandsBefore + 2 && local.NativeFinishes == finishesBefore,
                    "Observing the new explicit request sent another command.");
            }
        }
        local.BeforeNativeCommand = null;
    }
    private static async Task LocalEntryWorkspace(ClientController owner, SyntheticInstalledService local,
        Registration computer, Registration remote, string state, SyntheticEntryPage page)
    {
        var savedPreferences = File.ReadAllBytes(Path.Combine(state, "preferences.json"));
        var requested = new Uri(computer.Address + "/?chat=entry%26chat");
        var entries = local.Entries; var logins = page.Logins; var redemptions = page.Redemptions;
        var previous = Windows();
        var reply = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        local.PendingEntry = reply;
        owner.Activate(new(computer.Id, "entry&chat", NewWindow: true));
        await Until(() => local.Entries == entries + 1);
        var window = Windows().Single(x => !previous.Contains(x));
        var view = Descendant<WorkspaceBrowser>(window, visibleOnly: false)!;
        Require(view.CoreWebView2 != null && local.LastDestination == requested,
            "The local entry was issued before WebView2 existed or lost its requested chat.");
        var core = view.CoreWebView2!;
        var ticketSeen = false; var plainLoginSeen = false; var safeDestination = true;
        core.SourceChanged += (_, _) => {
            var source = new Uri(core.Source);
            ticketSeen |= LocalBrowserEntry.HasTicket(source);
            plainLoginSeen |= source.AbsolutePath == "/login" && source.Fragment.Length == 0;
            safeDestination &= window.Destination == requested && !LocalBrowserEntry.HasTicket(window.Destination);
        };
        local.PendingEntry = null;
        reply.SetResult(new Uri(computer.Address + "/login#ticket=" + new string('a', 43)));
        await UntilScript(view, "window.syntheticEntryReady === true", "true");
        Require(ticketSeen && plainLoginSeen && safeDestination && window.Destination == requested,
            "The one-use entry or intermediate login replaced the saved workspace destination.");
        Require(page.Logins == logins + 1 && page.Redemptions == redemptions,
            "The synthetic login did not wait for its single redemption.");
        owner.Activate(new(computer.Id, "during-login-old"));
        owner.Activate(new(computer.Id, "during-login-latest"));
        await core.ExecuteScriptAsync("window.completeSyntheticEntry(); undefined");
        Require(ReferenceEquals(await Ready(window), view), "Redemption replaced the intended WebView2 view.");
        await Until(() => window.Destination == requested && page.Redemptions == redemptions + 1);
        Require(core.Source == requested.AbsoluteUri && safeDestination
            && File.ReadAllBytes(Path.Combine(state, "preferences.json")).SequenceEqual(savedPreferences),
            "Entry navigation changed saved preferences or lost its ordinary destination.");
        await UntilScript(view, "window.selectedChat", "\"during-login-latest\"");
        Require(local.Entries == entries + 1,
            "A target received during sign-in reissued the local browser entry.");
        await core.ExecuteScriptAsync("window.unsentDraft = 'local entry draft'");
        window.BringForward(); await Until(() => window.IsActive);
        owner.OpenDefault();
        await owner.SwitchComputer(window, remote.Id); await Ready(window);
        await owner.SwitchComputer(window, computer.Id);
        Require(ReferenceEquals(await Ready(window), view)
            && await core.ExecuteScriptAsync("window.unsentDraft") == "\"local entry draft\""
            && local.Entries == entries + 1 && page.Logins == logins + 1 && page.Redemptions == redemptions + 1,
            "Warm reopening or switching back replayed local entry or replaced its draft.");
        window.Close();

        // Close after initialization/issuance but before the private reply arrives.
        previous = Windows();
        reply = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        local.PendingEntry = reply;
        owner.OpenComputer(computer.Id, newWindow: true);
        await Until(() => local.Entries == entries + 2);
        var closed = Windows().Single(x => !previous.Contains(x));
        var closingView = Descendant<WorkspaceBrowser>(closed, visibleOnly: false)!;
        var navigatedAfterClose = false;
        closingView.CoreWebView2.NavigationStarting += (_, _) => navigatedAfterClose = true;
        closed.Close();
        local.PendingEntry = null;
        reply.SetResult(new Uri(computer.Address + "/login#ticket=" + new string('b', 43)));

        // A separate uncertain reply renders the existing close/reopen guidance;
        // ordinary warm activation and a retained failed view do not issue again.
        previous = Windows(); local.FailEntry = true;
        owner.OpenComputer(computer.Id, newWindow: true);
        await Until(() => local.Entries == entries + 3);
        var failed = Windows().Single(x => !previous.Contains(x));
        await Until(() => Descendant<System.Windows.Controls.TextBlock>(failed)?.Text.StartsWith(
            "Amplifier could not open its workspace.", StringComparison.Ordinal) == true);
        System.Windows.Controls.Button? reconnect = null;
        await Until(() => (reconnect = Descendant<System.Windows.Controls.Button>(failed,
            predicate: button => button.Content as string == "Reconnect")) != null);
        Require(failed.OfflineSettings && failed.ShowingLocalSettings && !reconnect!.IsEnabled,
            "An uncertain private entry offered generic reconnect or lost native Settings.");
        await failed.ReconnectSettings();
        Require(local.Entries == entries + 3, "Reconnect replayed an uncertain private entry.");
        failed.BringForward(); await Until(() => failed.IsActive);
        owner.OpenDefault();
        await owner.SwitchComputer(failed, remote.Id); await Ready(failed);
        await owner.SwitchComputer(failed, computer.Id);
        await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Require(local.Entries == entries + 3 && !navigatedAfterClose
            && page.Logins == logins + 1 && page.Redemptions == redemptions + 1
            && Descendant<System.Windows.Controls.TextBlock>(failed)?.Text.StartsWith(
                "Amplifier could not open its workspace.", StringComparison.Ordinal) == true,
            "A closed view navigated after its late reply, or an uncertain entry was replayed.");
        local.FailEntry = false; failed.Close();
    }
    private static async Task ChatLaunchChecks(ClientController owner, Registration first, Registration other,
        WorkspaceWindow work, WorkspaceBrowser workView, SyntheticEntryPage page)
    {
        var originals = Windows().ToHashSet();
        var captured = new Registration(Guid.NewGuid().ToString("N"), first.Address, "Captured account");
        owner.Preferences.Services.Add(captured);
        try
        {
            work.BringForward(); await Until(() => work.IsActive);
            owner.Prefer(other); // A current-window command must not follow this preference.
            work.OpenSettings(WorkspaceSettingsSection.Appearance);
            await Until(() => work.ShowingLocalSettings && work.LocalSettings.Section == WorkspaceSettingsSection.Appearance);
            Require(Windows().Length == originals.Count && ReferenceEquals(await Ready(work), workView)
                && work.RegistrationId == first.Id && work.ChatWorkspace
                && await workView.CoreWebView2.ExecuteScriptAsync("documentMarker === savedMarker && unsentDraft === 'second draft'") == "true"
                && !work.HasSeparatePane,
                "Settings replaced the window/document/draft, changed computer or added online group navigation.");
            await workView.CoreWebView2.ExecuteScriptAsync("""
                (async () => {
                  const api = window.amplifierSettings, state = await api.read();
                  window.remoteChecked = !state.connectedHost.isLocal && !state.localService.canStop
                    && !state.updates.canCheck && !JSON.stringify(state).includes(location.origin)
                    && await api.perform('service-stop', {revision:state.revision}).then(()=>false,()=>true);
                })(); void 0
                """);
            await UntilScript(workView, "window.remoteChecked", "true");
            await workView.CoreWebView2.ExecuteScriptAsync("window.rejectNavigation = true;");
            work.OpenSettings(WorkspaceSettingsSection.Privacy);
            await UntilScript(workView, "window.lastRequestedSettings", "\"privacy\"");
            Require(work.LocalSettings.Section == WorkspaceSettingsSection.Appearance,
                "A requested Settings URL bypassed the web editor's rejected navigation.");
            owner.Activate(new(first.Id, "rejected-by-editor"));
            await UntilScript(workView, "window.lastRequestedChat", "\"rejected-by-editor\"");
            Require(work.ShowingLocalSettings && work.LocalSettings.Section == WorkspaceSettingsSection.Appearance,
                "A rejected chat navigation hid dirty Settings.");
            await workView.CoreWebView2.ExecuteScriptAsync("window.rejectNavigation = false; window.settingsGroup = null; header();");
            await Until(() => work.ShowingLocalSettings && work.LocalSettings.Section == null);
            var savedWidth = work.Width; var savedHeight = work.Height;
            work.Width = 600; work.Height = 600;
            await Until(() => workView.ActualWidth > 0 && workView.ActualWidth <= 600);
            Require(!work.HasSeparatePane && workView.ActualWidth >= ((FrameworkElement)work.Content).ActualWidth - 2,
                "Narrow Settings lost the shared client or added another pane.");
            work.Width = Math.Max(1100, savedWidth); work.Height = savedHeight;
            await Until(() => NativeCaption(work));
            Require(NativeCaption(work), "Settings covered the native maximize caption control.");
            await workView.CoreWebView2.ExecuteScriptAsync("window.settingsGroup = 'appearance'; header();");
            await Until(() => work.LocalSettings.Section == WorkspaceSettingsSection.Appearance);
            await workView.CoreWebView2.ExecuteScriptAsync("amplifierWindow.postMessage({...lastHeaderLayout,revision:lastHeaderLayout.revision-1,settings:{group:'privacy'}})");
            Require(work.LocalSettings.Section == WorkspaceSettingsSection.Appearance, "Stale Settings state changed the native pane.");
            owner.Activate(new(first.Id, "after-settings"));
            await UntilScript(workView, "window.selectedChat", "\"after-settings\"");
            await Until(() => !work.ShowingLocalSettings);
            Require(Windows().Length == originals.Count && work.ChatWorkspace,
                "Closing Settings changed workspace purpose or created a window.");
            work.Width = savedWidth;

            owner.OpenComputer(captured.Id, newWindow: true); await Until(() => Windows().Length == originals.Count + 1);
            var hidden = Windows().Single(x => !originals.Contains(x)); var hiddenView = await Ready(hidden);
            Require(await hiddenView.CoreWebView2.ExecuteScriptAsync("localStorage.getItem('account')") == "null",
                "A chat activation crossed same-origin account registrations.");
            await hiddenView.CoreWebView2.ExecuteScriptAsync("window.unsentDraft = 'hidden draft';");
            await owner.SwitchComputer(hidden, other.Id); await Ready(hidden);
            owner.Activate(new(captured.Id, "cold-captured")); await Until(() => Windows().Length == originals.Count + 2);
            var cold = Windows().Single(x => x != hidden && !originals.Contains(x)); var coldView = await Ready(cold);
            await UntilScript(coldView, "window.selectedChat", "\"cold-captured\"");
            Require(hidden.RegistrationId == other.Id && cold.RegistrationId == captured.Id
                && await hiddenView.CoreWebView2.ExecuteScriptAsync("unsentDraft") == "\"hidden draft\"",
                "A hidden retained computer was retargeted by a chat activation.");
            owner.Activate(new(captured.Id, "explicit-separate", NewWindow: true));
            await Until(() => Windows().Length == originals.Count + 3);
            var separate = Windows().Single(x => !originals.Contains(x) && x != hidden && x != cold); await Ready(separate);
            Require(separate.ChatWorkspace, "Explicit New Window lost its workspace purpose.");
            separate.Close(); cold.Close(); hidden.Close();

            page.HoldLaunchConsumer = true;
            owner.OpenComputer(captured.Id, newWindow: true); await Until(() => Windows().Length == originals.Count + 1);
            var loading = Windows().Single(x => !originals.Contains(x)); var loadingView = await Ready(loading);
            owner.Activate(new(captured.Id, "older")); owner.Activate(new(captured.Id, "latest"));
            await loadingView.CoreWebView2.ExecuteScriptAsync("beginLaunchConsumer();");
            await UntilScript(loadingView, "JSON.stringify(launchChats)", "\"[\\\"latest\\\"]\"");
            loading.Close();

            owner.OpenComputer(captured.Id, newWindow: true); await Until(() => Windows().Length == originals.Count + 1);
            var retiring = Windows().Single(x => !originals.Contains(x)); var retiringView = await Ready(retiring);
            owner.Activate(new(captured.Id, "must-not-arrive"));
            await owner.SwitchComputer(retiring, other.Id); await Ready(retiring);
            await retiringView.CoreWebView2.ExecuteScriptAsync("beginLaunchConsumer();");
            Require(await retiringView.CoreWebView2.ExecuteScriptAsync("JSON.stringify(launchChats)") == "\"[]\"",
                "A queued chat arrived after its computer was switched away.");
            retiring.Close();
        }
        finally
        {
            page.HoldLaunchConsumer = false;
            foreach (var window in Windows().Where(x => !originals.Contains(x)).ToArray()) window.Close();
            owner.Preferences.Services.Remove(captured);
            work.BringForward();
        }
    }
    private static async Task ChatAdapterNative(ClientController owner, Registration registration, string state)
    {
        var before = Windows();
        using var manager = new WorkspaceWindows(owner, Path.Combine(state, "launch-adapter"));
        manager.Open(registration, new Uri(registration.Address + "/launch-adapter"), newWindow: true);
        var window = Windows().Single(x => !before.Contains(x)); var view = await Ready(window);
        using var stream = typeof(WorkspaceView).Assembly.GetManifestResourceStream("Amplifier.Windows.WorkspaceChatLaunch.js")!;
        using var reader = new StreamReader(stream);
        var source = await reader.ReadToEndAsync();
        var result = await view.CoreWebView2.ExecuteScriptAsync($$$"""
            (() => {
              history.replaceState(null, '', '/?chat=initial');
              const native = {calls:0, setConsumer(callback) { this.calls++; this.callback=callback; return 73; }};
              Object.defineProperty(window, 'launchQueue', {value:native, configurable:true});
              ({{{source}}})(location.origin);
              const observed=[];
              const returned=launchQueue.setConsumer(params=>observed.push(params.targetURL));
              const bridge=window.__amplifierChatLaunch;
              const initial=location.href, later=location.origin+'/?chat=later';
              bridge.offer(bridge.document, 1, later);
              native.callback({targetURL:initial}); // A delayed first native startup is the same initial receipt.
              const afterInitial=observed.slice();
              native.callback({targetURL:initial}); // A later native launch is preserved.
              return launchQueue===native && native.calls===1 && returned===73
                && JSON.stringify(afterInitial)===JSON.stringify([initial,later])
                && JSON.stringify(observed)===JSON.stringify([initial,later,initial]);
            })();
            """);
        Require(result == "true" && !window.ChatWorkspace,
            "The launch adapter replaced the native queue or lost its initial/late launch behavior.");
        window.Close();
        manager.Open(registration, new Uri(registration.Address + "/?reset=1"), newWindow: true);
        var reset = Windows().Single(x => !before.Contains(x)); var resetView = await Ready(reset);
        await resetView.CoreWebView2.ExecuteScriptAsync("history.replaceState(null, '', '/');");
        Require(!reset.ChatWorkspace, "Consuming a Reset URL changed the window's stable purpose.");
    }
    private static async Task LocalStaleRecoveryNative(ClientController owner, SyntheticInstalledService local, Registration localComputer, Registration remoteComputer)
    {
        var managed = owner.Preferences.LocalInstallation!;
        var originalPreferred = owner.Preferences.PreferredId;
        try
        {
            // 1. Seed a stale unavailability error, then start a passive check and
            // call EnsureLocalRunning concurrently: it must coalesce onto the passive
            // check and succeed without surfacing the stale message or re-probing.
            local.State = "running";
            local.FailNextObservationMessage = "Amplifier's service status is not available yet.";
            await owner.CheckLocalStatus();
            Require(owner.LocalObservation == null && owner.LocalServiceMessage == "Amplifier's service status is not available yet."
                && owner.CanRetryLocal, "Stale observation failure did not leave Retry / Reconnect available.");
            var obsBefore = local.Observations;
            var pending = new TaskCompletionSource<LocalServiceObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingObservation = pending;
            var passive = owner.CheckLocalStatus();
            Require(owner.CanRetryLocal && local.Observations == obsBefore + 1, "Passive status check disabled Retry or failed to start.");
            var coalescedCheck = owner.CheckLocalStatus();
            var opening = owner.EnsureLocalRunning();
            Require(local.Observations == obsBefore + 1, "Concurrent callers spawned overlapping passive observations.");
            pending.SetResult(new LocalServiceObservation(managed.Home, managed.Origin, "running", true));
            local.PendingObservation = null;
            await passive;
            await coalescedCheck;
            Require(await opening && local.Observations == obsBefore + 1 && owner.LocalServiceMessage == null,
                "EnsureLocalRunning did not reuse the fresh passive readiness observation.");

            // 2. If the in-flight passive check fails, EnsureLocalRunning performs one
            // fresh bounded observation and recovers cleanly.
            obsBefore = local.Observations;
            pending = new TaskCompletionSource<LocalServiceObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingObservation = pending;
            passive = owner.CheckLocalStatus();
            opening = owner.EnsureLocalRunning();
            pending.SetException(new IOException("Amplifier's service status is not available yet."));
            local.PendingObservation = null;
            await passive;
            Require(await opening && local.Observations == obsBefore + 2 && owner.LocalServiceMessage == null,
                "Failed passive observation did not recover via a fresh bounded probe.");

            // 3. PrepareQuit waits for an in-flight passive check instead of silently no-oping.
            pending = new TaskCompletionSource<LocalServiceObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingObservation = pending;
            passive = owner.CheckLocalStatus();
            var quitAsked = false;
            var quitting = owner.PrepareQuit(() => { quitAsked = true; return false; });
            pending.SetResult(new LocalServiceObservation(managed.Home, managed.Origin, "running", true));
            local.PendingObservation = null;
            await passive;
            Require(!await quitting && quitAsked, "PrepareQuit silently skipped confirmation during a passive check.");

            // 4. Exclusive mutating command disables Retry / Reconnect and blocks observations.
            var changesBefore = local.Changes;
            local.PendingChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopping = owner.RunLocalAction("stop", () => true);
            await Until(() => local.Changes == changesBefore + 1);
            obsBefore = local.Observations;
            Require(!owner.CanRetryLocal, "Retry / Reconnect remained enabled during an active mutating command.");
            await owner.RetryLocalConnection();
            Require(local.Observations == obsBefore && local.Changes == changesBefore + 1,
                "Retry / Reconnect bypassed an active mutating command.");
            local.PendingChange.SetResult();
            Require(await stopping && owner.CanRetryLocal, "Completing Stop did not restore Retry / Reconnect.");
            local.PendingChange = null;

            // 5. Tray Retry / Reconnect is observe-only: never auto-starts a stopped service.
            var prompts = new System.Collections.Generic.List<string>();
            owner.RecoveryPrompt = message => { prompts.Add(message); return Task.FromResult(LocalRecoveryChoice.Close); };
            changesBefore = local.Changes;
            await owner.RetryLocalConnection();
            Require(local.Changes == changesBefore && prompts.Count == 1 && Windows().Length == 0,
                "Observe-only tray Retry started a stopped service or omitted recovery prompt.");

            // 6. Failed local activation retains one startup recovery owner and recovers into workspace,
            // and tray Retry on a retained local view hidden behind a remote Offline Settings view
            // does NOT reconnect or reload the remote view.
            local.State = "running";
            local.FailNextObservationMessage = "Amplifier's service status is not available yet.";
            prompts.Clear();
            owner.RecoveryPrompt = _ => throw new InvalidOperationException("Startup recovery opened a duplicate dialog.");
            await owner.ActivateAsync(new(localComputer.Id));
            Require(Windows().Length == 1 && Windows().Single().StartupFailureMessage == "Amplifier's service status is not available yet.",
                "Startup panel lost the actionable local failure.");
            var recoveredWindow = Windows().Single();
            await owner.RetryStartup(recoveredWindow, localComputer);
            Require(Windows().Single() == recoveredWindow, "Startup Retry created another window.");
            WorkspaceBrowser? recoveredView = null;
            await Until(() => (recoveredView = Descendant<WorkspaceBrowser>(recoveredWindow))?.CoreWebView2 != null);
            await UntilScript(recoveredView!, "window.syntheticEntryReady", "true");
            await recoveredView!.CoreWebView2.ExecuteScriptAsync("completeSyntheticEntry()");
            await Ready(recoveredWindow);
            await recoveredView.CoreWebView2.ExecuteScriptAsync("window.retainedRetryMarker = 'kept';");
            var entriesBeforeRetry = local.Entries;
            obsBefore = local.Observations;
            await owner.RetryLocalConnection();
            Require(local.Observations == obsBefore + 1 && local.Entries == entriesBeforeRetry
                && await recoveredView.CoreWebView2.ExecuteScriptAsync("window.retainedRetryMarker") == "\"kept\"",
                "Tray Retry reloaded a healthy retained workspace or skipped readiness verification.");
            await owner.SwitchComputer(recoveredWindow, remoteComputer.Id);
            var remoteView = await Ready(recoveredWindow);
            await remoteView.CoreWebView2.ExecuteScriptAsync("window.remoteRetainedMarker = 'kept';");
            recoveredWindow.Unavailable(recoveredWindow.RetainedViews.Single(v => v.Registration.Id == remoteComputer.Id));
            Require(recoveredWindow.OfflineSettings && recoveredWindow.RegistrationId == remoteComputer.Id
                && recoveredWindow.HasRegistration(localComputer.Id), "Remote view did not enter Offline Settings with retained local view.");
            await owner.RetryLocalConnection();
            Require(recoveredWindow.RegistrationId == localComputer.Id && !recoveredWindow.OfflineSettings,
                "Tray Retry did not switch back to the retained local workspace.");
            await owner.SwitchComputer(recoveredWindow, remoteComputer.Id);
            Require(await remoteView.CoreWebView2.ExecuteScriptAsync("window.remoteRetainedMarker") == "\"kept\"",
                "Tray Retry reloaded or retargeted an unrelated remote Offline Settings view.");
            recoveredWindow.Close();

            // 7. Recovery prompt Open Settings targets the local installation even when a remote
            // workspace is active and preferred, leaving the remote document intact and issuing no Start.
            owner.Prefer(remoteComputer);
            await owner.ActivateAsync(new(remoteComputer.Id));
            var activeRemote = Windows().Single();
            var activeRemoteView = await Ready(activeRemote);
            await activeRemoteView.CoreWebView2.ExecuteScriptAsync("window.activeRemoteMarker = 'intact';");
            local.FailNextObservationMessage = "Amplifier's service status is not available yet.";
            prompts.Clear();
            changesBefore = local.Changes;
            await owner.ActivateAsync(new(localComputer.Id));
            var localRecovery = Windows().Single(w => w != activeRemote);
            Require(localRecovery.StartupState == StartupStage.Failed, "Local recovery did not remain in its startup panel.");
            localRecovery.OpenSettings();
            Require(Windows().Length == 2 && local.Changes == changesBefore
                && !activeRemote.OfflineSettings && activeRemote.RegistrationId == remoteComputer.Id
                && await activeRemoteView.CoreWebView2.ExecuteScriptAsync("window.activeRemoteMarker") == "\"intact\"",
                "Local recovery Open Settings retargeted the active remote workspace or mutated the service.");
            var offlineWindow = Windows().Single(w => w != activeRemote);
            Require(offlineWindow.OfflineSettings && offlineWindow.RegistrationId == localComputer.Id,
                "Local recovery Open Settings did not open local Offline Settings.");
            activeRemote.Close();

            // 8. Offline Settings message refreshes on status change, and tray Retry against
            // local Offline Settings with a pending passive check performs exactly ONE observation
            // (no redundant probe) and at most one entry with no service mutation.
            await Until(() => owner.LocalObservation != null || owner.LocalServiceMessage != null);
            local.State = "stopped";
            await owner.CheckLocalStatus();
            Require(offlineWindow.OfflineMessageText.Contains("stopped", StringComparison.OrdinalIgnoreCase),
                "Offline Settings message did not refresh after service status changed.");
            local.State = "running";
            obsBefore = local.Observations;
            changesBefore = local.Changes;
            var entriesBeforeReconnect = local.Entries;
            pending = new TaskCompletionSource<LocalServiceObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingObservation = pending;
            passive = owner.CheckLocalStatus();
            var trayReconnect = owner.RetryLocalConnection();
            var buttonReconnect = offlineWindow.ReconnectSettings();
            Require(!offlineWindow.CanReconnect, "Offline Settings allowed concurrent Reconnect attempts.");
            pending.SetResult(new LocalServiceObservation(managed.Home, managed.Origin, "running", true));
            local.PendingObservation = null;
            await passive;
            await trayReconnect;
            await buttonReconnect;
            await Until(() => !offlineWindow.OfflineSettings);
            Require(local.Observations == obsBefore + 1 && local.Changes == changesBefore && local.Entries <= entriesBeforeReconnect + 1,
                "Tray Retry against local Offline Settings issued redundant observations, entries, or service changes.");
            offlineWindow.Close();
        }
        finally
        {
            local.PendingObservation = null;
            local.PendingChange = null;
            local.FailNextObservationMessage = null;
            owner.RecoveryPrompt = null;
            if (originalPreferred != null && owner.Preferences.Services.FirstOrDefault(x => x.Id == originalPreferred) is { } restored)
                owner.Prefer(restored);
            local.State = "running";
            await owner.CheckLocalStatus();
        }
    }
    private static async Task SelectionRacesNative(ClientController owner, SyntheticInstalledService local,
        Registration localComputer, Registration remoteComputer)
    {
        var binding = owner.Preferences.LocalInstallation!;
        try
        {
            owner.RecoveryPrompt = _ => throw new InvalidOperationException("A stale selection opened recovery UI.");
            foreach (var failure in new[] { false, true })
            {
                local.State = "running";
                var pending = new TaskCompletionSource<LocalServiceObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
                local.PendingObservation = pending;
                var observations = local.Observations;
                var activation = owner.ActivateAsync(new(localComputer.Id));
                await Until(() => Windows().Length == 1 && Windows()[0].StartupState == StartupStage.ConnectingLocal);
                var window = Windows().Single();
                await owner.ActivateAsync(new(localComputer.Id));
                Require(Windows().Single() == window && local.Observations == observations + 1,
                    "Repeated activation opened duplicate startup windows or observations.");
                await owner.SwitchComputer(window, remoteComputer.Id);
                var remote = await Ready(window);
                await remote.CoreWebView2.ExecuteScriptAsync("window.selectionRaceMarker='kept'");
                local.PendingObservation = null;
                if (failure) pending.SetException(new IOException("late synthetic local failure"));
                else pending.SetResult(new(binding.Home, binding.Origin, "running", true));
                await activation;
                Require(window.RegistrationId == remoteComputer.Id && window.StartupState == null
                    && await remote.CoreWebView2.ExecuteScriptAsync("selectionRaceMarker") == "\"kept\"",
                    "Late local completion or failure replaced the remote selection.");
                window.Close();
            }
            // Reuse the empty local Settings window; keep the exact service-owner
            // recovery message, then recover via Start Amplifier and failed-window reopen.
            local.State = "stopped";
            owner.OpenLocalSettings();
            await owner.CheckLocalStatus();
            var empty = Windows().Single();
            local.FailNextObservationMessage = "Synthetic service-owner recovery message.";
            await owner.ActivateAsync(new(localComputer.Id));
            Require(Windows().Single() == empty && empty.StartupState == StartupStage.Failed
                && empty.StartupFailureMessage == "Synthetic service-owner recovery message.",
                "Empty Settings was not reused, or actionable service-owner recovery was flattened.");
            var failedPanel = Descendant<StartupPanel>(empty) ?? throw new InvalidDataException("Startup failure lost its recovery panel.");
            var changesBeforeStoppedRetry = local.Changes;
            await owner.RetryLocalConnection();
            Require(Windows().Single() == empty && empty.StartupState == StartupStage.Failed
                && local.Changes == changesBeforeStoppedRetry,
                "Tray Retry / Reconnect mutated a stopped service.");
            var startButton = Descendant<System.Windows.Controls.Button>(failedPanel, predicate: x => x.Content as string == "Start Amplifier")
                ?? throw new InvalidDataException("Stopped startup recovery panel did not offer Start Amplifier.");
            Require(startButton.IsEnabled, "Start Amplifier button is disabled.");
            owner.Preferences.LocalInstallation = binding with { PendingAction = "stop" };
            startButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Until(() => local.Changes == changesBeforeStoppedRetry + 1 && owner.CanChangeLocal("stop")
                && owner.Preferences.LocalInstallation!.PendingAction == null && empty.StartupState != StartupStage.Failed);
            Require(Windows().Single() == empty && owner.Preferences.LocalInstallation!.PendingAction == null
                && owner.Preferences.LocalInstallation.LastUnconfirmedAction == "stop",
                "Clicking Start Amplifier did not start the stopped service in the same window or preserve LastUnconfirmedAction.");
            empty.Close();

            // Reopening via default activation or targeted activation onto a failed local
            // startup window retries in that same window and starts the stopped service.
            foreach (var targeted in new[] { false, true })
            {
                local.State = "stopped";
                local.FailNextObservationMessage = "Synthetic reopen recovery failure.";
                await owner.ActivateAsync(new(localComputer.Id));
                var reopenWindow = Windows().Single();
                Require(reopenWindow.StartupState == StartupStage.Failed, "Reopen test did not enter failed startup state.");
                var changesBeforeReopen = local.Changes;
                owner.Preferences.LocalInstallation = binding with { PendingAction = targeted ? "restart" : "start" };
                await owner.ActivateAsync(targeted ? new(localComputer.Id) : new());
                Require(Windows().Single() == reopenWindow && local.Changes == changesBeforeReopen + 1
                    && local.State == "running" && reopenWindow.StartupState != StartupStage.Failed
                    && owner.Preferences.LocalInstallation!.PendingAction == null
                    && owner.Preferences.LocalInstallation.LastUnconfirmedAction == (targeted ? "restart" : "start"),
                    "Reopening onto a failed local startup window did not start the stopped service in that window.");
                reopenWindow.Close();
            }

            // A stalled local startup window must NOT be retried on reactivation.
            local.State = "stopped";
            var stalledPending = new TaskCompletionSource<LocalServiceObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingObservation = stalledPending;
            var stalledObs = local.Observations;
            var stalledActivation = owner.ActivateAsync(new(localComputer.Id));
            await Until(() => Windows().Length == 1 && Windows()[0].StartupState == StartupStage.ConnectingLocal);
            var stalledWindow = Windows().Single();
            var stalledPanel = Descendant<StartupPanel>(stalledWindow)!;
            stalledPanel.State.CheckElapsed(WorkspaceStartup.StallAfter);
            stalledPanel.Advance(StartupStage.ConnectingLocal);
            Require(stalledWindow.StartupState == StartupStage.Stalled, "Stalled reopen test did not enter Stalled state.");
            await owner.ActivateAsync(new());
            Require(Windows().Single() == stalledWindow && local.Observations == stalledObs + 1,
                "Reactivation retried a stalled local startup window.");
            local.PendingObservation = null;
            stalledPending.SetResult(new(binding.Home, binding.Origin, "running", true));
            await stalledActivation;
            stalledWindow.Close();

            owner.Preferences.LocalInstallation = binding;
            local.State = "running"; await owner.CheckLocalStatus();

            // Delay native WebView2 setup before any browser-entry request.
            var setup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var setupReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.WorkspaceBrowserSetup = registration => {
                if (registration.Id != localComputer.Id) return Task.CompletedTask;
                setupReached.TrySetResult(); return setup.Task;
            };
            var entries = local.Entries;
            await owner.ActivateAsync(new(localComputer.Id));
            await setupReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var initializing = Windows().Single();
            var hidden = initializing.RetainedViews.Single();
            await owner.SwitchComputer(initializing, remoteComputer.Id);
            await Ready(initializing);
            setup.SetResult();
            await Until(() => hidden.BrowserConfigured);
            Require(local.Entries == entries && initializing.RegistrationId == remoteComputer.Id,
                "Late WebView2 setup issued a browser entry for the old selection.");
            initializing.Close(); owner.WorkspaceBrowserSetup = null;

            // Delay the actual one-use entry reply. Switching invalidates its
            // navigation; returning must not replay an uncertain issuance.
            var entry = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingEntry = entry;
            entries = local.Entries;
            var logins = local.EntryPage!.Logins;
            await owner.ActivateAsync(new(localComputer.Id));
            await Until(() => local.Entries == entries + 1);
            var entering = Windows().Single();
            hidden = entering.RetainedViews.Single();
            await owner.SwitchComputer(entering, remoteComputer.Id);
            var retainedRemote = await Ready(entering);
            await retainedRemote.CoreWebView2.ExecuteScriptAsync("window.pendingEntryMarker='kept'");
            local.PendingEntry = null;
            entry.SetResult(new Uri(binding.Origin + "/login#ticket=synthetic-unused-entry"));
            await Until(() => hidden.InitialEntryAbandoned);
            Require(entering.RegistrationId == remoteComputer.Id && local.EntryPage.Logins == logins,
                "A late entry reply navigated a hidden local view.");
            await owner.SwitchComputer(entering, localComputer.Id);
            Require(local.Entries == entries + 1 && local.EntryPage.Logins == logins && entering.OfflineSettings,
                "Returning to an abandoned entry repeated its issuance or navigation.");
            await owner.SwitchComputer(entering, remoteComputer.Id);
            Require(await retainedRemote.CoreWebView2.ExecuteScriptAsync("pendingEntryMarker") == "\"kept\"",
                "Abandoned local entry reloaded the retained remote document.");
            entering.Close();
        }
        finally
        {
            local.PendingObservation = null; local.PendingEntry = null;
            local.FailNextObservationMessage = null; local.FailNextCommandStart = false;
            owner.WorkspaceBrowserSetup = null; owner.RecoveryPrompt = null;
            owner.Preferences.LocalInstallation = binding; local.State = "running";
        }
    }
    private static void ClickStartupSettings(WorkspaceWindow window)
    {
        var panel = Descendant<StartupPanel>(window) ?? throw new InvalidDataException("The startup recovery panel is missing.");
        var button = Descendant<System.Windows.Controls.Button>(panel, predicate: x => x.Content as string == "Open Settings")
            ?? throw new InvalidDataException("Startup Open Settings is not visible.");
        Require(button.IsEnabled, "Startup Open Settings is disabled.");
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Require(window.OfflineSettings && window.HasSeparatePane && !window.StartupCurrent,
            "Startup Open Settings did not immediately reveal same-window Offline Settings.");
    }
    private static async Task OfflineSettingsInteractive(WorkspaceWindow window)
    {
        await Until(() => window.LocalSettings.Browser?.CoreWebView2 != null);
        var core = window.LocalSettings.Browser!.CoreWebView2;
        await UntilScript(core, "document.querySelectorAll('[data-settings-section]').length", "6");
        await core.ExecuteScriptAsync("document.querySelector('[data-settings-section=privacy]').click()");
        await Until(() => window.LocalSettings.Section == WorkspaceSettingsSection.Privacy);
    }
    private static async Task StartupRecoveryRegressions(ClientController owner, SyntheticInstalledService local,
        Registration computer, Registration remote, string state, string directory)
    {
        Require(Windows().Length == 0, "Startup regressions need independent synthetic windows.");
        var changes = local.Changes;
        var binding = owner.Preferences.LocalInstallation!;
        var stale = new Registration(Guid.NewGuid().ToString("N"), remote.Address, "Rebound account");
        owner.Preferences.Services.Add(stale);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using (var manager = new WorkspaceWindows(owner, Path.Combine(state, "stale-registration")))
            {
                manager.Open(stale, newWindow: true);
                var original = Windows().Single(); var browser = await Ready(original);
                await browser.CoreWebView2.ExecuteScriptAsync("window.staleRegistrationDraft='kept'");
                var rebound = stale with { HostIdentity = "synthetic-rebound-host" };
                owner.Preferences.Services[owner.Preferences.Services.IndexOf(stale)] = rebound;
                // NewWindowRequested captures the old view's registration after
                // Tempo pairing has changed the saved session key.
                manager.Open(stale, new Uri(stale.Address + "/?chat=from-stale-view"), newWindow: true);
                var rejected = Windows().Single(x => x != original);
                await Until(() => rejected.OfflineSettings);
                var invalid = rejected.RetainedViews.Single();
                for (var i = 0; i < 3; i++) await invalid.InitializePresented();
                Require(!invalid.RegistrationCurrent && !invalid.BrowserConfigured
                    && invalid.FailureMessage?.Contains("Choose it again in Settings", StringComparison.Ordinal) == true
                    && await browser.CoreWebView2.ExecuteScriptAsync("staleRegistrationDraft") == "\"kept\"",
                    "A stale-registration new window recursed, initialized an obsolete session or changed the old draft.");
                rejected.Close();

                var setupReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                owner.WorkspaceBrowserSetup = _ => { setupReached.TrySetResult(); return released.Task; };
                manager.Open(rebound, newWindow: true);
                var pending = Windows().Single(x => x != original);
                await setupReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
                owner.Preferences.Services[owner.Preferences.Services.IndexOf(rebound)] = rebound with { HostIdentity = "synthetic-new-host" };
                released.SetResult();
                await Until(() => pending.OfflineSettings);
                Require(pending.RetainedViews.Single().FailureMessage?.Contains("Choose it again in Settings", StringComparison.Ordinal) == true,
                    "A registration changed during browser setup re-entered initialization.");
                owner.WorkspaceBrowserSetup = null;
            }

            // The first tray observation is ready. A second observation would
            // see stopped and, on the old RetryStartup path, issue Start.
            local.FailNextObservationMessage = "Synthetic initial readiness failure.";
            await owner.ActivateAsync(new(computer.Id));
            var retryWindow = Windows().Single();
            Require(retryWindow.StartupState == StartupStage.Failed, "Tray regression did not begin with failed startup.");
            var ready = new TaskCompletionSource<LocalServiceObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingObservation = ready; local.State = "stopped";
            var beforeObservations = local.Observations;
            var beforeEntries = local.Entries;
            released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var retrySetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.WorkspaceBrowserSetup = _ => { retrySetup.TrySetResult(); return released.Task; };
            var retry = owner.RetryLocalConnection();
            await Until(() => local.Observations == beforeObservations + 1);
            local.PendingObservation = null;
            ready.SetResult(new(binding.Home, binding.Origin, "running", true));
            await retry;
            await retrySetup.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(local.Observations == beforeObservations + 1 && local.State == "stopped" && local.Changes == changes,
                "Tray startup Retry re-entered auto-start preparation after verified readiness.");
            await owner.CheckLocalStatus(); // Consume the next, stopped observation.
            Require(local.Observations == beforeObservations + 2 && owner.LocalObservation?.State == "stopped"
                && local.Changes == changes && local.Entries == beforeEntries,
                "Ready-to-stopped tray recovery mutated the service.");
            retryWindow.Close(); released.SetResult(); owner.WorkspaceBrowserSetup = null;

            // Offline Settings must be usable while either authority-free
            // WebView2 setup or one-use browser-entry issuance is still pending.
            foreach (var holdEntry in new[] { false, true })
            {
                local.State = "running"; await owner.CheckLocalStatus();
                released = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var setupReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var entry = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (holdEntry) local.PendingEntry = entry;
                else owner.WorkspaceBrowserSetup = _ => { setupReached.TrySetResult(); return released.Task; };
                var entries = local.Entries; var logins = local.EntryPage!.Logins;
                await owner.ActivateAsync(new(computer.Id));
                if (holdEntry) await Until(() => local.Entries == entries + 1);
                else await setupReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var window = Windows().Single(); var view = window.RetainedViews.Single();
                var generation = window.SelectionGeneration;
                var panel = Descendant<StartupPanel>(window)!;
                panel.State.CheckElapsed(WorkspaceStartup.StallAfter); panel.Advance(StartupStage.LoadingWorkspace);
                Require(window.StartupState == StartupStage.Stalled, "Settings regression did not stall startup.");
                ClickStartupSettings(window);
                Require(window.SelectionGeneration != generation && window.RegistrationId == computer.Id,
                    "Offline Settings did not invalidate its pending startup selection.");
                await OfflineSettingsInteractive(window);
                Capture(window, directory, holdEntry ? "settings-pending-entry" : "settings-pending-webview");
                if (holdEntry)
                {
                    local.PendingEntry = null;
                    entry.SetResult(new Uri(binding.Origin + "/login#ticket=" + new string('d', 43)));
                    await Until(() => view.InitialEntryAbandoned);
                }
                else { released.SetResult(); await Until(() => view.BrowserConfigured); }
                Require(window.OfflineSettings && !window.StartupCurrent && local.EntryPage.Logins == logins
                    && local.Entries == entries + (holdEntry ? 1 : 0) && local.Changes == changes,
                    "Late startup replaced Offline Settings, navigated a discarded grant or mutated the service.");
                window.Close(); owner.WorkspaceBrowserSetup = null;
            }

            // A failed selection can still retain another computer's live view.
            await owner.ActivateAsync(new(remote.Id));
            var retained = Windows().Single(); var remoteBrowser = await Ready(retained);
            await remoteBrowser.CoreWebView2.ExecuteScriptAsync("window.settingsRetainedDraft='kept'");
            local.FailNextObservationMessage = "Synthetic selection failure.";
            await owner.SwitchComputer(retained, computer.Id);
            Require(retained.StartupState == StartupStage.Failed, "The retained-computer regression did not fail startup.");
            await owner.CheckLocalStatus(); // Ready no longer excuses routing into the other view.
            ClickStartupSettings(retained);
            await OfflineSettingsInteractive(retained);
            Require(retained.RegistrationId == computer.Id && retained.Empty
                && await remoteBrowser.CoreWebView2.ExecuteScriptAsync("settingsRetainedDraft") == "\"kept\"",
                "Startup Settings targeted the retained other computer or changed its draft.");
            retained.Close();

            // Ordinary repeated Present of the identical selection is not a
            // computer switch and must not abandon a single in-flight entry.
            local.State = "running"; await owner.CheckLocalStatus();
            var sameEntry = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            local.PendingEntry = sameEntry;
            var entryCount = local.Entries;
            await owner.ActivateAsync(new(computer.Id));
            await Until(() => local.Entries == entryCount + 1);
            var same = Windows().Single(); var sameView = same.RetainedViews.Single();
            var sameGeneration = same.SelectionGeneration;
            same.Present(computer);
            Require(same.SelectionGeneration == sameGeneration && same.StartupCurrent,
                "Present of the same computer invalidated its pending entry.");
            local.PendingEntry = null;
            sameEntry.SetResult(new Uri(binding.Origin + "/login#ticket=" + new string('e', 43)));
            var sameBrowser = Descendant<WorkspaceBrowser>(same, visibleOnly: false)!;
            await UntilScript(sameBrowser, "window.syntheticEntryReady", "true");
            await sameBrowser.CoreWebView2.ExecuteScriptAsync("completeSyntheticEntry()");
            await Ready(same);
            Require(!sameView.InitialEntryAbandoned && local.Entries == entryCount + 1 && local.Changes == changes,
                "Same-computer presentation abandoned or repeated its sign-in entry.");
            same.Close();
            File.WriteAllText(Path.Combine(directory, "startup-regressions.json"), JsonSerializer.Serialize(new {
                staleRegistrationNewWindowSurvived = true, registrationChangedDuringSetupTerminal = true,
                trayReadyThenStoppedObservations = 2, trayServiceMutations = local.Changes - changes,
                pendingWebViewSettingsInteractive = true, pendingEntrySettingsInteractive = true,
                failedStartupRetainedComputerSettings = true, sameComputerPendingEntryPreserved = true
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            foreach (var window in Windows()) window.Close();
            released.TrySetResult();
            local.PendingObservation = null; local.PendingEntry = null; local.FailNextObservationMessage = null;
            owner.WorkspaceBrowserSetup = null;
            owner.Preferences.Services.RemoveAll(x => x.Id == stale.Id);
            local.State = "running";
        }
    }
    private sealed class SyntheticEntryPage
    {
        public string Next = "/";
        public int Logins, Redemptions;
        public bool HoldLaunchConsumer;
    }
    private sealed class SyntheticInstalledService : IInstalledLocalService
    {
        public int Observations, Changes, Entries;
        public int NativeObservations, NativeCommands, NativeFinishes;
        public bool Available;
        public string Root = @"C:\Owned-fixture";
        public string Origin = "https://localhost:8443";
        public SyntheticEntryPage? EntryPage;
        public string State = "stopped";
        public bool LoseNextReply;
        public bool LoseReplyAfterEffect;
        public bool FailNextCommandStart;
        public bool FailEntry;
        public Action? AfterChange;
        public Uri? LastDestination;
        public TaskCompletionSource<Uri>? PendingEntry;
        public TaskCompletionSource? PendingChange;
        public TaskCompletionSource<LocalServiceObservation>? PendingObservation;
        public string? FailNextObservationMessage;
        public TaskCompletionSource<NativeMaintenance>? PendingMaintenance;
        public TaskCompletionSource? PendingNativeReply;
        public NativeMaintenance NativeState = new("recommended", "idle", "Ready.",
            new("current", "You're up to date", "The observed components are ready."), 1234.25, "1.0.0",
            new("1.0.0", "1.1.0", new string('b', 40), "update", true, "An app update is available."), null, CanInstall: true);
        public NativeCommandIntent? LastNativeCommand;
        public bool LoseNativeReply, LoseMaintenanceReply;
        public Action<LocalInstallation, NativeCommandIntent>? BeforeNativeCommand;
        public SyntheticNativeFinish? NextNativeFinish;
        public System.Collections.Generic.IReadOnlyList<InstalledService> Discover() => Available
            ? [new("AmplifierUnified-0123456789abcdef", Root, Root + @"\bin\amplifier-unified.exe")]
            : throw new InvalidOperationException("No automatic discovery is allowed in this fixture.");
        public Task<LocalServiceObservation> Observe(InstalledService installation, LocalInstallation? expected = null)
        {
            Observations++;
            if (installation.Root != Root || expected != null && (installation.Root != expected.Root || installation.Launcher != expected.Launcher)) throw new InvalidDataException("Local fixture binding changed.");
            if (FailNextObservationMessage is { } failure) { FailNextObservationMessage = null; return Task.FromException<LocalServiceObservation>(new IOException(failure)); }
            if (PendingObservation != null) return PendingObservation.Task;
            return Task.FromResult(new LocalServiceObservation(expected?.Home ?? @"C:\Owned-fixture\app", Origin, State, State == "running"));
        }
        public async Task Change(LocalInstallation installation, string action)
        {
            if (installation.PendingAction != action) throw new InvalidDataException("Service intent must be saved before an effect.");
            if (FailNextCommandStart) { FailNextCommandStart = false; throw new ServiceCommandNotStarted(new IOException("Synthetic command did not start.")); }
            Changes++;
            if (LoseNextReply) { LoseNextReply = false; throw new IOException("Synthetic uncertain result."); }
            if (PendingChange != null) await PendingChange.Task;
            State = action is "start" or "restart" ? "running" : "stopped";
            if (LoseReplyAfterEffect) { LoseReplyAfterEffect = false; throw new IOException("Synthetic lost result after the service effect."); }
            AfterChange?.Invoke();
        }
        public Task<Uri> BrowserEntry(LocalInstallation installation, Uri destination)
        {
            Entries++; LastDestination = destination;
            if (EntryPage != null) EntryPage.Next = destination.PathAndQuery + destination.Fragment;
            if (FailEntry) throw new IOException("Synthetic unconfirmed entry.");
            if (PendingEntry != null) return PendingEntry.Task;
            return Task.FromResult(new Uri(installation.Origin + "/login#ticket=" + new string('a', 43)));
        }
        public Task<NativeMaintenance> Maintenance(LocalInstallation installation)
        {
            NativeObservations++;
            if (LoseMaintenanceReply) { LoseMaintenanceReply = false; throw new IOException("Synthetic unavailable native maintenance status."); }
            if (installation.Root != Root || installation.Origin != Origin || State != "running")
                throw new InvalidDataException("Synthetic native update observation is unavailable.");
            return PendingMaintenance?.Task ?? Task.FromResult(NativeState);
        }
        public async Task<NativeCommandReceipt> NativeCommand(LocalInstallation installation, NativeCommandIntent intent)
        {
            if (installation.Root != Root || installation.Origin != Origin || !intent.IsValid || installation.NativeRequest != intent)
                throw new InvalidDataException("Native update intent must be bound and saved before invocation.");
            await Maintenance(installation);
            BeforeNativeCommand?.Invoke(installation, intent);
            NativeCommands++; LastNativeCommand = intent;
            if (PendingNativeReply != null) await PendingNativeReply.Task;
            if (LoseNativeReply) { LoseNativeReply = false; throw new IOException("Synthetic uncertain native command result."); }
            return new NativeCommandReceipt(intent.Id, intent.Action, "accepted", true, false, "Request accepted.");
        }
        public async Task<INativeUpdateFinish> FinishNative(LocalInstallation installation, NativeUpdateRequest request)
        {
            var current = await Maintenance(installation);
            if (installation.Root != Root || installation.Origin != Origin || !request.CanRestart || current.NativeUpdate != request)
                throw new InvalidDataException("The native update preparation changed.");
            var finish = NextNativeFinish ?? throw new InvalidOperationException("No synthetic helper was allocated.");
            NextNativeFinish = null; NativeFinishes++;
            return finish;
        }
    }
    private sealed class SyntheticNativeFinish : INativeUpdateFinish
    {
        public bool RefuseReady, WaitForCancellation, Cancelled, Disposed;
        public int ReadyCalls, Commits;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task Ready(CancellationToken cancellation)
        {
            ReadyCalls++; Entered.TrySetResult();
            if (RefuseReady) throw new InvalidDataException("Synthetic helper READY refusal.");
            if (!WaitForCancellation) return;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
        }
        public void Commit()
        {
            Commits++;
            throw new InvalidOperationException("This fixture never authorizes COMMIT or application shutdown.");
        }
        public void Dispose() => Disposed = true;
    }
    private static async Task Serve(TcpListener listener, SyntheticEntryPage entry, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop);
                using var stream = client.GetStream();
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stop); request.CancelAfter(TimeSpan.FromSeconds(2));
                var buffer = new byte[8192];
                try
                {
                    var read = 0;
                    while (read < buffer.Length)
                    {
                        var next = await stream.ReadAsync(buffer.AsMemory(read), request.Token);
                        if (next == 0) break;
                        read += next;
                        if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                    }
                    var requestText = Encoding.ASCII.GetString(buffer, 0, read);
                    var headerEnd = requestText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd < 0) continue;
                    var lengthHeader = requestText[..headerEnd].Split("\r\n").FirstOrDefault(
                        x => x.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    var length = 0;
                    if (lengthHeader != null && (!int.TryParse(lengthHeader[15..].Trim(), out length)
                        || length < 0 || length > buffer.Length - headerEnd - 4)) continue;
                    // Consume the bounded synthetic POST before closing its socket.
                    while (read < headerEnd + 4 + length)
                    {
                        var next = await stream.ReadAsync(buffer.AsMemory(read), request.Token);
                        if (next == 0) break;
                        read += next;
                    }
                    if (read < headerEnd + 4 + length) continue;
                    var body = """
                        <!doctype html><html><title>Amplifier test</title><body style="margin:0">
                        <h1 id="workspace-check">Amplifier workspace</h1><textarea aria-label="Draft"></textarea>
                        <script>
                        window.launchChats = []; window.settingsOpen = false; window.settingsGroup = null;
                        const groups = {'chat-input':'general','ai-connections':'ai',computers:'computers',appearance:'appearance',updates:'updates',privacy:'privacy'};
                        window.beginLaunchConsumer = () => window.launchQueue?.setConsumer?.(params => {
                          const url = new URL(params.targetURL);
                          const chat = url.searchParams.get('chat');
                          if (chat) {
                            window.lastRequestedChat = chat;
                            if (window.rejectNavigation) return;
                            window.selectedChat = chat; window.launchChats.push(chat); window.settingsOpen = false;
                          }
                          if (url.searchParams.has('settings')) {
                            window.lastRequestedSettings = url.searchParams.get('settings');
                            if (window.rejectNavigation) return;
                            window.settingsOpen = true; window.settingsGroup = groups[window.lastRequestedSettings] ?? null;
                          }
                          header();
                        });
                        /* LAUNCH_CONSUMER */
                        function header() {
                          const adapter = window.amplifierWindow, state = adapter?.getState();
                          if (!state) return;
                          const r = state.rect;
                          const dragRegions = state.visible && r ? [{x:r.x + 180/state.scale,y:r.y,
                            width:Math.max(1,r.width - 180/state.scale),height:r.height}] : [];
                          window.lastHeaderLayout = {version:state.version,type:'layout',revision:state.revision,
                            viewport:{width:innerWidth,height:innerHeight},dragRegions,background:window.headerBackground ?? '#18202A',
                            settings:window.settingsOpen ? {group:window.settingsGroup} : null};
                          adapter.postMessage(window.lastHeaderLayout);
                        }
                        addEventListener('amplifier-window-changed', header);
                        addEventListener('resize', header); header();
                        </script></body></html>
                        """;
                    body = body.Replace("/* LAUNCH_CONSUMER */", entry.HoldLaunchConsumer ? "" : "beginLaunchConsumer();");
                    var contentType = "text/html; charset=utf-8";
                    if (requestText.StartsWith("GET /login ", StringComparison.Ordinal))
                    {
                        entry.Logins++;
                        body = """
                            <!doctype html><html><title>Synthetic local entry</title><body><script>
                            const grant = new URLSearchParams(location.hash.slice(1)).get('ticket');
                            history.replaceState(null, '', '/login');
                            window.syntheticEntryReady = grant?.length === 43;
                            window.completeSyntheticEntry = async () => {
                              const response = await fetch('/api/browser-entry/redeem', {
                                method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({ticket:grant})});
                              const result = await response.json(); location.replace(result.next);
                            };
                            </script></body></html>
                            """;
                    }
                    else if (requestText.StartsWith("POST /api/browser-entry/redeem ", StringComparison.Ordinal))
                    {
                        entry.Redemptions++; contentType = "application/json";
                        body = JsonSerializer.Serialize(new { next = entry.Next });
                    }
                    var response = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: " + contentType + "\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body);
                    await stream.WriteAsync(response, request.Token);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException) { }
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(CursorPoint point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref CursorPoint point);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, int data, nuint extra);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect value);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, int message, nint w, nint l);
}
