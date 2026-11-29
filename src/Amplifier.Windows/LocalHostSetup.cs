using Amplifier.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Amplifier.Windows;

/// Calls the installed native owner. It never extracts Python or registers a service.
internal sealed class LocalHostSetup
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Amplifier");
    private static string Command => Path.Combine(Root, "bin", "amplifier-unified.exe");
    private Task<string>? outstanding;
    public LocalHostPackage? Package { get; }
    public string? PackageError { get; }
    public LocalHostSetup(string? applicationDirectory = null)
    {
        try { Package = LocalHostPackage.Read(applicationDirectory ?? AppContext.BaseDirectory,
            RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "windows-x86_64" : "windows-aarch64"); }
        catch (Exception error) { PackageError = error.Message; }
    }
    public async Task<Endpoint> PrepareAsync(IProgress<string> progress, CancellationToken cancellation)
    {
        if (PackageError != null) throw new InvalidDataException(PackageError);
        if (outstanding is { IsCompleted: false }) throw new InvalidOperationException("Setup is still open. Finish or close that window, then continue here.");
        if (Package == null) throw new InvalidOperationException("This download connects to an existing Amplifier. Get the full download to set up this PC.");
        if (!File.Exists(Command))
        {
            if (Directory.Exists(Root)) throw new InvalidOperationException("This PC already has an Amplifier installation. Open it to finish its setup, or connect using its address below. No files were replaced.");
            progress.Report("Checking the included installation…");
            await Package.VerifyAsync(cancellation);
            progress.Report("Follow the Amplifier setup window. Windows may ask you to confirm this PC’s secure connection.");
            await OperationAsync(Package.Setup, [], visible: true, cancellation);
        }
        LocalHostPackage.OrdinaryPath(Command);
        progress.Report("Checking Amplifier on this PC…");
        var observed = await ObserveAsync(cancellation);
        if (!observed.Ready)
        {
            progress.Report("Starting Amplifier on this PC…");
            await OperationAsync(Command, ["--consumer-setup-service"], visible: false, cancellation);
            observed = await ObserveAsync(cancellation);
        }
        if (!observed.Ready) throw new InvalidOperationException("Amplifier is installed but has not finished starting. Your existing work is kept. Try Continue in a moment.");
        try { await VerifyTrustAsync(observed, cancellation); }
        catch (AuthenticationException)
        {
            // The existing native launcher owns Windows certificate consent.
            // This client never installs a root or bypasses a TLS warning.
            progress.Report("Confirm the secure connection in the Amplifier window, then return here.");
            var python = Path.Combine(Root, "host", "python", "pythonw.exe");
            LocalHostPackage.OrdinaryPath(python);
            await OperationAsync(python, ["-B", "-I", "-m", "amplifier_web.windows_consumer", "--root", Root],
                                 visible: true, cancellation);
            await VerifyTrustAsync(observed, cancellation);
        }
        progress.Report("Amplifier is ready. Connecting this companion…");
        return observed.Endpoint;
    }
    private async Task<LocalHostObservation> ObserveAsync(CancellationToken cancellation)
    {
        var text = await RunAsync(Command, ["--consumer-setup-observe"], visible: false).WaitAsync(TimeSpan.FromSeconds(45), cancellation);
        return LocalHostObservation.Parse(text.Trim().Split('\n')[^1], Root);
    }
    private async Task<string> OperationAsync(string program, string[] arguments, bool visible, CancellationToken cancellation)
    {
        // Cancelling this UI wait never cancels or retries an installer whose
        // effects may already be in progress. The same controller retains it.
        outstanding = RunAsync(program, arguments, visible);
        return await outstanding.WaitAsync(cancellation);
    }
    private static async Task<string> RunAsync(string program, string[] arguments, bool visible)
    {
        LocalHostPackage.OrdinaryPath(program);
        var start = new ProcessStartInfo(program) { UseShellExecute = visible, WorkingDirectory = Path.GetDirectoryName(program)!,
            CreateNoWindow = !visible, RedirectStandardOutput = !visible, RedirectStandardError = !visible };
        if (!visible) { start.StandardOutputEncoding = Encoding.UTF8;start.StandardErrorEncoding = Encoding.UTF8; }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Windows could not open Amplifier setup.");
        var output = visible ? Task.FromResult("") : ReadBoundedAsync(process.StandardOutput);
        var errors = visible ? Task.FromResult("") : ReadBoundedAsync(process.StandardError);
        await process.WaitForExitAsync();
        var text = await output;_ = await errors;
        if (process.ExitCode != 0) throw new InvalidOperationException("Amplifier setup did not finish. Your existing installation was kept; finish the setup window and try Continue again.");
        return text;
    }
    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var result = new StringBuilder();var buffer = new char[4096];long count = 0;
        for (int n; (n = await reader.ReadAsync(buffer)) != 0;)
        { count += n;if (result.Length < 65536) result.Append(buffer, 0, Math.Min(n, 65536 - result.Length)); }
        if (count > 65536) throw new InvalidDataException("The local setup returned too much information.");
        return result.ToString();
    }
    internal static async Task VerifyTrustAsync(LocalHostObservation observed, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = new TcpClient();
        await socket.ConnectAsync(observed.Endpoint.Origin.Host, observed.Endpoint.Origin.Port, deadline.Token);
        using var tls = new SslStream(socket.GetStream(), false, (_, _, chain, errors) =>
            errors == SslPolicyErrors.None && chain is { ChainElements.Count: > 0 }
            && string.Equals(chain.ChainElements[^1].Certificate.GetCertHashString(HashAlgorithmName.SHA256),
                observed.CaFingerprint, StringComparison.OrdinalIgnoreCase));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
            TargetHost = observed.Endpoint.Origin.Host }, deadline.Token);
    }
}
