using Amplifier.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Amplifier.Windows;

internal sealed class SettingsContent : UserControl, IDisposable
{
    private readonly ClientController owner;
    private readonly StackPanel serviceList = new();
    private readonly TextBox address = new() { MinWidth = 100 };
    private readonly TextBox name = new() { MinWidth = 100 };
    private readonly TextBlock pairingStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button connect = new() { Content = "Open Amplifier", Padding = new Thickness(16, 8, 16, 8) };
    private readonly List<AvatarVisual> previews = new();
    private CancellationTokenSource? pairing;
    private bool closed;
    private readonly Dictionary<NoticeVisibility, RadioButton> noticeModes = new();
    private readonly ComboBox groups = new() { Margin = new Thickness(0, 8, 0, 12), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ContentControl page = new();
    private readonly Dictionary<WorkspaceSettingsSection, ScrollViewer> sections = new();
    private readonly TextBlock scope = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 8) };
    private readonly TextBlock index = new() { Text = "Choose a Settings group to see its preferences for this PC.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    internal bool Offline { get; private set; }
    internal WorkspaceSettingsSection? Section { get; private set; }
    internal ComboBox GroupChooser => groups;
    private readonly Dictionary<string, Button> serviceButtons = new();
    private readonly TextBlock localStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) };
    private readonly TextBlock appVersions = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBlock appUpdateStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock observedUpdateStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
    private readonly Button checkApp = new() { Content = "Check for app updates", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 8) };
    private readonly Button updateApp = new() { Content = "Update app", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 8) };
    private readonly CheckBox showTempo = new() { Content = "Show Tempo on this PC", Margin = new Thickness(0, 12, 0, 18) };
    private Registration? context;
    private bool updatingPreferences;
    public SettingsContent(ClientController owner)
    {
        this.owner = owner;
        var layout = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
        var heading = new StackPanel();
        heading.Children.Add(new TextBlock { Text = "This PC", FontSize = 20, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(scope); heading.Children.Add(groups);
        DockPanel.SetDock(heading, Dock.Top); layout.Children.Add(heading); layout.Children.Add(page); Content = layout;
        AutomationProperties.SetName(this, "Settings for this PC");
        AutomationProperties.SetName(groups, "Settings group");
        groups.ItemsSource = Enum.GetValues<WorkspaceSettingsSection>().Select(section => new ComboBoxItem {
            Content = WorkspacePolicy.SettingsTitle(section), Tag = section }).ToArray();
        groups.SelectionChanged += (_, _) => { if (Offline && groups.SelectedItem is ComboBoxItem { Tag: WorkspaceSettingsSection section }) ShowSection(section); };
        StackPanel Page(WorkspaceSettingsSection section)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = WorkspacePolicy.SettingsTitle(section), FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 16) });
            var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetAutomationId(scroll, "settings-" + section.ToString().ToLowerInvariant());
            sections.Add(section, scroll);
            return panel;
        }
        static void Text(Panel panel, string text) => panel.Children.Add(new TextBlock {
            Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
        var general = Page(WorkspaceSettingsSection.General);
        Text(general, "Desktop app");
        Text(general, "Amplifier " + owner.DesktopVersion + "\n\nClose a window to keep Amplifier and its service running. Quit offers to stop this PC’s service; other computers stay independent.");
        Text(general, "Chat and input preferences belong to the connected computer.");
        var ai = Page(WorkspaceSettingsSection.AI);
        Text(ai, "AI connections and tools belong to the connected computer. There are no separate desktop AI preferences.");
        var connection = Page(WorkspaceSettingsSection.Computers);
        var appearance = Page(WorkspaceSettingsSection.Appearance);
        var updates = Page(WorkspaceSettingsSection.Updates);
        var privacy = Page(WorkspaceSettingsSection.Privacy);
        Text(privacy, "Data, access and sign-in controls belong to the connected computer. Each saved computer has its own web sign-in. Forgetting a computer does not delete its chats.");
        Text(privacy, "Appearance and Tempo preferences stay on this PC. Manage saved computers and their separate Tempo connections in Computers & connections.");

        appearance.Children.Add(new TextBlock { Text = "Make Tempo yours", FontSize = 24, FontWeight = FontWeights.SemiBold });
        appearance.Children.Add(new TextBlock { Text = "Choose a shape, color and glass. Changes appear immediately.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16) });
        var finishes = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var finish in new[] { "clear", "dark" })
        {
            var choice = new RadioButton { Content = char.ToUpper(finish[0]) + finish[1..], GroupName = "finish", IsChecked = owner.Preferences.Finish == finish, Margin = new Thickness(0, 0, 24, 12) };
            choice.Checked += (_, _) => { owner.Preferences.Finish = finish;AppearanceChanged(); };finishes.Children.Add(choice);
        }
        appearance.Children.Add(finishes);
        var colors = new WrapPanel();
        foreach (var palette in Presentation.Palettes)
        {
            var color = palette switch { "blue" => Colors.DodgerBlue, "cyan" => Colors.Cyan, "amber" => Colors.Orange, "crimson" => Colors.Crimson, "green" => Colors.MediumSeaGreen, "purple" => Colors.MediumPurple, "cyan-amber" => Colors.Turquoise, _ => Colors.BlueViolet };
            var swatch = new Button { Width = 34, Height = 28, Margin = new Thickness(0, 0, 10, 12), Background = new SolidColorBrush(color), ToolTip = palette };
            AutomationProperties.SetName(swatch, palette + " color");swatch.Click += (_, _) => { owner.Preferences.Palette = palette;AppearanceChanged(); };colors.Children.Add(swatch);
        }
        appearance.Children.Add(colors);
        var shapes = new UniformGrid { Columns = 3, Rows = 2 };
        foreach (var shape in Presentation.Shapes)
        {
            var art = new AvatarVisual { Width = 72, Height = 72, Tag = shape };previews.Add(art);
            var card = new StackPanel();card.Children.Add(art);card.Children.Add(new TextBlock { Text = shape == "d20" ? "d20" : char.ToUpper(shape[0]) + shape[1..], HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button { Content = card, Margin = new Thickness(4), Padding = new Thickness(8) };AutomationProperties.SetName(button, shape + " avatar");button.Click += (_, _) => { owner.Preferences.Shape = shape;owner.PreferencesChanged(); };shapes.Children.Add(button);
        }
        appearance.Children.Add(shapes);
        showTempo.IsChecked = !owner.Preferences.HideTempo;
        showTempo.Click += (_, _) => { if (showTempo.IsChecked == owner.Preferences.HideTempo) owner.ToggleTempo(); };
        appearance.Children.Add(showTempo);

        var tempo = new StackPanel { Margin = new Thickness(0, 24, 0, 0) };
        tempo.Children.Add(new TextBlock { Text = "Notices around Tempo", FontSize = 24, Margin = new Thickness(0, 0, 0, 20) });
        var visibility = new WrapPanel();
        foreach (var mode in Enum.GetValues<NoticeVisibility>())
        {
            var radio = new RadioButton { Content = NoticeSizes.Label(mode), GroupName = "notices", IsChecked = owner.Preferences.Visibility == mode, Margin = new Thickness(0, 0, 24, 20) };
            radio.Checked += (_, _) => { if (updatingPreferences) return;owner.Preferences.Visibility = mode;owner.PreferencesChanged(); };noticeModes[mode] = radio;visibility.Children.Add(radio);
        }
        tempo.Children.Add(visibility);
        tempo.Children.Add(new TextBlock { Text = "Hover over the avatar or notices to reveal the saved collapsed or expanded list.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 24) });
        var sizes = new ComboBox { ItemsSource = Enum.GetValues<NoticeSize>(), SelectedItem = owner.Preferences.NoticeSize, Width = 180, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 16) };
        AutomationProperties.SetName(sizes, "Notification size");
        sizes.SelectionChanged += (_, _) => { if (sizes.SelectedItem is NoticeSize size) { owner.Preferences.NoticeSize = size;owner.PreferencesChanged(); } };
        tempo.Children.Add(new Label { Content = "Notification size", Target = sizes });tempo.Children.Add(sizes);
        Toggle(tempo, "Include ongoing work", owner.Preferences.IncludeWorking, v => owner.Preferences.IncludeWorking = v);
        Toggle(tempo, "Group notices by computer", owner.Preferences.GroupByService, v => owner.Preferences.GroupByService = v);
        Toggle(tempo, "Show computer headings when grouped", owner.Preferences.ServiceHeadings, v => owner.Preferences.ServiceHeadings = v);
        tempo.Children.Add(new TextBlock { Text = "Without grouping, attention is sorted across computers. Drag the notice header to resize; reach the complete list to follow its size automatically.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 24, 0, 0) });
        appearance.Children.Add(tempo);

        if (!owner.Preview && owner.Preferences.LocalInstallation == null)
        {
            var usePC = new Button { Content = "Use this PC", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 0, 18) };
            usePC.Click += async (_, _) => { usePC.IsEnabled = false; try { await owner.UseThisPC(); if (owner.Preferences.LocalInstallation != null) usePC.Visibility = Visibility.Collapsed; } catch (Exception error) { MessageBox.Show(error.Message, "Amplifier"); } finally { usePC.IsEnabled = true; } };
            connection.Children.Add(usePC);
        }
        connection.Children.Add(new TextBlock { Text = "Your computers", FontSize = 24, Margin = new Thickness(0, 0, 0, 12) });connection.Children.Add(serviceList);
        connection.Children.Add(new TextBlock { Text = "Add a computer", FontSize = 18, Margin = new Thickness(0, 16, 0, 8) });
        connection.Children.Add(new Label { Content = "Amplifier address", Target = address });connection.Children.Add(address);
        AutomationProperties.SetName(address, "Amplifier address");
        connection.Children.Add(new Label { Content = "Name (optional)", Target = name });connection.Children.Add(name);
        AutomationProperties.SetName(name, "Computer name");
        connection.Children.Add(pairingStatus);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };actions.Children.Add(connect);
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(8, 0, 0, 0) };cancel.Click += (_, _) => pairing?.Cancel();actions.Children.Add(cancel);connection.Children.Add(actions);
        connect.IsEnabled = !owner.Preview;
        if (owner.Preview) pairingStatus.Text = "Connections are disabled in this isolated animation preview.";
        connect.Click += (_, _) => Act(() => { owner.AddComputer(new Endpoint(address.Text), name.Text); address.Clear(); name.Clear(); });
        Text(updates, "App on this PC");
        AutomationProperties.SetAutomationId(appUpdateStatus, "native-app-update-status");
        AutomationProperties.SetAutomationId(appVersions, "native-app-versions");
        updates.Children.Add(appVersions); updates.Children.Add(appUpdateStatus); updates.Children.Add(observedUpdateStatus);
        var appActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetAutomationId(checkApp, "native-app-check");
        AutomationProperties.SetAutomationId(updateApp, "native-app-update");
        checkApp.Click += async (_, _) => await owner.RunNativeCommand("updates.check");
        updateApp.Click += async (_, _) => {
            if (owner.CanFinishNative) await owner.ReopenForNativeUpdate();
            else await owner.RunNativeCommand("updates.install");
        };
        appActions.Children.Add(checkApp); appActions.Children.Add(updateApp); updates.Children.Add(appActions);
        Text(updates, "Update app prepares the update and reopens Amplifier when it is ready. Your service and its work keep running; your windows are restored.");
        Text(updates, "Service on this PC");
        AutomationProperties.SetAutomationId(localStatus, "local-service-status"); updates.Children.Add(localStatus);
        var serviceActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        foreach (var action in new[] { "start", "stop", "restart" })
        {
            var button = new Button { Content = char.ToUpperInvariant(action[0]) + action[1..] + " Amplifier", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 8) };
            AutomationProperties.SetAutomationId(button, "local-service-" + action);
            button.Click += (_, _) => owner.RequestLocalAction(action); serviceActions.Children.Add(button); serviceButtons.Add(action, button);
        }
        var check = new Button { Content = "Check status", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 8), IsEnabled = !owner.Preview };
        check.Click += async (_, _) => await owner.CheckLocalStatus(); serviceActions.Children.Add(check);
        updates.Children.Add(serviceActions);
        var repair = new Button { Content = "Repair Amplifier on this PC…", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 0, 12), IsEnabled = !owner.Preview };
        repair.Click += (_, _) => owner.OpenRepairGuide(); updates.Children.Add(repair);
        Text(updates, "Open the Windows Setup guide, then use Amplifier Setup under your usual Windows account and choose Repair. Your chats and settings are kept. This does not repair a remote computer.");
        Text(updates, "The connected computer’s update channel and included tools remain in its web Settings.");
        owner.Changed += UpdateNoticeModes;owner.Changed += UpdateServices;owner.Changed += UpdateContext;
        IsVisibleChanged += (_, _) => ObserveUpdates();
        LoadPreviews();UpdateServices();SetPresentation(null, true, WorkspaceSettingsSection.General);
    }
    internal void SetPresentation(Registration? selected, bool offline, WorkspaceSettingsSection? section)
    {
        context = selected; Offline = offline;
        groups.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        ShowSection(section); UpdateContext();
    }
    internal void ShowSection(WorkspaceSettingsSection? section)
    {
        Section = section;
        page.Content = section is { } selected ? sections[selected] : index;
        if (Offline && section is { } current)
            groups.SelectedItem = groups.Items.Cast<ComboBoxItem>().Single(item => (WorkspaceSettingsSection)item.Tag == current);
        ObserveUpdates();
    }
    private void ObserveUpdates() => owner.ObserveNativeUpdates(this, !closed && IsVisible && Section == WorkspaceSettingsSection.Updates);
    private void UpdateContext()
    {
        var selected = context is { } saved ? owner.Preferences.Services.FirstOrDefault(x => x.Id == saved.Id && x.Address == saved.Address && x.HostIdentity == saved.HostIdentity) : null;
        scope.Text = Offline
            ? "Desktop preferences remain available. " + (selected == null ? "Choose a computer to open its settings." : "Settings on " + selected.Label + " are unavailable here. Use Start, Reconnect or Repair.")
            : "Desktop preferences stay on this PC. The connected computer has its own settings.";
        localStatus.Text = owner.LocalStatus;
        appVersions.Text = "Desktop app: " + owner.DesktopVersion + "\nService: " + (owner.NativeMaintenance?.ApplicationVersion ?? "Not observed")
            + (owner.NativeMaintenance is { } observed ? "\nUpdate channel: " + observed.Channel : "");
        appUpdateStatus.Text = owner.NativeUpdateStatus;
        var current = owner.NativeMaintenance?.CurrentStatus;
        observedUpdateStatus.Text = current == null ? "" : "Current service status: " + current.Title + "\n" + current.Detail;
        checkApp.IsEnabled = owner.CanCheckNative;
        updateApp.Content = owner.NativeMaintenance?.NativeUpdate?.CanRestart == true ? "Reopen to finish" : "Update app";
        updateApp.IsEnabled = owner.CanUpdateNative || owner.CanFinishNative;
        foreach (var (action, button) in serviceButtons) button.IsEnabled = owner.CanChangeLocal(action);
    }
    public void Dispose()
    {
        if (closed) return;
        closed = true; pairing?.Cancel();
        owner.ObserveNativeUpdates(this, false);
        owner.Changed -= UpdateNoticeModes; owner.Changed -= UpdateServices; owner.Changed -= UpdateContext;
        foreach (var art in previews) art.Dispose();
    }
    private void Toggle(Panel panel, string label, bool initial, Action<bool> update)
    {
        var control = new CheckBox { Content = label, IsChecked = initial, Margin = new Thickness(0, 0, 0, 18) };
        control.Click += (_, _) => { update(control.IsChecked == true);owner.PreferencesChanged(); };panel.Children.Add(control);
    }
    private void UpdateNoticeModes()
    {
        updatingPreferences = true;
        showTempo.IsChecked = !owner.Preferences.HideTempo;
        foreach (var (mode, control) in noticeModes) control.IsChecked = owner.Preferences.Visibility == mode;
        updatingPreferences = false;
    }
    private void AppearanceChanged() { owner.PreferencesChanged();LoadPreviews(); }
    private void LoadPreviews() { foreach (var art in previews) { art.Load((string)art.Tag, owner.Preferences.Finish, owner.Preferences.Palette);art.Show(AvatarState.Offline, 0); } }
    private string renderedServices = "";
    private void UpdateServices()
    {
        var value = owner.Preferences.PreferredId + string.Join("|", owner.Preferences.Services.Select(x => x.Id + x.Name + x.Paused + x.HostIdentity + owner.Status(x.Id)));
        if (renderedServices == value) return;renderedServices = value;serviceList.Children.Clear();
        foreach (var registration in owner.Preferences.Services)
        {
            var row = new StackPanel { Margin = new Thickness(0, 4, 0, 12) };
            row.Children.Add(new TextBlock { Text = registration.Label + (owner.Preferences.PreferredId == registration.Id ? " · Preferred" : ""), FontWeight = FontWeights.SemiBold });
            row.Children.Add(new TextBlock { Text = registration.Address + "\n" + owner.Status(registration.Id), TextWrapping = TextWrapping.Wrap });
            var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };row.Children.Add(actions);
            void Action(string label, Action action)
            {
                var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6), IsEnabled = !owner.Preview };
                button.Click += (_, _) => Act(action); actions.Children.Add(button);
            }
            Action("Open", () => owner.OpenComputer(registration.Id));
            Action("New window", () => owner.OpenComputer(registration.Id, newWindow: true));
            var more = new Button { Content = "More", Margin = new Thickness(0, 0, 6, 6), IsEnabled = !owner.Preview };
            var menu = new ContextMenu(); more.ContextMenu = menu; more.Click += (_, _) => { menu.PlacementTarget = more; menu.IsOpen = true; }; actions.Children.Add(more);
            void MenuAction(string label, Action action)
            { var item = new MenuItem { Header = label }; item.Click += (_, _) => Act(action); menu.Items.Add(item); }
            MenuAction("Use for new windows", () => owner.Prefer(registration));
            MenuAction("Rename…", () => Rename(registration));
            if (registration.HostIdentity == null) MenuAction("Enable Tempo…", async () => await PairAsync(registration));
            else MenuAction(registration.Paused ? "Connect Tempo" : "Disconnect Tempo", () => owner.Pause(registration));
            MenuAction("Forget…", () => owner.Forget(registration));
            serviceList.Children.Add(row);
        }
    }
    private static void Act(Action action) { try { action(); } catch (Exception e) { MessageBox.Show(e.Message, "Amplifier"); } }
    private void Rename(Registration registration)
    {
        var input = new TextBox { Text = registration.Name, MaxLength = 100, Margin = new Thickness(0, 0, 0, 14) };
        AutomationProperties.SetName(input, "Computer name");
        var panel = new StackPanel { Margin = new Thickness(22) }; panel.Children.Add(new Label { Content = "Computer name", Target = input }); panel.Children.Add(input);
        var dialog = new Window { Owner = Window.GetWindow(this), Title = "Rename computer", Content = panel, Width = 360, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var save = new Button { Content = "Save", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(16, 6, 16, 6) };
        save.Click += (_, _) => { owner.Rename(registration, input.Text); dialog.Close(); }; panel.Children.Add(save);
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); }; dialog.ShowDialog();
    }
    private async Task PairAsync(Registration registration)
    {
        pairing?.Cancel();pairing = new CancellationTokenSource();var active = pairing;connect.IsEnabled = false;
        try
        {
            var endpoint = new Endpoint(registration.Address);var label = registration.Name;
            using var transport = new HostTransport(endpoint);var client = new PairingClient(transport);
            var request = await client.BeginAsync(active.Token);
            if (closed || pairing != active) return;
            pairingStatus.Text = "Compare this code in your browser: " + request.Code + "\nApprove chat access only if it matches.";
            owner.Open(endpoint.Resource(request.VerificationPath));
            var token = await client.CompleteAsync(request, active.Token);
            if (closed || pairing != active) return;
            await owner.RegisterAsync(endpoint, label, token, active.Token, registration.Id);
            pairingStatus.Text = "Tempo connected. Show Tempo from the Amplifier tray menu.";
        }
        catch (OperationCanceledException) { if (!closed) pairingStatus.Text = "Connection request canceled or expired. Saved computers are unchanged."; }
        catch (Exception error) { if (!closed) pairingStatus.Text = error.Message; }
        finally { if (pairing == active) { pairing = null;connect.IsEnabled = true; }active.Dispose(); }
    }
}
