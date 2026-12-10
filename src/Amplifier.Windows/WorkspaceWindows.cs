using Amplifier.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;

namespace Amplifier.Windows;

/// Windows share only their registration's web session, never a browser's profile.
internal sealed class WorkspaceWindows(ClientController owner, string directory) : IDisposable
{
    private readonly List<WorkspaceWindow> windows = new();
    private readonly Dictionary<string, Task<CoreWebView2Environment>> environments = new();
    public bool HasWindow(string registrationId) => windows.Any(x => x.HasWorkspace(registrationId));
    public bool Resume()
    {
        var window = windows.LastOrDefault();
        if (window == null) return false;
        // Activation order already belongs to this list. Do not select a retained
        // computer view or ask the service owner again for an ordinary reopen.
        window.BringForward();
        return true;
    }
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
        var window = windows.LastOrDefault();
        if (window == null)
        {
            window = Create(null, null, chatWorkspace: true);
            window.SetSettingsContext(owner.Preferences.Services.FirstOrDefault(x => x.Id == owner.Preferences.PreferredId));
        }
        window.OpenSettings(); window.BringForward();
    }
    private WorkspaceWindow Create(Registration? registration, Uri? destination, bool chatWorkspace)
    {
        var window = new WorkspaceWindow(owner, this, registration, destination, chatWorkspace);
        windows.Add(window);
        window.Activated += (_, _) => { windows.Remove(window); windows.Add(window); };
        window.Closed += (_, _) => windows.Remove(window);
        window.Show(); return window;
    }
    public void CloseRegistration(string id)
    {
        foreach (var window in windows.Where(x => x.HasRegistration(id)).ToArray()) window.RemoveRegistration(id);
    }
    public void Dispose() { foreach (var window in windows.ToArray()) window.Close(); windows.Clear(); environments.Clear(); }
}

