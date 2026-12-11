using System.Text;
using System.Text.Json;

namespace Amplifier.Core;

/// Saved before the one native CLI invocation; acceptance is never completion.
public sealed record NativeCommandIntent(string Id, string Action)
{
    public bool IsValid => NativeUpdateJson.Hex(Id, 32) && Action is "updates.check" or "updates.install";
}

public sealed record NativeCommandReceipt(string? Id, string Action, string Status,
    bool? Accepted, bool Completed, string Message)
{
    public static NativeCommandReceipt Read(string json, NativeCommandIntent expected)
    {
        if (!expected.IsValid) throw NativeUpdateJson.Invalid();
        using var document = NativeUpdateJson.Parse(json, 4096);
        var value = document.RootElement;
        var ok = NativeUpdateJson.Boolean(value, "ok");
        var status = NativeUpdateJson.Text(value, "status", 32);
        // A canonical unavailable observation confirms that no command was
        // admitted and may contain service fields instead of a command receipt.
        var unavailable = !ok && status == "unavailable";
        if (!unavailable)
            NativeUpdateJson.Fields(value, ["ok", "action", "status", "accepted", "completed", "message"], ["id"]);
        var action = unavailable && !value.TryGetProperty("action", out _) ? expected.Action
            : NativeUpdateJson.Text(value, "action", 32);
        var acceptedValue = unavailable && !value.TryGetProperty("accepted", out _) ? default
            : NativeUpdateJson.Property(value, "accepted");
        bool? accepted = acceptedValue.ValueKind == JsonValueKind.Undefined ? false
            : acceptedValue.ValueKind == JsonValueKind.Null ? null : NativeUpdateJson.Boolean(value, "accepted");
        var completed = !(unavailable && !value.TryGetProperty("completed", out _)) && NativeUpdateJson.Boolean(value, "completed");
        var id = value.TryGetProperty("id", out _) ? NativeUpdateJson.NullableText(value, "id", 32) : null;
        var message = NativeUpdateJson.Text(value, "message", 1024, empty: true);
        if (action != expected.Action || completed || id != expected.Id && !(id == null && status == "unavailable")
            || status switch {
                "accepted" => !ok || accepted != true,
                "unknown" => ok || accepted != null,
                "rejected" or "unavailable" => ok || accepted != false,
                _ => true
            }) throw NativeUpdateJson.Invalid();
        return new(id, action, status, accepted, completed, message);
    }
}

/// These are bounded source-owned display fields, never authority to run an action.
public sealed record NativeCurrentStatus(string Status, string Title, string Detail);
public sealed record NativeApplicationPart(string? Current, string? Latest, string? Source,
    string Status, bool UpdateAvailable, string Detail);
public sealed record NativeUpdateRequest(string RequestId, string? Operation, string Status,
    bool ReadyToExit, string? RequestSha256, string? Channel, string Message)
{
    public bool CanRestart => Status == "native-ready" && ReadyToExit
        && RequestId.Length is > 0 and <= 200 && NativeUpdateJson.Hex(Operation, 32)
        && NativeUpdateJson.Hex(RequestSha256, 64) && !string.IsNullOrWhiteSpace(Channel);
}

