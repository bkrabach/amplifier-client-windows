using System.Text.Json;

namespace Amplifier.Core;

// Presentation identity only. Web recovery content stays in the origin's browser
// storage; neither a destination URL nor a draft crosses this boundary.
public sealed record WorkspaceViewState(string Id, string RegistrationId, string SessionKey);
public sealed record WorkspaceWindowState(bool ChatWorkspace, string? ActiveViewId,
    List<WorkspaceViewState> Views, double Left, double Top, double Width, double Height,
    bool Maximized, string? SettingsRegistrationId = null, WorkspaceSettingsSection? OfflineSettings = null,
    string? SettingsSessionKey = null, bool FullScreen = false);
public sealed record WorkspaceRestartState(string RequestId, List<WorkspaceWindowState> Windows)
{
    private bool ValidStructure()
    {
        if (!ViewRestartReceipt.Identifier(RequestId) || Windows == null) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var window in Windows)
        {
            if (window == null || window.Views == null || !double.IsFinite(window.Left) || !double.IsFinite(window.Top)
                || !double.IsFinite(window.Width) || !double.IsFinite(window.Height) || window.Width < 480 || window.Height < 360
                || window.OfflineSettings is { } section && !Enum.IsDefined(section)) return false;
            if (window.ActiveViewId != null && !window.Views.Any(x => x?.Id == window.ActiveViewId)) return false;
            if ((window.SettingsRegistrationId == null) != (window.SettingsSessionKey == null)) return false;
            var sessions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var view in window.Views)
            {
                if (view == null || !ViewRestartReceipt.Identifier(view.Id) || !ids.Add(view.Id) || !sessions.Add(view.SessionKey)) return false;
            }
        }
        return true;
    }
    private static bool Registered(IReadOnlyList<Registration> registrations, string id, string sessionKey)
        => registrations.Any(x => x.Id == id && WorkspacePolicy.SessionKey(x) == sessionKey);
    public bool Matches(IReadOnlyList<Registration> registrations) => ValidStructure()
        && Windows.All(window => window.Views.All(view => Registered(registrations, view.RegistrationId, view.SessionKey))
            && (window.SettingsRegistrationId == null || Registered(registrations, window.SettingsRegistrationId, window.SettingsSessionKey!)));

    public IReadOnlyList<WorkspaceWindowState> RetainedFor(IReadOnlyList<Registration> registrations)
    {
        if (!ValidStructure()) return [];
        var retained = new List<WorkspaceWindowState>();
        foreach (var window in Windows)
        {
            var views = window.Views.Where(view => Registered(registrations, view.RegistrationId, view.SessionKey)).ToList();
            var context = window.SettingsRegistrationId != null && Registered(registrations, window.SettingsRegistrationId, window.SettingsSessionKey!);
            if (views.Count == 0 && window.Views.Count != 0 && !context) continue;
            var active = views.Any(view => view.Id == window.ActiveViewId) ? window.ActiveViewId : null;
            // Keep valid hidden views, but never switch the visible computer merely
            // because its old registration disappeared. Native Settings is neutral.
            retained.Add(window with { Views = views, ActiveViewId = active,
                SettingsRegistrationId = context ? window.SettingsRegistrationId : null,
                SettingsSessionKey = context ? window.SettingsSessionKey : null,
                OfflineSettings = active == null ? window.OfflineSettings ?? WorkspaceSettingsSection.General : window.OfflineSettings });
        }
        return retained;
    }
}

public static class ViewRestartReceipt
{
    public static bool Identifier(string? value) => value is { Length: 32 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static bool? Read(string json, string viewId, string document, string requestId)
    {
        if (json.Length > 1024 || !Identifier(viewId) || !Identifier(document) || !Identifier(requestId)) return null;
        try
        {
            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            var value = parsed.RootElement;
            if (value.ValueKind != JsonValueKind.Object) return null;
            var names = value.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Distinct().Count() != names.Length || names.Length is not (6 or 7)
                || names.Except(new[] { "type", "version", "viewId", "document", "requestId", "ready", "reason" }).Any()) return null;
            // Six fixed fields, with an optional closed refusal code.
            if (value.GetProperty("type").GetString() != "amplifier-view-restart"
                || value.GetProperty("version").GetInt32() != 1 || value.GetProperty("viewId").GetString() != viewId
                || value.GetProperty("document").GetString() != document || value.GetProperty("requestId").GetString() != requestId)
                return null;
            var ready = value.GetProperty("ready").GetBoolean();
            var hasReason = value.TryGetProperty("reason", out var reason);
            if (ready) return hasReason ? null : true;
            return hasReason && reason.GetString() is "not-ready" or "unsaved-editor" or "local-effect"
                or "storage-unavailable" or "preparation-failed" or "cancelled" ? false : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return null; }
    }
}

public interface IRestartView
{
    string ViewId { get; }
    Task<bool> PrepareRestart(string requestId, CancellationToken cancellation);
    bool RestartReady(string requestId);
    Task CancelRestart(string requestId);
}

/// One finite attempt. Refusal never closes a view or retries an uncertain prepare.
public sealed class WorkspaceRestartPreparation(IReadOnlyList<IRestartView> views)
{
    public string RequestId { get; } = Guid.NewGuid().ToString("N");
    private readonly List<IRestartView> attempted = [];
    private bool started;
    public bool Ready { get; private set; }
    public bool StillReady => Ready && views.All(x => x.RestartReady(RequestId));
    public async Task<bool> Prepare(Func<bool> current, Action persist, CancellationToken cancellation)
    {
        if (started) throw new InvalidOperationException("A restart preparation cannot be replayed.");
        started = true;
        try
        {
            if (views.Any(x => !ViewRestartReceipt.Identifier(x.ViewId)) || views.Select(x => x.ViewId).Distinct().Count() != views.Count)
                return false;
            foreach (var view in views)
            {
                cancellation.ThrowIfCancellationRequested();
                attempted.Add(view);
                if (!current() || !await view.PrepareRestart(RequestId, cancellation)) return false;
            }
            cancellation.ThrowIfCancellationRequested();
            if (!current() || views.Any(x => !x.RestartReady(RequestId))) return false;
            persist();
            Ready = true;
            return true;
        }
        finally { if (!Ready) await Cancel(); }
    }
    public async Task Cancel()
    {
        Ready = false;
        // Cancel the refusing/in-flight view too. Never let one failed renderer
        // prevent the other prepared documents from receiving their cancellation.
        foreach (var view in attempted)
        {
            try { await view.CancelRestart(RequestId); }
            catch (Exception) { /* A lost document cannot retain input admission. */ }
        }
        attempted.Clear();
    }
}
