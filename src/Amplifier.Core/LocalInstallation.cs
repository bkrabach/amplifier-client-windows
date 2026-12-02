using System.Text.Json;

namespace Amplifier.Core;

/// Explicit installation-owned binding, not authority inferred from a computer's URL.
public sealed record LocalInstallation(string RegistrationId, string RegistryKey, string Root,
    string Launcher, string Home, string Origin, string? PendingAction = null);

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

    public bool Settles(string action) => action switch { "start" => Ready, "stop" => State == "stopped", _ => false };
}

/// The native caller records uncertain effects in its existing preferences. It never owns the service.
public static class LocalServiceIntent
{
    public static LocalInstallation Reconcile(LocalInstallation installation, LocalServiceObservation observed)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(installation.Home, observed.Home) || new Endpoint(installation.Origin) != new Endpoint(observed.Origin))
            throw new InvalidOperationException("The observation belongs to another installation.");
        return installation.PendingAction is { } action && observed.Settles(action)
            ? installation with { PendingAction = null } : installation;
    }
    public static LocalInstallation Begin(LocalInstallation installation, string action)
    {
        if (action is not ("start" or "stop")) throw new ArgumentException("Unsupported service action.");
        if (installation.PendingAction != null) throw new InvalidOperationException("A previous service operation is unconfirmed. Check its status before trying again.");
        return installation with { PendingAction = action };
    }
}
