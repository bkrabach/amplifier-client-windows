using Amplifier.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Amplifier.Windows;

// One binding per window, shared by the current workspace and the bundled
// no-service page. Preferences, maintenance and effects keep their existing owners.
internal sealed class SettingsContent : IDisposable
{
    private readonly ClientController owner;
    private readonly WorkspaceWindow window;
    private readonly string directory;
    private CancellationTokenSource? pairing;
    private string? pairingId;
    private bool closed, performing;
    private string notice = "";
    private long revision;
    private string? lastState, document;
    private CoreWebView2? current;
    private static readonly Uri OfflineUrl = new("https://amplifier-settings.invalid/native-settings.html");
    internal bool Pairing => pairing != null;
    internal WorkspaceSettingsSection? Section { get; private set; }
    internal WebView2? Browser { get; private set; }
    internal SettingsContent(ClientController owner, WorkspaceWindow window, string directory)
    {
        this.owner = owner; this.window = window; this.directory = directory;
        owner.Changed += Changed;
    }

    internal static async Task Install(CoreWebView2 core, Uri target)
    {
        using var source = typeof(SettingsContent).Assembly.GetManifestResourceStream("Amplifier.Windows.WorkspaceSettings.js")
            ?? throw new InvalidDataException("The Settings adapter is missing.");
        using var reader = new StreamReader(source);
        await core.AddScriptToExecuteOnDocumentCreatedAsync($"({await reader.ReadToEndAsync()})({JsonSerializer.Serialize(target.GetLeftPart(UriPartial.Authority))}, {JsonSerializer.Serialize(target.AbsolutePath)});");
    }

    internal void ShowSection(WorkspaceSettingsSection? section)
    {
        if (Section == section) return;
        Section = section;
        owner.ObserveNativeUpdates(this, !closed && section == WorkspaceSettingsSection.Updates && Local);
    }

    internal void Hide()
    {
        current = null; document = null;
        ShowSection(null);
    }