/// Only reads the already authenticated installed owner's status. The caller must
/// separately bind that observation to the current installation and service run.
public sealed record NativeMaintenance(string Channel, string Phase, string Detail,
    NativeCurrentStatus? CurrentStatus, double? LastCheck, string? ApplicationVersion,
    NativeApplicationPart? NativeApplication, NativeUpdateRequest? NativeUpdate, bool CanInstall = false)
{
    public const int MaximumBytes = 65536;
    public bool CanFinishNative => NativeUpdate is { CanRestart: true } request && request.Channel == Channel;

    public static NativeMaintenance Read(string json)
    {
        using var document = NativeUpdateJson.Parse(json, MaximumBytes);
        var root = document.RootElement;
        if (!NativeUpdateJson.Boolean(root, "ok") || NativeUpdateJson.Text(root, "service", 32) != "running"
            || !NativeUpdateJson.Boolean(root, "processVerified")) throw NativeUpdateJson.Invalid();
        var maintenance = NativeUpdateJson.Object(root, "maintenance");
        var channel = NativeUpdateJson.Text(maintenance, "channel", 64);
        var updates = NativeUpdateJson.Object(maintenance, "updates");
        var phase = NativeUpdateJson.OptionalText(updates, "phase", 64) ?? "unknown";
        var detail = NativeUpdateJson.OptionalText(updates, "detail", 2048, empty: true) ?? "";
        var lastCheckValue = updates.TryGetProperty("lastCheck", out var checkedValue) ? checkedValue : default;
        double? lastCheck = null;
        if (lastCheckValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (lastCheckValue.ValueKind != JsonValueKind.Number || !lastCheckValue.TryGetDouble(out var time)
                || !double.IsFinite(time) || time < 0) throw NativeUpdateJson.Invalid();
            lastCheck = time;
        }
        var currentValue = updates.TryGetProperty("currentStatus", out var statusValue) ? statusValue : default;
        var current = currentValue.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : new NativeCurrentStatus(
            NativeUpdateJson.Text(currentValue, "status", 64), NativeUpdateJson.Text(currentValue, "title", 512),
            NativeUpdateJson.Text(currentValue, "detail", 2048, empty: true));
        var parts = NativeUpdateJson.Property(maintenance, "parts");
        if (parts.ValueKind != JsonValueKind.Array) throw NativeUpdateJson.Invalid();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? application = null;
        NativeApplicationPart? native = null;
        foreach (var part in parts.EnumerateArray())
        {
            var id = NativeUpdateJson.Text(part, "id", 128);
            if (!ids.Add(id)) throw NativeUpdateJson.Invalid();
            if (id == "application") application = NativeUpdateJson.NullableText(part, "version", 128);
            if (id != "native-application") continue;
            var status = NativeUpdateJson.Text(part, "status", 32);
            var available = NativeUpdateJson.Boolean(part, "updateAvailable");
            if (status is not ("current" or "update" or "unverified" or "not_checked") || available != (status == "update"))
                throw NativeUpdateJson.Invalid();
            native = new(NativeUpdateJson.OptionalText(part, "current", 128),
                NativeUpdateJson.OptionalText(part, "latest", 128), NativeUpdateJson.OptionalText(part, "source", 128),
                status, available, NativeUpdateJson.Text(part, "detail", 2048, empty: true));
        }
        NativeUpdateRequest? request = null;
        if (maintenance.TryGetProperty("nativeUpdate", out var pending) && pending.ValueKind != JsonValueKind.Null)
        {
            var requestId = NativeUpdateJson.Text(pending, "requestId", 200);
            var operation = NativeUpdateJson.OptionalText(pending, "operation", 32);
            var status = NativeUpdateJson.Text(pending, "status", 64);
            var ready = NativeUpdateJson.Boolean(pending, "readyToExit");
            var digest = NativeUpdateJson.OptionalText(pending, "requestSha256", 64);
            var requestChannel = NativeUpdateJson.OptionalText(pending, "channel", 64);
            if (operation != null && !NativeUpdateJson.Hex(operation, 32)
                || digest != null && !NativeUpdateJson.Hex(digest, 64)
                || status == "native-ready" && (digest == null || operation == null || requestChannel == null)
                || ready && status != "native-ready") throw NativeUpdateJson.Invalid();
            request = new(requestId, operation, status, ready, digest, requestChannel,
                NativeUpdateJson.Text(pending, "message", 1024, empty: true));
        }
        return new(channel, phase, detail, current, lastCheck, application, native, request,
            NativeUpdateJson.Boolean(updates, "canInstall"));
    }
}

/// A fixed two-message protocol for the installation-owned helper. It has no URL,
/// path, executable or generic message field. Neither method owns a helper process.
public static class NativeUpdatePipe
{
    public const int MaximumLineBytes = 1024; // Includes the terminating LF.

