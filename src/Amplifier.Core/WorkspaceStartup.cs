namespace Amplifier.Core;

public enum StartupStage { Starting, StartingLocalService, ConnectingLocal, LoadingWorkspace, Ready, Stalled, Failed }

/// A window selection, not a service-operation cancellation or retry token.
public sealed class WorkspaceSelection
{
    public long Generation { get; private set; }
    private bool closed;
    public long Begin() => ++Generation;
    public bool Current(long generation) => !closed && generation == Generation;
    public void Close() { closed = true; ++Generation; }
}

/// Presentation only. A timeout never cancels or repeats an installed service command.
public sealed class WorkspaceStartup
{
    public static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(45);
    public StartupStage Stage { get; private set; } = StartupStage.Starting;
    public bool Busy => Stage is StartupStage.Starting or StartupStage.StartingLocalService or StartupStage.ConnectingLocal or StartupStage.LoadingWorkspace;
    public bool ShowComputerChoice => Stage != StartupStage.Ready;
    public string Title => Stage switch {
        StartupStage.Starting => "Starting Amplifier…",
        StartupStage.StartingLocalService => "Starting local service…",
        StartupStage.ConnectingLocal => "Connecting to this PC…",
        StartupStage.LoadingWorkspace => "Loading workspace…",
        StartupStage.Stalled => "Amplifier is taking longer than expected",
        StartupStage.Failed => "Amplifier could not open this workspace",
        _ => "Workspace ready"
    };
    public string Detail => Busy ? "No action needed — opening your workspace automatically."
        : Stage == StartupStage.Stalled
            ? "The original request may still be running. You can check again when it finishes, get troubleshooting help, or choose another computer."
            : "Your saved chats and sign-ins are kept. Try again, get troubleshooting help, or choose another computer.";
    public void Advance(StartupStage stage)
    {
        // A late success can finish a slow launch; ordinary milestones cannot
        // restart the spinner after timeout or overwrite a terminal failure.
        if (Stage is StartupStage.Ready or StartupStage.Failed) return;
        if (Stage == StartupStage.Stalled && stage != StartupStage.Ready && stage != StartupStage.Failed) return;
        Stage = stage;
    }
    public bool CheckElapsed(TimeSpan elapsed)
    {
        if (!Busy || elapsed < StallAfter) return false;
        Stage = StartupStage.Stalled;
        return true;
    }
}