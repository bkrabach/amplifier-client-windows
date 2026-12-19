using System;
using System.Windows;
using System.Windows.Controls;

namespace Amplifier.Windows;

internal enum LocalRecoveryChoice { Close, Retry, OpenSettings }

internal sealed class LocalRecoveryDialog : Window
{
    private readonly TextBlock headline = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16),
        Text = "Amplifier's local service may still be starting or restarting. Choose Retry / Reconnect to check again, or open Settings to manage the service." };
    private Action<LocalRecoveryChoice>? onChoice;
    private bool chosen;

    public LocalRecoveryDialog(string message, Action<LocalRecoveryChoice> onChoice)
    {
        Title = "Amplifier";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Topmost = false;

        var retry = new Button { Content = "Retry / Reconnect", IsDefault = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var settings = new Button { Content = "Open Settings", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        retry.Click += (_, _) => Choose(LocalRecoveryChoice.Retry);
        settings.Click += (_, _) => Choose(LocalRecoveryChoice.OpenSettings);
        close.Click += (_, _) => Choose(LocalRecoveryChoice.Close);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(retry);
        buttons.Children.Add(settings);
        buttons.Children.Add(close);

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(headline);
        root.Children.Add(detail);
        root.Children.Add(buttons);
        Content = root;

        Update(message, onChoice);
        Closed += (_, _) =>
        {
            if (chosen) return;
            chosen = true;
            var callback = this.onChoice;
            this.onChoice = null;
            callback?.Invoke(LocalRecoveryChoice.Close);
        };
    }

    public void Update(string message, Action<LocalRecoveryChoice> onChoice)
    {
        headline.Text = message;
        this.onChoice = onChoice;
        chosen = false;
    }

    public void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    private void Choose(LocalRecoveryChoice choice)
    {
        if (chosen) return;
        chosen = true;
        var callback = onChoice;
        onChoice = null;
        Close();
        callback?.Invoke(choice);
    }
}
