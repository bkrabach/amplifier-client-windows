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
        if (e.Args.Length == 3 && e.Args[0] == "--workspace-self-test" && e.Args[1] == "--installed-update")
        {
            try
            {
                // This explicit disposable-account check owns the ordinary
                // singleton/profile. Never forward it into an existing app.
                var pipeName = ActivationPipe.Name(false);
                singleton = new Mutex(true, "Local\\" + pipeName, out var first);
                if (!first) throw new InvalidOperationException("Another Amplifier app is open.");
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Amplifier for Windows");
                controller = await InstalledUpdateChecks.Open(e.Args[2], directory);
                activationPipe = new ActivationPipe(pipeName, command => Dispatcher.InvokeAsync(() => controller.ActivateNative(command)).Task.Unwrap());
            }
            catch (Exception)
            {
                // No raw paths, saved content or underlying command output.
                MessageBox.Show("The installed update check was refused. Keep its original stage and check the explicit disposable-account plan.", "Amplifier checks");
                Shutdown(1);
            }
            return;
        }
        if (e.Args.FirstOrDefault() == "--workspace-self-test" && e.Args.Length <= 2)
        {
            var results = e.Args.Length == 2 ? Path.GetFullPath(e.Args[1]) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Amplifier for Windows Preview", "native-checks");
            // The synthetic fixture must also retain failures raised from native
            // window callbacks outside the awaited test body. This does not handle
            // or suppress the exception, or touch normal application startup.
            DispatcherUnhandledException += (_, failure) => {
                Directory.CreateDirectory(results);
                File.WriteAllText(Path.Combine(results, "workspace-callback-failure.txt"), failure.Exception.ToString());
            };
            try { await WorkspaceChecks.RunAsync(results); Shutdown(0); }
            catch (Exception error) { Directory.CreateDirectory(results); File.WriteAllText(Path.Combine(results, "workspace-failure.txt"), error.ToString()); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--self-test", StringComparer.Ordinal))
        {
            var results = e.Args.Length == 2 ? Path.GetFullPath(e.Args[1]) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Amplifier for Windows Preview", "native-checks");
            try { InstalledUpdateChecks.CheckInputReader(); NativeChecks.Run(results);Shutdown(0); }
            catch (Exception error) { Directory.CreateDirectory(results);File.WriteAllText(Path.Combine(results, "failure.txt"), error.ToString());Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--interaction-test", StringComparer.Ordinal))
        {
            var results = e.Args.Length == 2 ? Path.GetFullPath(e.Args[1]) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Amplifier for Windows Preview", "native-checks");
            try { await InteractionChecks.RunAsync(results);Shutdown(0); }
            catch (Exception error) { Directory.CreateDirectory(results);File.WriteAllText(Path.Combine(results,"interaction-failure.txt"),error.ToString());Shutdown(1); }
            return;
        }
        var preview = e.Args.Contains("--preview", StringComparer.Ordinal);
        var registrationRequest = e.Args.FirstOrDefault() is "--register-installation" or "--background-installation";
        try
        {
            var activation = ClientActivation.Parse(e.Args);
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
            // A first registration has no presentation to replace. Complete it
            // before admitting another activation into this process.
            if (activation.InstallationKey != null)
            {
                await controller.ActivateNative(activation);
                if (!activation.Workspace.Background) { Shutdown(); return; }
            }
            var restoredRestart = await controller.RestoreAppRestart();
            controller.Start();
            activationPipe = new ActivationPipe(pipeName, command => Dispatcher.InvokeAsync(() => controller.ActivateNative(command)).Task.Unwrap());
            // Restoring an intentionally empty workspace set must not open/start
            // the preferred local computer. A new explicit destination still acts.
            if (activation.InstallationKey == null && !(restoredRestart && activation.Workspace == new WorkspaceActivation()))
                await controller.ActivateNative(activation);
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