    internal async void ShowOffline(Panel panel, WorkspaceSettingsSection section)
    {
        ShowSection(section);
        var group = section.ToString().ToLowerInvariant();
        try
        {
            if (Browser != null)
            {
                if (Browser.CoreWebView2 is { } core)
                    await core.ExecuteScriptAsync($"window.dispatchEvent(new Event('amplifier-settings-changed'));window.dispatchEvent(new CustomEvent('amplifier-settings-navigate',{{detail:{{group:'{group}'}}}}))");
                return;
            }
            var browser = Browser = new WebView2();
            panel.Children.Add(browser);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: directory);
            if (closed) return;
            await browser.EnsureCoreWebView2Async(environment);
            if (closed) return;
            var offline = browser.CoreWebView2;
            offline.Settings.AreHostObjectsAllowed = false;
            offline.Settings.AreDevToolsEnabled = false;
            offline.SetVirtualHostNameToFolderMapping(OfflineUrl.Host, Path.Combine(AppContext.BaseDirectory, "Settings"),
                CoreWebView2HostResourceAccessKind.Deny);
            offline.NavigationStarting += (_, e) => e.Cancel = !Matches(OfflineUrl, e.Uri);
            offline.NewWindowRequested += (_, e) => e.Handled = true;
            offline.WebMessageReceived += (_, e) => Receive(offline, e, OfflineUrl, () => window.OfflineSettings && !closed);
            await Install(offline, OfflineUrl);
            if (!closed) offline.Navigate(OfflineUrl.AbsoluteUri + "?settings=" + (Section ?? section).ToString().ToLowerInvariant());
        }
        catch (Exception) when (!closed)
        {
            if (Browser != null) { panel.Children.Remove(Browser); Browser.Dispose(); Browser = null; }
            panel.Children.Add(new TextBlock { Text = "Could not open local Settings. Repair Amplifier or install Microsoft Edge WebView2.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16) });
        }
        catch (Exception) when (closed) { }
    }

    private static bool Matches(Uri target, string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && uri.UserInfo.Length == 0 && uri.GetLeftPart(UriPartial.Path) == target.GetLeftPart(UriPartial.Path);

    internal static bool IsSettings(string json)
    {
        if (json.Length > 4096 || !json.Contains("amplifier-settings", StringComparison.Ordinal)) return false;
        try
        {
            using var message = JsonDocument.Parse(json);
            var body = message.RootElement;
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.GetString() == "amplifier-settings";
        }
        catch (JsonException) { return false; }
    }
    internal async void Receive(CoreWebView2 core, CoreWebView2WebMessageReceivedEventArgs e, Uri target, Func<bool> active)
    {
        var json = e.WebMessageAsJson; var source = e.Source;
        if (closed || json.Length > 4096 || !Matches(target, source)) return;
        string? id = null; long request = 0;
        bool Current() => !closed && active() && core.Source == source;
        void Reply(object? snapshot)
        {
            if (!closed && request > 0 && core.Source == source)
                core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "amplifier-settings", document = id, request, snapshot = Current() ? snapshot : null }));
        }
        try
        {
            using var message = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var body = message.RootElement;
            if (body.GetProperty("type").GetString() != "amplifier-settings") return;
            id = body.GetProperty("document").GetString();
            if (!Guid.TryParseExact(id, "D", out _)) return;
            if (body.TryGetProperty("request", out var serial)) request = serial.GetInt64();
            if (!Current()) { Reply(null); return; }
            if (await core.ExecuteScriptAsync("window.__amplifierSettingsDocument") != JsonSerializer.Serialize(id) || !Current()) { Reply(null); return; }
            if (core == Browser?.CoreWebView2 && body.TryGetProperty("group", out var mounted))
            {
                var group = mounted.GetString();
                if (group == "") ShowSection(null);
                else if (Enum.TryParse<WorkspaceSettingsSection>(group, true, out var section)
                    && section.ToString().ToLowerInvariant() == group && Enum.IsDefined(section)) ShowSection(section);
                return;
            }
            var action = body.GetProperty("action").GetString();
            var args = body.GetProperty("args");
            if (request <= 0 || body.EnumerateObject().Count() != 5 || args.ValueKind != JsonValueKind.Object) { Reply(null); return; }
            var state = Read();
            if (action == "read" && !args.EnumerateObject().Any())
            {
                current = core; document = id; Reply(state); return;
            }
            if (current != core || document != id || Section == null || !window.IsEnabled || owner.Preview || performing ||
                args.GetProperty("revision").GetInt64() != revision) { Reply(null); return; }
            performing = true;
            try
            {
                await Perform(action, args);
                Reply(current == core && document == id ? Read() : null);
            }
            finally { performing = false; }
        }
        catch (Exception)
        {
            // A closed or changed document cannot receive a result or retry an action.
            try { Reply(null); } catch (Exception) { }
        }
    }

    private bool Local => window.Registration == null || owner.Preferences.LocalInstallation is { } binding
        && binding.RegistrationId == window.Registration.Id && new Endpoint(binding.Origin) == new Endpoint(window.Registration.Address);
    private string DisplayName(Registration row) => !string.IsNullOrWhiteSpace(row.Name) ? row.Name :
        row.Id == owner.Preferences.LocalInstallation?.RegistrationId ? "This PC" : "Saved computer " + (owner.Preferences.Services.IndexOf(row) + 1);

    // The shared page accepts labels up to 500 characters. A long update
    // detail must not make every Settings group unavailable.
    internal static string Summary(string text) => text.Length <= 500 ? text :
        text[..(char.IsHighSurrogate(text[498]) ? 498 : 499)] + "…";

    private object Read()
    {
        var p = owner.Preferences;
        var selected = p.Services.FirstOrDefault(x => x.Id == window.RegistrationId);
        if (window.RegistrationId != null && (selected == null || window.SessionKey != WorkspacePolicy.SessionKey(selected)))
            throw new InvalidOperationException();
        var local = Local;
        var offline = window.OfflineSettings;
        var state = new {
            version = 1, deviceName = "this PC", platform = "windows", appVersion = owner.DesktopVersion,
            currentConnectionId = selected?.Id, pairingConnectionId = pairingId, notice,
            preferences = new {
                tempoEnabled = !p.HideTempo, tempoOngoingWork = p.IncludeWorking,
                tempoGroupByComputer = p.GroupByService, tempoComputerHeadings = p.ServiceHeadings,
                tempoNoticeVisibility = p.Visibility.ToString().ToLowerInvariant(), tempoNoticeSize = p.NoticeSize.ToString().ToLowerInvariant(),
                tempoShape = p.Shape, tempoPalette = p.Palette, tempoFinish = p.Finish
            },
            connections = p.Services.Select(x => new {
                id = x.Id, name = DisplayName(x),
                isDefault = p.PreferredId == x.Id, status = !offline && x.Id == selected?.Id ? "ready" : "saved",
                tempoStatus = x.HostIdentity == null ? "Not connected" : x.Paused ? "Paused" : "Enabled",
                tempoPaired = x.HostIdentity != null, tempoPaused = x.Paused, canDisconnect = x.HostIdentity != null, canTempo = x.HostIdentity == null
            }).ToArray(),
            connectedHost = selected == null ? null : new { id = selected.Id, name = DisplayName(selected), isLocal = local, available = !offline },
            localService = new {
                state = owner.LocalObservation?.Ready == true ? "running" : owner.LocalObservation?.State == "stopped" ? "stopped" : "unknown",
                summary = local ? owner.LocalTrayStatus : "Open this PC’s workspace to manage its service.",
                canStart = local && owner.CanChangeLocal("start"), canStop = local && owner.CanChangeLocal("stop"),
                canRestart = local && owner.CanChangeLocal("restart"), canRepair = local && !owner.Preview
            },
            updates = new { summary = local ? Summary(owner.NativeUpdateStatus) : "Open this PC’s workspace to update this installation.",
                canCheck = local && owner.CanCheckNative, canUpdate = local && (owner.CanUpdateNative || owner.CanFinishNative),
                canFinish = local && owner.CanFinishNative }
        };
        // Compare only Settings inputs. Polls of unrelated chat state must not
        // invalidate a click. The installation and registration binding stay native.
        var binding = JsonSerializer.Serialize(new { state, p.LocalInstallation, bindings = p.Services.Select(WorkspacePolicy.SessionKey) });
        if (binding != lastState) { revision++; lastState = binding; }
        var snapshot = JsonSerializer.SerializeToNode(state)!.AsObject();
        snapshot.Add("revision", revision);
        return snapshot;
    }

    private void Changed()
    {
        if (closed || current == null || document == null || Section == null) return;
        try
        {
            var prior = revision;
            Read();
            if (revision != prior)
                current.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "amplifier-settings", document, changed = true }));
        }
        catch (Exception) { current = null; document = null; }
    }

    private async Task Perform(string? action, JsonElement args)
    {
        var p = owner.Preferences;
        var local = Local;
        var count = args.EnumerateObject().Count();
        if (action == "preference" && count == 3 && Section == WorkspaceSettingsSection.Appearance)
        {
            var value = args.GetProperty("value");
            switch (args.GetProperty("key").GetString())
            {
                case "tempoEnabled": if (p.HideTempo == value.GetBoolean()) owner.ToggleTempo(); return;
                case "tempoOngoingWork": p.IncludeWorking = value.GetBoolean(); break;
                case "tempoGroupByComputer": p.GroupByService = value.GetBoolean(); break;
                case "tempoComputerHeadings": p.ServiceHeadings = value.GetBoolean(); break;
                case "tempoShape" when Presentation.Shapes.Contains(value.GetString()): p.Shape = value.GetString()!; break;
                case "tempoPalette" when Presentation.Palettes.Contains(value.GetString()): p.Palette = value.GetString()!; break;
                case "tempoFinish" when value.GetString() is "clear" or "dark": p.Finish = value.GetString()!; break;
                case "tempoNoticeSize": p.NoticeSize = Enum.GetValues<NoticeSize>().Single(x => x.ToString().ToLowerInvariant() == value.GetString()); break;
                case "tempoNoticeVisibility": p.Visibility = Enum.GetValues<NoticeVisibility>().Single(x => x.ToString().ToLowerInvariant() == value.GetString()); break;
                default: throw new ArgumentException();
            }
            owner.PreferencesChanged(); return;
        }
        if (count == 2 && (Section == WorkspaceSettingsSection.Computers || action == "connection-open" && window.OfflineSettings))
        {
            var row = p.Services.Single(x => x.Id == args.GetProperty("id").GetString());
            switch (action)
            {
                case "connection-open":
                    if (!local && row.Id == p.LocalInstallation?.RegistrationId && !ConfirmOpenLocal(row.Id)) return;
                    if (window.OfflineSettings && row.Id == window.RegistrationId) await window.ReconnectSettings();
                    else owner.OpenComputer(row.Id);
                    return;
                case "connection-edit": Edit(row); return;
                case "connection-default": owner.Prefer(row); return;
                case "connection-disconnect" when row.HostIdentity != null: owner.Pause(row); return;
                case "connection-forget": owner.Forget(row); return;
                case "connection-tempo" when row.HostIdentity == null:
                    if (pairingId == row.Id) pairing?.Cancel();
                    else if (pairing == null) _ = PairAsync(row);
                    else throw new InvalidOperationException();
                    return;
            }
        }
        if (count != 1) throw new ArgumentException();
        switch (action)
        {
            case "connection-add" when Section == WorkspaceSettingsSection.Computers: Edit(null); return;
            case "connection-local" when Section == WorkspaceSettingsSection.Computers:
                if (!local && p.LocalInstallation is { } installed && !ConfirmOpenLocal(installed.RegistrationId)) return;
                await owner.UseThisPC(); return;
            case "repair" when local && Section == WorkspaceSettingsSection.Updates: owner.OpenRepairGuide(); return;
            case "update-check" when local && Section == WorkspaceSettingsSection.Updates && owner.CanCheckNative:
                await owner.RunNativeCommand("updates.check"); return;
            case "update-install" when local && Section == WorkspaceSettingsSection.Updates && owner.CanFinishNative:
                await owner.ReopenForNativeUpdate(); return;
            case "update-install" when local && Section == WorkspaceSettingsSection.Updates && owner.CanUpdateNative:
                await owner.RunNativeCommand("updates.install"); return;
            case "service-start" or "service-stop" or "service-restart" when local && (window.OfflineSettings || Section == WorkspaceSettingsSection.General)
                && owner.CanChangeLocal(action[8..]): owner.RequestLocalAction(action[8..]); return;
            default: throw new ArgumentException();
        }
    }

    // Opening a saved local workspace may start the service. A remote
    // document alone cannot consent to that transition.
    private bool ConfirmOpenLocal(string id)
    {
        var before = revision;
        if (MessageBox.Show(window, "Open Amplifier on this PC? This may start its service.", "Amplifier",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        Read();
        return !closed && current != null && before == revision && owner.Preferences.LocalInstallation?.RegistrationId == id;
    }

    private void Edit(Registration? saved)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var address = new TextBox { Text = saved?.Address ?? "", IsReadOnly = saved != null, MaxLength = 2048 };
        var name = new TextBox { Text = saved?.Name ?? "", MaxLength = 100 };
        panel.Children.Add(new Label { Content = "Amplifier address", Target = address }); panel.Children.Add(address);
        panel.Children.Add(new Label { Content = "Computer name", Target = name }); panel.Children.Add(name);
        var dialog = new Window { Owner = window, Title = saved == null ? "Add computer" : "Rename computer", Content = panel,
            Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var save = new Button { Content = saved == null ? "Open Amplifier" : "Save", IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 14, 0, 0) };
        save.Click += (_, _) =>
        {
            try
            {
                if (saved == null) owner.AddComputer(new Endpoint(address.Text), name.Text);
                else if (owner.Preferences.Services.Contains(saved)) owner.Rename(saved, name.Text);
                dialog.Close();
            }
            catch (Exception error) { MessageBox.Show(dialog, error.Message, "Amplifier"); }
        };
        panel.Children.Add(save);
        dialog.Loaded += (_, _) => { if (saved == null) address.Focus(); else { name.Focus(); name.SelectAll(); } };
        dialog.ShowDialog();
    }

    private async Task PairAsync(Registration registration)
    {
        using var active = pairing = new CancellationTokenSource();
        pairingId = registration.Id; notice = "Connecting Tempo…"; Changed();
        try
        {
            var endpoint = new Endpoint(registration.Address);
            using var transport = new HostTransport(endpoint);
            var client = new PairingClient(transport);
            var request = await client.BeginAsync(active.Token);
            if (closed || active.IsCancellationRequested) return;
            // Keep the comparison code in the native window, never the workspace.
            var prompt = new Window { Owner = window, Title = "Connect Tempo", SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextBlock { Margin = new Thickness(22), Text = "Compare this code in your browser: " + request.Code +
                    "\nApprove chat access only if it matches. Close to cancel." } };
            prompt.Closed += (_, _) => active.Cancel();
            try
            {
                prompt.Show(); owner.Open(endpoint.Resource(request.VerificationPath));
                var token = await client.CompleteAsync(request, active.Token);
                if (closed || active.IsCancellationRequested || !owner.Preferences.Services.Contains(registration)) return;
                await owner.RegisterAsync(endpoint, registration.Name, token, active.Token, registration.Id);
                notice = "Tempo connected.";
            }
            finally { if (prompt.IsVisible) prompt.Close(); }
        }
        catch (OperationCanceledException) { notice = "Connection canceled or expired."; }
        catch (Exception) { notice = "Tempo couldn’t connect. Check the saved computer and try again."; }
        finally { pairing = null; pairingId = null; Changed(); }
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true; pairing?.Cancel(); owner.Changed -= Changed;
        Hide(); Browser?.Dispose();
    }
}
