using System.Text.Json;

namespace Amplifier.Core;

/// Explicit installation-owned binding, not authority inferred from a computer's URL.
public sealed record LocalInstallation(string RegistrationId, string RegistryKey, string Root,
    string Launcher, string Home, string Origin, string? PendingAction = null,
    string? LastUnconfirmedAction = null, NativeCommandIntent? NativeRequest = null);

public sealed record LocalServiceObservation(string Home, string Origin, string State, bool Ready)
{
    public static LocalServiceObservation Read(JsonElement value, string root, string launcher,
        string? expectedHome = null, string? expectedOrigin = null)
    {
        static string Text(JsonElement value, string key) => value.GetProperty(key).GetString() ?? throw new InvalidDataException("Missing installation identity.");
        try
        {
            if (value.GetProperty("schemaVersion").GetInt32() != 1
                || !StringComparer.OrdinalIgnoreCase.Equals(Text(value, "root"), root)
                || !StringComparer.OrdinalIgnoreCase.Equals(Text(value, "launcher"), launcher))
                throw new InvalidDataException("The installed Amplifier binding changed.");
            var home = Text(value, "home");
            var origin = new Endpoint(Text(value.GetProperty("network"), "origin"));
            if (origin.Origin.Scheme != "https" || string.IsNullOrWhiteSpace(home)
                || expectedHome != null && !StringComparer.OrdinalIgnoreCase.Equals(home, expectedHome)
                || expectedOrigin != null && origin != new Endpoint(expectedOrigin))
                throw new InvalidDataException("The installed computer's address or data folder changed.");
            var service = value.GetProperty("service");
            if (!service.GetProperty("registered").GetBoolean()) throw new InvalidDataException("Amplifier's managed service is not installed.");
            var health = service.GetProperty("health"); var state = Text(health, "service");
            if (state is not ("running" or "stopped" or "starting" or "stopping" or "failed" or "unknown"))
                throw new InvalidDataException("Amplifier's service state is unknown.");
            var ready = service.GetProperty("ready").GetBoolean();
            if (value.GetProperty("ok").GetBoolean() != ready || ready && (!health.GetProperty("ok").GetBoolean() || state != "running"))
                throw new InvalidDataException("Amplifier's health observation is inconsistent.");
            return new(home, origin.ToString(), state, ready);
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or ArgumentException)
        { throw new InvalidDataException("The installed Amplifier observation is invalid.", error); }
    }

    public bool Allows(string action) => action switch {
        "start" => State == "stopped", "stop" or "restart" => Ready, _ => false
    };

    public bool Settles(string action, bool commandCompleted = false) => commandCompleted && (action switch {
        "start" or "restart" => Ready, "stop" => State == "stopped", _ => false
    });
}

/// The native caller records uncertain effects in its existing preferences. It never owns the service.
public static class LocalServiceIntent
{
    public static LocalInstallation Reconcile(LocalInstallation installation, LocalServiceObservation observed,
        string? completedCommand = null)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(installation.Home, observed.Home) || new Endpoint(installation.Origin) != new Endpoint(observed.Origin))
            throw new InvalidOperationException("The observation belongs to another installation.");
        return installation.PendingAction is { } action && observed.Settles(action, completedCommand == action)
            ? installation with { PendingAction = null } : installation;
    }
    public static LocalInstallation Begin(LocalInstallation installation, string action, LocalServiceObservation observed)
    {
        if (action is not ("start" or "stop" or "restart")) throw new ArgumentException("Unsupported service action.");
        _ = Reconcile(installation, observed); // Validate the exact installation before new intent.
        if (!observed.Allows(action)) throw new InvalidOperationException("Check this PC's service before trying this action.");
        // A new explicit action does not turn an earlier unknown outcome into success.
        // Keep one bounded historical fact, never a second service-operation fence.
        return installation with { PendingAction = action,
            LastUnconfirmedAction = installation.PendingAction ?? installation.LastUnconfirmedAction };
    }
}
