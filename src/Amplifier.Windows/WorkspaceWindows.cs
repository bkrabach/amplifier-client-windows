using Amplifier.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Amplifier.Windows;

/// Windows share only their registration's web session, never a browser's profile.
internal sealed class WorkspaceWindows(ClientController owner, string directory) : IDisposable
{
    private readonly List<WorkspaceWindow> windows = new();
    private readonly Dictionary<string, Task<CoreWebView2Environment>> environments = new();
    public bool HasWindow(string registrationId) => windows.Any(x => x.HasRegistration(registrationId));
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
        var existing = !newWindow ? windows.LastOrDefault(x => x.Contains(key, target)) : null;
        if (existing != null) { existing.Present(registration, target); existing.BringForward(); return; }
        var window = new WorkspaceWindow(owner, this, registration, target ?? origin.Origin);
        windows.Add(window);
        window.Activated += (_, _) => { windows.Remove(window); windows.Add(window); };
        window.Closed += (_, _) => windows.Remove(window);
        window.Show();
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
    private readonly Dictionary<string, WorkspaceView> views = new();
    private readonly MenuItem computers = new() { Header = "_Computers" };
    private WorkspaceView current = null!;
    private bool closed;
    public string RegistrationId => current.Registration.Id;
    public string SessionKey => current.SessionKey;
    public Uri Destination => current.Destination;
    public bool HasRegistration(string id) => views.Values.Any(x => x.Registration.Id == id);
    public bool Contains(string key, Uri? target) => views.TryGetValue(key, out var view) && (target == null || view.Destination == target);

    public WorkspaceWindow(ClientController owner, WorkspaceWindows manager, Registration registration, Uri destination)
    {
        this.owner = owner; this.manager = manager;
        Width = 1200; Height = 820; MinWidth = 480; MinHeight = 360; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var root = new DockPanel(); Content = root;
        var menu = new Menu(); DockPanel.SetDock(menu, Dock.Top); root.Children.Add(menu);
        var app = new MenuItem { Header = "_Amplifier" }; menu.Items.Add(app); menu.Items.Add(computers);
        Item(app, "_New window", () => owner.OpenComputer(RegistrationId, newWindow: true));
        Item(app, "Open in default _browser", () => owner.Open(Destination));
        app.Items.Add(new Separator()); Item(app, "_Settings…", owner.OpenSettings);
        Item(app, "_Close window", Close); Item(app, "_Quit Amplifier", owner.Quit);
        root.Children.Add(pages); Present(registration, destination);
        owner.Changed += RefreshComputers;
        Closed += (_, _) => { closed = true; owner.Changed -= RefreshComputers; foreach (var view in views.Values) view.Dispose(); views.Clear(); };
    }
    private static void Item(MenuItem parent, string name, Action action)
    {
        var item = new MenuItem { Header = name }; item.Click += (_, _) => action(); parent.Items.Add(item);
    }
    public void Present(Registration registration, Uri? destination = null)
    {
        if (closed) return;
        var key = WorkspacePolicy.SessionKey(registration);
        if (!views.TryGetValue(key, out var view))
        {
            view = new WorkspaceView(owner, manager, registration, destination ?? new Endpoint(registration.Address).Origin);
            views.Add(key, view); pages.Children.Add(view.Root);
        }
        else if (destination != null && view.Destination != destination)
            throw new InvalidOperationException("Open that chat in another window to keep the current draft.");
        current = view;
        foreach (var saved in views.Values) saved.Root.Visibility = saved == current ? Visibility.Visible : Visibility.Collapsed;
        RefreshComputers();
    }
    public void RemoveRegistration(string id)
    {
        foreach (var pair in views.Where(x => x.Value.Registration.Id == id).ToArray())
        { pages.Children.Remove(pair.Value.Root); pair.Value.Dispose(); views.Remove(pair.Key); }
        if (views.Count == 0) { Close(); return; }
        if (!views.ContainsKey(current.SessionKey)) Present(views.Values.Last().Registration);
        RefreshComputers();
    }
    private void RefreshComputers()
    {
        if (closed) return;
        var selected = owner.Preferences.Services.FirstOrDefault(x => x.Id == RegistrationId);
        Title = (selected?.Label ?? current.Registration.Label) + " — Amplifier";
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
        computers.Items.Add(new Separator()); Item(computers, "_Manage computers…", owner.OpenSettings);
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
    private readonly Endpoint endpoint;
    private readonly WebView2 web = new();
    private readonly StackPanel notice = new() { Margin = new Thickness(40), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 500 };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 18, Margin = new Thickness(0, 0, 0, 18) };
    private bool disposed;
    private bool initialized;
    public Registration Registration { get; }
    public string SessionKey { get; }
    public Uri Destination { get; private set; }
    public Grid Root { get; } = new();

