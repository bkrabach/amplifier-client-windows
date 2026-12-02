using System.Text.RegularExpressions;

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
