using Amplifier.Core;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Amplifier.Windows;

internal sealed record InstalledService(string RegistryKey, string Root, string Launcher);

internal interface IInstalledLocalService
{
    IReadOnlyList<InstalledService> Discover();
    Task<LocalServiceObservation> Observe(InstalledService installation, LocalInstallation? expected = null);
    Task Change(LocalInstallation installation, string action);
    Task<Uri> BrowserEntry(LocalInstallation installation, Uri destination);
    Task<NativeMaintenance> Maintenance(LocalInstallation installation);
    Task<NativeCommandReceipt> NativeCommand(LocalInstallation installation, NativeCommandIntent intent);
    Task<INativeUpdateFinish> FinishNative(LocalInstallation installation, NativeUpdateRequest request);
}

internal interface INativeUpdateFinish : IDisposable
{
    Task Ready(CancellationToken cancellation);
    void Commit();
}

internal sealed class ServiceCommandNotStarted(Exception inner) : Exception("Windows could not start the installed Amplifier command.", inner);

internal sealed class InstalledLocalService : IInstalledLocalService
{
    private Task<NativeMaintenance>? maintenanceRead;
    private LocalInstallation? maintenanceBinding;
    private const string RegistryRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly Regex ProductKey = new(@"\AAmplifierUnified-[0-9a-f]{16}\z", RegexOptions.CultureInvariant);
    public IReadOnlyList<InstalledService> Discover()
    {
        using var installed = Registry.CurrentUser.OpenSubKey(RegistryRoot);
        if (installed == null) return [];
        return installed.GetSubKeyNames().Where(name => ProductKey.IsMatch(name)).Select(Read).ToArray();
    }
    internal static InstalledService Read(string key)
    {
        if (!ProductKey.IsMatch(key)) throw new InvalidDataException("This is not an Amplifier installation record.");
        using var entry = Registry.CurrentUser.OpenSubKey(RegistryRoot + "\\" + key);
        if (entry == null || entry.GetValueKind("InstallLocation") != RegistryValueKind.String
            || entry.GetValueKind("DisplayName") != RegistryValueKind.String
            || entry.GetValue("DisplayName") as string is not ("Amplifier" or "Amplifier Unified (unsigned preview)")
            || entry.GetValue("InstallLocation") is not string root)
            throw new InvalidDataException("Amplifier's installed-app entry changed. Run its installer to repair it.");
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(root), root)
            || root.Any(char.IsControl)) throw new InvalidDataException("The installed Amplifier folder is invalid.");
        // This is the setup-receipt-bound packaged command, not the current
        // generation's Scripts/amplifier.exe or a same-name command on PATH.
        var launcher = Path.Combine(root, "bin", "amplifier-unified.exe");
        if (!File.Exists(launcher)) throw new InvalidDataException("Run the Amplifier installer to restore its command.");
        return new(key, root, launcher);
    }
    private static void Verify(InstalledService installation)
    {
        var current = Read(installation.RegistryKey);
        if (current != installation) throw new InvalidDataException("The installed Amplifier entry changed. Nothing was started or stopped.");
    }
    public async Task<LocalServiceObservation> Observe(InstalledService installation, LocalInstallation? expected = null)
    {
        Verify(installation);
        var output = await Run(installation, ["--consumer-setup-observe"], TimeSpan.FromSeconds(40), effect: false);
        Verify(installation);
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        using var document = JsonDocument.Parse(line ?? throw new InvalidDataException("Amplifier did not return its installation state."));
        return LocalServiceObservation.Read(document.RootElement, installation.Root, installation.Launcher, expected?.Home, expected?.Origin);
    }
    public async Task Change(LocalInstallation installation, string action)
    {
        if (action is not ("start" or "stop" or "restart")) throw new ArgumentException("Unsupported service action.");
        var selected = new InstalledService(installation.RegistryKey, installation.Root, installation.Launcher);
        // The canonical observation validates the private task, payload, data and address binding.
        try { await Observe(selected, installation); }
        catch (Exception error) { throw new ServiceCommandNotStarted(error); }
        await Run(selected, ["service", action, "--json"], limit: null, effect: true);
    }
    public async Task<Uri> BrowserEntry(LocalInstallation installation, Uri destination)
    {
        var selected = new InstalledService(installation.RegistryKey, installation.Root, installation.Launcher);
        var entry = await Run(selected, LocalBrowserEntry.Arguments(installation, destination),
            TimeSpan.FromSeconds(120), effect: false,
            reader => LocalBrowserEntry.ReadAsync(reader.BaseStream, installation.Origin));
        Verify(selected);
        return entry;
    }
    private static InstalledService NativeBinding(LocalInstallation installation)
    {
        var selected = new InstalledService(installation.RegistryKey, installation.Root, installation.Launcher);
        Verify(selected);
        var image = Environment.ProcessPath;
        var expected = Path.Combine(selected.Root, "bin", "desktop", "Amplifier.exe");
        if (image == null || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(image), expected)
            || (File.GetAttributes(image) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Open the Amplifier app installed on this PC to update it. This copy cannot update a different installation.");
        return selected;
    }
    public async Task<NativeMaintenance> Maintenance(LocalInstallation installation)
    {
        var selected = NativeBinding(installation);
        // Read the installed owner's authenticated projection, not a complete
        // setup/file inventory on every visible Settings observation. Retain a
        // slow original reader so another poll cannot create overlapping children.
        if (maintenanceRead == null || maintenanceRead.IsCompleted)
        {
            maintenanceBinding = installation;
            maintenanceRead = Run(selected, ["--data-dir", installation.Home, "service", "status", "--json"], limit: null, effect: false,
                async reader => NativeMaintenance.Read(await ReadBounded(reader)));
            _ = maintenanceRead.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }
        if (maintenanceBinding is not { } captured || captured.RegistryKey != installation.RegistryKey
            || captured.Root != installation.Root || captured.Launcher != installation.Launcher
            || captured.Home != installation.Home || captured.Origin != installation.Origin)
            throw new InvalidDataException("Another installation observation is still active.");
        var current = await maintenanceRead.WaitAsync(TimeSpan.FromSeconds(40));
        NativeBinding(installation);
        return current;
    }
    public async Task<NativeCommandReceipt> NativeCommand(LocalInstallation installation, NativeCommandIntent intent)
    {
        if (!intent.IsValid || installation.NativeRequest != intent)
            throw new InvalidDataException("The app update request must be saved before sending it.");
        InstalledService selected;
        try { selected = NativeBinding(installation); await Maintenance(installation); }
        catch (Exception error) { throw new ServiceCommandNotStarted(error); }
        var args = new List<string> { "--data-dir", installation.Home, "update", "--native", "--json", "--request-id", intent.Id };
        if (intent.Action == "updates.check") args.Add("--check");
        var receipt = await Run(selected, args.ToArray(), limit: null, effect: true,
            async reader => NativeCommandReceipt.Read(await ReadBounded(reader), intent),
            (code, result) => code == (result.Accepted == true ? 0 : 1));
        NativeBinding(installation);
        return receipt;
    }
    public async Task<INativeUpdateFinish> FinishNative(LocalInstallation installation, NativeUpdateRequest request)
    {
        var observed = await Maintenance(installation);
        var current = observed.NativeUpdate;
        if (!request.CanRestart || !observed.CanFinishNative || current is not { CanRestart: true } || current.RequestId != request.RequestId
            || current.Operation != request.Operation || current.RequestSha256 != request.RequestSha256)
            throw new InvalidDataException("The prepared app update changed. Check its current status before reopening.");
        return StartNativeFinish(installation, request);
    }
    // The ordinary caller above retains authenticated offer admission. The
    // installed workspace check uses this same launcher after binding its one
    // explicit local stage; the installed helper independently verifies it.
    internal static INativeUpdateFinish StartNativeFinish(LocalInstallation installation, NativeUpdateRequest request)
    {
        if (!request.CanRestart) throw new InvalidDataException("The native update is not ready.");
        var selected = NativeBinding(installation);
        using var parent = Process.GetCurrentProcess();
        var info = new ProcessStartInfo(selected.Launcher) { UseShellExecute = false, WorkingDirectory = selected.Root,
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "--data-dir", installation.Home, "update", "--finish-native", request.Operation!,
            "--parent-pid", parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--parent-created", parent.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture) })
            info.ArgumentList.Add(argument);
        info.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        var process = Process.Start(info) ?? throw new IOException("Windows could not open the app update helper.");
        return new NativeUpdateFinish(process, request.Operation!, request.RequestSha256!);
    }
    private sealed class NativeUpdateFinish(Process process, string operation, string digest) : INativeUpdateFinish
    {
        private readonly Task<string> errors = ReadBounded(process.StandardError);
        private bool disposed, ready, commitAttempted;
        private Task? readiness;
        public async Task Ready(CancellationToken cancellation)
        {
            if (disposed || ready || commitAttempted) throw new InvalidOperationException("This app update handoff cannot be replayed.");
            readiness = NativeUpdatePipe.ReadReadyAsync(process.StandardOutput.BaseStream, operation, digest, cancellation);
            // Some Windows anonymous-pipe reads cannot abort their underlying
            // synchronous I/O immediately. Return cancellation to the UI without
            // starting a competing read or abandoning ownership of that child.
            await readiness.WaitAsync(cancellation);
            if (process.HasExited) throw new IOException("The app update helper ended before reopening was ready.");
            ready = true;
        }
        public void Commit()
        {
            if (disposed || !ready || commitAttempted) throw new InvalidOperationException("This app update handoff is not ready.");
            commitAttempted = true;
            NativeUpdatePipe.WriteCommit(process.StandardInput.BaseStream, operation, digest);
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            // Before COMMIT, EOF refuses replacement. After COMMIT it cannot undo
            // the handoff. Never terminate this helper or replay its request.
            try { process.StandardInput.Close(); } catch (IOException) { }
            _ = Drain();
        }
        private async Task Drain()
        {
            try
            {
                if (readiness != null) { try { await readiness; } catch (Exception) { } }
                await ReadBounded(process.StandardOutput); await errors; await process.WaitForExitAsync();
            }
            catch (Exception) { /* The original installation owner keeps the result. */ }
            finally { process.Dispose(); }
        }
    }
    private static Task<string> Run(InstalledService installation, string[] args, TimeSpan? limit, bool effect)
        => Run(installation, args, limit, effect, ReadBounded);
    private static async Task<T> Run<T>(InstalledService installation, string[] args, TimeSpan? limit, bool effect,
        Func<StreamReader, Task<T>> read, Func<int, T, bool>? validExit = null)
    {
        try { Verify(installation); }
        catch (Exception error) when (effect) { throw new ServiceCommandNotStarted(error); }
        var info = new ProcessStartInfo(installation.Launcher) { UseShellExecute = false,
            WorkingDirectory = installation.Root, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in args) info.ArgumentList.Add(argument);
        info.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        Process process;
        try { process = Process.Start(info) ?? throw new IOException(); }
        catch (Exception error) { throw new ServiceCommandNotStarted(error); }
        async Task<T> Complete()
        {
            using (process)
            {
                var output = read(process.StandardOutput); var error = ReadBounded(process.StandardError);
                await process.WaitForExitAsync();
                var text = await output; await error;
                if (!(validExit?.Invoke(process.ExitCode, text) ?? process.ExitCode == 0))
                    throw new IOException("The installed Amplifier command did not confirm completion.");
                return text;
            }
        }
        var completion = Complete();
        // An issued service command owns its place until the actual child exits.
        // A caller's elapsed-time limit must not release admission while it still runs.
        if (effect || limit == null) return await completion;
        try { return await completion.WaitAsync(limit!.Value); }
        catch (TimeoutException)
        {
            // Never kill or replay an uncertain command. Drain its pipes; a late
            // sign-in result has no navigation callback and is discarded.
            _ = completion.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            throw new IOException("Amplifier's service status is not available yet.");
        }
    }
    private static async Task<string> ReadBounded(StreamReader reader)
    {
        var result = new StringBuilder(); var buffer = new char[4096]; int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
            if (result.Length < 1024 * 1024) result.Append(buffer, 0, Math.Min(count, 1024 * 1024 - result.Length));
        return result.ToString();
    }
}
