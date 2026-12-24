using Amplifier.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Runtime.InteropServices;

namespace Amplifier.Windows;

/// Windows share only their registration's web session, never a browser's profile.
internal sealed class WorkspaceWindows(ClientController owner, string directory) : IDisposable
{
    private readonly List<WorkspaceWindow> windows = new();
    private readonly Dictionary<string, Task<CoreWebView2Environment>> environments = new();
    private WorkspaceRestartPreparation? restart;
    private CancellationTokenSource? restartCancellation;
    private Task? cancellingRestart;
    private TaskCompletionSource<bool>? preparationEnded;
    private CancellationTokenRegistration restartCancellationRegistration;
    private bool preparingRestart;
    private bool committingRestart;
    private bool disposing;
    internal bool DeferringInitialization { get; private set; }
    internal bool Restarting => restart != null;
    internal bool AllowClose => disposing || committingRestart;
    internal void InvalidateRestart()
    {
        if (AllowClose) return;
        restartCancellation?.Cancel();
        if (restart != null && !preparingRestart) _ = CancelRestart();
    }
    internal void RecheckRestart()
    {
        if (restart != null && windows.SelectMany(x => x.RetainedViews).Any(x => !x.RegistrationCurrent)) InvalidateRestart();
    }
    internal async Task<bool> PrepareRestart(CancellationToken cancellation)
    {
        if (Restarting || disposing || windows.Any(x => x.SettingsBusy)) return false;
        var captured = windows.ToArray();
        var views = captured.SelectMany(x => x.RetainedViews).ToArray();
        var pending = new WorkspaceRestartPreparation(views);
        restart = pending;
        preparingRestart = true; cancellingRestart = null;
        preparationEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        restartCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = restartCancellation.Token;
        restartCancellationRegistration = token.Register(() => owner.DispatchRestartCancellation(() => {
            if (restart == pending && !preparingRestart && !AllowClose) _ = CancelRestart();
        }));
        foreach (var window in captured) window.FreezeForRestart(true);
        bool Current() => !token.IsCancellationRequested && captured.SequenceEqual(windows)
            && views.SequenceEqual(captured.SelectMany(x => x.RetainedViews)) && views.All(x => x.RegistrationCurrent);
        try
        {
            var ready = await pending.Prepare(Current, () => {
                var snapshot = new WorkspaceRestartState(pending.RequestId, captured.Select(x => x.RestartState()).ToList());
                if (!snapshot.Matches(owner.Preferences.Services)) throw new InvalidOperationException("The workspace changed while preparing to restart.");
                owner.Preferences.WorkspaceRestart = snapshot;
                owner.Save();
            }, token);
            if (ready && Current()) return true;
        }
        catch (Exception) { /* Failed preparation leaves all views and the service running. */ }
        finally { preparingRestart = false; preparationEnded.TrySetResult(true); }
        await CancelRestart();
        return false;
    }
    internal bool ReadyToExit => restart is { StillReady: true } && restartCancellation?.IsCancellationRequested == false
        && owner.Preferences.WorkspaceRestart is { } saved && saved.RequestId == restart.RequestId
        && saved.Matches(owner.Preferences.Services);
    internal bool CommitRestart()
    {
        if (!ReadyToExit) return false;
        committingRestart = true;
        return true;
    }
    internal Task CancelRestart() => cancellingRestart ??= CancelRestartCore();
    private async Task CancelRestartCore()
    {
        if (restart is not { } pending) return;
        restartCancellation?.Cancel();
        if (preparationEnded is { } ended) await ended.Task;
        await pending.Cancel();
        if (owner.Preferences.WorkspaceRestart?.RequestId == pending.RequestId)
        {
            owner.Preferences.WorkspaceRestart = null;
            // The live views are resumed even if a preference write is refused.
            // An app-only exit remains closed; the in-memory state is not ready.
            try { owner.Save(); } catch (Exception) { /* Keep the original durable file; this process cannot exit as ready. */ }
        }
        restart = null; restartCancellationRegistration.Dispose(); restartCancellation?.Dispose(); restartCancellation = null;
        foreach (var window in windows) window.FreezeForRestart(false);
    }
    internal bool RestoreRestart(bool deferInitialization = false)
    {
        if (owner.Preferences.WorkspaceRestart is not { } saved) return false;
        // Consume metadata through the same atomic owner before ordinary activation.
        // An obsolete registration must never inherit another origin's view storage.
        var retained = saved.RetainedFor(owner.Preferences.Services);
        owner.Preferences.WorkspaceRestart = null;
        owner.Save();
        DeferringInitialization = deferInitialization;
        foreach (var state in retained) Create(null, null, state.ChatWorkspace, state);
        return true;
    }
    internal void ContinueRestore()
    {
        DeferringInitialization = false;
        foreach (var window in windows) window.ContinueRestore();
    }
    public bool HasWindow(string registrationId) => windows.Any(x => x.HasWorkspace(registrationId));
    internal WorkspaceWindow? FindStartupWindow(Registration registration) => windows.LastOrDefault(x =>
        x.StartupCurrent && x.SessionKey == WorkspacePolicy.SessionKey(registration));
    internal WorkspaceWindow? FindOfflineWindow(Registration registration) =>
        windows.LastOrDefault(x => x.OfflineSettings && x.RegistrationId == registration.Id
            && x.SessionKey == WorkspacePolicy.SessionKey(registration));
    internal WorkspaceWindow BeginStartup(Registration registration, bool newWindow = false)
    {
        var key = WorkspacePolicy.SessionKey(registration);
        var window = !newWindow ? windows.LastOrDefault(x => x.Empty && x.ChatWorkspace
            && (x.RegistrationId == null || x.SessionKey == key)) : null;
        window ??= Create(null, null, chatWorkspace: true);
        window.BringForward();
        return window;
    }
    public WorkspaceWindow? Resume()
    {
        if (Restarting) return null;
        var window = windows.LastOrDefault();
        if (window == null) return null;
        // Activation order already belongs to this list. Do not select a retained
        // computer view or ask the service owner again for an ordinary reopen.
        window.BringForward();
        return window;
    }
    internal string SettingsDirectory => Path.Combine(directory, "offline-settings");
    public Task<CoreWebView2Environment> Environment(Registration registration)
    {
        var key = WorkspacePolicy.SessionKey(registration);
        if (!environments.TryGetValue(key, out var pending) || pending.IsFaulted || pending.IsCanceled)
        {
            pending = CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(directory, "web-sessions", key));
            environments[key] = pending;
        }
        return pending;
    }
    public void Open(Registration registration, Uri? target = null, bool newWindow = false)
    {
        if (Restarting) return;
        var origin = new Endpoint(registration.Address);
        if (target != null && WorkspacePolicy.Classify(origin, target) != WorkspaceNavigation.Inside)
            throw new InvalidOperationException("That destination belongs to a different computer.");
        var key = WorkspacePolicy.SessionKey(registration);
        var existing = !newWindow ? windows.LastOrDefault(x => x.Contains(key, target))
            ?? windows.LastOrDefault(x => x.Empty && x.ChatWorkspace && (x.RegistrationId == null || x.SessionKey == key)) : null;
        if (existing != null) { existing.Present(registration, target); existing.BringForward(); return; }
        Create(registration, target ?? origin.Origin, chatWorkspace: target == null);
    }
    public void OpenChat(Registration registration, string id, bool newWindow = false)
    {
        if (Restarting) return;
        var target = WorkspacePolicy.ChatDestination(registration, id);
        var key = WorkspacePolicy.SessionKey(registration);
        // A retained hidden computer is not the computer the person is using.
        // Editor windows keep their purpose after the host consumes their URL.
        var existing = !newWindow ? windows.LastOrDefault(x => x.ChatWorkspace && !x.Empty && x.SessionKey == key) : null;
        if (existing != null) { existing.OpenChat(target); existing.BringForward(); return; }
        Create(registration, target, chatWorkspace: true);
    }
    public void OpenSettings()
    {
        if (Restarting) return;
        var window = windows.LastOrDefault();
        if (window == null)
        {
            window = Create(null, null, chatWorkspace: true);
            window.SetSettingsContext(owner.Preferences.Services.FirstOrDefault(x => x.Id == owner.Preferences.PreferredId));
        }
        window.OpenSettings(); window.BringForward();
    }
    internal void OpenLocalSettings(Registration local)
    {
        if (Restarting) return;
        var key = WorkspacePolicy.SessionKey(local);
        var window = windows.LastOrDefault(x => x.RegistrationId == local.Id && x.SessionKey == key);
        if (window == null)
        {
            window = Create(null, null, chatWorkspace: true);
            window.SetSettingsContext(local);
        }
        window.OpenSettings(); window.BringForward();
    }
    private WorkspaceWindow Create(Registration? registration, Uri? destination, bool chatWorkspace, WorkspaceWindowState? restored = null)
    {
        var window = new WorkspaceWindow(owner, this, registration, destination, chatWorkspace);
        if (restored != null) window.RestoreRestart(restored);
        if (DeferringInitialization) window.ShowRestoredStartup();
        windows.Add(window);
        window.Activated += (_, _) => { if (!Restarting) { windows.Remove(window); windows.Add(window); } };
        window.Closed += (_, _) => windows.Remove(window);
        window.Show(); return window;
    }
    public void CloseRegistration(string id)
    {
        foreach (var window in windows.Where(x => x.HasRegistration(id)).ToArray()) window.RemoveRegistration(id);
    }
    public void Dispose() { disposing = true; foreach (var window in windows.ToArray()) window.Close(); windows.Clear(); environments.Clear(); restartCancellationRegistration.Dispose(); restartCancellation?.Dispose(); }
}

