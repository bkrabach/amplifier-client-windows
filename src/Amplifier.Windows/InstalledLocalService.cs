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
}

internal sealed class ServiceCommandNotStarted(Exception inner) : Exception("Windows could not start the installed Amplifier command.", inner);

internal sealed class InstalledLocalService : IInstalledLocalService
{
    private const string RegistryRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly Regex ProductKey = new(@"\AAmplifierUnified-[0-9a-f]{16}\z", RegexOptions.CultureInvariant);
    public ClientActivation SetupActivation(string[] args)
    {
        if (args.Length != 2 || !Path.IsPathFullyQualified(args[1]) || args[1].StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Choose the result returned by Amplifier Setup.");
        using var file = new FileStream(args[1], FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 128 * 1024) throw new InvalidDataException("The setup result is too large.");
        using var document = JsonDocument.Parse(file);
        var root = InstallerResult.Root(document.RootElement);
        var selected = Discover().SingleOrDefault(x => StringComparer.OrdinalIgnoreCase.Equals(x.Root, root))
            ?? throw new InvalidDataException("The completed setup does not match an installed Amplifier entry.");
        return ClientActivation.Parse(["--register-installation", selected.RegistryKey]);
    }
    public IReadOnlyList<InstalledService> Discover()
    {
        using var installed = Registry.CurrentUser.OpenSubKey(RegistryRoot);
        if (installed == null) return [];
        return installed.GetSubKeyNames().Where(name => ProductKey.IsMatch(name)).Select(Read).ToArray();
    }
    private static InstalledService Read(string key)
    {
        if (!ProductKey.IsMatch(key)) throw new InvalidDataException("This is not an Amplifier installation record.");
        using var entry = Registry.CurrentUser.OpenSubKey(RegistryRoot + "\\" + key);
        if (entry == null || entry.GetValueKind("InstallLocation") != RegistryValueKind.String
            || entry.GetValue("DisplayName") as string != "Amplifier Unified (unsigned preview)"
            || entry.GetValue("InstallLocation") is not string root)
            throw new InvalidDataException("Amplifier's installed-app entry changed. Run its installer to repair it.");
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(root), root)
            || root.Any(char.IsControl)) throw new InvalidDataException("The installed Amplifier folder is invalid.");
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
        if (action is not ("start" or "stop")) throw new ArgumentException("Unsupported service action.");
        var selected = new InstalledService(installation.RegistryKey, installation.Root, installation.Launcher);
        // The canonical observation validates the private task, payload, data and address binding.
        try { await Observe(selected, installation); }
        catch (Exception error) { throw new ServiceCommandNotStarted(error); }
        await Run(selected, ["service", action, "--json"], TimeSpan.FromSeconds(100), effect: true);
    }
    private static async Task<string> Run(InstalledService installation, string[] args, TimeSpan limit, bool effect)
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
        async Task<string> Complete()
        {
            using (process)
            {
                var output = ReadBounded(process.StandardOutput); var error = ReadBounded(process.StandardError);
                await process.WaitForExitAsync();
                var text = await output; await error;
                if (process.ExitCode != 0) throw new IOException("The installed Amplifier command did not confirm completion.");
                return text;
            }
        }
        var completion = Complete();
        try { return await completion.WaitAsync(limit); }
        catch (TimeoutException)
        {
            // Never kill a changing service or replay an uncertain command. Continue draining its pipes.
            _ = completion.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            throw new IOException(effect ? "The service operation is still unconfirmed. Check its status before trying again." : "Amplifier's service status is not available yet.");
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
