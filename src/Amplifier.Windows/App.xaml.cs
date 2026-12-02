using Amplifier.Core;
using Microsoft.Web.WebView2.Core;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Amplifier.Windows;

public partial class App : Application
{
    private Mutex? singleton;
    private ClientController? controller;
    private ActivationPipe? activationPipe;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.SequenceEqual(new[] { "--webview2-status" }))
        {
            try { Shutdown(string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString()) ? 1 : 0); }
            catch (WebView2RuntimeNotFoundException) { Shutdown(1); }
            return;
        }
        if (e.Args.SequenceEqual(new[] { "--workspace-self-test" }))
        {
            var results = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Amplifier for Windows Preview", "native-checks");
            try { await WorkspaceChecks.RunAsync(results); Shutdown(0); }
            catch (Exception error) { Directory.CreateDirectory(results); File.WriteAllText(Path.Combine(results, "workspace-failure.txt"), error.ToString()); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--self-test", StringComparer.Ordinal))
        {
            var results = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Amplifier for Windows Preview", "native-checks");
            try { NativeChecks.Run(results);Shutdown(0); }
            catch (Exception error) { Directory.CreateDirectory(results);File.WriteAllText(Path.Combine(results, "failure.txt"), error.ToString());Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--interaction-test", StringComparer.Ordinal))
        {
            var results = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Amplifier for Windows Preview", "native-checks");
            try { await InteractionChecks.RunAsync(results);Shutdown(0); }
            catch (Exception error) { Directory.CreateDirectory(results);File.WriteAllText(Path.Combine(results,"interaction-failure.txt"),error.ToString());Shutdown(1); }
            return;
        }
        var preview = e.Args.Contains("--preview", StringComparer.Ordinal);
        var registrationRequest = e.Args.FirstOrDefault() is "--register-installation" or "--register-setup-result" or "--background-installation";
        try
        {
            var activation = e.Args.FirstOrDefault() == "--register-setup-result"
                ? new InstalledLocalService().SetupActivation(e.Args) : ClientActivation.Parse(e.Args);
            var pipeName = ActivationPipe.Name(preview);
            singleton = new Mutex(true, "Local\\" + pipeName, out var first);
            if (!first) { await ActivationPipe.Forward(pipeName, activation); Shutdown(); return; }
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", preview ? "Amplifier for Windows Preview" : "Amplifier for Windows");
            Directory.CreateDirectory(directory);
            controller = new ClientController(directory, preview);
            if (preview && !File.Exists(Path.Combine(directory, "preferences.json")))
            {
                controller.Preferences.Visibility = NoticeVisibility.Hover;
                controller.Preferences.Finish = "dark";
                controller.Save();
            }
            var presenting = false;
            async Task Activate(ClientActivation command)
            {
                if ((command.InstallationKey == null || command.Workspace.Background) && !presenting) { presenting = true; controller.Start(); }
                await controller.ActivateNative(command);
            }
            activationPipe = new ActivationPipe(pipeName, command => Dispatcher.InvokeAsync(() => Activate(command)).Task.Unwrap());
            await Activate(activation);
            // A normal open arriving while setup checks its owner keeps the app alive.
            if (registrationRequest && !presenting) Shutdown();
        }
        catch (Exception error)
        {
            if (!registrationRequest)
                MessageBox.Show("Amplifier could not open its saved state. Existing files have been preserved.\n\n" + error.Message,
                    "Amplifier", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
    protected override void OnExit(ExitEventArgs e) { activationPipe?.Dispose();controller?.Dispose();singleton?.Dispose();base.OnExit(e); }
}
