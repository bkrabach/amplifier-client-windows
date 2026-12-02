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
    public bool HasWindow(string registrationId) => windows.Any(x => x.RegistrationId == registrationId);
    public Task<CoreWebView2Environment> Environment(Registration registration)
    {
        var key = WorkspacePolicy.SessionKey(registration);
        if (!environments.TryGetValue(key, out var pending) || pending.IsFaulted || pending.IsCanceled)
        {
            var profile = Path.Combine(directory, "web-sessions", key);
            pending = CoreWebView2Environment.CreateAsync(userDataFolder: profile);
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
        var existing = !newWindow ? windows.LastOrDefault(x => x.SessionKey == key && (target == null || x.Destination == target)) : null;
        if (existing != null) { existing.BringForward(); return; }
        var window = new WorkspaceWindow(owner, this, registration, target ?? origin.Origin);
        windows.Add(window);
        window.Activated += (_, _) => { windows.Remove(window); windows.Add(window); };
        window.Closed += (_, _) => windows.Remove(window);
        window.Show();
    }
    public void CloseRegistration(string id)
    {
        foreach (var window in windows.Where(x => x.RegistrationId == id).ToArray()) window.Close();
    }
    public void Dispose() { foreach (var window in windows.ToArray()) window.Close(); windows.Clear(); environments.Clear(); }
}

internal sealed class WorkspaceWindow : Window
{
    private readonly ClientController owner;
    private readonly WorkspaceWindows manager;
    private readonly Registration registration;
    private readonly Endpoint endpoint;
    private readonly WebView2 web = new();
    private readonly Grid page = new();
    private readonly StackPanel notice = new() { Margin = new Thickness(40), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 500 };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 18, Margin = new Thickness(0, 0, 0, 18) };
    private readonly MenuItem computers = new() { Header = "_Computers" };
    private bool closed;
    private bool initializing;
    public string RegistrationId => registration.Id;
    public string SessionKey { get; }
    public Uri Destination { get; private set; }

    public WorkspaceWindow(ClientController owner, WorkspaceWindows manager, Registration registration, Uri destination)
    {
        this.owner = owner; this.manager = manager; this.registration = registration;
        endpoint = new Endpoint(registration.Address); Destination = destination; SessionKey = WorkspacePolicy.SessionKey(registration);
        Title = registration.Label + " — Amplifier"; Width = 1200; Height = 820; MinWidth = 480; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        AutomationProperties.SetName(web, "Amplifier workspace on " + registration.Label);
        var root = new DockPanel(); Content = root;
        var menu = new Menu(); DockPanel.SetDock(menu, Dock.Top); root.Children.Add(menu);
        var app = new MenuItem { Header = "_Amplifier" }; menu.Items.Add(app); menu.Items.Add(computers);
        Item(app, "_New window", () => owner.OpenComputer(registration.Id, newWindow: true));
        Item(app, "Open in default _browser", () => owner.Open(Destination));
        app.Items.Add(new Separator()); Item(app, "_Settings…", owner.OpenSettings);
        Item(app, "_Close window", Close); Item(app, "_Quit Amplifier", owner.Quit);
        page.Children.Add(web); notice.Children.Add(message); page.Children.Add(notice); root.Children.Add(page);
        owner.Changed += RefreshComputers; RefreshComputers();
        Loaded += async (_, _) => await Initialize();
        Closed += (_, _) => { closed = true; owner.Changed -= RefreshComputers; web.Dispose(); };
    }
    private static void Item(MenuItem parent, string name, Action action)
    {
        var item = new MenuItem { Header = name }; item.Click += (_, _) => action(); parent.Items.Add(item);
    }
    private void RefreshComputers()
    {
        var current = owner.Preferences.Services.FirstOrDefault(x => x.Id == registration.Id);
        Title = (current?.Label ?? registration.Label) + " — Amplifier";
        computers.Items.Clear();
        foreach (var computer in owner.Preferences.Services)
        {
            var item = new MenuItem { Header = computer.Label, IsCheckable = true, IsChecked = computer.Id == registration.Id };
            item.Click += (_, _) => owner.OpenComputer(computer.Id); computers.Items.Add(item);
        }
        computers.Items.Add(new Separator()); Item(computers, "_Manage computers…", owner.OpenSettings);
    }
    private async Task Initialize()
    {
        if (closed || initializing) return;
        initializing = true; ShowNotice("Opening Amplifier…");
        try
        {
            var environment = await manager.Environment(registration);
            if (closed) return;
            await web.EnsureCoreWebView2Async(environment);
            if (closed) return;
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
                    case WorkspaceNavigation.Inside: manager.Open(registration, target, newWindow: true); break;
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
        catch (Exception) { if (!closed) ShowNotice("Amplifier could not open its workspace. Close this window and try again. Your saved sign-ins and chats are kept."); }
        finally { initializing = false; }
    }
    private void ShowNotice(string text, string? action = null, Action? clicked = null)
    {
        if (closed) return;
        message.Text = text;
        while (notice.Children.Count > 1) notice.Children.RemoveAt(1);
        if (action != null)
        {
            var button = new Button { Content = action, Padding = new Thickness(18, 8, 18, 8), HorizontalAlignment = HorizontalAlignment.Left };
            button.Click += (_, _) => clicked?.Invoke(); notice.Children.Add(button);
        }
        web.Visibility = Visibility.Collapsed; notice.Visibility = Visibility.Visible;
    }
    public void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show(); Activate();
    }
}