/// A window retains each visited computer's view, including its unsent draft and current page.
internal sealed class WorkspaceWindow : Window
{
    private readonly ClientController owner;
    private readonly WorkspaceWindows manager;
    private readonly Grid pages = new();
    private readonly Grid layout = new();
    private readonly Grid browserRegion = new();
    private readonly Border settingsPane = new() { Visibility = Visibility.Collapsed, ClipToBounds = true };
    private readonly DockPanel settingsLayout = new();
    private readonly TextBlock offlineMessage = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 12, 16, 0) };
    private readonly WrapPanel offlineActions = new() { Margin = new Thickness(16, 8, 16, 0) };
    private SettingsContent? settings;
    private readonly Button reconnect = new() { Content = "Reconnect", Margin = new Thickness(0, 0, 8, 8) };
    private readonly Button viewRecovery = new() { Margin = new Thickness(0, 0, 8, 8), Visibility = Visibility.Collapsed };
    private Registration? settingsContext;
    private bool offlineSettings;
    private bool reconnecting;
    private WindowSettings? mountedSettings;
    private readonly Dictionary<string, WorkspaceView> views = new();
    private readonly ContextMenu computers = new();
    private readonly ContextMenu commands = new();
    private readonly WorkspaceChrome chrome;
    private WorkspaceView? current;
    private bool closed;
    private readonly WorkspaceSelection selection = new();
    private StartupPanel? startup;
    private Registration? startupRegistration;
    internal Registration? StartupRegistration => startupRegistration;
    internal bool StartupCurrent => !closed && startup != null && !offlineSettings;
    internal bool StartupRequestPending => startup?.RequestPending == true;
    internal long SelectionGeneration => selection.Generation;
    internal bool SelectionCurrent(long generation) => selection.Current(generation) && !manager.Restarting;
    internal string? StartupFailureMessage => startup?.FailureMessage;
    internal StartupStage? StartupState => startup?.State.Stage;
    internal event Func<Task>? StartupPainted;
    internal async Task PaintStartup()
    {
        if (closed || startup == null) return;
        var painted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = 0;
        void Render(object? sender, EventArgs args) { if (++frames >= 2) painted.TrySetResult(); }
        void Stop(object? sender, EventArgs args) => painted.TrySetCanceled();
        CompositionTarget.Rendering += Render; Closed += Stop;
        try
        {
            // A dispatcher yield alone can advance the text before the WPF
            // render thread has submitted the first frame to DWM. Wait for a
            // real frame boundary, not a fabricated startup-progress timer.
            await painted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            DwmFlush();
            if (!closed && startup?.State.Stage == StartupStage.Starting && StartupPainted is { } captured)
                await captured();
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException) { }
        finally { CompositionTarget.Rendering -= Render; Closed -= Stop; }
    }
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    internal long BeginStartup(Registration registration)
    {
        if (closed || manager.Restarting) return selection.Generation;
        var generation = selection.Begin();
        current?.RetireChatLaunch(); current?.SuspendPresentation();
        mountedSettings = null; offlineSettings = false; settingsContext = null;
        pages.Visibility = Visibility.Hidden; settingsPane.Visibility = Visibility.Collapsed;
        settings?.Hide(); chrome.Reset();
        startupRegistration = registration;
        startup?.Dispose();
        if (startup != null) layout.Children.Remove(startup);
        startup = new StartupPanel(() => _ = owner.RetryStartup(this, registration),
            anchor => ShowStartupComputers(anchor), () => OpenSettings(), owner.OpenRepairGuide) { RequestPending = true };
        startup.ThemeChanged += dark => chrome.StartupTheme(dark);
        chrome.StartupTheme(startup.Dark);
        layout.Children.Insert(layout.Children.Count - 1, startup);
        Title = "Amplifier";
        return generation;
    }
    internal void StartupLoading() { if (startup != null) startup.RequestPending = true; }
    internal void StartupProgress(StartupStage stage) { if (!closed) startup?.Advance(stage); }
    internal void StartupPrepared() { if (startup != null) startup.RequestPending = false; }
    internal void StartupFailed(string message, string? retryLabel = null) { StartupPrepared(); startup?.Fail(message, retryLabel); }
    internal void StartupReady(WorkspaceView view)
    {
        if (!IsCurrent(view) || startup == null) return;
        startup.Advance(StartupStage.Ready); EndStartup();
    }
    private void EndStartup()
    {
        if (startup == null) return;
        startup.Dispose(); layout.Children.Remove(startup); startup = null; startupRegistration = null;
    }
    internal void ShowRestoredStartup()
    {
        if (current != null && !offlineSettings) BeginStartup(current.Registration);
    }
    internal void ContinueRestore()
    {
        StartupLoading();
        StartupProgress(StartupStage.LoadingWorkspace);
        pages.Visibility = Visibility.Visible;
        if (current != null) _ = current.InitializePresented();
    }
    internal IEnumerable<WorkspaceView> RetainedViews => views.Values;
    internal void FreezeForRestart(bool frozen) => IsEnabled = !frozen;
    internal WorkspaceWindowState RestartState()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        return new(ChatWorkspace, current?.ViewId, views.Values.Select(x => x.RestartState()).ToList(),
            bounds.Left, bounds.Top, bounds.Width, bounds.Height, chrome.RestoredWindowState == WindowState.Maximized,
            settingsContext?.Id, offlineSettings ? settings?.Section ?? WorkspaceSettingsSection.General : null,
            settingsContext == null ? null : WorkspacePolicy.SessionKey(settingsContext), chrome.FullScreen);
    }
    internal void RestoreRestart(WorkspaceWindowState saved)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = Math.Min(saved.Width, Math.Max(MinWidth, SystemParameters.VirtualScreenWidth));
        Height = Math.Min(saved.Height, Math.Max(MinHeight, SystemParameters.VirtualScreenHeight));
        Left = Math.Clamp(saved.Left, SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenLeft + Math.Max(0, SystemParameters.VirtualScreenWidth - Width));
        Top = Math.Clamp(saved.Top, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenTop + Math.Max(0, SystemParameters.VirtualScreenHeight - Height));
        foreach (var state in saved.Views)
        {
            var registration = owner.Preferences.Services.Single(x => x.Id == state.RegistrationId);
            var view = new WorkspaceView(owner, manager, this, registration, new Endpoint(registration.Address).Origin, state.Id);
            view.Root.Visibility = Visibility.Collapsed;
            views.Add(view.SessionKey, view); pages.Children.Add(view.Root);
        }
        if (saved.ActiveViewId is { } id) Present(views.Values.Single(x => x.ViewId == id).Registration);
        settingsContext = owner.Preferences.Services.SingleOrDefault(x => x.Id == saved.SettingsRegistrationId);
        if (saved.OfflineSettings is { } section) ShowOfflineSettings(section);
        if (saved.Maximized) WindowState = WindowState.Maximized;
        if (saved.FullScreen) chrome.ToggleFullScreen();
    }
    internal Registration? Registration => startupRegistration ?? current?.Registration ?? settingsContext;
    public string? RegistrationId => Registration?.Id;
    public string? SessionKey => Registration is { } selected ? WorkspacePolicy.SessionKey(selected) : null;
    public Uri? Destination => current?.Destination;
    internal bool Empty => current == null;
    internal SettingsContent LocalSettings => settings ??= new SettingsContent(owner, this, manager.SettingsDirectory);
    internal bool ShowingLocalSettings => offlineSettings || mountedSettings != null;
    internal bool OfflineSettings => offlineSettings;
    internal bool SettingsBusy => settings?.Pairing == true || OwnedWindows.Count != 0;
    internal bool HasSeparatePane => settingsPane.Visibility == Visibility.Visible;
    public bool ChatWorkspace { get; }
    internal bool IntegratedHeader => chrome.Integrated;
    internal void ToggleFullScreen() => chrome.ToggleFullScreen();
    internal bool HasWorkspace(string id) => views.Values.Any(x => x.Registration.Id == id);
    public bool HasRegistration(string id) => RegistrationId == id || HasWorkspace(id);
    public bool Contains(string key, Uri? target) => views.TryGetValue(key, out var view) && (target == null || view.Destination == target);

    public WorkspaceWindow(ClientController owner, WorkspaceWindows manager, Registration? registration, Uri? destination, bool chatWorkspace)
    {
        this.owner = owner; this.manager = manager; ChatWorkspace = chatWorkspace;
        settingsLayout.SetResourceReference(Panel.BackgroundProperty, SystemColors.WindowBrushKey);
        settingsLayout.SetResourceReference(TextElement.ForegroundProperty, SystemColors.WindowTextBrushKey);
        MinWidth = 480; MinHeight = 360;
        Width = Math.Max(MinWidth, Math.Min(1200, SystemParameters.WorkArea.Width - 24));
        Height = Math.Max(MinHeight, Math.Min(820, SystemParameters.WorkArea.Height - 24));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        browserRegion.Children.Add(pages); browserRegion.Children.Add(settingsPane);
        layout.Children.Add(browserRegion);
        var captions = new CaptionButtons(this) { IsHitTestVisible = false, SnapsToDevicePixels = true, Visibility = Visibility.Collapsed };
        layout.Children.Add(captions); Content = layout;
        DockPanel.SetDock(offlineMessage, Dock.Top); settingsLayout.Children.Add(offlineMessage);
        DockPanel.SetDock(offlineActions, Dock.Top); settingsLayout.Children.Add(offlineActions);
        settingsPane.Child = settingsLayout;
        reconnect.Click += async (_, _) => await ReconnectSettings(); offlineActions.Children.Add(reconnect);
        viewRecovery.Click += (_, _) => current?.Recover(); offlineActions.Children.Add(viewRecovery);
        chrome = new WorkspaceChrome(this, layout, browserRegion, captions, () => ShowComputers(), ShowCommands);
        chrome.Changed += () => current?.RefreshPresentation();
        Item(commands, "_New window", () => { if (RegistrationId is { } id) owner.OpenComputer(id, newWindow: true); }, "Ctrl+N");
        Item(commands, "Open in default _browser", () => { if (Destination is { } target) owner.Open(target); }, "Ctrl+Shift+B");
        Item(commands, "_Computers…", () => ShowComputers(), "Ctrl+Shift+M");
        commands.Items.Add(new Separator());
        Item(commands, "_Back", () => current?.Back(), "Alt+Left");
        Item(commands, "_Forward", () => current?.Forward(), "Alt+Right");
        Item(commands, "_Reload", () => current?.Reload(), "Ctrl+R");
        Item(commands, "Full _screen", chrome.ToggleFullScreen, "F11");
        commands.Items.Add(new Separator()); Item(commands, "_Settings…", () => OpenSettings());
        Item(commands, "_Close window", Close, "Ctrl+W"); Item(commands, "_Quit Amplifier", owner.Quit);
        PreviewKeyDown += Shortcut;
        if (registration != null) Present(registration, destination);
        owner.Changed += RefreshComputers;
        Closing += (_, e) => { if (manager.Restarting && !manager.AllowClose) e.Cancel = true; };
        Closed += (_, _) => { closed = true; selection.Close(); startup?.Dispose(); owner.Changed -= RefreshComputers; settings?.Dispose(); chrome.Dispose(); foreach (var view in views.Values) view.Dispose(); views.Clear(); };
    }
    private static void Item(ItemsControl parent, string name, Action action, string gesture = "")
    {
        var item = new MenuItem { Header = name, InputGestureText = gesture }; item.Click += (_, _) => action(); parent.Items.Add(item);
    }
    private void Shortcut(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        Action? action = (key, modifiers) switch {
            (Key.F10, ModifierKeys.None) => ShowCommands,
            (Key.F11, ModifierKeys.None) => chrome.ToggleFullScreen,
            (Key.M, ModifierKeys.Control | ModifierKeys.Shift) => () => ShowComputers(),
            (Key.B, ModifierKeys.Control | ModifierKeys.Shift) => () => { if (Destination is { } target) owner.Open(target); },
            (Key.N, ModifierKeys.Control) => () => { if (RegistrationId is { } id) owner.OpenComputer(id, newWindow: true); },
            (Key.W, ModifierKeys.Control) => Close,
            (Key.R, ModifierKeys.Control) => () => current?.Reload(),
            (Key.Left, ModifierKeys.Alt) => () => current?.Back(),
            (Key.Right, ModifierKeys.Alt) => () => current?.Forward(),
            _ => null
        };
        if (action != null) { e.Handled = true; action(); }
    }
    private void ShowCommands() => ShowMenu(commands, new Rect(12, 8, 1, 1));
    private void ShowStartupComputers(FrameworkElement button)
    {
        RefreshComputers();
        ShowMenu(computers, new Rect(button.TranslatePoint(new Point(), layout), button.RenderSize));
    }
    internal void ShowComputers(WindowRect? anchor = null)
    {
        RefreshComputers();
        var zoom = current?.Zoom ?? 1;
        ShowMenu(computers, anchor is { } rect ? new Rect(rect.X * zoom, rect.Y * zoom, rect.Width * zoom, rect.Height * zoom) : new Rect(12, 8, 1, 1));
    }
    private void ShowMenu(ContextMenu menu, Rect anchor)
    {
        menu.PlacementTarget = layout; menu.PlacementRectangle = anchor; menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
    internal WindowRect? TitleArea(WorkspaceView view) => chrome.UsableTitleArea(view.Root, view.Zoom);
    internal bool IsCurrent(WorkspaceView view) => !closed && current == view
        && (startupRegistration == null || WorkspacePolicy.SessionKey(startupRegistration) == view.SessionKey);
    internal bool HasLocalMaintenance(WorkspaceView view) => IsCurrent(view) && !offlineSettings
        && mountedSettings?.Group == WorkspaceSettingsSection.Updates && ShowingLocalSettings
        && owner.HasLocalMaintenance(view.Registration);
    internal void AcceptPresentation(WorkspaceView view, WindowPresentationMessage layout, bool overlay)
    {
        if (!IsCurrent(view) || offlineSettings) return;
        chrome.Accept(layout, view.Zoom, overlay);
        if (!layout.CurrentViewport) return;
        mountedSettings = layout.Settings;
        ShowMountedSettings();
        view.RefreshPresentation();
    }
    internal void AwaitPresentation(WorkspaceView view) { if (IsCurrent(view)) chrome.AwaitLayout(); }
    internal void ResetPresentation(WorkspaceView view)
    {
        if (!IsCurrent(view)) return;
        mountedSettings = null; chrome.Reset();
        if (!offlineSettings) ShowMountedSettings();
    }
    internal void SetSettingsContext(Registration? registration) => settingsContext = registration;
    internal void OpenSettings(WorkspaceSettingsSection? section = null)
    {
        if (closed) return;
        var selected = Registration;
        if (StartupCurrent || selected == null || !owner.CanOpenHostSettings(selected)
            || (current is { } view && !(view.DocumentReady && view.Available)))
        {
            ShowOfflineSettings(section ?? WorkspaceSettingsSection.General);
            _ = owner.CheckLocalStatus(); return;
        }
        var saved = owner.Preferences.Services.SingleOrDefault(x => x.Id == selected.Id);
        var target = WorkspacePolicy.SettingsDestination(selected, saved, section);
        if (current == null) Present(selected);
        offlineSettings = false; pages.Visibility = Visibility.Visible; ShowMountedSettings();
        current!.RefreshPresentation();
        current!.OpenChat(target);
    }
    private void ShowOfflineSettings(WorkspaceSettingsSection section)
    {
        settingsContext = Registration;
        // A pending selection must never expose the previously retained computer.
        if (startupRegistration != null && current?.SessionKey != WorkspacePolicy.SessionKey(startupRegistration))
        { current = null; }
        selection.Begin();
        EndStartup();
        mountedSettings = null; offlineSettings = true;
        current?.RetireChatLaunch(); current?.SuspendPresentation(); chrome.Reset(); pages.Visibility = Visibility.Hidden;
        LocalSettings.Hide(); settingsPane.Visibility = Visibility.Visible;
        LocalSettings.ShowOffline(settingsLayout, section);
        offlineMessage.Text = current?.FailureMessage ?? owner.LocalStatus;
        viewRecovery.Content = current?.RecoveryLabel;
        viewRecovery.Visibility = current?.RecoveryLabel != null ? Visibility.Visible : Visibility.Collapsed;
        offlineMessage.Visibility = Visibility.Visible; offlineActions.Visibility = Visibility.Visible;
        RefreshComputers();
    }
    private void ShowMountedSettings()
    {
        if (offlineSettings) return;
        offlineMessage.Visibility = Visibility.Collapsed; offlineActions.Visibility = Visibility.Collapsed;
        settingsPane.Visibility = Visibility.Collapsed;
        if (mountedSettings != null) LocalSettings.ShowSection(mountedSettings.Group);
        else settings?.Hide();
    }
    internal bool CanReconnect => !closed && !reconnecting && !owner.Preview && Registration != null
        && (current == null || current.CanReconnect);
    internal string OfflineMessageText => offlineMessage.Text;
    internal async Task ReconnectSettings(bool checkLocalStatus = true)
    {
        var captured = Registration;
        var capturedView = current;
        var capturedGeneration = selection.Generation;
        if (!CanReconnect || captured == null) return;
        reconnecting = true;
        reconnect.IsEnabled = false;
        try
        {
            if (checkLocalStatus) await owner.CheckLocalStatus();
            if (!SelectionCurrent(capturedGeneration) || !offlineSettings || Registration != captured || current != capturedView
                || current is { CanReconnect: false } || !owner.CanOpenHostSettings(captured)) return;
            var target = WorkspacePolicy.SettingsDestination(captured, owner.Preferences.Services.SingleOrDefault(x => x.Id == captured.Id), LocalSettings.Section);
            offlineSettings = false; pages.Visibility = Visibility.Visible; ShowMountedSettings();
            if (current == null) { Present(captured); current!.OpenChat(target); }
            else if (current.Available) current.OpenChat(target);
            else current.Reconnect(target);
        }
        catch (Exception error) { if (!closed) MessageBox.Show(this, error.Message, "Amplifier"); }
        finally { reconnecting = false; if (!closed) RefreshComputers(); }
    }
    internal void Unavailable(WorkspaceView view)
    {
        if (IsCurrent(view)) ShowOfflineSettings(settings?.Section ?? WorkspaceSettingsSection.General);
    }
    internal void Recovered(WorkspaceView view)
    {
        if (!IsCurrent(view) || !offlineSettings) return;
        offlineSettings = false; pages.Visibility = Visibility.Visible; ShowMountedSettings();
    }
    public void Present(Registration registration, Uri? destination = null) => Present(registration, destination, null);
    internal void PresentPrepared(Registration registration, long generation) => Present(registration, null, generation);
    private void Present(Registration registration, Uri? destination, long? prepared)
    {
        if (closed || manager.Restarting) return;
        var key = WorkspacePolicy.SessionKey(registration);
        if (prepared is { } generation) { if (!SelectionCurrent(generation)) return; StartupLoading(); }
        else if (offlineSettings || current?.SessionKey != key
            || startupRegistration is { } pending && WorkspacePolicy.SessionKey(pending) != key)
        { selection.Begin(); EndStartup(); }
        if (!views.TryGetValue(key, out var view))
        {
            view = new WorkspaceView(owner, manager, this, registration, destination ?? new Endpoint(registration.Address).Origin);
            views.Add(key, view); pages.Children.Add(view.Root);
        }
        else if (destination != null && view.Destination != destination)
            throw new InvalidOperationException("Open that chat in another window to keep the current draft.");
        if (current != view)
        {
            current?.RetireChatLaunch(); current?.SuspendPresentation(); chrome.Reset();
            current = view; settingsContext = null; offlineSettings = false; mountedSettings = null;
            pages.Visibility = Visibility.Visible; ShowMountedSettings();
        }
        foreach (var saved in views.Values) saved.Root.Visibility = saved == current ? Visibility.Visible : Visibility.Collapsed;
        // Adding a view to a loaded tree can raise its visibility events before
        // it becomes current. Selection supplies the final initialization edge.
        pages.Visibility = Visibility.Visible;
        _ = current.InitializePresented();
        if (current.DocumentReady) EndStartup();
        if (!current.Available) ShowOfflineSettings(settings?.Section ?? WorkspaceSettingsSection.General);
        RefreshComputers();
        current.RefreshPresentation();
    }
    internal void OpenChat(Uri target)
    {
        if (closed || !ChatWorkspace) return;
        if (offlineSettings) { MessageBox.Show(this, "Reconnect to this computer before opening that chat. Your current workspace was kept.", "Amplifier"); return; }
        current?.OpenChat(target);
    }
    public void RemoveRegistration(string id)
    {
        manager.InvalidateRestart();
        foreach (var pair in views.Where(x => x.Value.Registration.Id == id).ToArray())
        { pages.Children.Remove(pair.Value.Root); pair.Value.Dispose(); views.Remove(pair.Key); }
        if (views.Count == 0) { Close(); return; }
        if (current == null || !views.ContainsKey(current.SessionKey)) Present(views.Values.Last().Registration);
        RefreshComputers();
    }
    private async Task SwitchComputerWithRecoveryAsync(string computerId)
    {
        if (closed) return;
        try { await owner.SwitchComputer(this, computerId); }
        catch (Exception error) { MessageBox.Show(error.Message, "Amplifier"); }
    }
    private void RefreshComputers()
    {
        if (closed) return;
        manager.RecheckRestart();
        var selected = owner.Preferences.Services.FirstOrDefault(x => x.Id == RegistrationId);
        Title = (selected?.Label ?? Registration?.Label ?? startupRegistration?.Label ?? "Settings") + " — Amplifier";
        if (!offlineSettings && mountedSettings != null && RegistrationId == owner.Preferences.LocalInstallation?.RegistrationId
            && owner.LocalObservation is { Ready: false }) { ShowOfflineSettings(settings?.Section ?? WorkspaceSettingsSection.General); return; }
        if (offlineSettings) offlineMessage.Text = current?.FailureMessage ?? owner.LocalStatus;
        reconnect.IsEnabled = CanReconnect;
        computers.Items.Clear();
        foreach (var computer in owner.Preferences.Services)
        {
            var item = new MenuItem { Header = computer.Label, IsCheckable = true, IsChecked = computer.Id == RegistrationId };
            item.Click += async (_, _) => await SwitchComputerWithRecoveryAsync(computer.Id);
            computers.Items.Add(item);
        }
        computers.Items.Add(new Separator()); Item(computers, "_Manage computers…", () => OpenSettings(WorkspaceSettingsSection.Computers));
        current?.RefreshPresentation(selected?.Label);
    }
    public void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show(); Activate();
    }
}

