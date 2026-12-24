using Amplifier.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Amplifier.Windows;

internal sealed class ServiceRuntime(Registration registration, HostTransport transport) : IDisposable
{
    public Registration Registration = registration;
    public HostTransport Transport { get; } = transport;
    public CancellationTokenSource Cancellation { get; } = new();
    public Observation? Observation;
    public NoticeDetails Details { get; } = new();
    public string Status = "Connecting…";
    public bool Sending;
    public bool SyncingDismissals;
    public string? DismissalStatus;
    public void Dispose() { Cancellation.Cancel();Transport.Dispose();Cancellation.Dispose(); }
}

internal sealed class LocalServiceUnavailableException(string message) : InvalidOperationException(message);

internal sealed class ClientController : IDisposable
{
    public bool Preview { get; }
    public Preferences Preferences { get; }
    public Outbox Outbox { get; }
    private readonly string preferencePath;
    private readonly CredentialStore credentials;
    private readonly Dictionary<string, ServiceRuntime> services = new();
    private readonly Forms.NotifyIcon tray;
    private readonly TempoWindow tempo;
    private readonly WorkspaceWindows workspaces;
    private readonly IInstalledLocalService localService;
    private bool localBusy;
    private TaskCompletionSource<LocalServiceObservation?>? localStatusCheck;
    private bool PassiveLocalCheckActive => localStatusCheck != null;
    private LocalRecoveryDialog? recoveryDialog;
    internal Func<string, Task<LocalRecoveryChoice>>? RecoveryPrompt { get; set; }
    internal Func<Registration, Task>? WorkspaceBrowserSetup { get; set; }
    private bool nativeBusy, nativeReading;
    private readonly HashSet<object> nativeObservers = new();
    private CancellationTokenSource? nativeObservation, nativeRestart;
    private LocalInstallation? nativeUpdateToFinish;
    internal NativeMaintenance? NativeMaintenance { get; private set; }
    internal string? NativeUpdateMessage { get; private set; }
    internal bool NativeUpdateBusy => nativeBusy;
    private bool UnobservedNativeRequest => Preferences.LocalInstallation?.NativeRequest is { Action: "updates.install" } intent
        && NativeMaintenance?.NativeUpdate?.RequestId != intent.Id;
    internal bool CanCheckNative => !Preview && !disposed && !nativeBusy && !localBusy
        && !workspaces.Restarting && Preferences.LocalInstallation != null && !UnobservedNativeRequest;
    internal bool CanUpdateNative => CanCheckNative && NativeMaintenance?.CanInstall == true
        && NativeOperationSettled(NativeMaintenance);
    private static bool NativeOperationSettled(NativeMaintenance current) => current.NativeUpdate is null
        or { Status: "current" or "installed" or "failed" or "cancelled" or "rejected" or "unavailable" };
    internal bool CanFinishNative => CanCheckNative && NativeMaintenance?.CanFinishNative == true;
    internal string NativeUpdateStatus => NativeUpdateMessage
        ?? (UnobservedNativeRequest ? "The previous app update has not confirmed its result. Its saved request is being checked; it will not be sent again."
            : Preferences.LocalInstallation == null ? "Connect this PC's installed Amplifier service to check app updates."
            : NativeMaintenance?.NativeUpdate is { CanRestart: true } prepared && NativeMaintenance.Channel != prepared.Channel
                ? "An app update was prepared for " + prepared.Channel + ". Choose that update channel to finish it. Your current app is unchanged."
            : NativeMaintenance?.CurrentStatus is { } current ? current.Title + "\n" + current.Detail
            : "No update check has been made here.");
    private bool quitting;
    private Task<(bool Ready, string? FailureMessage)>? localStartup;
    public string? LocalServiceMessage { get; private set; }
    internal LocalServiceObservation? LocalObservation { get; private set; }
    internal bool CanRetryLocal => !Preview && !disposed && !nativeBusy && !workspaces.Restarting
        && Preferences.LocalInstallation != null && (!localBusy || PassiveLocalCheckActive);
    internal string DesktopVersion => typeof(ClientController).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(ClientController).Assembly.GetName().Version?.ToString() ?? "Version unavailable";
    internal string LocalStatus => Preferences.LocalInstallation == null ? "No Amplifier installation is connected on this PC."
        : localBusy ? "Checking Amplifier on this PC…" : LocalServiceMessage
        ?? (LocalObservation is { } observed ? "Amplifier on this PC is " + (observed.Ready ? "running" : observed.State) + "." : "Check the service on this PC.");
    internal bool CanChangeLocal(string action) => !Preview && !localBusy && !nativeBusy && !workspaces.Restarting && Preferences.LocalInstallation != null
        && LocalObservation?.Allows(action) == true;
    internal string LocalTrayStatus => Preferences.LocalInstallation == null ? "This PC · Not connected"
        : localBusy ? "This PC · Checking service…"
        : LocalObservation?.Ready == true ? "This PC · Running"
        : LocalObservation?.State == "stopped" ? "This PC · Stopped" : "This PC · Needs attention";
    private bool disposed;
    private readonly SharedDismissals dismissals;
    public event Action? Changed;
    public IReadOnlyList<NoticeRow> Rows { get; private set; } = [];
    public IReadOnlyList<NoticeRow> AllRows { get; private set; } = [];
    public IReadOnlyList<ServiceRuntime> Services => Preferences.Services.Select(x => services.GetValueOrDefault(x.Id)).Where(x => x != null).Cast<ServiceRuntime>().ToArray();
    public string BubbleCountLabel => Rows.Count + (Rows.Count == 1 ? " chat" : " chats");
    public int Working => Services.Where(x => x.Observation != null).Sum(x => x.Observation!.Sessions.Count(s => (s.Execution || s.Preparing) && (s.AgentCreated != true || s.Pinned)));
    public bool Connected => Services.Any(x => x.Observation != null);
    public bool Connecting => Services.Any(x => x.Status == "Connecting…");
    public ClientController(string directory, bool preview = false, IInstalledLocalService? localService = null)
    {
        Preview = preview;
        this.localService = localService ?? new InstalledLocalService();
        preferencePath = Path.Combine(directory, "preferences.json");
        dismissals = new SharedDismissals(Path.Combine(directory, "dismissals.json"));
        _ = dismissals.Entries; // Preserve/report a corrupt journal; never reset silently.
        Preferences = AtomicFile.Read(preferencePath, Preferences.ForNewUser);
        if (Preferences.Version != 1 || Preferences.Services.Select(x => x.Id).Distinct().Count() != Preferences.Services.Count)
            throw new InvalidDataException("Unsupported or corrupt saved service catalog.");
        foreach (var service in Preferences.Services) _ = new Endpoint(service.Address);
        if (Preferences.LocalInstallation is { } local &&
            (Preferences.Services.SingleOrDefault(x => x.Id == local.RegistrationId) is not { } computer
                || new Endpoint(computer.Address) != new Endpoint(local.Origin)
                || local.PendingAction is not (null or "start" or "stop" or "restart")
                || local.LastUnconfirmedAction is not (null or "start" or "stop" or "restart")
                || local.NativeRequest is { IsValid: false }))
            throw new InvalidDataException("The saved local installation does not match its computer registration.");
        credentials = new CredentialStore(Path.Combine(directory, "credentials"));
        Outbox = new Outbox(Path.Combine(directory, "outbox.json"));
        _ = Outbox.Entries; // Validate recovery data before admitting any new input.
        tray = new Forms.NotifyIcon { Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "amplifier.ico")), Text = "Amplifier" };
        tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        tray.ContextMenuStrip.Opening += async (_, _) => await CheckLocalStatus();
        tray.DoubleClick += (_, _) => OpenDefault();
        tempo = new TempoWindow(this);
        workspaces = new WorkspaceWindows(this, directory);
    }
    public void Start()
    {
        tray.Visible = true;
        if (Preview)
        {
            Preferences.Services = [new Registration("11111111111111111111111111111111", "https://preview.example", "Preview", "synthetic")];
            var service = Preferences.Services[0];
            var runtime = new ServiceRuntime(service, new HostTransport(new Endpoint(service.Address)));
            runtime.Status = "Synthetic activity · no network";
            runtime.Observation = new Observation("synthetic", "preview", [new Session("sample", "Preview animation", "working", false, false, new(true, false, false))],
                [new Notice("ready", "sample1", "completion", new("session", "sample"), false, false, "Amplifier preview", "Synthetic activity — no computers connected", false, false)], new(1, 0, 0, 1, 0));
            services.Add(service.Id, runtime);
        }
        else foreach (var service in Preferences.Services) Connect(service);
        Refresh();
        if (!Preferences.HideTempo) tempo.Show();
    }
    public void Save() => AtomicFile.Write(preferencePath, Preferences);
    public void PreferencesChanged() { Save();Refresh(); }
    public async void OpenSettings()
    {
        if (workspaces.Restarting || nativeRestart != null) await CancelAppRestart();
        workspaces.OpenSettings();
        _ = CheckLocalStatus();
    }
    internal async void OpenLocalSettings()
    {
        if (workspaces.Restarting || nativeRestart != null) await CancelAppRestart();
        var local = Preferences.LocalInstallation is { } binding
            ? Preferences.Services.SingleOrDefault(x => x.Id == binding.RegistrationId) : null;
        if (local != null) workspaces.OpenLocalSettings(local);
        else workspaces.OpenSettings();
        _ = CheckLocalStatus();
    }
    internal bool CanOpenHostSettings(Registration captured) => !Preview
        && Preferences.Services.Any(x => x.Id == captured.Id && x.Address == captured.Address && x.HostIdentity == captured.HostIdentity)
        && (Preferences.LocalInstallation?.RegistrationId != captured.Id
            || !localBusy && LocalObservation?.Ready == true);
    internal bool HasLocalMaintenance(Registration captured) => Preferences.LocalInstallation is { } binding
        && binding.RegistrationId == captured.Id && new Endpoint(captured.Address) == new Endpoint(binding.Origin)
        && CanOpenHostSettings(captured);
    internal void OpenRepairGuide() => Open(new Uri("https://github.com/microsoft/amplifier-unified/blob/main/docs/INSTALL.md#windows"));
    public void Open(Uri url)
    {
        if (!url.IsAbsoluteUri || url.UserInfo.Length != 0 || url.Scheme is not ("https" or "http")
            || LocalBrowserEntry.HasTicket(url)) return;
        try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); }
        catch { MessageBox.Show("Windows could not open the browser. Your chat has not been marked read.", "Amplifier"); }
    }
    public async void Activate(WorkspaceActivation activation) => await ActivateAsync(activation);
    internal async Task ActivateAsync(WorkspaceActivation activation)
    {
        // A new explicit destination supersedes app restart, never becomes a
        // saved replay. Passive background observation does not cancel it.
        if (workspaces.Restarting || nativeRestart != null)
        {
            if (activation.Background) return;
            await CancelAppRestart();
        }
        if (activation.Background) { await CheckLocalStatus(); return; }
        if (activation.Settings || Preview || Preferences.Services.Count == 0 && activation.ComputerId == null) { OpenSettings(); return; }
        try
        {
            if (activation.ComputerId == null && activation.ChatId == null && !activation.NewWindow)
            {
                if (workspaces.Restarting) return;
                if (workspaces.Resume() is { } resumed)
                {
                    if (resumed.StartupState == StartupStage.Failed && !resumed.StartupRequestPending
                        && resumed.StartupRegistration is { } failedLocal
                        && failedLocal.Id == Preferences.LocalInstallation?.RegistrationId)
                        await RetryStartup(resumed, failedLocal);
                    return;
                }
            }
            var selected = WorkspacePolicy.Resolve(Preferences.Services, Preferences.PreferredId, activation.ComputerId);
            if (!activation.NewWindow && activation.ChatId == null && workspaces.FindStartupWindow(selected) is { } pending)
            {
                pending.BringForward();
                if (pending.StartupState == StartupStage.Failed && !pending.StartupRequestPending
                    && selected.Id == Preferences.LocalInstallation?.RegistrationId)
                    await RetryStartup(pending, selected);
                return;
            }
            if (activation.ChatId == null && !workspaces.HasWindow(selected.Id))
            {
                var opening = workspaces.BeginStartup(selected, activation.NewWindow);
                // Repeated activation brings forward the same pending/failure panel.
                if (!opening.StartupRequestPending) await SelectComputer(opening, selected);
                return;
            }
            await PrepareComputer(selected);
            if (activation.ChatId is { } chat) workspaces.OpenChat(selected, chat, activation.NewWindow);
            else workspaces.Open(selected, newWindow: activation.NewWindow);
        }
        catch (LocalServiceUnavailableException error)
        {
            await PresentLocalRecoveryAsync(error.Message, () => ActivateAsync(activation));
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Amplifier");
        }
    }
    internal async Task PresentLocalRecoveryAsync(string message, Func<Task> onRetry)
    {
        if (disposed) return;
        if (RecoveryPrompt is { } prompt)
        {
            var choice = await prompt(message);
            if (disposed) return;
            if (choice == LocalRecoveryChoice.Retry) await onRetry();
            else if (choice == LocalRecoveryChoice.OpenSettings) OpenLocalSettings();
            return;
        }
        void Handle(LocalRecoveryChoice choice)
        {
            if (disposed) return;
            if (choice == LocalRecoveryChoice.Retry) _ = onRetry();
            else if (choice == LocalRecoveryChoice.OpenSettings) OpenLocalSettings();
        }
        if (recoveryDialog != null)
        {
            recoveryDialog.Update(message, Handle);
            recoveryDialog.BringForward();
            return;
        }
        var dialog = new LocalRecoveryDialog(message, Handle);
        recoveryDialog = dialog;
        dialog.Closed += (_, _) => { if (ReferenceEquals(recoveryDialog, dialog)) recoveryDialog = null; };
        dialog.BringForward();
    }
    internal async Task ActivateNative(ClientActivation activation)
    {
        if ((workspaces.Restarting || nativeBusy) && activation.InstallationKey != null)
            throw new InvalidOperationException("Amplifier is preparing to restart its windows. Try again when it has reopened.");
        if (activation.InstallationKey is not { } key) { Activate(activation.Workspace); return; }
        await RegisterInstalled(key);
        if (activation.Workspace.Background) Activate(activation.Workspace);
        // Setup waits for registration, then separately offers the ordinary app launch.
    }
    private async Task<LocalServiceObservation?> WaitForPassiveLocalCheckAsync()
    {
        LocalServiceObservation? observed = null;
        while (localStatusCheck is { } active)
            observed = await active.Task;
        return observed;
    }
    internal async Task CheckLocalStatus()
    {
        if (localStatusCheck is { } active) { await active.Task; return; }
        if (Preview || disposed || Preferences.LocalInstallation is not { } binding || localBusy) return;
        var pending = new TaskCompletionSource<LocalServiceObservation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        localStatusCheck = pending;
        localBusy = true;
        LocalServiceObservation? result = null;
        try
        {
            Refresh();
            result = await ObserveLocal(binding);
            LocalServiceMessage = result.Ready ? null : "Amplifier on this PC is " + result.State + ".";
        }
        catch (Exception error) { LocalObservation = null; LocalServiceMessage = error.Message; }
        finally
        {
            localStatusCheck = null;
            localBusy = false;
            try { if (!disposed) Refresh(); }
            finally { pending.TrySetResult(result); }
        }
    }
    internal async Task RetryLocalConnection()
    {
        if (!CanRetryLocal || Preferences.LocalInstallation is not { } initialBinding) return;
        var registrationId = initialBinding.RegistrationId;
        var awaitedPassive = PassiveLocalCheckActive;
        var passiveResult = await WaitForPassiveLocalCheckAsync();
        if (disposed || nativeBusy || workspaces.Restarting
            || Preferences.LocalInstallation is not { } binding || binding.RegistrationId != registrationId || localBusy) return;
        if (!awaitedPassive || passiveResult is not { Ready: true } || LocalObservation != passiveResult)
            await CheckLocalStatus();
        if (disposed || nativeBusy || workspaces.Restarting
            || Preferences.LocalInstallation is not { } verified || verified.RegistrationId != registrationId) return;
        var selected = Preferences.Services.SingleOrDefault(x => x.Id == verified.RegistrationId);
        if (selected == null) return;
        if (workspaces.FindStartupWindow(selected) is { } startupWindow)
        {
            startupWindow.BringForward();
            if (startupWindow.StartupRequestPending) return;
            if (LocalObservation is { Ready: true })
            {
                // Tray recovery is observe-only. Reuse this verified readiness;
                // SelectComputer/RetryStartup may auto-start a stopped service.
                var generation = startupWindow.BeginStartup(selected);
                startupWindow.StartupPrepared();
                startupWindow.StartupProgress(StartupStage.LoadingWorkspace);
                startupWindow.PresentPrepared(selected, generation);
            }
            else startupWindow.StartupFailed(LocalServiceMessage ?? LocalStatus,
                LocalObservation?.Allows("start") == true ? "Start Amplifier" : null);
            return;
        }
        if (workspaces.FindOfflineWindow(selected) is { } offlineWindow)
        {
            offlineWindow.BringForward();
            if (offlineWindow.CanReconnect) await offlineWindow.ReconnectSettings(checkLocalStatus: false);
            return;
        }
        if (LocalObservation is { Ready: true })
        {
            try { workspaces.Open(selected); }
            catch (Exception error) { MessageBox.Show(error.Message, "Amplifier"); }
            return;
        }
        await PresentLocalRecoveryAsync(LocalServiceMessage ?? LocalStatus, RetryLocalConnection);
    }
    internal void ObserveNativeUpdates(object viewer, bool visible)
    {
        if (visible && !Preview && !disposed) nativeObservers.Add(viewer);
        else nativeObservers.Remove(viewer);
        UpdateNativeObservation();
    }
    private void UpdateNativeObservation()
    {
        if (disposed || nativeObservers.Count == 0 && nativeUpdateToFinish == null)
        { nativeObservation?.Cancel(); nativeObservation = null; return; }
        if (nativeObservation != null) return;
        nativeObservation = new CancellationTokenSource();
        _ = ObserveNativeUpdates(nativeObservation);
    }
    private async Task ObserveNativeUpdates(CancellationTokenSource observation)
    {
        try
        {
            while (!observation.IsCancellationRequested)
            {
                await CheckNativeStatus();
                await Task.Delay(TimeSpan.FromSeconds(3), observation.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { observation.Dispose(); }
    }
    internal async Task CheckNativeStatus()
    {
        if (nativeUpdateToFinish is { } capturedUpdate
            && (Preferences.LocalInstallation is not { } installation
                || installation with { NativeRequest = capturedUpdate.NativeRequest } != capturedUpdate))
        {
            nativeUpdateToFinish = null;
            UpdateNativeObservation();
        }
        if (Preview || disposed || nativeBusy || nativeReading || localBusy || workspaces.Restarting
            || Preferences.LocalInstallation is not { } binding) return;
        nativeReading = true;
        try
        {
            var current = await localService.Maintenance(binding);
            if (disposed || !ReferenceEquals(Preferences.LocalInstallation, binding)) return;
            NativeMaintenance = current;
            if (binding.NativeRequest is { Action: "updates.install" } intent)
            {
                // Exact host correlation replaces the transport record. After a
                // lost reply or app restart, current owner eligibility can also
                // release it for a new explicit action; it does not complete or
                // replay the old request. Keep an accepted live continuation and
                // every active/unknown native operation with their real owners.
                if (current.NativeUpdate?.RequestId == intent.Id
                    || nativeUpdateToFinish == null && NativeOperationSettled(current)
                        && (current.CanInstall || current.CurrentStatus?.Status == "current"
                            && current.Phase is "idle" or "checked" or "installed"))
                    LocalBinding(binding with { NativeRequest = null });
            }
            NativeUpdateMessage = null;
        }
        catch (Exception)
        {
            if (!disposed && ReferenceEquals(Preferences.LocalInstallation, binding))
            {
                NativeMaintenance = null;
                NativeUpdateMessage = "App update status is unavailable. Check this PC's service or use Repair; it has not been started or stopped.";
            }
        }
        finally { nativeReading = false; if (!disposed) Refresh(); }
        if (nativeUpdateToFinish is not { NativeRequest: { } acceptedIntent } captured) return;
        if (Preferences.LocalInstallation is not { } selected
            || selected with { NativeRequest = acceptedIntent } != captured)
        {
            nativeUpdateToFinish = null;
            UpdateNativeObservation();
            return;
        }
        // A service restart can temporarily lose a read of this same Update.
        // Keep only the accepted intent; never resubmit its command.
        if (NativeMaintenance == null) return;
        if (NativeMaintenance.NativeUpdate is not { } request || request.RequestId != acceptedIntent.Id) return;
        if (request.Status is "waiting-for-service" or "preparing") return;
        // Consume this process's explicit Update intent once. A failed or
        // cancelled reopen remains an explicit recovery, never a timer retry.
        nativeUpdateToFinish = null;
        UpdateNativeObservation();
        if (CanFinishNative) await ReopenForNativeUpdate();
    }
    internal async Task RunNativeCommand(string action)
    {
        if (action is not ("updates.check" or "updates.install")) throw new ArgumentException("Unsupported app update action.");
        if (!(action == "updates.check" ? CanCheckNative : CanUpdateNative)
            || Preferences.LocalInstallation is not { } binding) return;
        nativeBusy = true; NativeUpdateMessage = action == "updates.check" ? "Requesting an app update check…" : "Requesting the app update…"; Refresh();
        LocalInstallation? pending = null;
        var saved = false;
        try
        {
            var intent = new NativeCommandIntent(Guid.NewGuid().ToString("N"), action);
            pending = binding with { NativeRequest = intent };
            LocalBinding(pending); // A failed save cannot launch a command.
            saved = true;
            var receipt = await localService.NativeCommand(pending, intent);
            if (disposed || !ReferenceEquals(Preferences.LocalInstallation, pending)) return;
            if (receipt.Accepted == false) LocalBinding(pending with { NativeRequest = null });
            if (action == "updates.install" && receipt.Accepted == true)
            {
                if (NativeMaintenance?.NativeApplication != null) nativeUpdateToFinish = pending;
                else
                {
                    // A service-only installation has no desktop finish to
                    // correlate. Acceptance ends this command, not the update.
                    LocalBinding(pending with { NativeRequest = null });
                    NativeMaintenance = null;
                }
            }
            NativeUpdateMessage = receipt.Status == "accepted"
                ? action == "updates.check" ? "Check requested. The current observed status is shown below." : "Updating this installation. Amplifier will reopen if its desktop app changes."
                : receipt.Message;
        }
        catch (ServiceCommandNotStarted)
        {
            if (pending != null && ReferenceEquals(Preferences.LocalInstallation, pending))
            {
                try { LocalBinding(binding); }
                catch (Exception)
                { NativeUpdateMessage = "The app update command did not start, but its saved request could not be cleared. Use Repair if its status remains unavailable."; return; }
            }
            NativeUpdateMessage = "The app update command did not start. Check this PC's service, then try again.";
        }
        catch (Exception)
        {
            NativeUpdateMessage = saved ? "The app update request has not confirmed its result. Its saved request is kept; nothing will be sent again automatically."
                : "The app update request could not be saved. No update command was sent.";
        }
        finally { nativeBusy = false; if (!disposed) { Refresh(); UpdateNativeObservation(); } }
    }
    internal async Task ReopenForNativeUpdate()
    {
        if (!CanFinishNative || Preferences.LocalInstallation is not { } binding
            || NativeMaintenance?.NativeUpdate is not { CanRestart: true } request) return;
        nativeUpdateToFinish = null;
        UpdateNativeObservation();
        nativeBusy = true;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        nativeRestart = cancellation;
        INativeUpdateFinish? finish = null;
        var committed = false;
        NativeUpdateMessage = "Preparing to reopen the app. Your service and its work will keep running."; Refresh();
        try
        {
            finish = await localService.FinishNative(binding, request);
            await finish.Ready(cancellation.Token);
            if (!ReferenceEquals(Preferences.LocalInstallation, binding) || cancellation.IsCancellationRequested)
                throw new InvalidOperationException("The local installation changed before reopening.");
            if (!await PrepareAppRestart(cancellation.Token))
                throw new InvalidOperationException("Save unfinished edits or finish signing in before reopening the app.");
            // No await or message loop between final readiness, COMMIT and exit.
            // Once pipe emission begins, even uncertain delivery must exit now:
            // a committed helper must never wait for a later unrelated quit.
            if (cancellation.IsCancellationRequested || !ReferenceEquals(Preferences.LocalInstallation, binding)
                || !AppRestartReady || !workspaces.CommitRestart())
                throw new InvalidOperationException("A workspace changed before reopening. Your windows remain open.");
            committed = true;
            try { finish.Commit(); }
            catch (Exception) { /* Keep the checkpoint; uncertain COMMIT never resumes normal app use. */ }
            Application.Current.Shutdown();
        }
        catch (Exception) when (!committed)
        {
            NativeUpdateMessage = "The app could not safely reopen. Save unfinished edits or finish signing in, then choose Reopen to finish. Your service is unchanged.";
        }
        finally
        {
            if (!committed) await CancelAppRestart();
            finish?.Dispose();
            nativeRestart = null; nativeBusy = false;
            if (!disposed && !committed) Refresh();
        }
    }
    internal async Task<Registration> RegisterInstalled(string key)
    {
        if (Preview || localBusy || nativeBusy) throw new InvalidOperationException("Amplifier is still checking its local installation. Try opening it when setup finishes.");
        localBusy = true;
        try
        {
            // Only the installer's exact Windows app record chooses an executable.
            var installation = localService.Discover().SingleOrDefault(x => x.RegistryKey == key)
                ?? throw new InvalidOperationException("Run Amplifier Setup to restore its installed-app entry.");
            var previous = Preferences.LocalInstallation;
            if (previous != null && (previous.RegistryKey != key || previous.Root != installation.Root || previous.Launcher != installation.Launcher))
                throw new InvalidOperationException("This app already manages another installation. Its settings have been kept.");
            var observed = await localService.Observe(installation, previous);
            if (disposed || Preferences.LocalInstallation != previous)
                throw new InvalidOperationException("The local computer changed while setup was being checked. Its settings have been kept.");
            if (previous != null) return Preferences.Services.Single(x => x.Id == previous.RegistrationId);
            return BindInstalled(installation, observed, makePreferred: false);
        }
        finally { localBusy = false; }
    }
    private Registration BindInstalled(InstalledService installation, LocalServiceObservation observed, bool makePreferred)
    {
        var computer = new Registration(Guid.NewGuid().ToString("N"), observed.Origin, "This PC");
        var preferred = Preferences.PreferredId;
        Preferences.Services.Add(computer);
        if (makePreferred || preferred == null) Preferences.PreferredId = computer.Id;
        Preferences.LocalInstallation = new(computer.Id, installation.RegistryKey, installation.Root, installation.Launcher, observed.Home, observed.Origin);
        try { Save(); }
        catch { Preferences.Services.Remove(computer); Preferences.PreferredId = preferred; Preferences.LocalInstallation = null; throw; }
        Refresh();
        return computer;
    }
    public void OpenDefault() => Activate(new());
    public void OpenComputer(string id, bool newWindow = false) => Activate(new(id, NewWindow: newWindow));
    internal async Task<Uri?> LocalWorkspaceEntry(Registration registration, Uri destination, Func<bool>? selectionCurrent = null)
    {
        var binding = Preferences.LocalInstallation;
        if (binding == null || binding.RegistrationId != registration.Id) return null;
        bool Unchanged() => !disposed && (selectionCurrent?.Invoke() ?? true) && !localBusy && LocalObservation?.Ready == true
            && ReferenceEquals(Preferences.LocalInstallation, binding)
            && Preferences.Services.Any(x => x.Id == registration.Id && x.Address == registration.Address
                && x.HostIdentity == registration.HostIdentity)
            && new Endpoint(registration.Address) == new Endpoint(binding.Origin);
        if (!Unchanged())
            throw new InvalidOperationException("The local computer changed while it was opening.");
        var entry = await localService.BrowserEntry(binding, destination);
        if (!Unchanged()) throw new InvalidOperationException("The local computer changed while it was opening.");
        return entry;
    }
    internal async Task RetryStartup(WorkspaceWindow window, Registration selected)
    {
        if (!window.StartupCurrent || window.StartupRequestPending) return;
        await SelectComputer(window, selected);
    }
    private async Task SelectComputer(WorkspaceWindow window, Registration selected)
    {
        var generation = window.BeginStartup(selected);
        bool Current() => window.SelectionCurrent(generation);
        try
        {
            await window.PaintStartup();
            if (!Current()) return;
            await PrepareComputer(selected, stage => { if (Current()) window.StartupProgress(stage); });
            if (!Current()) return;
            window.StartupPrepared();
            window.StartupProgress(StartupStage.LoadingWorkspace);
            window.PresentPrepared(selected, generation);
        }
        catch (Exception error)
        {
            if (Current()) window.StartupFailed(error.Message);
        }
    }
    private async Task PrepareComputer(Registration selected, Action<StartupStage>? progress = null)
    {
        if (selected.Id == Preferences.LocalInstallation?.RegistrationId && !workspaces.HasWindow(selected.Id))
        {
            progress?.Invoke(StartupStage.ConnectingLocal);
            var startup = localStartup is { IsCompleted: false } active ? active : (localStartup = EnsureLocalRunningCore(progress));
            (bool Ready, string? FailureMessage) result;
            try { result = await startup; }
            finally { if (ReferenceEquals(localStartup, startup)) localStartup = null; }
            if (!result.Ready) throw new LocalServiceUnavailableException(result.FailureMessage ?? "Amplifier is opening on this PC. Please wait a moment.");
        }
        if (!Preferences.Services.Any(x => x.Id == selected.Id && x.Address == selected.Address && x.HostIdentity == selected.HostIdentity))
            throw new InvalidOperationException("This computer changed while it was opening. Choose it again in Settings.");
    }
    internal async Task SwitchComputer(WorkspaceWindow window, string id)
    {
        var selected = WorkspacePolicy.Resolve(Preferences.Services, Preferences.PreferredId, id);
        await SelectComputer(window, selected);
    }
    public void OpenChat(NoticeRow row)
    {
        if (Preview) { OpenSettings();return; }
        var service = Preferences.Services.FirstOrDefault(x => x.Id == row.RegistrationId && x.HostIdentity == row.HostIdentity);
        if (service != null) Activate(new(service.Id, row.SessionId));
    }
    public void AddComputer(Endpoint endpoint, string label)
    {
        if (Preview) return;
        var registration = new Registration(Guid.NewGuid().ToString("N"), endpoint.ToString(), label.Trim());
        var preferred = Preferences.PreferredId;
        Preferences.Services.Add(registration); Preferences.PreferredId ??= registration.Id;
        try { Save(); }
        catch { Preferences.Services.Remove(registration); Preferences.PreferredId = preferred; throw; }
        Refresh(); OpenComputer(registration.Id);
    }
    public void Rename(Registration registration, string name)
    {
        var index = Preferences.Services.FindIndex(x => x.Id == registration.Id);
        if (index < 0 || name.Length > 100) return;
        var updated = registration with { Name = name.Trim() };
        Preferences.Services[index] = updated; Save();
        if (services.TryGetValue(registration.Id, out var runtime)) runtime.Registration = updated;
        Refresh();
    }
    public void Prefer(Registration registration) { Preferences.PreferredId = registration.Id; PreferencesChanged(); }
    public async Task UseThisPC()
    {
        if (Preview || localBusy || nativeBusy) return;
        if (Preferences.LocalInstallation is { } saved) { OpenComputer(saved.RegistrationId); return; }
        localBusy = true;
        try
        {
            var installations = localService.Discover();
            if (installations.Count != 1) throw new InvalidOperationException(installations.Count == 0
                ? "Install Amplifier on this PC first, then choose Use this PC."
                : "More than one Amplifier installation is registered. Open the installation you want from its existing shortcut.");
            var installation = installations[0]; var observed = await localService.Observe(installation);
            if (MessageBox.Show("Use Amplifier installed on this PC? Opening this app will start its service when needed. Quit will offer to stop it. Your other computers stay independent.",
                "Amplifier", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            BindInstalled(installation, observed, makePreferred: true);
        }
        finally { localBusy = false; }
        if (Preferences.LocalInstallation is { } current) OpenComputer(current.RegistrationId);
    }
    private void LocalBinding(LocalInstallation value)
    {
        if (Preferences.LocalInstallation?.RegistrationId != value.RegistrationId) throw new InvalidOperationException("The local computer selection changed.");
        var previous = Preferences.LocalInstallation; Preferences.LocalInstallation = value;
        try { Save(); } catch { Preferences.LocalInstallation = previous; throw; }
    }
    private async Task<LocalServiceObservation> ObserveLocal(LocalInstallation binding, string? completedCommand = null)
    {
        var observed = await localService.Observe(new(binding.RegistryKey, binding.Root, binding.Launcher), binding);
        if (disposed || !ReferenceEquals(Preferences.LocalInstallation, binding)) throw new InvalidOperationException("The local computer changed while its service was being checked.");
        var reconciled = LocalServiceIntent.Reconcile(binding, observed, completedCommand);
        if (reconciled != binding) LocalBinding(reconciled);
        LocalObservation = observed;
        return observed;
    }
    private async Task ChangeLocal(string action, LocalServiceObservation observed)
    {
        var binding = Preferences.LocalInstallation ?? throw new InvalidOperationException("No managed local installation.");
        var pending = LocalServiceIntent.Begin(binding, action, observed); LocalBinding(pending); LocalObservation = null; Refresh();
        try { await localService.Change(pending, action); }
        catch (ServiceCommandNotStarted) { LocalBinding(binding); throw; }
        // A completed process alone cannot stand in for the canonical observed service outcome.
        var current = await ObserveLocal(pending, action);
        if (!current.Settles(action, commandCompleted: true)) throw new InvalidOperationException("Amplifier has not confirmed the service operation yet. Check its current status.");
    }
    internal async Task<bool> RunLocalAction(string action, Func<bool> confirm)
    {
        if (Preview || localBusy || nativeBusy || workspaces.Restarting || Preferences.LocalInstallation is not { } binding) return false;
        if (action is not ("start" or "stop" or "restart")) throw new ArgumentException("Unsupported service action.");
        localBusy = true; Refresh();
        try
        {
            var observed = await ObserveLocal(binding);
            if (action == "start" && observed.Ready || action == "stop" && observed.State == "stopped")
            { LocalServiceMessage = observed.Ready ? null : "Amplifier on this PC is stopped."; return true; }
            if (!observed.Allows(action))
                throw new InvalidOperationException("Check this PC's service before trying this action.");
            if (action != "start" && !confirm()) return false;
            await ChangeLocal(action, observed); LocalServiceMessage = null; return true;
        }
        catch (Exception error) { LocalObservation = null; LocalServiceMessage = error.Message; return false; }
        finally { localBusy = false; Refresh(); }
    }
    internal async void RequestLocalAction(string action)
    {
        await RunLocalAction(action, () => MessageBox.Show(
            (action == "restart" ? "Restart" : "Stop") + " Amplifier on this PC? Active work will be interrupted; your chats stay saved. Other computers keep running.",
            "Amplifier", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
    }
    internal async Task<bool> EnsureLocalRunning() => (await EnsureLocalRunningCore()).Ready;
    private async Task<(bool Ready, string? FailureMessage)> EnsureLocalRunningCore(Action<StartupStage>? progress = null)
    {
        if (disposed || workspaces.Restarting || nativeBusy)
            return (false, "Amplifier is updating or restarting. Please wait a moment.");
        if (Preferences.LocalInstallation is not { } initialBinding) return (true, null);
        var originalRegistrationId = initialBinding.RegistrationId;
        var awaitedPassive = PassiveLocalCheckActive;
        var passiveResult = await WaitForPassiveLocalCheckAsync();
        if (disposed || workspaces.Restarting || nativeBusy)
            return (false, "Amplifier is updating or restarting. Please wait a moment.");
        if (Preferences.LocalInstallation is not { } binding || binding.RegistrationId != originalRegistrationId)
            return (false, "The local computer changed while it was opening.");
        if (localBusy)
            return (false, "Amplifier is checking or updating its service on this PC. Please wait a moment.");
        if (awaitedPassive && passiveResult is { Ready: true } && LocalObservation == passiveResult)
        {
            LocalServiceMessage = null;
            return (true, null);
        }
        localBusy = true; Refresh();
        try
        {
            var observed = await ObserveLocal(binding);
            if (observed.Ready) { LocalServiceMessage = null; return (true, null); }
            if (observed.State != "stopped") throw new InvalidOperationException("Amplifier on this PC is not ready yet. Its installation may need attention.");
            progress?.Invoke(StartupStage.StartingLocalService);
            await ChangeLocal("start", observed);
            progress?.Invoke(StartupStage.ConnectingLocal);
            LocalServiceMessage = null; return (true, null);
        }
        catch (Exception error) { LocalObservation = null; LocalServiceMessage = error.Message; return (false, error.Message); }
        finally { localBusy = false; if (!disposed) Refresh(); }
    }
    internal async Task<bool> PrepareQuit(Func<bool> confirm)
    {
        await WaitForPassiveLocalCheckAsync();
        if (disposed || quitting || localBusy || nativeBusy || workspaces.Restarting) return false;
        if (Preferences.LocalInstallation is not { } binding) return true;
        quitting = true; localBusy = true;
        try
        {
            var observed = await ObserveLocal(binding);
            if (observed.State != "stopped")
            {
                if (!observed.Ready) throw new InvalidOperationException("Check this PC's service before stopping it.");
                if (!confirm()) return false;
                await ChangeLocal("stop", observed);
            }
            return true;
        }
        finally { quitting = false; localBusy = false; if (!disposed) Refresh(); }
    }
    public async void Quit()
    {
        try
        {
            if (await PrepareQuit(() => MessageBox.Show("Quit Amplifier and stop its service on this PC? Active work will be interrupted; your chats stay saved. Other computers will keep running.",
                "Quit Amplifier", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes))
                Application.Current.Shutdown();
        }
        catch (Exception error)
        {
            LocalServiceMessage = error.Message;
            if (MessageBox.Show("Amplifier couldn't confirm its local service stopped.\n\nQuit the app anyway? The service may keep running. Its status will be checked next time.",
                "Quit Amplifier", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                Application.Current.Shutdown();
        }
    }
    internal Task<bool> PrepareAppRestart(CancellationToken cancellation)
    {
        if (disposed || quitting || localBusy) return Task.FromResult(false);
        return workspaces.PrepareRestart(cancellation);
    }
    internal Task CancelAppRestart()
    {
        nativeRestart?.Cancel();
        return workspaces.CancelRestart();
    }
    internal void DispatchRestartCancellation(Action cancel) => _ = Application.Current.Dispatcher.InvokeAsync(cancel);
    internal bool AppRestartReady => !disposed && workspaces.ReadyToExit;
    internal async Task<bool> RestoreAppRestart()
    {
        var needsLocalObservation = Preferences.WorkspaceRestart is { } saved && Preferences.LocalInstallation is { } local
            && saved.RetainedFor(Preferences.Services).Any(x => x.Views.Any(view => view.RegistrationId == local.RegistrationId));
        // Restore the actual windows first. A slow owner read must not make an
        // app-only update/restart look like an unacknowledged taskbar click.
        var restored = workspaces.RestoreRestart(deferInitialization: needsLocalObservation);
        if (needsLocalObservation)
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            await CheckLocalStatus(); // Observe the existing owner; never EnsureLocalRunning.
            workspaces.ContinueRestore();
        }
        return restored;
    }
    internal bool ExitForAppRestart()
    {
        if (disposed || !workspaces.CommitRestart()) return false;
        // Ordinary native teardown only. In particular, never enter PrepareQuit:
        // the installed host and its active work are independent of this restart.
        Application.Current.Shutdown();
        return true;
    }
    public void Dismiss(NoticeRow row)
    {
        if (Preview) { Preferences.Dismissed[row.Key] = row.Fingerprint; Refresh(); return; }
        if (!services.TryGetValue(row.RegistrationId, out var runtime) || runtime.Registration.HostIdentity != row.HostIdentity || row.Dismissal == null) return;
        try { dismissals.SaveAll(runtime.Registration, row.VisibleStates); Refresh(); _ = SyncDismissalsAsync(runtime); }
        catch (Exception) { runtime.DismissalStatus = "Couldn't save dismissal — try again"; Changed?.Invoke(); }
    }
    private static DismissalDescriptor[] Descriptors(Observation snapshot) => snapshot.Notices.Select(x => x.Dismissal)
        .Concat(snapshot.Sessions.Select(x => x.Dismissal)).OfType<DismissalDescriptor>().ToArray();
    private async Task SyncDismissalsAsync(ServiceRuntime runtime)
    {
        if (runtime.SyncingDismissals || runtime.Observation == null) return;
        runtime.SyncingDismissals = true;
        try
        {
            foreach (var entry in dismissals.Entries.Where(x => SharedDismissals.Matches(x, runtime.Registration) && !x.Accepted).Take(20))
            {
                if (!services.TryGetValue(runtime.Registration.Id, out var current) || current != runtime) return;
                await new ObservationClient(runtime.Transport).DismissAsync(entry, runtime.Cancellation.Token);
                dismissals.Accepted(entry.RequestId);
            }
            runtime.DismissalStatus = null;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { runtime.DismissalStatus = "Dismissals waiting to sync"; }
        finally { runtime.SyncingDismissals = false; if (!disposed) Refresh(); }
    }
    public void ToggleTempo() { Preferences.HideTempo = !Preferences.HideTempo;Save();if (Preferences.HideTempo) tempo.Hide();else tempo.Show();Refresh(); }
    public string Status(string id) => id == Preferences.LocalInstallation?.RegistrationId && LocalServiceMessage != null ? LocalServiceMessage
        : services.TryGetValue(id, out var runtime) ? "Tempo · " + runtime.Status + (runtime.DismissalStatus == null ? "" : " · " + runtime.DismissalStatus)
        : Preferences.Services.FirstOrDefault(x => x.Id == id)?.Paused == true ? "Tempo disconnected" : "Workspace";
    public async Task RegisterAsync(Endpoint endpoint, string label, string token, CancellationToken cancellation, string? existingId = null)
    {
        if (Preview) throw new InvalidOperationException("Connections are disabled in the isolated preview.");
        var previous = existingId == null ? null : Preferences.Services.SingleOrDefault(x => x.Id == existingId);
        if (existingId != null && (previous == null || new Endpoint(previous.Address) != endpoint)) throw new InvalidOperationException("The selected computer changed. Nothing was connected.");
        if (previous?.HostIdentity != null) throw new InvalidOperationException("Tempo is already connected for this computer.");
        using var transport = new HostTransport(endpoint, token, Preferences.ClientId);
        var host = await new ObservationClient(transport).AttachAsync(previous?.HostIdentity, cancellation);
        var registration = new Registration(previous?.Id ?? Guid.NewGuid().ToString("N"), endpoint.ToString(), label.Trim(), host);
        cancellation.ThrowIfCancellationRequested();
        var previousPreferred = Preferences.PreferredId;
        credentials.Write(registration.Id, token);
        try { if (previous != null) Preferences.Services.Remove(previous); Preferences.Services.Add(registration);Preferences.PreferredId ??= registration.Id;Save(); }
        catch { Preferences.Services.Remove(registration); if (previous != null) Preferences.Services.Add(previous); Preferences.PreferredId = previousPreferred;credentials.Remove(registration.Id);throw; }
        if (services.Remove(registration.Id, out var old)) old.Dispose();
        Connect(registration);Refresh();
    }
    public void Pause(Registration registration)
    {
        if (Preview) return;
        if (services.GetValueOrDefault(registration.Id)?.Sending == true) throw new InvalidOperationException("Wait for the current message delivery before disconnecting.");
        var replacement = registration with { Paused = !registration.Paused };
        Preferences.Services[Preferences.Services.FindIndex(x => x.Id == registration.Id)] = replacement;Save();
        if (services.Remove(registration.Id, out var old)) old.Dispose();Connect(replacement);Refresh();
    }
    public void Forget(Registration registration)
    {
        if (Preview) return;
        if (registration.Id == Preferences.LocalInstallation?.RegistrationId && (localBusy || nativeBusy))
            throw new InvalidOperationException("Wait for the local service operation to finish before forgetting this computer.");
        if (services.GetValueOrDefault(registration.Id)?.Sending == true) throw new InvalidOperationException("Wait for current message delivery before forgetting this service.");
        var localNote = registration.Id == Preferences.LocalInstallation?.RegistrationId ? " Its service will keep running independently." : "";
        if (MessageBox.Show("Close this computer's windows and forget " + registration.Label + " on this PC? Save unfinished drafts first. Saved messages keep their original destination." + localNote, "Amplifier", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        workspaces.CloseRegistration(registration.Id);
        credentials.Remove(registration.Id);
        Preferences.Services.RemoveAll(x => x.Id == registration.Id);
        if (Preferences.LocalInstallation?.RegistrationId == registration.Id)
        { Preferences.LocalInstallation = null; NativeMaintenance = null; NativeUpdateMessage = null; }
        if (Preferences.PreferredId == registration.Id) Preferences.PreferredId = Preferences.Services.FirstOrDefault()?.Id;
        Save();if (services.Remove(registration.Id, out var old)) old.Dispose();Refresh();
    }
    public async Task SendAsync(PendingReply reply)
    {
        if (!services.TryGetValue(reply.RegistrationId, out var runtime) || runtime.Observation == null || runtime.Sending)
            throw new InvalidOperationException("The captured service is unavailable or already sending. Your message remains saved.");
        runtime.Sending = true;
        try { await Outbox.SendAsync(reply, runtime.Registration, runtime.Transport, runtime.Cancellation.Token); }
        finally { runtime.Sending = false;Changed?.Invoke(); }
    }
    public void Compose() { if (Preview) OpenSettings();else new ComposerWindow(this).Show(); }
    private void Connect(Registration registration)
    {
        if (registration.Paused || registration.HostIdentity == null) return;
        try
        {
            var runtime = new ServiceRuntime(registration, new HostTransport(new Endpoint(registration.Address), credentials.Read(registration.Id), Preferences.ClientId));
            services.Add(registration.Id, runtime);_ = PollAsync(runtime);
        }
        catch (Exception) { /* Saved registration is retained; UI exposes disconnected status. */ }
    }
    private async Task PollAsync(ServiceRuntime runtime)
    {
        var token = runtime.Cancellation.Token;var observer = new ObservationClient(runtime.Transport);var delay = 5;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await observer.AttachAsync(runtime.Registration.HostIdentity, token);
                var snapshot = await observer.PollAsync(token);
                if (!services.TryGetValue(runtime.Registration.Id, out var current) || current != runtime) return;
                runtime.Details.Reconcile(snapshot);runtime.Observation = snapshot;
                dismissals.Reconcile(runtime.Registration, Descriptors(snapshot));
                // Migrate only exact observed attention states. Historical work
                // labels cannot be translated into host-issued activity identity.
                foreach (var row in Presentation.Rows(runtime.Registration, snapshot, false))
                    if (row.Dismissal != null && Preferences.Dismissed.GetValueOrDefault(row.Key) == row.Fingerprint)
                    { dismissals.Save(runtime.Registration, row.Dismissal); Preferences.Dismissed.Remove(row.Key); Save(); }
                await SyncDismissalsAsync(runtime);runtime.Status = "Connected";delay = Preferences.HideTempo ? 15 : 5;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (HostException error) when (error.AuthenticationLost)
            {
                runtime.Observation = null;runtime.Status = "Connection approval required";Refresh();return;
            }
            catch (Exception error)
            {
                runtime.Observation = null;runtime.Status = error is InvalidDataException ? error.Message : "Unavailable — reconnecting";
                delay = Math.Min(60, Math.Max(5, delay * 2));
            }
            if (disposed || token.IsCancellationRequested) return;
            Refresh();
            if (tempo.NoticesVisible && runtime.Observation is { } observed)
            {
                try { await runtime.Details.FetchAsync(runtime.Transport, observed, Rows.Where(x => x.RegistrationId == runtime.Registration.Id).ToArray(), token); }
                catch (Exception) { /* Optional display enrichment never changes connection authority or membership. */ }
                if (disposed || token.IsCancellationRequested) return;
                Refresh();
            }
            try { await Task.Delay(TimeSpan.FromSeconds(delay + Random.Shared.NextDouble()), token); }
            catch (OperationCanceledException) { return; }
        }
    }
    private void Refresh()
    {
        if (disposed) return;
        AllRows = Services.Where(x => x.Observation != null).SelectMany(x => Presentation.Rows(x.Registration, x.Observation!, Preferences.IncludeWorking).Select(row => x.Details.Enrich(row, x.Observation!))).ToArray();
        Rows = Presentation.Sort(Presentation.ChatRows(AllRows.Where(x => Preview ? !Presentation.Dismissed(x, Preferences.Dismissed) : x.Dismissal == null || !dismissals.Hidden(services[x.RegistrationId].Registration, x.Dismissal))), Preferences.Services.Select(x => x.Id).ToArray(), Preferences.GroupByService);
        var menu = tray.ContextMenuStrip!;
        foreach (Forms.ToolStripItem item in menu.Items.Cast<Forms.ToolStripItem>().ToArray()) item.Dispose();
        menu.Items.Clear();
        menu.Items.Add(LocalTrayStatus).Enabled = false;
        if (Preferences.LocalInstallation != null)
        {
            foreach (var action in new[] { "start", "stop", "restart" })
                menu.Items.Add(char.ToUpperInvariant(action[0]) + action[1..] + " Amplifier on this PC", null,
                    (_, _) => RequestLocalAction(action)).Enabled = CanChangeLocal(action);
            menu.Items.Add("Retry / Reconnect", null, async (_, _) => await RetryLocalConnection()).Enabled = CanRetryLocal;
            menu.Items.Add(new Forms.ToolStripSeparator());
        }
        menu.Items.Add(Connected ? BubbleCountLabel + " · " + Working + " working"
            : Preferences.Services.Count + (Preferences.Services.Count == 1 ? " computer" : " computers")).Enabled = false;
        menu.Items.Add("Open Amplifier", null, (_, _) => OpenDefault());
        menu.Items.Add("New message…", null, (_, _) => Compose()).Enabled = !Preview;
        var serviceMenu = new Forms.ToolStripMenuItem("Computers");
        foreach (var registration in Preferences.Services)
            serviceMenu.DropDownItems.Add(registration.Label, null, (_, _) => OpenComputer(registration.Id));
        menu.Items.Add(serviceMenu);menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Preferences.HideTempo ? "Show Tempo" : "Hide Tempo", null, (_, _) => ToggleTempo());
        menu.Items.Add("Settings…", null, (_, _) => OpenSettings());
        menu.Items.Add("Quit Amplifier", null, (_, _) => Quit());
        tray.Text = Preview ? "Amplifier preview · synthetic activity" : Connected ? "Amplifier · " + BubbleCountLabel + " · " + Working + " working" : "Amplifier";
        tempo.Refresh();Changed?.Invoke();
    }
    public void Dispose()
    {
        disposed = true;nativeObservation?.Cancel();nativeRestart?.Cancel();nativeObservers.Clear();
        recoveryDialog?.Close();recoveryDialog = null;
        foreach (var runtime in services.Values) runtime.Dispose();services.Clear();
        tray.Visible = false;tray.ContextMenuStrip?.Dispose();tray.Dispose();tempo.Dispose();workspaces.Dispose();
    }
}
