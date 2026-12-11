using Amplifier.Core;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class NativeAppUpdateChecks
{
    private const string Request = "1234567890abcdef1234567890abcdef";
    private const string Operation = "abcdef1234567890abcdef1234567890";
    private static readonly string Digest = new('a', 64);

    public static async Task<int> Run()
    {
        var count = 0;
        async Task Check(string name, Func<Task> run) { await run(); count++; Console.WriteLine("PASS " + name); }
        void Assert(bool value) { if (!value) throw new Exception("Native app update assertion failed."); }
        async Task Refused(Func<Task> run)
        {
            try { await run(); }
            catch (InvalidDataException error) { Assert(error.InnerException == null); return; }
            throw new Exception("Expected native app update refusal.");
        }
        Task RefuseRead(string json) => Refused(() => { _ = NativeMaintenance.Read(json); return Task.CompletedTask; });
        var intent = new NativeCommandIntent(Request, "updates.install");

        await Check("native command acceptance is correlated and never completion", () => {
            foreach (var action in new[] { "updates.check", "updates.install" })
            {
                var receipt = NativeCommandReceipt.Read(Command(action: action), new(Request, action));
                Assert(receipt.Id == Request && receipt.Action == action && receipt.Accepted == true && !receipt.Completed);
            }
            var unknown = NativeCommandReceipt.Read(Command(ok: false, status: "unknown", accepted: null), intent);
            Assert(unknown.Accepted == null && !unknown.Completed);
            var rejected = NativeCommandReceipt.Read(Command(ok: false, status: "rejected", accepted: false), intent);
            Assert(rejected.Accepted == false && rejected.Id == Request);
            Assert(!new NativeCommandIntent(Request.ToUpperInvariant(), "updates.install").IsValid);
            Assert(!new NativeCommandIntent(Request, "service.stop").IsValid);
            return Task.CompletedTask;
        });
        await Check("unavailable confirms no command without manufacturing a command ID", async () => {
            var absent = NativeCommandReceipt.Read("{\"ok\":false,\"status\":\"unavailable\",\"message\":\"Start Amplifier first.\",\"service\":\"stopped\"}", intent);
            Assert(absent.Id == null && absent.Action == intent.Action && absent.Accepted == false && !absent.Completed);
            var full = NativeCommandReceipt.Read(Command(ok: false, status: "unavailable", accepted: false), intent);
            Assert(full.Id == Request && full.Accepted == false);
            foreach (var text in new[] {
                "{\"ok\":true,\"status\":\"unavailable\",\"message\":\"Unavailable.\"}",
                "{\"ok\":false,\"status\":\"accepted\",\"message\":\"Unavailable.\"}",
                "{\"ok\":false,\"status\":\"unavailable\",\"accepted\":null,\"message\":\"Unavailable.\"}" })
                await Refused(() => { _ = NativeCommandReceipt.Read(text, intent); return Task.CompletedTask; });
        });
        await Check("command receipts refuse mismatched malformed duplicate or contradictory fields", async () => {
            var valid = Command();
            var invalid = new List<string> {
                valid.Replace(Request, Operation), valid.Replace("updates.install", "updates.check"),
                valid.Replace("\"completed\":false", "\"completed\":true"),
                valid.Replace("\"accepted\":true", "\"accepted\":null"),
                valid.Replace("\"ok\":true", "\"ok\":false"),
                valid.Replace("\"id\":\"" + Request + "\",", ""),
                valid.Replace("\"status\":\"accepted\"", "\"status\":\"finished\""),
                valid[..^1] + ",\"accepted\":true}", valid[..^1] + ",\"url\":\"https://other.example\"}",
                "[]", "null", valid + valid, new string(' ', 4097),
                valid.Replace("Accepted.", new string('x', 1025)), valid.Replace("Accepted.", "line\\nbreak"),
                valid.Replace("Accepted.", "\\ud800") };
            foreach (var text in invalid)
                await Refused(() => { _ = NativeCommandReceipt.Read(text, intent); return Task.CompletedTask; });
            foreach (var key in new[] { "ok", "status", "action", "accepted", "completed", "message" })
            {
                var node = JsonNode.Parse(valid)!.AsObject(); node.Remove(key);
                await Refused(() => { _ = NativeCommandReceipt.Read(node.ToJsonString(), intent); return Task.CompletedTask; });
            }
        });
        await Check("authenticated maintenance projects display and exact ready identity separately", () => {
            var observed = NativeMaintenance.Read(Status());
            Assert(observed.Channel == "recommended" && observed.Phase == "idle" && observed.LastCheck == 1234.25);
            Assert(observed.CurrentStatus?.Title == "You're up to date" && observed.ApplicationVersion == "1.2.3");
            Assert(observed.NativeApplication is { Current: "1.0.0", Latest: "1.1.0", UpdateAvailable: true });
            Assert(observed.NativeUpdate is { CanRestart: true, RequestId: Request, Operation: Operation });
            Assert(observed.NativeUpdate!.RequestSha256 == Digest && observed.CanInstall);
            var noNative = StatusNode(); noNative["maintenance"]!["parts"] = new JsonArray();
            noNative["maintenance"]!.AsObject().Remove("nativeUpdate");
            noNative["maintenance"]!["updates"]!["phase"] = "native-ready";
            var displayOnly = NativeMaintenance.Read(noNative.ToJsonString());
            Assert(displayOnly.NativeUpdate == null && displayOnly.NativeApplication == null);
            return Task.CompletedTask;
        });
        await Check("startup display omissions and unverified native rows never become readiness", () => {
            var value = StatusNode();
            value["maintenance"]!["updates"] = new JsonObject { ["canInstall"] = false };
            value["maintenance"]!["parts"] = JsonNode.Parse("[{\"id\":\"native-application\",\"status\":\"unverified\",\"updateAvailable\":false,\"detail\":\"No accepted selection.\"}]");
            value["maintenance"]!["nativeUpdate"] = JsonSerializer.SerializeToNode(new {
                requestId = Request, status = "unavailable", readyToExit = false, message = "Try again after connecting." });
            var unavailable = NativeMaintenance.Read(value.ToJsonString());
            Assert(unavailable.Phase == "unknown" && unavailable.Detail == "" && unavailable.LastCheck == null && unavailable.CurrentStatus == null);
            Assert(unavailable.NativeApplication is { Current: null, Latest: null, Source: null, UpdateAvailable: false });
            Assert(unavailable.NativeUpdate is { CanRestart: false, Operation: null, Channel: null, RequestSha256: null });
            value["maintenance"]!["nativeUpdate"] = JsonSerializer.SerializeToNode(new {
                requestId = Request, operation = Operation, status = "preparing", readyToExit = false,
                channel = "recommended", message = "Preparing the app." });
            Assert(NativeMaintenance.Read(value.ToJsonString()).NativeUpdate is { CanRestart: false, RequestSha256: null });
            value["maintenance"]!["parts"]![0]!["status"] = "not_checked";
            value["maintenance"]!["nativeUpdate"]!["status"] = "waiting-for-service";
            var waiting = NativeMaintenance.Read(value.ToJsonString());
            Assert(!waiting.CanInstall && waiting.NativeApplication!.Status == "not_checked"
                && waiting.NativeUpdate is { CanRestart: false, RequestId: Request, Operation: Operation });
            value["maintenance"]!["nativeUpdate"]!["requestId"] = "browser-update-123";
            Assert(NativeMaintenance.Read(value.ToJsonString()).NativeUpdate!.RequestId == "browser-update-123");
            return Task.CompletedTask;
        });
        await Check("maintenance accepts bounded ordinary component inventories beyond sixty-four rows", () => {
            var value = StatusNode(); var parts = value["maintenance"]!["parts"]!.AsArray();
            for (var i = 0; i < 100; i++) parts.Add(new JsonObject { ["id"] = "component-" + i });
            Assert(NativeMaintenance.Read(value.ToJsonString()).NativeUpdate!.CanRestart);
            return Task.CompletedTask;
        });
        await Check("channel changes preserve original outcomes without authorizing a different prepared channel", () => {
            var value = StatusNode();
            Assert(NativeMaintenance.Read(value.ToJsonString()).CanFinishNative);
            value["maintenance"]!["channel"] = "preview";
            var changed = NativeMaintenance.Read(value.ToJsonString());
            Assert(changed.NativeUpdate!.RequestId == Request && changed.NativeUpdate.Channel == "recommended"
                && changed.NativeUpdate.Status == "native-ready" && !changed.CanFinishNative);
            value["maintenance"]!["nativeUpdate"]!["status"] = "installed";
            value["maintenance"]!["nativeUpdate"]!["readyToExit"] = false;
            var completed = NativeMaintenance.Read(value.ToJsonString());
            Assert(completed.NativeUpdate!.Status == "installed" && completed.NativeUpdate.RequestId == Request
                && completed.Channel == "preview" && !completed.CanFinishNative);
            return Task.CompletedTask;
        });
        await Check("service and ready fields refuse missing or malformed authority", async () => {
            foreach (var (key, replacement) in new (string, JsonNode?)[] {
                ("ok", JsonValue.Create(false)), ("service", JsonValue.Create("stopped")),
                ("processVerified", JsonValue.Create(false)), ("processVerified", JsonValue.Create("true")) })
            {
                var value = StatusNode(); value[key] = replacement;
                await RefuseRead(value.ToJsonString());
            }
            foreach (var key in new[] { "ok", "service", "processVerified", "maintenance" })
            {
                var value = StatusNode(); value.Remove(key); await RefuseRead(value.ToJsonString());
            }
            foreach (var key in new[] { "requestId", "operation", "requestSha256", "channel", "status", "readyToExit", "message" })
            {
                var value = StatusNode(); value["maintenance"]!["nativeUpdate"]!.AsObject().Remove(key);
                await RefuseRead(value.ToJsonString());
            }
            foreach (var (key, replacement) in new (string, JsonNode?)[] {
                ("requestId", JsonValue.Create("")), ("requestId", JsonValue.Create(new string('x', 201))),
                ("requestId", JsonValue.Create("unsafe\nrequest")), ("operation", JsonValue.Create("x")),
                ("requestSha256", JsonValue.Create(Digest.ToUpperInvariant())), ("requestSha256", null),
                ("status", JsonValue.Create("preparing")),
                ("readyToExit", JsonValue.Create("true")), ("message", JsonValue.Create("unsafe\ntext")) })
            {
                var value = StatusNode(); value["maintenance"]!["nativeUpdate"]![key] = replacement;
                await RefuseRead(value.ToJsonString());
            }
            var notReady = StatusNode(); notReady["maintenance"]!["nativeUpdate"]!["readyToExit"] = false;
            Assert(!NativeMaintenance.Read(notReady.ToJsonString()).NativeUpdate!.CanRestart);
            var absentInstall = StatusNode(); absentInstall["maintenance"]!["updates"]!.AsObject().Remove("canInstall");
            await RefuseRead(absentInstall.ToJsonString());
            var invalidInstall = StatusNode(); invalidInstall["maintenance"]!["updates"]!["canInstall"] = "true";
            await RefuseRead(invalidInstall.ToJsonString());
        });
        await Check("all observation duplicate keys unsafe text and size depth excess refuse safely", async () => {
            await RefuseRead(Status()[..^1] + ",\"ok\":true}");
            await RefuseRead(Status().Replace("\"phase\":\"idle\"", "\"phase\":\"idle\",\"phase\":\"idle\""));
            await RefuseRead(Status()[..^1] + ",\"unused\":{\"x\":1,\"x\":2}}");
            var repeated = StatusNode(); repeated["maintenance"]!["parts"]!.AsArray().Add(new JsonObject { ["id"] = "application", ["version"] = "1.2.3" });
            await RefuseRead(repeated.ToJsonString());
            await RefuseRead(Status() + "{}");
            await RefuseRead(new string(' ', NativeMaintenance.MaximumBytes + 1));
            await RefuseRead(Status()[..^1] + ",\"unused\":" + new string('[', 20) + "0" + new string(']', 20) + "}");
            foreach (var text in new[] { "unsafe\u0000text", "unsafe\u202etext", new string('x', 2049) })
            {
                var value = StatusNode(); value["maintenance"]!["updates"]!["detail"] = text;
                await RefuseRead(value.ToJsonString());
            }
            foreach (var time in new[] { "-1", "1e400", "\"1234.25\"", "true" })
                await RefuseRead(Status().Replace("1234.25", time));
        });
        await Check("native status contradictions and malformed projections cannot enable installation", async () => {
            foreach (var (key, replacement) in new (string, JsonNode?)[] {
                ("status", JsonValue.Create("current")), ("updateAvailable", JsonValue.Create(false)),
                ("status", JsonValue.Create("complete")), ("source", JsonValue.Create(123)),
                ("current", new JsonObject()), ("latest", new JsonArray()) })
            {
                var value = StatusNode(); value["maintenance"]!["parts"]![1]![key] = replacement;
                await RefuseRead(value.ToJsonString());
            }
            var malformed = StatusNode(); malformed["maintenance"]!["updates"]!["currentStatus"] = "current";
            await RefuseRead(malformed.ToJsonString());
        });

        await Check("helper READY reads partial binary input without consuming the next byte", async () => {
            var bytes = Encoding.UTF8.GetBytes(Ready() + "\nNEXT");
            using var input = new FragmentedInput(bytes);
            await NativeUpdatePipe.ReadReadyAsync(input, Operation, Digest);
            Assert(input.Position == bytes.Length - 4 && input.LargestRequest == 1);
            Assert(input.ReadByte() == 'N');
        });
        await Check("helper EOF and missing delimiter never produce COMMIT", async () => {
            foreach (var bytes in new[] { Array.Empty<byte>(), Encoding.UTF8.GetBytes(Ready()), Encoding.UTF8.GetBytes(Ready()[..^8]), new byte[] { (byte)'\n' } })
                await RefuseHandshake(bytes);
        });
        await Check("helper rejects invalid UTF8 oversized lines and BOM before COMMIT", async () => {
            await RefuseHandshake([(byte)'{', (byte)'"', 0xff, (byte)'"', (byte)':', (byte)'0', (byte)'}', (byte)'\n']);
            await RefuseHandshake([0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes(Ready() + "\n")]);
            await RefuseHandshake(Encoding.UTF8.GetBytes(new string(' ', 1024) + "\n"));
            await RefuseHandshake(Encoding.UTF8.GetBytes(Ready() + new string(' ', 1024) + "\n"));
        });
        await Check("helper refuses duplicate extra missing mismatched and non-ready messages", async () => {
            var valid = Ready();
            var invalid = new List<string> {
                valid[..^1] + ",\"status\":\"ready\"}", valid[..^1] + ",\"url\":\"https://other.example\"}",
                valid.Replace(Operation, Request), valid.Replace(Digest, new string('b', 64)),
                valid.Replace("\"ready\"", "\"waiting\""), valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"),
                valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":true"), "[]", "null", valid + valid };
            foreach (var key in new[] { "schemaVersion", "status", "operation", "requestSha256" })
            {
                var node = JsonNode.Parse(valid)!.AsObject(); node.Remove(key); invalid.Add(node.ToJsonString());
            }
            foreach (var text in invalid) await RefuseHandshake(Encoding.UTF8.GetBytes(text + "\n"));
        });
        await Check("helper accepts exactly the 1024-byte line bound", async () => {
            var ready = Ready(); var line = ready + new string(' ', NativeUpdatePipe.MaximumLineBytes - ready.Length - 1) + "\n";
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(line));
            await NativeUpdatePipe.ReadReadyAsync(input, Operation, Digest);
            Assert(input.Position == NativeUpdatePipe.MaximumLineBytes);
        });
        await Check("cancelling helper readiness does not consume later input or write a commit", async () => {
            using var input = new WaitingInput(); using var output = new MemoryStream();
            using var cancellation = new CancellationTokenSource();
            var read = NativeUpdatePipe.ReadReadyAsync(input, Operation, Digest, cancellation.Token);
            await input.Entered.Task; cancellation.Cancel();
            try { await read; throw new Exception("Expected cancelled read."); } catch (OperationCanceledException) { }
            Assert(output.Length == 0 && input.Reads == 1);
        });
        await Check("cancellation after READY and before COMMIT writes no bytes", async () => {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(Ready() + "\n"));
            using var output = new CommitOutput(); using var cancellation = new CancellationTokenSource();
            await NativeUpdatePipe.ReadReadyAsync(input, Operation, Digest, cancellation.Token);
            cancellation.Cancel();
            try { await NativeUpdatePipe.WriteCommitAsync(output, Operation, Digest, cancellation.Token); throw new Exception("Expected cancelled commit."); }
            catch (OperationCanceledException) { }
            Assert(output.Length == 0 && output.Writes == 0 && output.Flushes == 0);
        });
        await Check("synchronous commit writes and flushes only the fixed correlated line", () => {
            using var output = new CommitOutput();
            NativeUpdatePipe.WriteCommit(output, Operation, Digest);
            var expected = JsonSerializer.Serialize(new { schemaVersion = 1, action = "commit", operation = Operation, requestSha256 = Digest }) + "\n";
            Assert(Encoding.UTF8.GetString(output.ToArray()) == expected && output.Writes == 1 && output.Flushes == 1);
            return Task.CompletedTask;
        });
        await Check("invalid correlation refuses before either synchronous or asynchronous write", async () => {
            using var output = new CommitOutput();
            foreach (var (operation, digest) in new[] { (Operation.ToUpperInvariant(), Digest), (Operation, "bad"), ("", Digest) })
            {
                await Refused(() => { NativeUpdatePipe.WriteCommit(output, operation, digest); return Task.CompletedTask; });
                await Refused(() => NativeUpdatePipe.WriteCommitAsync(output, operation, digest));
            }
            Assert(output.Length == 0 && output.Writes == 0 && output.Flushes == 0);
        });
        await Check("commit cancellation after write starts does not abandon or replay the handoff", async () => {
            using var cancellation = new CancellationTokenSource();
            using var output = new CommitOutput { OnWrite = cancellation.Cancel };
            await NativeUpdatePipe.WriteCommitAsync(output, Operation, Digest, cancellation.Token);
            Assert(cancellation.IsCancellationRequested && output.Writes == 1 && output.Flushes == 1 && !output.WriteWasCancellable);
        });
        await Check("flush failure remains uncertain after complete bytes without a second write", () => {
            using var output = new CommitOutput { FailFlush = true };
            try { NativeUpdatePipe.WriteCommit(output, Operation, Digest); throw new Exception("Expected failed flush."); }
            catch (IOException) { }
            Assert(output.Writes == 1 && output.Flushes == 1 && output.Length > 0 && output.ToArray()[^1] == '\n');
            return Task.CompletedTask;
        });
        return count;

        async Task RefuseHandshake(byte[] bytes)
        {
            using var input = new MemoryStream(bytes); using var output = new CommitOutput();
            await Refused(async () => {
                await NativeUpdatePipe.ReadReadyAsync(input, Operation, Digest);
                NativeUpdatePipe.WriteCommit(output, Operation, Digest);
            });
            Assert(output.Length == 0 && output.Writes == 0 && output.Flushes == 0);
        }
    }

    private static string Command(bool ok = true, string status = "accepted", bool? accepted = true, string action = "updates.install")
        => JsonSerializer.Serialize(new { ok, id = Request, action, status, accepted, completed = false, message = "Accepted." });
    private static string Ready() => JsonSerializer.Serialize(new { schemaVersion = 1, status = "ready", operation = Operation, requestSha256 = Digest });
    private static string Status() => JsonSerializer.Serialize(new {
        ok = true, service = "running", processVerified = true, maintenance = new {
            channel = "recommended", updates = new { phase = "idle", detail = "Ready.", lastCheck = 1234.25, canInstall = true,
                currentStatus = new { status = "current", title = "You're up to date", detail = "Components are ready.", action = (string?)null } },
            parts = new object[] { new { id = "application", version = "1.2.3" },
                new { id = "native-application", current = "1.0.0", latest = "1.1.0", source = new string('b', 40),
                    status = "update", updateAvailable = true, detail = "A new app is available." } },
            nativeUpdate = new { requestId = Request, operation = Operation, status = "native-ready", readyToExit = true,
                requestSha256 = Digest, channel = "recommended", message = "Restart to update Amplifier." } } });
    private static JsonObject StatusNode() => JsonNode.Parse(Status())!.AsObject();

    private sealed class FragmentedInput(byte[] bytes) : MemoryStream(bytes)
    {
        public int LargestRequest;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            LargestRequest = Math.Max(LargestRequest, buffer.Length);
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
        }
    }
    private sealed class WaitingInput : MemoryStream
    {
        public int Reads;
        public TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++; Entered.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
    private sealed class CommitOutput : MemoryStream
    {
        public int Writes, Flushes;
        public bool FailFlush, WriteWasCancellable;
        public Action? OnWrite;
        public override void Write(ReadOnlySpan<byte> buffer) { Writes++; OnWrite?.Invoke(); base.Write(buffer); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++; WriteWasCancellable = cancellationToken.CanBeCanceled; OnWrite?.Invoke();
            base.Write(buffer.Span); return ValueTask.CompletedTask;
        }
        public override void Flush() { Flushes++; if (FailFlush) throw new IOException("Synthetic flush refusal."); base.Flush(); }
        public override Task FlushAsync(CancellationToken cancellationToken = default) { Flush(); return Task.CompletedTask; }
    }
}
