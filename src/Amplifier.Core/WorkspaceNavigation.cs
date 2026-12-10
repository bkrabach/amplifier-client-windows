using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Amplifier.Core;

/// An activation names a saved registration, never an arbitrary URL or native command.
public sealed record WorkspaceActivation(string? ComputerId = null, string? ChatId = null,
    bool NewWindow = false, bool Background = false, bool Settings = false)
{
    public static WorkspaceActivation Parse(string[] args)
    {
        if (args.Length > 8) throw new ArgumentException("Invalid Amplifier shortcut.");
        string? computer = null, chat = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var arg in args)
            if (arg == null || arg.Length > 1024 || arg.Any(char.IsControl)) throw new ArgumentException("Invalid Amplifier shortcut.");
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!seen.Add(arg)) throw new ArgumentException("Repeated Amplifier shortcut option.");
            switch (arg)
            {
                case "--preview": case "--new-window": case "--background": case "--settings": break;
                case "--computer":
                    if (++i == args.Length || !Guid.TryParseExact(args[i], "N", out _)) throw new ArgumentException("Choose a saved computer.");
                    computer = args[i]; break;
                case "--chat":
                    if (++i == args.Length || !WorkspacePolicy.ValidChatId(args[i]))
                        throw new ArgumentException("Invalid chat destination.");
                    chat = args[i]; break;
                default: throw new ArgumentException("Unknown Amplifier shortcut option.");
            }
        }
        var background = seen.Contains("--background"); var settings = seen.Contains("--settings");
        if (chat != null && computer == null || (background || settings) && (computer != null || chat != null || seen.Contains("--new-window")) || background && settings)
            throw new ArgumentException("Conflicting Amplifier shortcut options.");
        return new(computer, chat, seen.Contains("--new-window"), background, settings);
    }

    public string[] Arguments()
    {
        var args = new List<string>();
        if (ComputerId != null) { args.Add("--computer"); args.Add(ComputerId); }
        if (ChatId != null) { args.Add("--chat"); args.Add(ChatId); }
        if (NewWindow) args.Add("--new-window");
        if (Background) args.Add("--background");
        if (Settings) args.Add("--settings");
        return args.ToArray();
    }
}

public enum WorkspaceNavigation { Inside, Browser, Refuse }

public enum WorkspaceSettingsSection { General, AI, Computers, Appearance, Updates, Privacy }

public static class WorkspacePolicy
{
    public static bool ValidChatId(string? value) => !string.IsNullOrEmpty(value) && value.Length <= 200
        && !value.Any(char.IsControl);

    public static Uri ChatDestination(Registration registration, string id) => ValidChatId(id)
        ? new Endpoint(registration.Address).Chat(id) : throw new ArgumentException("Invalid chat destination.");

    public static string SettingsTitle(WorkspaceSettingsSection section) => section switch {
        WorkspaceSettingsSection.General => "General", WorkspaceSettingsSection.AI => "AI & tools",
        WorkspaceSettingsSection.Computers => "Computers & connections",
        WorkspaceSettingsSection.Appearance => "Appearance & notifications",
        WorkspaceSettingsSection.Updates => "Updates & repair", WorkspaceSettingsSection.Privacy => "Privacy & data",
        _ => throw new ArgumentOutOfRangeException(nameof(section))
    };

    public static Uri SettingsDestination(Registration captured, Registration? current, WorkspaceSettingsSection? section = null)
    {
        if (current == null || captured.Id != current.Id || captured.Address != current.Address
            || captured.HostIdentity != current.HostIdentity)
            throw new InvalidOperationException("This computer changed. Choose it again in Settings.");
        var page = section switch {
            null => null,
            WorkspaceSettingsSection.General => "chat-input", WorkspaceSettingsSection.AI => "ai-connections",
            WorkspaceSettingsSection.Computers => "computers", WorkspaceSettingsSection.Appearance => "appearance",
            WorkspaceSettingsSection.Updates => "updates", WorkspaceSettingsSection.Privacy => "privacy",
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };
        return new Uri(new Endpoint(captured.Address).Origin, page == null ? "/?settings" : "/?settings=" + page);
    }

    // This directory name carries no URL, account label, credential or filesystem input.
    // Two registrations of the same origin deliberately have separate browser sessions.
    public static string SessionKey(Registration registration)
    {
        if (!Guid.TryParseExact(registration.Id, "N", out _)) throw new InvalidDataException("Invalid saved computer identity.");
        var binding = JsonSerializer.Serialize(new[] { registration.Id, new Endpoint(registration.Address).ToString(), registration.HostIdentity });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));
    }

    public static WorkspaceNavigation Classify(Endpoint endpoint, Uri target)
    {
        if (!target.IsAbsoluteUri || target.UserInfo.Length != 0 || target.Scheme is not ("https" or "http")
            || LocalBrowserEntry.HasTicket(target))
            return WorkspaceNavigation.Refuse;
        return target.GetLeftPart(UriPartial.Authority) == endpoint.ToString()
            ? WorkspaceNavigation.Inside : WorkspaceNavigation.Browser;
    }

    public static Registration Resolve(IReadOnlyList<Registration> registrations, string? preferred, string? exact)
    {
        // A removed shortcut target must never silently fall back to another computer.
        var selected = exact != null ? registrations.SingleOrDefault(x => x.Id == exact)
            : registrations.FirstOrDefault(x => x.Id == preferred) ?? registrations.FirstOrDefault();
        return selected ?? throw new InvalidOperationException(exact != null ? "This computer was removed. Choose a computer in Settings." : "Add a computer in Settings.");
    }
}