    public static async Task ReadReadyAsync(Stream input, string operation, string requestSha256,
        CancellationToken cancellation = default)
    {
        ValidateIdentity(operation, requestSha256);
        var line = new byte[MaximumLineBytes];
        var length = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            // Reading one byte deliberately avoids StreamReader/decoder prefetch.
            if (await input.ReadAsync(line.AsMemory(length, 1), cancellation).ConfigureAwait(false) != 1)
                throw NativeUpdateJson.Invalid();
            if (line[length++] == (byte)'\n') break;
            if (length == MaximumLineBytes) throw NativeUpdateJson.Invalid();
        }
        cancellation.ThrowIfCancellationRequested();
        string json;
        try { json = NativeUpdateJson.Utf8.GetString(line, 0, length - 1); }
        catch (DecoderFallbackException) { throw NativeUpdateJson.Invalid(); }
        using var document = NativeUpdateJson.Parse(json, MaximumLineBytes - 1);
        var value = document.RootElement;
        NativeUpdateJson.Fields(value, ["schemaVersion", "status", "operation", "requestSha256"]);
        var schema = NativeUpdateJson.Property(value, "schemaVersion");
        if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1
            || NativeUpdateJson.Text(value, "status", 16) != "ready"
            || NativeUpdateJson.Text(value, "operation", 32) != operation
            || NativeUpdateJson.Text(value, "requestSha256", 64) != requestSha256)
            throw NativeUpdateJson.Invalid();
    }

    /// Call immediately after the final readiness check on the UI dispatcher.
    /// Any write/flush error is uncertain delivery; never automatically retry it.
    public static void WriteCommit(Stream output, string operation, string requestSha256)
    {
        var bytes = Commit(operation, requestSha256);
        output.Write(bytes);
        output.Flush();
    }

    /// Cancellation can refuse before the write starts. Once it starts, cancellation
    /// cannot turn possibly delivered COMMIT bytes into an uncommitted outcome.
    public static async Task WriteCommitAsync(Stream output, string operation, string requestSha256,
        CancellationToken cancellation = default)
    {
        var bytes = Commit(operation, requestSha256);
        cancellation.ThrowIfCancellationRequested();
        await output.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
        await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static byte[] Commit(string operation, string requestSha256)
    {
        ValidateIdentity(operation, requestSha256);
        return NativeUpdateJson.Utf8.GetBytes(JsonSerializer.Serialize(new {
            schemaVersion = 1, action = "commit", operation, requestSha256 }) + "\n");
    }

    private static void ValidateIdentity(string operation, string requestSha256)
    {
        if (!NativeUpdateJson.Hex(operation, 32) || !NativeUpdateJson.Hex(requestSha256, 64))
            throw NativeUpdateJson.Invalid();
    }
}

internal static class NativeUpdateJson
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static InvalidDataException Invalid() => new("The installed app update response is invalid.");
    internal static bool Hex(string? value, int length) => value?.Length == length
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static JsonDocument Parse(string json, int maximumBytes)
    {
        JsonDocument? document = null;
        try
        {
            if (json.Length > maximumBytes || Utf8.GetByteCount(json) > maximumBytes) throw Invalid();
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            Unique(document.RootElement);
            return document;
        }
        catch (Exception error) when (error is JsonException or EncoderFallbackException or InvalidDataException or InvalidOperationException)
        {
            document?.Dispose();
            throw Invalid(); // Never carry command output or raw parser errors to UI/logs.
        }
    }

    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw Invalid();
                Unique(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var child in value.EnumerateArray()) Unique(child);
    }

    internal static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(name, out var result) ? result : throw Invalid();
    internal static JsonElement Object(JsonElement value, string name)
    {
        var result = Property(value, name);
        return result.ValueKind == JsonValueKind.Object ? result : throw Invalid();
    }
    internal static bool Boolean(JsonElement value, string name)
    {
        var result = Property(value, name);
        return result.ValueKind is JsonValueKind.True or JsonValueKind.False ? result.GetBoolean() : throw Invalid();
    }
    internal static string Text(JsonElement value, string name, int maximum, bool empty = false)
    {
        var result = Property(value, name);
        if (result.ValueKind != JsonValueKind.String) throw Invalid();
        string text;
        try { text = result.GetString()!; }
        catch (InvalidOperationException) { throw Invalid(); }
        if (text.Length > maximum || !empty && string.IsNullOrWhiteSpace(text)
            || text.Any(c => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            throw Invalid();
        try { _ = Utf8.GetByteCount(text); }
        catch (EncoderFallbackException) { throw Invalid(); }
        return text;
    }
    internal static string? NullableText(JsonElement value, string name, int maximum)
        => Property(value, name).ValueKind == JsonValueKind.Null ? null : Text(value, name, maximum);
    internal static string? OptionalText(JsonElement value, string name, int maximum, bool empty = false)
        => value.TryGetProperty(name, out var property) && property.ValueKind != JsonValueKind.Null
            ? Text(value, name, maximum, empty) : null;
    internal static void Fields(JsonElement value, string[] required, string[]? optional = null)
    {
        if (value.ValueKind != JsonValueKind.Object || required.Any(name => !value.TryGetProperty(name, out _))
            || value.EnumerateObject().Any(p => !required.Contains(p.Name) && !(optional?.Contains(p.Name) ?? false)))
            throw Invalid();
    }
}
