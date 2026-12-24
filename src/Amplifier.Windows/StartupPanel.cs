using Amplifier.Core;
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Amplifier.Windows;

internal sealed class StartupPanel : Border, IDisposable
{
    internal WorkspaceStartup State { get; } = new();
    private readonly TextBlock title = new() { FontSize = 24, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) };
    private readonly TextBlock detail = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 16) };
    private readonly ProgressBar progress = new() { Height = 4, IsIndeterminate = true };
    private readonly Button retry = new() { Content = "Retry", Padding = new Thickness(18, 7, 18, 7), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button help = new() { Content = "Troubleshooting", Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button settings = new() { Content = "Open Settings", Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button choice = new() { Content = "Choose another computer", BorderThickness = new Thickness(0),
        Padding = new Thickness(0, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    internal bool RequestPending { get => !retry.IsEnabled; set => retry.IsEnabled = !value; }
    internal string? FailureMessage { get; private set; }
    internal bool Dark { get; private set; }
    private bool disposed;
    internal event Action<bool>? ThemeChanged;
    public StartupPanel(Action retryAction, Action<FrameworkElement> computers, Action openSettings, Action troubleshoot)
    {
        ApplyTheme();
        var stack = new StackPanel { MaxWidth = 500, Margin = new Thickness(40), VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(title); stack.Children.Add(progress); stack.Children.Add(detail);
        stack.Children.Add(retry); stack.Children.Add(settings); stack.Children.Add(help);
        choice.Click += (_, _) => computers(choice);
        retry.Click += (_, _) => retryAction(); settings.Click += (_, _) => openSettings(); help.Click += (_, _) => troubleshoot();
        stack.Children.Add(choice); Child = stack;
        AutomationProperties.SetLiveSetting(title, AutomationLiveSetting.Polite);
        SystemEvents.UserPreferenceChanged += PreferenceChanged;
        timer.Tick += Tick; timer.Start(); Refresh();
    }
    private void PreferenceChanged(object sender, UserPreferenceChangedEventArgs args) =>
        Dispatcher.BeginInvoke(ApplyTheme);
    private void ApplyTheme()
    {
        if (disposed) return;
        // Tempo's Finish is an avatar preference, not the desktop/app theme.
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        // App.xaml already opts into Fluent ThemeMode="System". The narrow
        // diagnostic suppression is for reading that same opt-in choice here.
#pragma warning disable WPF0001
        var mode = Application.Current.ThemeMode;
        var dark = mode == ThemeMode.Dark
            || mode == ThemeMode.System && key?.GetValue("AppsUseLightTheme") is int light && light == 0;
#pragma warning restore WPF0001
        Dark = dark;
        Background = new SolidColorBrush(dark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(250, 250, 250));
        var foreground = dark ? Brushes.WhiteSmoke : Brushes.Black;
        title.Foreground = detail.Foreground = foreground;
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
        style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(dark ? Color.FromRgb(48, 48, 48) : Colors.White)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(dark ? Color.FromRgb(96, 96, 96) : Color.FromRgb(150, 150, 150))));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentSourceProperty, "Content");
        content.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        content.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.AppendChild(content);
        style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(Button)) { VisualTree = border }));
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(dark ? Color.FromRgb(64, 64, 64) : Color.FromRgb(232, 232, 232))));
        style.Triggers.Add(hover);
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(Control.BorderBrushProperty, dark ? Brushes.LightSkyBlue : Brushes.DodgerBlue));
        style.Triggers.Add(focus);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .55)); style.Triggers.Add(disabled);
        Resources[typeof(Button)] = style;
        choice.Background = Brushes.Transparent;
        choice.Foreground = new SolidColorBrush(dark ? Color.FromRgb(96, 205, 255) : Color.FromRgb(0, 95, 184));
        if (SystemParameters.HighContrast)
        { Background = SystemColors.WindowBrush; title.Foreground = detail.Foreground = choice.Foreground = SystemColors.WindowTextBrush; }
        ThemeChanged?.Invoke(dark);
    }
    private void Tick(object? sender, EventArgs args) { if (State.CheckElapsed(elapsed.Elapsed)) Refresh(); }
    internal void Advance(StartupStage stage) { State.Advance(stage); Refresh(); }
    internal void Fail(string message, string? retryLabel = null) { FailureMessage = message; retry.Content = retryLabel ?? "Retry"; Advance(StartupStage.Failed); }
    private void Refresh()
    {
        // Keep launch acknowledgment visible even when the first status read is
        // fast. Real milestones remain separate from the overall startup title.
        title.Text = State.Busy ? "Starting Amplifier…" : State.Title;
        detail.Text = FailureMessage ?? (State.Busy && State.Stage != StartupStage.Starting
            ? State.Title + "\n\n" + State.Detail : State.Detail);
        progress.Visibility = State.Busy ? Visibility.Visible : Visibility.Collapsed;
        progress.IsIndeterminate = State.Busy && SystemParameters.ClientAreaAnimation;
        retry.Visibility = settings.Visibility = help.Visibility = State.Busy ? Visibility.Collapsed : Visibility.Visible;
        if (!State.Busy) timer.Stop();
    }
    public void Dispose() { disposed = true; timer.Stop(); timer.Tick -= Tick; SystemEvents.UserPreferenceChanged -= PreferenceChanged; ThemeChanged = null; }
}