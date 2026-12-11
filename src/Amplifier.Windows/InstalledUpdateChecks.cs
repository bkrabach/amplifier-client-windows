using Amplifier.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Amplifier.Windows;

/// Explicit installed replacement proof in an externally owned disposable account.
/// The operator enters only new synthetic drafts through real controls and clicks
/// Update once. No web receiver, checkpoint, service projection or credential is seeded.
internal sealed class InstalledUpdateChecks : IInstalledLocalService
{
    private sealed record Plan(int SchemaVersion, string Kind, string Scope, string AccountSid,
        string RegistryKey, string Root, string Home, string Origin, string Operation,
        string RequestSha256, string BaselineSource, string BaselineManifestSha256,
        string TargetSource, string TargetManifestSha256, string ApplicationVersion,
        string ApplicationSource, string Channel, string PreferencesSha256,
        int Windows, int Views, int HiddenViews);
    private static readonly JsonSerializerOptions InputJson = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, MaxDepth = 16
    };
    private readonly InstalledLocalService real = new();
    private readonly Plan plan;
    private readonly string input, inputHash, profile, observations;
    private readonly LocalInstallation binding;
    private NativeCommandIntent? acceptedIntent;
    private NativeUpdateRequest? offer;
    private FileStream? trace;
    private ClientController? owner;
    private string preferences = "";
    private bool commandAttempted, finishing;

    private InstalledUpdateChecks(string input, string profile, Plan plan, string inputHash, LocalInstallation binding)
    {
        this.input = input; this.profile = profile; this.plan = plan; this.inputHash = inputHash; this.binding = binding;
        observations = Path.Combine(Path.GetDirectoryName(input)!, "observations.jsonl");
    }

    internal static async Task<ClientController> Open(string input, string profile)
    {
        input = CanonicalPath(input); profile = CanonicalPath(profile);
        var raw = Read(input, 16384);
        var plan = ReadPlan(raw, WindowsIdentity.GetCurrent().User?.Value ?? "");
        // One new finite evidence folder under the normal account profile; no
        // arbitrary output path, ambient resume marker or target-side test hook.
        if (input != Path.Combine(profile, "native-checks", "installed-update", plan.Operation, "input.json")) throw Refused();
        var saved = Read(Path.Combine(profile, "preferences.json"), 1048576);
        if (Hash(saved) != plan.PreferencesSha256) throw Refused();
        var state = AtomicFile.Read<Preferences>(Path.Combine(profile, "preferences.json"), () => throw Refused());
        var binding = state.LocalInstallation ?? throw Refused();
        if (state.WorkspaceRestart != null || binding.PendingAction != null || binding.LastUnconfirmedAction != null
            || binding.NativeRequest != null || state.Services.Count is < 1 or > 4
            || state.Services.Any(x => new Endpoint(x.Address).ToString() != plan.Origin)) throw Refused();
        var check = new InstalledUpdateChecks(input, profile, plan, Hash(raw), binding);
        check.Verify(binding);
        if (File.Exists(check.observations) || Directory.Exists(check.observations)) throw Refused();
        // CreateNew is also the one-attempt fence; failures retain this original.
        check.trace = new FileStream(check.observations, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        Application.Current.Exit += (_, _) => check.trace.Dispose();
        ClientController? controller = null;
        try
        {
            controller = new ClientController(profile, localService: check);
            check.owner = controller;
            check.preferences = PreferenceIdentity(controller.Preferences);
            await check.Observe(new(binding.RegistryKey, binding.Root, binding.Launcher), binding);
            await check.Maintenance(binding);
            using var process = Process.GetCurrentProcess();
            check.Record("opened", new { pid = process.Id, created = process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(),
                baselineSource = plan.BaselineSource, targetSource = plan.TargetSource,
                baselineManifestSha256 = plan.BaselineManifestSha256, targetManifestSha256 = plan.TargetManifestSha256,
                preferencesSha256 = plan.PreferencesSha256 });
            controller.Start();
            await controller.CheckLocalStatus();
            await controller.CheckNativeStatus();
            controller.Activate(new WorkspaceActivation(ComputerId: binding.RegistrationId));
            return controller;
        }
        catch (Exception)
        {
            try { check.Record("refused", new { }); }
            finally { controller?.Dispose(); check.trace.Dispose(); }
            throw;
        }
    }

    private void Verify(LocalInstallation installation)
    {
        if (installation != binding && (acceptedIntent == null || installation != binding with { NativeRequest = acceptedIntent })
            || binding.RegistryKey != plan.RegistryKey || binding.Root != plan.Root
            || binding.Home != plan.Home || binding.Origin != plan.Origin
            || binding.Launcher != Path.Combine(plan.Root, "bin", "amplifier-unified.exe")
            || Environment.ProcessPath != Path.Combine(plan.Root, "bin", "desktop", "Amplifier.exe")
            || InstalledLocalService.Read(plan.RegistryKey) != new InstalledService(plan.RegistryKey, plan.Root, binding.Launcher)
            || Hash(Read(input, 16384)) != inputHash) throw Refused();
        var manifest = Read(Path.Combine(plan.Root, "bin", "desktop", "client-manifest.json"), 1048576);
        using var native = Parse(manifest);
        if (Hash(manifest) != plan.BaselineManifestSha256 || Text(native.RootElement, "source") != plan.BaselineSource
            || Text(native.RootElement, "entrypoint") != "Amplifier.exe") throw Refused();
        var raw = Read(Path.Combine(plan.Root, "temp", "online-" + plan.Operation + "-native-stage.json"), 1048576);
        using var staged = Parse(raw);
        var stage = staged.RootElement; var request = stage.GetProperty("request");
        var selected = stage.GetProperty("desktopSelection"); var host = stage.GetProperty("nativeState");
        var target = NativeTarget(request);
        if (Hash(raw) != plan.RequestSha256 || stage.GetProperty("schemaVersion").GetInt32() != 1
            || Text(stage, "phase") != "ready" || stage.GetProperty("exitCode").GetInt32() != 0
            || Text(request, "action") != "install" || !request.GetProperty("nativeOnly").GetBoolean()
            || !request.GetProperty("yes").GetBoolean() || Text(request, "destination") != plan.Root
            || Text(request, "operation") != plan.Operation || Text(request, "channel") != plan.Channel
            || Text(request, "version") != plan.ApplicationVersion || Text(request, "revision") != plan.ApplicationSource
            || Text(host, "home") != plan.Home || Text(host, "channel") != plan.Channel
            || Text(selected, "source") != plan.TargetSource || Text(target, "source") != plan.TargetSource
            || Text(selected, "manifestSha256") != plan.TargetManifestSha256
            || Text(target, "manifestSha256") != plan.TargetManifestSha256
            || Text(selected, "entrypoint") != "Amplifier.exe") throw Refused();
        // The installed helper remains the authority for the full inventory,
        // stage ownership, host PID/birth, task, health and replacement transaction.
    }

    private static JsonElement NativeTarget(JsonElement request)
    {
        var delivery = request.GetProperty("delivery");
        return delivery.TryGetProperty("recipe", out var recipe)
            ? recipe.GetProperty("native")
            : request.GetProperty("nativeInstallerReceipt").GetProperty("desktop");
    }

    public IReadOnlyList<InstalledService> Discover() => throw Refused();
    public async Task<LocalServiceObservation> Observe(InstalledService selected, LocalInstallation? expected = null)
    {
        Verify(expected ?? binding);
        if (selected != new InstalledService(binding.RegistryKey, binding.Root, binding.Launcher)) throw Refused();
        var result = await real.Observe(selected, binding);
        Verify(binding);
        if (!result.Ready || result.State != "running") throw Refused();
        return result;
    }
    public Task Change(LocalInstallation installation, string action) => throw new ServiceCommandNotStarted(Refused());
    public async Task<NativeCommandReceipt> NativeCommand(LocalInstallation installation, NativeCommandIntent intent)
    {
        if (commandAttempted || !intent.IsValid || intent.Action != "updates.install"
            || installation != binding with { NativeRequest = intent } || owner == null)
            throw new ServiceCommandNotStarted(Refused());
        commandAttempted = true;
        // The local stage already exists and is verified. This explicit adapter
        // accepts one click in memory; it never issues or replays a service command.
        await Maintenance(binding);
        Verify(binding);
        var saved = AtomicFile.Read<Preferences>(Path.Combine(profile, "preferences.json"), () => throw Refused());
        if (saved.LocalInstallation != installation || owner.Preferences.LocalInstallation != installation) throw Refused();
        acceptedIntent = intent;
        offer = new(intent.Id, plan.Operation, "native-ready", true, plan.RequestSha256, plan.Channel,
            "Explicit installed workspace check: the retained local native stage is ready.");
        Record("accepted", new { requestId = intent.Id, localStageOnly = true });
        return new(intent.Id, intent.Action, "accepted", true, false, "Local installed check accepted.");
    }
    public async Task<Uri> BrowserEntry(LocalInstallation installation, Uri destination)
    {
        Verify(installation);
        return await real.BrowserEntry(installation, destination);
    }
    public async Task<NativeMaintenance> Maintenance(LocalInstallation installation)
    {
        Verify(installation);
        var current = await real.Maintenance(installation);
        Verify(installation);
        return WithOffer(current, plan, offer);
    }
    private static NativeMaintenance WithOffer(NativeMaintenance current, Plan plan, NativeUpdateRequest? offer)
    {
        if (current.Channel != plan.Channel || current.ApplicationVersion != plan.ApplicationVersion
            || current.NativeUpdate != null) throw Refused();
        // Only this explicit check substitutes the private offer. No service
        // record is written and ordinary authenticated offer admission is untested.
        // This baseline requires no prior native offer, even a terminal one;
        // repeated installed updates are not covered. Component-check phase is
        // independent: the real stage/helper owns unchanged-host admission.
        return current with { NativeUpdate = offer, CanInstall = true,
            NativeApplication = new(current.NativeApplication?.Current, current.NativeApplication?.Latest,
                plan.TargetSource, "update", true, "Explicit installed workspace check using the verified retained stage.") };
    }
    public async Task<INativeUpdateFinish> FinishNative(LocalInstallation installation, NativeUpdateRequest request)
    {
        if (finishing) throw Refused();
        finishing = true; // One attempt, including a pre-helper refusal.
        var phase = "admission";
        try
        {
            if (acceptedIntent == null || request != offer || owner == null || PreferenceIdentity(owner.Preferences) != preferences) throw Refused();
            var windows = Application.Current.Windows.OfType<WorkspaceWindow>().Select(x => x.RestartState()).ToList();
            CheckWorkspace(windows);
            phase = "maintenance";
            await Maintenance(installation);
            Verify(installation);
            phase = "helper";
            Record("helper-starting", new { });
            return new ObservedFinish(this, InstalledLocalService.StartNativeFinish(installation, request));
        }
        catch (Exception) { Record("finish-refused", new { phase }); throw; }
    }
    private void CheckWorkspace(List<WorkspaceWindowState> windows)
    {
        if (windows.Count != plan.Windows || windows.Sum(x => x.Views.Count) != plan.Views
            || windows.Sum(x => x.Views.Count(v => v.Id != x.ActiveViewId)) != plan.HiddenViews) throw Refused();
    }
    private sealed class ObservedFinish(InstalledUpdateChecks check, INativeUpdateFinish inner) : INativeUpdateFinish
    {
        public async Task Ready(CancellationToken cancellation)
        {
            try { await inner.Ready(cancellation); check.Record("ready", new { }); }
            catch (Exception) { check.Record("ready-refused", new { }); throw; }
        }
        public void Commit()
        {
            var owner = check.owner ?? throw Refused();
            var checkpoint = owner.Preferences.WorkspaceRestart ?? throw Refused();
            check.CheckWorkspace(checkpoint.Windows);
            if (!owner.AppRestartReady || !checkpoint.Matches(owner.Preferences.Services)
                || PreferenceIdentity(owner.Preferences) != check.preferences) throw Refused();
            // Read, never manufacture, the checkpoint just saved by the normal
            // all-view owner. It contains only presentation identities/geometry.
            var saved = AtomicFile.Read<Preferences>(Path.Combine(check.profile, "preferences.json"), () => throw Refused());
            if (JsonSerializer.Serialize(saved.WorkspaceRestart) != JsonSerializer.Serialize(checkpoint)
                || PreferenceIdentity(saved) != check.preferences) throw Refused();
            check.Record("commit-attempt", new { checkpointSha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(checkpoint)),
                checkpoint.RequestId, windows = checkpoint.Windows, preferencesPreserved = true });
            inner.Commit(); // No synthetic acknowledgement or completion claim.
        }
        public void Dispose() => inner.Dispose();
    }

    private void Record(string phase, object facts)
    {
        var row = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, phase, operation = plan.Operation,
            planSha256 = inputHash, requestSha256 = plan.RequestSha256, facts });
        var stream = trace ?? throw Refused();
        if (row.Length > 16384 || stream.Length + row.Length + 1 > 65536) throw Refused();
        stream.Write(row); stream.WriteByte((byte)'\n'); stream.Flush(true);
    }
    private static string PreferenceIdentity(Preferences value)
    {
        var node = JsonSerializer.SerializeToNode(value)!.AsObject();
        node.Remove(nameof(Preferences.WorkspaceRestart));
        return node.ToJsonString();
    }
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private static string Text(JsonElement value, string name) => value.GetProperty(name).GetString() ?? throw Refused();
    private static InvalidDataException Refused() => new("The explicit installed update check does not match its owned plan.");
    private static string CanonicalPath(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1024 || value.Any(char.IsControl) || value.Contains('%')
            || !Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal)
            || Path.GetFullPath(value) != value) throw Refused();
        return value;
    }
    private static byte[] Read(string path, int limit)
    {
        path = CanonicalPath(path);
        for (var part = path; part != null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw Refused();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 || stream.Length > limit) throw Refused();
        var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes); return bytes;
    }
    private static JsonDocument Parse(byte[] bytes)
    {
        var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        try { Unique(document.RootElement); return document; }
        catch { document.Dispose(); throw; }
    }
    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in value.EnumerateObject()) { if (!names.Add(entry.Name)) throw Refused(); Unique(entry.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var entry in value.EnumerateArray()) Unique(entry);
    }
    private static Plan ReadPlan(byte[] bytes, string sid)
    {
        if (bytes.Length is <= 0 or > 16384) throw Refused();
        using var document = Parse(bytes);
        var plan = document.RootElement.Deserialize<Plan>(InputJson) ?? throw Refused();
        static bool Hex(string? value, int length) => value != null && value.Length == length && value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'f');
        if (plan.SchemaVersion != 1 || plan.Kind != "installed-native-update-check" || plan.Scope != "owned-disposable-account"
            || plan.AccountSid != sid || !Regex.IsMatch(sid, @"\AS-1-5-21-(\d+-){3}\d+\z")
            || plan.RegistryKey == null || !Regex.IsMatch(plan.RegistryKey, @"\AAmplifierUnified-[0-9a-f]{16}\z")
            || !Hex(plan.Operation, 32) || !Hex(plan.BaselineSource, 40) || !Hex(plan.TargetSource, 40)
            || plan.BaselineSource == plan.TargetSource || !Hex(plan.ApplicationSource, 40)
            || new[] { plan.RequestSha256, plan.BaselineManifestSha256, plan.TargetManifestSha256, plan.PreferencesSha256 }.Any(x => !Hex(x, 64))
            || plan.BaselineManifestSha256 == plan.TargetManifestSha256
            || plan.ApplicationVersion == null || !Regex.IsMatch(plan.ApplicationVersion, @"\A\d{1,4}\.\d{1,4}\.\d{1,4}\z")
            || plan.Channel is not ("recommended" or "preview" or "experimental")
            || plan.Windows is < 2 or > 4 || plan.Views < plan.Windows + 1 || plan.Views > 8
            || plan.HiddenViews < 1 || plan.HiddenViews > plan.Views - plan.Windows) throw Refused();
        CanonicalPath(plan.Root); CanonicalPath(plan.Home);
        if (plan.Home != Path.Combine(plan.Root, "app") || plan.Origin == null
            || new Endpoint(plan.Origin).ToString() != plan.Origin || !new Endpoint(plan.Origin).Origin.IsLoopback
            || new Endpoint(plan.Origin).Origin.Scheme != "https") throw Refused();
        return plan;
    }

    // Runs with the existing native --self-test owner, without an installed
    // product, service, account mutation, browser or replacement operation.
    internal static void CheckInputReader()
    {
        const string sid = "S-1-5-21-1-2-3-1001";
        var plan = new Plan(1, "installed-native-update-check", "owned-disposable-account", sid,
            "AmplifierUnified-0123456789abcdef", @"C:\Owned", @"C:\Owned\app", "https://localhost:8941", new('a', 32),
            new('b', 64), new('c', 40), new('d', 64), new('e', 40), new('f', 64), "0.142.11", new('a', 40),
            "recommended", new('a', 64), 2, 3, 1);
        byte[] Bytes(Plan value) => JsonSerializer.SerializeToUtf8Bytes(value, InputJson);
        if (ReadPlan(Bytes(plan), sid) != plan) throw Refused();
        foreach (var invalid in new[] { plan with { Scope = "kept-account" }, plan with { AccountSid = sid + "0" },
            plan with { Operation = "../other" }, plan with { RequestSha256 = new('B', 64) },
            plan with { BaselineSource = plan.TargetSource }, plan with { Root = @"C:\Owned\..\Elsewhere" },
            plan with { Home = @"C:\Elsewhere" }, plan with { Origin = "http://localhost:8941" },
            plan with { Origin = "https://other.example" }, plan with { Windows = 1 }, plan with { Views = 2 },
            plan with { HiddenViews = 0 }, plan with { Channel = "private" } }) Reject(Bytes(invalid));
        var json = Encoding.UTF8.GetString(Bytes(plan));
        Reject(Encoding.UTF8.GetBytes("{\"schemaVersion\":1," + json[1..]));
        var node = JsonNode.Parse(json)!.AsObject(); node["unknown"] = true; Reject(Encoding.UTF8.GetBytes(node.ToJsonString()));
        node.Remove("unknown"); node.Remove("scope"); Reject(Encoding.UTF8.GetBytes(node.ToJsonString()));
        var target = new { source = plan.TargetSource, manifestSha256 = plan.TargetManifestSha256 };
        foreach (var request in new[] {
            JsonSerializer.SerializeToUtf8Bytes(new { delivery = new { recipe = new { native = target } } }),
            JsonSerializer.SerializeToUtf8Bytes(new { delivery = new { url = "https://example.test/host.zip" },
                nativeInstallerReceipt = new { desktop = target } }) })
        {
            using var document = Parse(request);
            var selected = NativeTarget(document.RootElement);
            if (Text(selected, "source") != plan.TargetSource
                || Text(selected, "manifestSha256") != plan.TargetManifestSha256) throw Refused();
        }
        var complete = new JsonObject { ["delivery"] = new JsonObject(),
            ["nativeInstallerReceipt"] = new JsonObject { ["desktop"] = JsonSerializer.SerializeToNode(target) } };
        foreach (var recipe in new JsonNode?[] { null, new JsonObject(), new JsonObject { ["native"] = null } })
        {
            var invalid = complete.DeepClone().AsObject();
            invalid["delivery"]!["recipe"] = recipe;
            RejectTarget(invalid); // A present but invalid recipe must not fall back to a receipt.
        }
        foreach (var missing in new[] { "delivery", "nativeInstallerReceipt" })
        {
            var invalid = complete.DeepClone().AsObject(); invalid.Remove(missing); RejectTarget(invalid);
        }
        var noDesktop = complete.DeepClone().AsObject();
        noDesktop["nativeInstallerReceipt"]!.AsObject().Remove("desktop"); RejectTarget(noDesktop);
        var offer = new NativeUpdateRequest(plan.Operation, plan.Operation, "native-ready", true,
            plan.RequestSha256, plan.Channel, "Explicit local stage.");
        foreach (var phase in new[] { "idle", "current", "check-failed", "offline", "waiting", "checking" })
        {
            var current = new NativeMaintenance(plan.Channel, phase, "Original component state.",
                new("current", "Current", "Unchanged"), 1234.25, plan.ApplicationVersion, null, null);
            var available = WithOffer(current, plan, null);
            if (available.NativeUpdate != null || available.CanFinishNative
                || available.NativeApplication is not { UpdateAvailable: true, Status: "update" } selected
                || selected.Source != plan.TargetSource) throw Refused();
            var projected = WithOffer(current, plan, offer);
            // The pure adapter has no command/service owner; every observed
            // component field is retained, rather than reclassified as idle.
            if (projected != available with { NativeUpdate = offer } || !projected.CanFinishNative) throw Refused();
            foreach (var conflict in new[] { current with { Channel = "experimental" },
                current with { ApplicationVersion = "0.0.0" },
                current with { NativeUpdate = offer with { Status = "installed", ReadyToExit = false } },
                current with { NativeUpdate = offer with { Status = "failed", ReadyToExit = false } } })
            {
                try { WithOffer(conflict, plan, offer); }
                catch (InvalidDataException) { continue; }
                throw new InvalidDataException("A conflicting installed-check offer was accepted.");
            }
        }
        void Reject(byte[] invalid)
        {
            try { ReadPlan(invalid, sid); }
            catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException) { return; }
            throw new InvalidDataException("An invalid installed-check input was accepted.");
        }
        void RejectTarget(JsonObject invalid)
        {
            try
            {
                using var document = Parse(Encoding.UTF8.GetBytes(invalid.ToJsonString()));
                var selected = NativeTarget(document.RootElement);
                _ = Text(selected, "source"); _ = Text(selected, "manifestSha256");
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or KeyNotFoundException) { return; }
            throw new InvalidDataException("An invalid installed-check native target was accepted.");
        }
    }
}
