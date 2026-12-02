using Amplifier.Core;
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Amplifier.Windows;

/// Current-user, current-desktop-session display activation only. No credentials or service commands.
internal sealed class ActivationPipe : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly string name;
    private readonly Func<WorkspaceActivation, Task> activate;
    public static string Name(bool preview) => "Amplifier.Workspace." + WindowsIdentity.GetCurrent().User!.Value
        + "." + Process.GetCurrentProcess().SessionId + (preview ? ".Preview" : "");
    public ActivationPipe(string name, Func<WorkspaceActivation, Task> activate)
    { this.name = name; this.activate = activate; _ = Listen(); }
    private async Task Listen()
    {
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(lifetime.Token);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                request.CancelAfter(TimeSpan.FromSeconds(3));
                var header = new byte[4]; await pipe.ReadExactlyAsync(header, request.Token);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 2 or > 8192) continue;
                var body = new byte[length]; await pipe.ReadExactlyAsync(body, request.Token);
                var args = JsonSerializer.Deserialize<string[]>(body) ?? throw new InvalidDataException();
                var command = WorkspaceActivation.Parse(args);
                await activate(command);
                await pipe.WriteAsync(new byte[] { 1 }, request.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or ArgumentException) { }
        }
    }
    public static async Task Forward(string name, WorkspaceActivation activation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token);
        if (GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid)) AllowSetForegroundWindow(pid);
        var body = JsonSerializer.SerializeToUtf8Bytes(activation.Arguments());
        var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await pipe.WriteAsync(header, timeout.Token); await pipe.WriteAsync(body, timeout.Token);
        var response = new byte[1]; await pipe.ReadExactlyAsync(response, timeout.Token);
        if (response[0] != 1) throw new IOException("Amplifier did not confirm opening the window.");
    }
    public void Dispose() { lifetime.Cancel(); }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint processId);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint processId);
}
