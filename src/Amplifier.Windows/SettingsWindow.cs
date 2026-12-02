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

internal sealed class SettingsWindow : Window
{
    private readonly ClientController owner;
    private readonly StackPanel serviceList = new();
    private readonly TextBox address = new() { MinWidth = 340 };
    private readonly TextBox name = new() { MinWidth = 340 };
    private readonly TextBlock pairingStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button connect = new() { Content = "Open Amplifier", Padding = new Thickness(16, 8, 16, 8) };
    private readonly List<AvatarVisual> previews = new();
    private CancellationTokenSource? pairing;
    private bool closed;
    private readonly Dictionary<NoticeVisibility, RadioButton> noticeModes = new();
    private bool updatingPreferences;
    public SettingsWindow(ClientController owner)
    {
        this.owner = owner;Title = owner.Preview ? "Amplifier Preview Settings · synthetic activity" : "Amplifier Settings";Width = 720;Height = 610;MinWidth = 640;MinHeight = 500;WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var tabs = new TabControl { Margin = new Thickness(18) };Content = tabs;
        var appearance = new StackPanel { Margin = new Thickness(22) };
        appearance.Children.Add(new TextBlock { Text = "Make Tempo yours", FontSize = 24, FontWeight = FontWeights.SemiBold });
        appearance.Children.Add(new TextBlock { Text = "Choose a shape, color and glass. Changes appear immediately.", Margin = new Thickness(0, 8, 0, 16) });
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
            var art = new AvatarVisual { Width = 92, Height = 92, Tag = shape };previews.Add(art);
            var card = new StackPanel();card.Children.Add(art);card.Children.Add(new TextBlock { Text = shape == "d20" ? "d20" : char.ToUpper(shape[0]) + shape[1..], HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button { Content = card, Margin = new Thickness(4), Padding = new Thickness(8) };AutomationProperties.SetName(button, shape + " avatar");button.Click += (_, _) => { owner.Preferences.Shape = shape;owner.PreferencesChanged(); };shapes.Children.Add(button);
        }
        appearance.Children.Add(shapes);tabs.Items.Add(new TabItem { Header = "Appearance", Content = appearance });

        var tempo = new StackPanel { Margin = new Thickness(22) };
        tempo.Children.Add(new TextBlock { Text = "Notices around Tempo", FontSize = 24, Margin = new Thickness(0, 0, 0, 20) });
        var visibility = new StackPanel { Orientation = Orientation.Horizontal };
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
        Toggle(tempo, "Group notices by service", owner.Preferences.GroupByService, v => owner.Preferences.GroupByService = v);
        Toggle(tempo, "Show service headings when grouped", owner.Preferences.ServiceHeadings, v => owner.Preferences.ServiceHeadings = v);
        tempo.Children.Add(new TextBlock { Text = "Without grouping, attention is sorted across all services. Drag the notice header to resize; reach the complete list to follow its size automatically.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 24, 0, 0) });
        tabs.Items.Add(new TabItem { Header = "Tempo", Content = tempo });

        var connection = new StackPanel { Margin = new Thickness(22) };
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
        AutomationProperties.SetName(name, "Service name");
        connection.Children.Add(pairingStatus);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };actions.Children.Add(connect);
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(8, 0, 0, 0) };cancel.Click += (_, _) => pairing?.Cancel();actions.Children.Add(cancel);connection.Children.Add(actions);
        connect.IsEnabled = !owner.Preview;
        if (owner.Preview) pairingStatus.Text = "Connections are disabled in this isolated animation preview.";
        connect.Click += (_, _) => Act(() => { owner.AddComputer(new Endpoint(address.Text), name.Text); address.Clear(); name.Clear(); });
        tabs.Items.Insert(0, new TabItem { Header = "Computers", Content = new ScrollViewer { Content = connection } });

        var about = new TextBlock { Margin = new Thickness(22), TextWrapping = TextWrapping.Wrap, Text = "Amplifier · development preview\n\nOpen your computers in separate windows. Each computer has its own sign-in. Enable Tempo for optional desktop notices.\n\nThis preview connects to existing Amplifier services. Use this PC connects to its existing installed service. Signed integrated installation, notifications and physical-device acceptance are not yet qualified." };
        tabs.Items.Add(new TabItem { Header = "About", Content = about });
        owner.Changed += UpdateNoticeModes;owner.Changed += UpdateServices;Closed += (_, _) => { closed = true;pairing?.Cancel();owner.Changed -= UpdateNoticeModes;owner.Changed -= UpdateServices;foreach (var art in previews) art.Dispose(); };
        LoadPreviews();UpdateServices();tabs.SelectedIndex = 0;
    }
    private void Toggle(Panel panel, string label, bool initial, Action<bool> update)
    {
        var control = new CheckBox { Content = label, IsChecked = initial, Margin = new Thickness(0, 0, 0, 18) };
        control.Click += (_, _) => { update(control.IsChecked == true);owner.PreferencesChanged(); };panel.Children.Add(control);
    }
    private void UpdateNoticeModes()
    {
        updatingPreferences = true;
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
        var dialog = new Window { Owner = this, Title = "Rename computer", Content = panel, Width = 360, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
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
        catch (OperationCanceledException) { if (!closed) pairingStatus.Text = "Connection request canceled or expired. Saved services are unchanged."; }
        catch (Exception error) { if (!closed) pairingStatus.Text = error.Message; }
        finally { if (pairing == active) { pairing = null;connect.IsEnabled = true; }active.Dispose(); }
    }
}