    public WorkspaceView(ClientController owner, WorkspaceWindows manager, Registration registration, Uri destination)
    {
        this.owner = owner; this.manager = manager; Registration = registration;
        endpoint = new Endpoint(registration.Address); Destination = destination; SessionKey = WorkspacePolicy.SessionKey(registration);
        AutomationProperties.SetName(web, "Amplifier workspace on " + registration.Label);
        Root.Children.Add(web); notice.Children.Add(message); Root.Children.Add(notice);
        Root.Loaded += async (_, _) => { if (!initialized) { initialized = true; await Initialize(); } };
    }
    private async Task Initialize()
    {
        ShowNotice("Opening Amplifier…");
        try
        {
            var environment = await manager.Environment(Registration);
            if (disposed) return;
            await web.EnsureCoreWebView2Async(environment);
            if (disposed) return;
            var core = web.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.ServerCertificateErrorDetected += (_, e) =>
            {
                e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
                ShowNotice("Windows does not trust this computer's certificate. Complete Amplifier setup on that computer, then reopen this window.");
            };
            core.NavigationStarting += (_, e) =>
            {
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target)) { e.Cancel = true; return; }
                var route = WorkspacePolicy.Classify(endpoint, target);
                if (route == WorkspaceNavigation.Inside) return;
                e.Cancel = true;
                if (route == WorkspaceNavigation.Browser && e.IsUserInitiated) owner.Open(target);
                else if (route == WorkspaceNavigation.Browser) ShowNotice("This page wants to open another website.", "Open in browser", () => owner.Open(target));
            };
            core.SourceChanged += (_, _) =>
            {
                if (Uri.TryCreate(core.Source, UriKind.Absolute, out var target) && WorkspacePolicy.Classify(endpoint, target) == WorkspaceNavigation.Inside)
                    Destination = target;
            };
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
            core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) { notice.Visibility = Visibility.Collapsed; web.Visibility = Visibility.Visible; }
                else ShowNotice("Amplifier could not open this computer. Check that it is running and its certificate is trusted.", "Try again", () => core.Navigate(Destination.AbsoluteUri));
            };
            core.ProcessFailed += (_, _) => ShowNotice("This workspace stopped responding. Close this window and reopen Amplifier. Other windows and saved chats are kept.");
            core.Navigate(Destination.AbsoluteUri);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowNotice("Install Microsoft Edge WebView2 Runtime to open Amplifier on this PC.", "Get WebView2", () => owner.Open(new Uri("https://developer.microsoft.com/microsoft-edge/webview2/")));
        }
        catch (Exception) { if (!disposed) ShowNotice("Amplifier could not open its workspace. Close this window and try again. Your saved sign-ins and chats are kept."); }
    }
    private void ShowNotice(string text, string? action = null, Action? clicked = null)
    {
        if (disposed) return;
        message.Text = text;
        while (notice.Children.Count > 1) notice.Children.RemoveAt(1);
        if (action != null)
        {
            var button = new Button { Content = action, Padding = new Thickness(18, 8, 18, 8), HorizontalAlignment = HorizontalAlignment.Left };
            button.Click += (_, _) => clicked?.Invoke(); notice.Children.Add(button);
        }
        web.Visibility = Visibility.Collapsed; notice.Visibility = Visibility.Visible;
    }
    public void Dispose() { disposed = true; web.Dispose(); }
}
