using Amplifier.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Amplifier.Windows;

/// A temporary, release-bound connection helper. It does not install a local host.
internal sealed class RemoteHostSetup(LocalHostSetup local)
{
    private Task<Endpoint>? outstanding;
    internal async Task<Endpoint> ConnectAsync(string offerFile, Func<ConnectionInspection, CancellationToken, Task<bool>> confirm,
        IProgress<string> progress, CancellationToken cancellation)
    {
        if (outstanding is { IsCompleted: false })
            throw new InvalidOperationException("A connection setup is still open. Finish or close its Windows confirmation before trying again.");
        var package = local.Package ?? throw new InvalidOperationException(local.PackageError ?? "This download has no included connection helper. You can still connect using a trusted service address.");
        outstanding = ConnectCoreAsync(package, offerFile, confirm, progress, cancellation);
        // Cancel stops waiting here. Once Windows is showing its trust prompt,
        // its outcome must settle before cleanup or a second attempt is allowed.
        return await outstanding.WaitAsync(cancellation);
    }
    private static async Task<Endpoint> ConnectCoreAsync(LocalHostPackage package, string offerFile,
        Func<ConnectionInspection, CancellationToken, Task<bool>> confirm, IProgress<string> progress, CancellationToken cancellation)
    {
        LocalHostPackage.OrdinaryPath(offerFile);
        byte[] offer;
        await using (var stream = new FileStream(offerFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > 32768) throw new InvalidDataException("This connection file is too large.");
            offer = new byte[checked((int)stream.Length)];await stream.ReadExactlyAsync(offer, cancellation);
        }
        progress.Report("Checking the included connection helper…");
        await package.VerifyAsync(cancellation);
        var temporary = PrivateTemporaryDirectory();
        try
        {
            var payload = Path.Combine(temporary, "payload");
            var python = await HostHelperArchive.ExtractAsync(package, payload, cancellation);
            await RunAsync(python, ["-B", "-I", "-c",
                "import sys; from pathlib import Path; from amplifier_web.consumer_bundles import validate_bundle; validate_bundle(Path(sys.argv[1]), expected_sha256=sys.argv[2], target='windows-x86_64'); print('{\"ok\": true}')",
                payload, package.ManifestHash], requireSuccess: true);
            cancellation.ThrowIfCancellationRequested();
            var copiedOffer = Path.Combine(temporary, "connection.json");
            await File.WriteAllBytesAsync(copiedOffer, offer, cancellation);
            var arguments = new[] { "-B", "-I", "-m", "amplifier_web.consumer_connection", "--offer-file", copiedOffer };
            progress.Report("Checking the computer in this connection file…");
            var inspection = ConnectionInspection.Parse(await RunAsync(python, arguments));
            cancellation.ThrowIfCancellationRequested();
            if (!await confirm(inspection, cancellation)) throw new OperationCanceledException(cancellation);
            cancellation.ThrowIfCancellationRequested();
            progress.Report("Confirm the secure connection when Windows asks. Then Amplifier will open the browser to connect this companion.");
            // Neither cancellation nor reopening Settings replays this mutation.
            var trusted = await RunAsync(python, [.. arguments, "--confirmed-digest", inspection.Digest]);
            inspection.VerifyTrusted(trusted);
            return inspection.Endpoint;
        }
        finally
        {
            // The child has exited before reaching this cleanup, including if
            // the user stopped waiting in the Settings window.
            try { Directory.Delete(temporary, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    private static string PrivateTemporaryDirectory()
    {
        var parent = Path.GetFullPath(Path.GetTempPath());LocalHostPackage.OrdinaryPath(parent);
        var path = Path.Combine(parent, "amplifier-connect-" + Guid.NewGuid().ToString("N"));
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Windows did not identify the signed-in user.");
        var security = new DirectorySecurity();security.SetOwner(user);security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        return path;
    }
    private static async Task<string> RunAsync(string python, string[] arguments, bool requireSuccess = false)
    {
        LocalHostPackage.OrdinaryPath(python);
        var start = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(python)!, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Windows could not start the connection helper.");
        var output = ReadBoundedAsync(process.StandardOutput);var errors = ReadBoundedAsync(process.StandardError);
        await process.WaitForExitAsync();var text = await output;_ = await errors;
        // The canonical CLI returns a useful, bounded JSON error even on failure.
        if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("The connection helper did not finish. Your saved services are unchanged.");
        if (process.ExitCode != 0 && requireSuccess)
            throw new InvalidDataException("The included connection helper could not verify its files. Download Amplifier again.");
        return text;
    }
    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var result = new StringBuilder();var buffer = new char[4096];long count = 0;
        for (int length; (length = await reader.ReadAsync(buffer)) != 0;)
        { count += length;if (result.Length < 65536) result.Append(buffer, 0, Math.Min(length, 65536 - result.Length)); }
        if (count > 65536) throw new InvalidDataException("The connection helper returned too much information.");
        return result.ToString();
    }
}