internal sealed class WorkspaceView : IDisposable, IRestartView
{
    private readonly ClientController owner;
    private readonly WorkspaceWindows manager;
    private readonly WorkspaceWindow window;
    private readonly Endpoint endpoint;
    private readonly WebView2CompositionControl web = new();
    private readonly StackPanel notice = new() { Margin = new Thickness(40), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 500 };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 18, Margin = new Thickness(0, 0, 0, 18) };
    private bool disposed;
    private bool initialized;
    private Task? browserSetup;
    private bool initialEntryAbandoned;
    internal bool InitialEntryAbandoned => initialEntryAbandoned;
    internal bool BrowserConfigured => browserSetup?.IsCompletedSuccessfully == true;
    private long entrySelection;
    private readonly bool restored;
    private bool documentReady;
    internal bool DocumentReady => documentReady;
    internal string? FailureMessage { get; private set; }
    internal string? RecoveryLabel { get; private set; }
    private Action? recovery;
    internal void Recover() { if (!disposed && window.IsCurrent(this)) recovery?.Invoke(); }
    internal bool Available => FailureMessage == null;
    internal bool CanReconnect => !disposed && !enteringLocal && web.CoreWebView2 is { } core
        && Uri.TryCreate(core.Source, UriKind.Absolute, out var source)
        && WorkspacePolicy.Classify(endpoint, source) == WorkspaceNavigation.Inside
        && !LocalBrowserEntry.IsEntryRoute(source);
    private bool updatingPresentation;
    private bool refreshAgain;
    private bool suspendingPresentation;
    private Uri? pendingEntry;
    private bool enteringLocal;
    private Uri? pendingChat;
    private string? chatDocument;
    private long chatNavigation;
    private long chatRevision;
    private long revision;
    private string? lastPresentation;
    private WindowRect? titleArea;
    private double presentationZoom;
    private Size presentationSize;
    private string computerName;
    private string? restartRequest;
    private string? restartDocument;
    private long restartNavigation;
    private bool restartReady;
    private TaskCompletionSource<bool>? restartReply;
    public string ViewId { get; }
    internal bool RegistrationCurrent => owner.Preferences.Services.Any(x => x.Id == Registration.Id && WorkspacePolicy.SessionKey(x) == SessionKey);
    internal bool Dormant => restored && !disposed && !initialized && !window.IsCurrent(this) && RegistrationCurrent
        && web.CoreWebView2 == null && !enteringLocal && pendingEntry == null && pendingChat == null;
    internal WorkspaceViewState RestartState() => new(ViewId, Registration.Id, SessionKey);
    public double Zoom => web.ZoomFactor;
    public Registration Registration { get; }
    public string SessionKey { get; }
    public Uri Destination { get; private set; }
    public Grid Root { get; } = new();

    public WorkspaceView(ClientController owner, WorkspaceWindows manager, WorkspaceWindow window, Registration registration, Uri destination, string? viewId = null)
    {
        this.owner = owner; this.manager = manager; this.window = window; Registration = registration; computerName = registration.Label;
        restored = viewId != null;
        ViewId = viewId ?? Guid.NewGuid().ToString("N");
        if (!ViewRestartReceipt.Identifier(ViewId)) throw new ArgumentException("Invalid retained view identity.");
        endpoint = new Endpoint(registration.Address); Destination = destination; SessionKey = WorkspacePolicy.SessionKey(registration);
        AutomationProperties.SetName(web, "Amplifier workspace on " + registration.Label);
        Root.Children.Add(web); notice.Children.Add(message); Root.Children.Add(notice);
        Root.Loaded += async (_, _) => await InitializePresented();
        Root.IsVisibleChanged += async (_, _) => await InitializePresented();
        web.ZoomFactorChanged += (_, _) => RefreshPresentation();
        web.SizeChanged += (_, _) => RefreshPresentation();
    }
    internal async Task InitializePresented()
    {
        if (disposed || initialized || manager.Restarting || manager.DeferringInitialization || !Root.IsVisible || !window.IsCurrent(this)) return;
        // Restored hidden views retain only their identity and browser-owned
        // recovery. Do not open a document or acquire an entry until selected.
        InvalidateViewRestart();
        initialized = true;
        if (!RegistrationCurrent)
        {
            ShowRegistrationChanged();
            return;
        }
        if (initialEntryAbandoned)
        {
            ShowNotice("The computer changed while sign-in was opening. Close this window and reopen Amplifier. No sign-in request was repeated.");
            return;
        }
        var generation = window.SelectionGeneration;
        bool Current() => !disposed && RegistrationCurrent && window.IsCurrent(this) && window.SelectionCurrent(generation);
        var issued = false;
        var settled = false;
        ShowNotice("Opening Amplifier…", unavailable: false);
        try
        {
            // Browser construction is authority-free and shared once. A late
            // construction can finish hidden, but may not issue or navigate an
            // entry for a superseded selection.
            await (browserSetup ??= ConfigureBrowser());
            if (!Current()) return;
            issued = true;
            var entry = await owner.LocalWorkspaceEntry(Registration, Destination, Current);
            if (!Current()) return; // Discard the one-use grant; NEVER retry it.
            entrySelection = generation;
            pendingEntry = entry; enteringLocal = entry != null;
            web.CoreWebView2.Navigate(entry?.AbsoluteUri ?? Destination.AbsoluteUri);
            settled = true;
            return;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (Current())
            {
                settled = true;
                ShowNotice("Install Microsoft Edge WebView2 Runtime to open Amplifier on this PC.", "Get WebView2", () => owner.Open(new Uri("https://developer.microsoft.com/microsoft-edge/webview2/")));
            }
        }
        catch (Exception)
        {
            pendingEntry = null;
            if (Current())
            {
                settled = true;
                ShowNotice("Amplifier could not open its workspace. Close this window and try again. Your saved sign-ins and chats are kept.");
            }
        }
        finally
        {
            if (!settled && !Current())
            {
                initialEntryAbandoned |= issued;
                // A rebound/removed registration is terminal for this view. In
                // particular, completed browserSetup must not cause synchronous
                // recursive re-entry with a permanently false Current().
                initialized = !RegistrationCurrent;
                if (!disposed && initialized && window.IsCurrent(this)) ShowRegistrationChanged();
                // A new explicit selection may already be waiting for this
                // authority-free construction. Resume only that selection;
                // an issued/uncertain entry instead presents recovery.
                if (!disposed && RegistrationCurrent && Root.IsVisible && window.IsCurrent(this)
                    && !manager.Restarting && !manager.DeferringInitialization)
                    _ = InitializePresented();
            }
        }
    }
    private void ShowRegistrationChanged() =>
        ShowNotice("This computer changed while its workspace was opening. Choose it again in Settings. Your existing windows and drafts are kept.");
    private async Task ConfigureBrowser()
    {
            var environment = await manager.Environment(Registration);
            if (disposed) return;
            if (owner.WorkspaceBrowserSetup is { } setup) await setup(Registration);
            if (disposed) return;
            await web.EnsureCoreWebView2Async(environment);
            if (disposed) return;
            var core = web.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = true;
            using (var source = typeof(WorkspaceView).Assembly.GetManifestResourceStream("Amplifier.Windows.WorkspaceRestart.js")
                ?? throw new InvalidDataException("The workspace restart adapter is missing."))
            using (var reader = new StreamReader(source))
                await core.AddScriptToExecuteOnDocumentCreatedAsync($"({await reader.ReadToEndAsync()})({JsonSerializer.Serialize(endpoint.ToString())}, {JsonSerializer.Serialize(ViewId)});");
            if (disposed) return;
            using (var source = typeof(WorkspaceView).Assembly.GetManifestResourceStream("Amplifier.Windows.WorkspaceChatLaunch.js")
                ?? throw new InvalidDataException("The chat launch adapter is missing."))
            using (var reader = new StreamReader(source))
                await core.AddScriptToExecuteOnDocumentCreatedAsync($"({await reader.ReadToEndAsync()})({JsonSerializer.Serialize(endpoint.ToString())});");
            if (disposed) return;
            await SettingsContent.Install(core, endpoint.Origin);
            if (disposed) return;
            // Composition avoids child-HWND airspace above the native caption buttons.
            // The bounded layout supplies hit tests; do not also enable engine dragging.
            core.Settings.IsNonClientRegionSupportEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.ServerCertificateErrorDetected += (_, e) =>
            {
                e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
                ShowNotice("Windows does not trust this computer's certificate. Complete Amplifier setup on that computer, then reopen this window.");
            };
            core.NavigationStarting += (_, e) =>
            {
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target)) { e.Cancel = true; return; }
                if (LocalBrowserEntry.HasTicket(target))
                {
                    var issuedHere = !e.IsRedirected && window.SelectionCurrent(entrySelection) && window.IsCurrent(this)
                        && pendingEntry?.AbsoluteUri == target.AbsoluteUri;
                    pendingEntry = null;
                    if (!issuedHere) { e.Cancel = true; return; }
                    BeginChatDocument();
                    SuspendPresentation(); documentReady = false;
                    return;
                }
                var route = WorkspacePolicy.Classify(endpoint, target);
                if (route == WorkspaceNavigation.Inside) { BeginChatDocument(); SuspendPresentation(); documentReady = false; return; }
                e.Cancel = true;
                if (route == WorkspaceNavigation.Browser && e.IsUserInitiated) owner.Open(target);
                else if (route == WorkspaceNavigation.Browser) ShowNotice("This page wants to open another website.", "Open in browser", () => owner.Open(target));
            };
            core.SourceChanged += (_, _) =>
            {
                if (Uri.TryCreate(core.Source, UriKind.Absolute, out var target)
                    && WorkspacePolicy.Classify(endpoint, target) == WorkspaceNavigation.Inside
                    && !(enteringLocal && LocalBrowserEntry.IsEntryRoute(target)))
                    Destination = target;
                if (restartRequest != null && !RestartDocumentCurrent) InvalidateViewRestart();
            };
            // CoreWebView2's event is top-level only. No frame message receivers or host objects.
            core.WebMessageReceived += (_, e) =>
            {
                if (SettingsContent.IsSettings(e.WebMessageAsJson))
                {
                    var navigation = chatNavigation;
                    window.LocalSettings.Receive(core, e, endpoint.Origin, () => !disposed && window.IsCurrent(this)
                        && !window.OfflineSettings && RegistrationCurrent && navigation == chatNavigation && pendingEntry == null);
                }
                else if (!ReceiveRestart(e)) ReceivePresentation(e);
            };
            core.DOMContentLoaded += async (_, _) => { documentReady = true; RefreshPresentation(); await BindChatDocument(); };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (!e.IsUserInitiated || !Uri.TryCreate(e.Uri, UriKind.Absolute, out var target)) return;
                switch (WorkspacePolicy.Classify(endpoint, target))
                {
                    case WorkspaceNavigation.Inside: manager.Open(Registration, target, newWindow: true); break;
                    case WorkspaceNavigation.Browser: owner.Open(target); break;
                }
            };
            core.NavigationCompleted += async (_, e) =>
            {
                if (e.IsSuccess)
                {
                    if (Uri.TryCreate(core.Source, UriKind.Absolute, out var target) && !LocalBrowserEntry.IsEntryRoute(target))
                        enteringLocal = false;
                    var recovered = FailureMessage != null;
                    FailureMessage = null; RecoveryLabel = null; recovery = null;
                    if (recovered) window.Recovered(this);
                    notice.Visibility = Visibility.Collapsed; web.Visibility = Visibility.Visible; documentReady = true; RefreshPresentation();
                    window.StartupReady(this);
                    // Back/forward may restore a retained document without DOMContentLoaded.
                    if (chatDocument == null) await BindChatDocument();
                }
                else if (enteringLocal)
                {
                    pendingEntry = null;
                    ShowNotice("Amplifier could not confirm sign-in. Close this window and reopen Amplifier. Your saved chats are kept.");
                }
                else ShowNotice("Amplifier could not open this computer. Check that it is running and its certificate is trusted.", "Try again", () => core.Navigate(Destination.AbsoluteUri));
            };
            core.ProcessFailed += (_, _) => ShowNotice("This workspace stopped responding. Close this window and reopen Amplifier. Other windows and saved chats are kept.");
    }
    public void Back() { if (!enteringLocal && web.CoreWebView2?.CanGoBack == true) web.CoreWebView2.GoBack(); }
    public void Forward() { if (!enteringLocal && web.CoreWebView2?.CanGoForward == true) web.CoreWebView2.GoForward(); }
    public void Reload() { if (!enteringLocal) web.CoreWebView2?.Reload(); }
    internal void Reconnect(Uri target)
    {
        if (disposed || enteringLocal || !window.IsCurrent(this) || web.CoreWebView2 is not { } core) return;
        RetireChatLaunch(); BeginChatDocument();
        pendingChat = target; chatRevision++;
        core.Reload();
    }
    internal void OpenChat(Uri target)
    {
        if (disposed || !window.IsCurrent(this) || WorkspacePolicy.Classify(endpoint, target) != WorkspaceNavigation.Inside) return;
        pendingChat = target;
        chatRevision++;
        DeliverChatLaunch();
    }
    private void BeginChatDocument()
    {
        InvalidateViewRestart();
        // A new document cannot inherit an already handed-off warm activation.
        // A not-yet-delivered target may still cross the ordinary sign-in page.
        chatDocument = null;
        chatNavigation++;
    }
    private bool RestartDocumentCurrent => !disposed && documentReady && RegistrationCurrent && pendingEntry == null
        && web.CoreWebView2 is { } core && Uri.TryCreate(core.Source, UriKind.Absolute, out var source)
        && WorkspacePolicy.Classify(endpoint, source) == WorkspaceNavigation.Inside && source.AbsolutePath is "/" or "/login"
        && !LocalBrowserEntry.HasTicket(source)
        && restartNavigation == chatNavigation;
    public bool RestartReady(string requestId) => restartReady && restartRequest == requestId
        && RegistrationCurrent && (Dormant || RestartDocumentCurrent);
    private void InvalidateViewRestart()
    {
        if (restartRequest == null) return;
        restartReady = false; restartReply?.TrySetResult(false); manager.InvalidateRestart();
    }
    public async Task<bool> PrepareRestart(string requestId, CancellationToken cancellation)
    {
        if (restartRequest != null || !ViewRestartReceipt.Identifier(requestId) || disposed || cancellation.IsCancellationRequested
            || !RegistrationCurrent || pendingEntry != null || pendingChat != null) return false;
        if (Dormant)
        {
            // No document has opened since restoration, so no new local edits
            // need flushing. Preserve the same opaque ID for web recovery.
            restartRequest = requestId;
            restartReady = true;
            return true;
        }
        if (!documentReady || web.CoreWebView2 is not { } core) return false;
        restartRequest = requestId; restartNavigation = chatNavigation;
        restartReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var origin = JsonSerializer.Serialize(endpoint.ToString());
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            // Preparation is a local safe-point check, never a timer authorizing exit.
            // An unavailable receiver refuses this attempt and returns the live views.
            bounded.CancelAfter(TimeSpan.FromSeconds(30));
            var identity = await core.ExecuteScriptAsync($$"""
                window === window.top && location.origin === {{origin}} && ['/', '/login'].includes(location.pathname)
                  ? window.__amplifierViewRestart?.document ?? null : null
                """).WaitAsync(bounded.Token);
            restartDocument = JsonSerializer.Deserialize<string>(identity);
            if (!ViewRestartReceipt.Identifier(restartDocument) || !RestartDocumentCurrent) return false;
            var admitted = await core.ExecuteScriptAsync($$"""
                window === window.top && location.origin === {{origin}} && ['/', '/login'].includes(location.pathname)
                  && window.__amplifierViewRestart?.prepare({{JsonSerializer.Serialize(restartDocument)}}, {{JsonSerializer.Serialize(requestId)}})
                """).WaitAsync(bounded.Token);
            if (admitted != "true") return false;
            var ready = await restartReply.Task.WaitAsync(bounded.Token);
            restartReady = ready && RestartDocumentCurrent;
            return restartReady;
        }
        catch (Exception) { return false; }
    }
    public async Task CancelRestart(string requestId)
    {
        if (restartRequest != requestId) return;
        var document = restartDocument;
        restartRequest = null; restartDocument = null; restartReady = false;
        restartReply?.TrySetResult(false); restartReply = null;
        if (disposed || document == null || web.CoreWebView2 is not { } core) return;
        var origin = JsonSerializer.Serialize(endpoint.ToString());
        try
        {
            await core.ExecuteScriptAsync($$"""
                window === window.top && location.origin === {{origin}} && ['/', '/login'].includes(location.pathname)
                  && window.__amplifierViewRestart?.cancel({{JsonSerializer.Serialize(document)}}, {{JsonSerializer.Serialize(requestId)}})
                """).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception) { /* Navigation already retired it; a failed renderer retains no native exit authority. */ }
    }
    private bool ReceiveRestart(CoreWebView2WebMessageReceivedEventArgs args)
    {
        var json = args.WebMessageAsJson;
        if (json.Length > 1024) return false;
        try
        {
            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            if (parsed.RootElement.ValueKind != JsonValueKind.Object || !parsed.RootElement.TryGetProperty("type", out var type)
                || type.GetString() != "amplifier-view-restart") return false;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return false; }
        if (restartRequest == null || restartDocument == null || !RestartDocumentCurrent
            || !Uri.TryCreate(args.Source, UriKind.Absolute, out var source) || WorkspacePolicy.Classify(endpoint, source) != WorkspaceNavigation.Inside
            || web.CoreWebView2?.Source != args.Source) return true;
        if (ViewRestartReceipt.Read(json, ViewId, restartDocument, restartRequest) is { } ready) restartReply?.TrySetResult(ready);
        return true;
    }
    private async Task BindChatDocument()
    {
        if (disposed || web.CoreWebView2 is not { } core) return;
        var navigation = chatNavigation;
        try
        {
            var origin = JsonSerializer.Serialize(endpoint.ToString());
            var value = await core.ExecuteScriptAsync($$"""
                window === window.top && location.origin === {{origin}} && location.pathname === '/'
                  ? window.__amplifierChatLaunch?.document ?? null : null
                """);
            if (disposed || navigation != chatNavigation) return;
            chatDocument = JsonSerializer.Deserialize<string>(value);
            DeliverChatLaunch();
        }
        catch (Exception) { /* A replaced or failed document has no launch receiver. */ }
    }
    private async void DeliverChatLaunch()
    {
        if (disposed || pendingChat is not { } target || chatDocument is not { } document
            || !window.IsCurrent(this) || web.CoreWebView2 is not { } core) return;
        // The document adapter accepts only this URL handoff. The shared client
        // alone reports the eventual navigation outcome; no server success is inferred.
        pendingChat = null;
        var selected = chatRevision;
        var navigation = chatNavigation;
        var origin = JsonSerializer.Serialize(endpoint.ToString());
        try
        {
            var result = await core.ExecuteScriptAsync($$"""
                window === window.top && location.origin === {{origin}} && location.pathname === '/'
                  && window.__amplifierChatLaunch?.offer({{JsonSerializer.Serialize(document)}}, {{selected}}, {{JsonSerializer.Serialize(target.AbsoluteUri)}})
                """);
            if (result != "true" && !disposed && navigation == chatNavigation && selected == chatRevision && window.IsCurrent(this))
                MessageBox.Show("Amplifier could not open that page. Your current workspace was kept.", "Amplifier");
        }
        catch (Exception)
        {
            // No replay after uncertainty. A newer link is a new explicit navigation.
            if (!disposed && navigation == chatNavigation && selected == chatRevision && window.IsCurrent(this))
                MessageBox.Show("Amplifier could not open that page. Your current workspace was kept.", "Amplifier");
        }
    }
    internal async void RetireChatLaunch()
    {
        pendingChat = null;
        var retired = ++chatRevision;
        if (disposed || chatDocument is not { } document || web.CoreWebView2 is not { } core) return;
        var origin = JsonSerializer.Serialize(endpoint.ToString());
        try
        {
            await core.ExecuteScriptAsync($$"""
                window === window.top && location.origin === {{origin}}
                  && window.__amplifierChatLaunch?.cancel({{JsonSerializer.Serialize(document)}}, {{retired}})
                """);
        }
        catch (Exception) { /* Closing or replacing the document already discards its queue. */ }
    }
    public void SuspendPresentation()
    {
        revision++; lastPresentation = null; titleArea = null;
        RevokePresentation(revision);
        suspendingPresentation = true;
        try { window.ResetPresentation(this); }
        finally { suspendingPresentation = false; }
    }
    private async void RevokePresentation(long revokedAt)
    {
        if (disposed || !documentReady || web.CoreWebView2 is not { } core) return;
        var origin = JsonSerializer.Serialize(endpoint.ToString());
        try
        {
            await core.ExecuteScriptAsync($$"""
                (() => {
                  if (window !== window.top || location.origin !== {{origin}}) return;
                  if ((window.__amplifierWindowPendingRevision ?? -1) > {{revokedAt}}) return;
                  window.__amplifierWindowPendingRevision = {{revokedAt}};
                  const state = window.amplifierWindow?.getState?.();
                  if (state && state.revision < {{revokedAt}}) {
                    window.amplifierWindow = null;
                    window.dispatchEvent(new Event('amplifier-window-changed'));
                  }
                })();
                """);
        }
        catch (Exception) { /* Navigation/disposal already revoked the native receiver. */ }
    }
    public async void RefreshPresentation(string? label = null)
    {
        if (label != null) computerName = label;
        if (updatingPresentation) { refreshAgain = true; return; }
        if (disposed || suspendingPresentation || !documentReady || !window.IsCurrent(this) || window.OfflineSettings || web.CoreWebView2 is not { } core
            || !Uri.TryCreate(core.Source, UriKind.Absolute, out var source)
            || WorkspacePolicy.Classify(endpoint, source) != WorkspaceNavigation.Inside || web.ActualWidth <= 0 || web.ActualHeight <= 0) return;
        titleArea = window.TitleArea(this);
        var rect = titleArea is { } area ? new { x = area.X, y = area.Y, width = area.Width, height = area.Height } : null;
        var localMaintenance = window.HasLocalMaintenance(this);
        var shape = JsonSerializer.Serialize(new { origin = endpoint.ToString(), visible = rect != null, rect, scale = Zoom, localMaintenance,
            computerName = computerName.Length <= 160 ? computerName : computerName[..160], width = web.ActualWidth / Zoom, height = web.ActualHeight / Zoom });
        if (shape == lastPresentation) return;
        lastPresentation = shape; var currentRevision = ++revision;
        presentationZoom = Zoom; presentationSize = new(web.ActualWidth, web.ActualHeight);
        var state = JsonSerializer.Serialize(new { version = 3, revision = currentRevision, origin = endpoint.ToString(), visible = rect != null, rect,
            scale = Zoom, computerName = computerName.Length <= 160 ? computerName : computerName[..160], localMaintenance });
        var origin = JsonSerializer.Serialize(endpoint.ToString());
        updatingPresentation = true;
        try
        {
            await core.ExecuteScriptAsync($$"""
                (() => {
                  if (window !== window.top || location.origin !== {{origin}}) return;
                  const state = Object.freeze({{state}});
                  const width = {{JsonSerializer.Serialize(web.ActualWidth / Zoom)}};
                  const height = {{JsonSerializer.Serialize(web.ActualHeight / Zoom)}};
                  if ((window.__amplifierWindowPendingRevision ?? -1) > state.revision) return;
                  window.__amplifierWindowPendingRevision = state.revision;
                  const publish = () => {
                    if (window.__amplifierWindowPendingRevision !== state.revision) return;
                    // Native maximize/fullscreen can reach WPF before Chromium's
                    // viewport. Never pair new drag geometry with that old size.
                    if (Math.abs(innerWidth - width) > 2 || Math.abs(innerHeight - height) > 2) {
                      requestAnimationFrame(publish); return;
                    }
                    window.amplifierWindow = Object.freeze({version: 3, getState: () => state,
                      postMessage: message => window.chrome.webview.postMessage(message)});
                    window.dispatchEvent(new Event('amplifier-window-changed'));
                  };
                  publish();
                })();
                """);
        }
        catch (Exception) { if (!disposed && currentRevision == revision) SuspendPresentation(); }
        finally { updatingPresentation = false; if (refreshAgain) { refreshAgain = false; RefreshPresentation(); } }
    }
    private void ReceivePresentation(CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (disposed || !documentReady || !window.IsCurrent(this) || window.OfflineSettings || !Uri.TryCreate(args.Source, UriKind.Absolute, out var source)
            || WorkspacePolicy.Classify(endpoint, source) != WorkspaceNavigation.Inside
            || web.CoreWebView2?.Source != args.Source || lastPresentation == null) return;
        // Chromium can emit its resize before the native zoom/size notification
        // republishes the safe area. Never combine that new viewport with the
        // previous state's geometry, or revoke a valid document for the race.
        if (presentationZoom != Zoom || presentationSize != new Size(web.ActualWidth, web.ActualHeight)
            || titleArea != window.TitleArea(this))
        {
            window.AwaitPresentation(this); RefreshPresentation(); return;
        }
        var json = args.WebMessageAsJson;
        // A valid previous layout can already be queued during resize/navigation.
        // It is stale, not a new request to reset the current window's chrome.
        if (json.Length <= 16384)
        {
            try
            {
                using var message = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 6 });
                if (message.RootElement.ValueKind == JsonValueKind.Object && message.RootElement.TryGetProperty("revision", out var sent)
                    && sent.TryGetInt64(out var sentRevision) && sentRevision != revision) return;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { }
        }
        var value = WindowPresentation.Read(json, revision, web.ActualWidth / Zoom, web.ActualHeight / Zoom, titleArea, version: 3);
        if (value == null) { SuspendPresentation(); return; }
        if (value.Type == "computers") window.ShowComputers(value.Anchor);
        else window.AcceptPresentation(this, value, titleArea != null);
    }
    private void ShowNotice(string text, string? action = null, Action? clicked = null, bool unavailable = true)
    {
        if (disposed) return;
        InvalidateViewRestart();
        documentReady = false; SuspendPresentation();
        message.Text = text;
        while (notice.Children.Count > 1) notice.Children.RemoveAt(1);
        if (action != null)
        {
            var button = new Button { Content = action, Padding = new Thickness(18, 8, 18, 8), HorizontalAlignment = HorizontalAlignment.Left };
            button.Click += (_, _) => clicked?.Invoke(); notice.Children.Add(button);
        }
        var computers = new Button { Content = "Choose computer", Padding = new Thickness(18, 8, 18, 8), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        computers.Click += (_, _) => window.ShowComputers(); notice.Children.Add(computers);
        // The composition controller is initialized against this layout size.
        // Collapsing it while opening leaves Chromium at its default viewport;
        // hide its pixels without removing the bounds behind the notice.
        web.Visibility = Visibility.Hidden; notice.Visibility = Visibility.Visible;
        if (unavailable) { FailureMessage = text; RecoveryLabel = action; recovery = clicked; window.Unavailable(this); }
    }
    public void Dispose() { InvalidateViewRestart(); pendingChat = null; chatDocument = null; chatRevision++; disposed = true; pendingEntry = null; web.Dispose(); }
}
