using System.Text.RegularExpressions;
using System.Text.Json;

namespace Amplifier.Core;

/// Presentation remains separate from the installer's explicit local-service registration.
public sealed record ClientActivation(WorkspaceActivation Workspace, string? InstallationKey = null)
{
    public static ClientActivation Parse(string[] args)
    {
        if (args.FirstOrDefault() is not ("--register-installation" or "--background-installation")) return new(WorkspaceActivation.Parse(args));
        if (args.Length != 2 || args[1] == null
            || !Regex.IsMatch(args[1], @"\AAmplifierUnified-[0-9a-f]{16}\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Choose the installed Amplifier entry created by Setup.");
        return new(new(Background: args[0] == "--background-installation"), args[1]);
    }

    public string[] Arguments() => InstallationKey is { } key
        ? [Workspace.Background ? "--background-installation" : "--register-installation", key]
        : Workspace.Arguments();
}

public static class InstallerResult
{
    // This is only a selection hint. The installed owner must validate it again.
    public static string Root(JsonElement value)
    {
        if (value.GetProperty("schemaVersion").GetInt32() != 1
            || !value.GetProperty("ok").GetBoolean()
            || value.GetProperty("status").GetString() is not ("installed" or "ready")
            || value.GetProperty("root").GetString() is not { } root
            || root.Length is < 3 or > 1024 || root.Any(char.IsControl))
            throw new InvalidDataException("Amplifier Setup has not confirmed an installed computer.");
        return root;
    }
}