/// A window retains each visited computer's view, including its unsent draft and current page.
internal sealed class WorkspaceWindow : Window
{
    private readonly ClientController owner;
    private readonly WorkspaceWindows manager;
    private readonly Grid pages = new();
    private readonly Grid layout = new();
    private readonly Border settingsPane = new() { Visibility = Visibility.Collapsed, ClipToBounds = true };
    private readonly DockPanel settingsLayout = new();
    private readonly TextBlock offlineMessage = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 12, 16, 0) };
    private readonly WrapPanel offlineActions = new() { Margin = new Thickness(16, 8, 16, 0) };
    private SettingsContent? settings;
    private readonly Button start = new() { Content = "Start Amplifier", Margin = new Thickness(0, 0, 8, 8) };
    private readonly Button reconnect = new() { Content = "Reconnect", Margin = new Thickness(0, 0, 8, 8) };
    private readonly Button viewRecovery = new() { Margin = new Thickness(0, 0, 8, 8), Visibility = Visibility.Collapsed };
    private Registration? settingsContext;
    private bool offlineSettings;
    private WindowSettings? mountedSettings;
    private readonly Dictionary<string, WorkspaceView> views = new();
    private readonly ContextMenu computers = new();
    private readonly ContextMenu commands = new();
    private readonly WorkspaceChrome chrome;
    private WorkspaceView? current;
    private bool closed;
    internal Registration? Registration => current?.Registration ?? settingsContext;
    public string? RegistrationId => Registration?.Id;
    public string? SessionKey => Registration is { } selected ? WorkspacePolicy.SessionKey(selected) : null;
    public Uri? Destination => current?.Destination;
    internal bool Empty => current == null;
    internal SettingsContent LocalSettings
    {
        get
        {
            if (settings == null) { settings = new SettingsContent(owner); settingsLayout.Children.Add(settings); }
            return settings;
        }
    }
    internal bool ShowingLocalSettings => settingsPane.Visibility == Visibility.Visible;
    internal bool OfflineSettings => offlineSettings;
    internal bool StackedSettings => Grid.GetRow(settingsPane) == 1;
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
        layout.ColumnDefinitions.Add(new()); layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        layout.RowDefinitions.Add(new()); layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(pages); layout.Children.Add(settingsPane); Content = layout;
        DockPanel.SetDock(offlineMessage, Dock.Top); settingsLayout.Children.Add(offlineMessage);
        DockPanel.SetDock(offlineActions, Dock.Top); settingsLayout.Children.Add(offlineActions);
        settingsPane.Child = settingsLayout;
        start.Click += (_, _) => owner.RequestLocalAction("start"); offlineActions.Children.Add(start);
        reconnect.Click += async (_, _) => await ReconnectSettings(); offlineActions.Children.Add(reconnect);
        viewRecovery.Click += (_, _) => current?.Recover(); offlineActions.Children.Add(viewRecovery);
        var repair = new Button { Content = "Repair this PC…", Margin = new Thickness(0, 0, 8, 8), IsEnabled = !owner.Preview };
        repair.Click += (_, _) => owner.OpenRepairGuide(); offlineActions.Children.Add(repair);
        var choose = new Button { Content = "Choose computer", Margin = new Thickness(0, 0, 8, 8) };
        choose.Click += (_, _) => ShowComputers(); offlineActions.Children.Add(choose);
        SizeChanged += (_, _) => ArrangeSettings();
        chrome = new WorkspaceChrome(this, () => ShowComputers(), ShowCommands);
        chrome.Changed += () => { ArrangeSettings(); current?.RefreshPresentation(); };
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
        Closed += (_, _) => { closed = true; owner.Changed -= RefreshComputers; settings?.Dispose(); chrome.Dispose(); foreach (var view in views.Values) view.Dispose(); views.Clear(); };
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
    internal bool IsCurrent(WorkspaceView view) => !closed && current == view;
    internal void AcceptPresentation(WorkspaceView view, WindowPresentationMessage layout, bool overlay)
    {
        if (!IsCurrent(view) || offlineSettings) return;
        chrome.Accept(layout, view.Zoom, overlay);
        if (!layout.CurrentViewport) return;
        mountedSettings = layout.Settings;
        ShowMountedSettings();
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
        if (selected == null || !owner.CanOpenHostSettings(selected) || current is { Available: false })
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
        mountedSettings = null; offlineSettings = true;
        current?.RetireChatLaunch(); current?.SuspendPresentation(); chrome.Reset(); pages.Visibility = Visibility.Hidden;
        LocalSettings.SetPresentation(Registration, true, section); settingsPane.Visibility = Visibility.Visible;
        offlineMessage.Text = current?.FailureMessage ?? owner.LocalStatus;
        viewRecovery.Content = current?.RecoveryLabel;
        viewRecovery.Visibility = current?.RecoveryLabel != null ? Visibility.Visible : Visibility.Collapsed;
        offlineMessage.Visibility = Visibility.Visible; offlineActions.Visibility = Visibility.Visible;
        RefreshComputers(); ArrangeSettings();
    }
    private void ShowMountedSettings()
    {
        if (offlineSettings) return;
        offlineMessage.Visibility = Visibility.Collapsed; offlineActions.Visibility = Visibility.Collapsed;
        settingsPane.Visibility = mountedSettings == null ? Visibility.Collapsed : Visibility.Visible;
        if (mountedSettings != null) LocalSettings.SetPresentation(Registration, false, mountedSettings.Group);
        ArrangeSettings();
    }
    private void ArrangeSettings()
    {
        if (closed) return;
        // Keep the WebView at (0,0): existing native drag coordinates stay valid.
        var shown = settingsPane.Visibility == Visibility.Visible;
        var stacked = shown && !offlineSettings && layout.ActualWidth < 960;
        layout.ColumnDefinitions[1].Width = shown && !offlineSettings && !stacked ? new GridLength(360) : new GridLength(0);
        layout.RowDefinitions[1].Height = stacked ? new GridLength(Math.Min(280, layout.ActualHeight * .45)) : new GridLength(0);
        Grid.SetColumn(settingsPane, offlineSettings || stacked ? 0 : 1);
        Grid.SetRow(settingsPane, stacked ? 1 : 0);
        // Caption buttons remain above native content in side-by-side mode.
        settingsPane.Padding = shown && !offlineSettings && !stacked && chrome.Integrated
            ? new Thickness(0, Math.Max(36, SystemParameters.CaptionHeight), 0, 0) : new Thickness(0);
    }
    internal async Task ReconnectSettings()
    {
        var captured = Registration;
        if (closed || captured == null || current is { CanReconnect: false }) return;
        reconnect.IsEnabled = false;
        try
        {
            await owner.CheckLocalStatus();
            if (closed || Registration != captured || !owner.CanOpenHostSettings(captured)) return;
            var target = WorkspacePolicy.SettingsDestination(captured, owner.Preferences.Services.SingleOrDefault(x => x.Id == captured.Id), LocalSettings.Section);
            offlineSettings = false; pages.Visibility = Visibility.Visible; ShowMountedSettings();
            if (current == null) { Present(captured); current!.OpenChat(target); }
            else if (current.Available) current.OpenChat(target);
            else current.Reconnect(target);
        }
        catch (Exception error) { if (!closed) MessageBox.Show(this, error.Message, "Amplifier"); }
        finally { if (!closed) RefreshComputers(); }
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
    public void Present(Registration registration, Uri? destination = null)
    {
        if (closed) return;
        var key = WorkspacePolicy.SessionKey(registration);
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
        foreach (var pair in views.Where(x => x.Value.Registration.Id == id).ToArray())
        { pages.Children.Remove(pair.Value.Root); pair.Value.Dispose(); views.Remove(pair.Key); }
        if (views.Count == 0) { Close(); return; }
        if (current == null || !views.ContainsKey(current.SessionKey)) Present(views.Values.Last().Registration);
        RefreshComputers();
    }
    private void RefreshComputers()
    {
        if (closed) return;
        var selected = owner.Preferences.Services.FirstOrDefault(x => x.Id == RegistrationId);
        Title = (selected?.Label ?? Registration?.Label ?? "Settings") + " — Amplifier";
        if (!offlineSettings && mountedSettings != null && RegistrationId == owner.Preferences.LocalInstallation?.RegistrationId
            && owner.LocalObservation is { Ready: false }) { ShowOfflineSettings(settings?.Section ?? WorkspaceSettingsSection.General); return; }
        start.IsEnabled = owner.CanChangeLocal("start");
        reconnect.IsEnabled = !owner.Preview && Registration != null && (current == null || current.CanReconnect);
        computers.Items.Clear();
        foreach (var computer in owner.Preferences.Services)
        {
            var item = new MenuItem { Header = computer.Label, IsCheckable = true, IsChecked = computer.Id == RegistrationId };
            item.Click += async (_, _) =>
            {
                try { await owner.SwitchComputer(this, computer.Id); }
                catch (Exception error) { MessageBox.Show(error.Message, "Amplifier"); }
            };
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

internal sealed class WorkspaceView : IDisposable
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
    private bool documentReady;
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
    public double Zoom => web.ZoomFactor;
    public Registration Registration { get; }
    public string SessionKey { get; }
    public Uri Destination { get; private set; }
    public Grid Root { get; } = new();

    public WorkspaceView(ClientController owner, WorkspaceWindows manager, WorkspaceWindow window, Registration registration, Uri destination)
    {
        this.owner = owner; this.manager = manager; this.window = window; Registration = registration; computerName = registration.Label;
        endpoint = new Endpoint(registration.Address); Destination = destination; SessionKey = WorkspacePolicy.SessionKey(registration);
        AutomationProperties.SetName(web, "Amplifier workspace on " + registration.Label);
        Root.Children.Add(web); notice.Children.Add(message); Root.Children.Add(notice);
        Root.Loaded += async (_, _) => { if (!initialized) { initialized = true; await Initialize(); } };
        web.ZoomFactorChanged += (_, _) => RefreshPresentation();
        web.SizeChanged += (_, _) => RefreshPresentation();
    }
    private async Task Initialize()
    {
        ShowNotice("Opening Amplifier…", unavailable: false);
        try
        {
            var environment = await manager.Environment(Registration);
            if (disposed) return;
            await web.EnsureCoreWebView2Async(environment);
            if (disposed) return;
            var core = web.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = true;
            using (var source = typeof(WorkspaceView).Assembly.GetManifestResourceStream("Amplifier.Windows.WorkspaceChatLaunch.js")
                ?? throw new InvalidDataException("The chat launch adapter is missing."))
            using (var reader = new StreamReader(source))
                await core.AddScriptToExecuteOnDocumentCreatedAsync($"({await reader.ReadToEndAsync()})({JsonSerializer.Serialize(endpoint.ToString())});");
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
                    var issuedHere = !e.IsRedirected && pendingEntry?.AbsoluteUri == target.AbsoluteUri;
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
            };
            // CoreWebView2's event is top-level only. No frame message receivers or host objects.
            core.WebMessageReceived += (_, e) => ReceivePresentation(e);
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
            // The browser exists before the owner issues its short-lived entry.
            // Retained views never reenter initialization or request another one.
            var entry = await owner.LocalWorkspaceEntry(Registration, Destination);
            if (disposed) return;
            pendingEntry = entry; enteringLocal = entry != null;
            core.Navigate(entry?.AbsoluteUri ?? Destination.AbsoluteUri);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowNotice("Install Microsoft Edge WebView2 Runtime to open Amplifier on this PC.", "Get WebView2", () => owner.Open(new Uri("https://developer.microsoft.com/microsoft-edge/webview2/")));
        }
        catch (Exception)
        {
            pendingEntry = null;
            if (!disposed) ShowNotice("Amplifier could not open its workspace. Close this window and try again. Your saved sign-ins and chats are kept.");
        }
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
        // A new document cannot inherit an already handed-off warm activation.
        // A not-yet-delivered target may still cross the ordinary sign-in page.
        chatDocument = null;
        chatNavigation++;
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
        var shape = JsonSerializer.Serialize(new { origin = endpoint.ToString(), visible = rect != null, rect, scale = Zoom,
            computerName = computerName.Length <= 160 ? computerName : computerName[..160], width = web.ActualWidth / Zoom, height = web.ActualHeight / Zoom });
        if (shape == lastPresentation) return;
        lastPresentation = shape; var currentRevision = ++revision;
        presentationZoom = Zoom; presentationSize = new(web.ActualWidth, web.ActualHeight);
        var state = JsonSerializer.Serialize(new { version = 2, revision = currentRevision, origin = endpoint.ToString(), visible = rect != null, rect,
            scale = Zoom, computerName = computerName.Length <= 160 ? computerName : computerName[..160] });
        var origin = JsonSerializer.Serialize(endpoint.ToString());
        updatingPresentation = true;
        try
        {
            await core.ExecuteScriptAsync($$"""
                (() => {
                  if (window !== window.top || location.origin !== {{origin}}) return;
                  const state = Object.freeze({{state}});
                  window.amplifierWindow = Object.freeze({version: 2, getState: () => state,
                    postMessage: message => window.chrome.webview.postMessage(message)});
                  window.dispatchEvent(new Event('amplifier-window-changed'));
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
        var value = WindowPresentation.Read(json, revision, web.ActualWidth / Zoom, web.ActualHeight / Zoom, titleArea, version: 2);
        if (value == null) { SuspendPresentation(); return; }
        if (value.Type == "computers") window.ShowComputers(value.Anchor);
        else window.AcceptPresentation(this, value, titleArea != null);
    }
    private void ShowNotice(string text, string? action = null, Action? clicked = null, bool unavailable = true)
    {
        if (disposed) return;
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
    public void Dispose() { pendingChat = null; chatDocument = null; chatRevision++; disposed = true; pendingEntry = null; web.Dispose(); }
}
