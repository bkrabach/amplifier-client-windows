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
using System.Threading.Tasks;

namespace Amplifier.Windows;

internal sealed record InstalledService(string RegistryKey, string Root, string Launcher);

internal interface IInstalledLocalService
{
    IReadOnlyList<InstalledService> Discover();
    Task<LocalServiceObservation> Observe(InstalledService installation, LocalInstallation? expected = null);
    Task Change(LocalInstallation installation, string action);
    Task<Uri> BrowserEntry(LocalInstallation installation, Uri destination);
}

internal sealed class ServiceCommandNotStarted(Exception inner) : Exception("Windows could not start the installed Amplifier command.", inner);

internal sealed class InstalledLocalService : IInstalledLocalService
{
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
    private static Task<string> Run(InstalledService installation, string[] args, TimeSpan? limit, bool effect)
        => Run(installation, args, limit, effect, ReadBounded);
    private static async Task<T> Run<T>(InstalledService installation, string[] args, TimeSpan? limit, bool effect,
        Func<StreamReader, Task<T>> read)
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
                if (process.ExitCode != 0) throw new IOException("The installed Amplifier command did not confirm completion.");
                return text;
            }
        }
        var completion = Complete();
        // An issued service command owns its place until the actual child exits.
        // A caller's elapsed-time limit must not release admission while it still runs.
        if (effect) return await completion;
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
