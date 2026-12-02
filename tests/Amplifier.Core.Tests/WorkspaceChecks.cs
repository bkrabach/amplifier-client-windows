using Amplifier.Core;
using System.Text.Json;

internal static class WorkspaceChecks
{
    public static int Run()
    {
        var count = 0;
        void Check(string name, Action run) { run(); count++; Console.WriteLine("PASS " + name); }
        void Assert(bool value) { if (!value) throw new Exception("Workspace assertion failed."); }
        void Reject(Action action) { try { action(); } catch (ArgumentException) { return; } catch (InvalidOperationException) { return; } throw new Exception("Expected workspace refusal."); }
        var first = new Registration("11111111111111111111111111111111", "https://one.example", "First", "host-one");
        var other = new Registration("22222222222222222222222222222222", "https://two.example", "Other", "host-two");
        Check("captured activation never follows a later preferred computer", () =>
        {
            var saved = WorkspaceActivation.Parse(["--computer", first.Id, "--chat", "a&b", "--new-window"]);
            Assert(WorkspacePolicy.Resolve([first, other], other.Id, saved.ComputerId) == first);
            Assert(saved == WorkspaceActivation.Parse(saved.Arguments()));
            Assert(new Endpoint(first.Address).Chat(saved.ChatId!).Query == "?chat=a%26b");
            Reject(() => WorkspacePolicy.Resolve([other], other.Id, saved.ComputerId));
        });
        Check("activation accepts only bounded presentation destinations", () =>
        {
            foreach (var args in new string[][] {
                ["--url", "https://one.example"], ["--computer", "../x"], ["--chat", "chat"],
                ["--computer"], ["--settings", "--background"], ["--background", "--new-window"],
                ["--computer", first.Id, "--chat", "bad\ninput"], ["--new-window", "--new-window"],
                ["--computer", first.Id, "--chat", new string('x', 513)], [null!] })
                Reject(() => WorkspaceActivation.Parse(args));
            Assert(WorkspaceActivation.Parse(["--background"]).Background);
            Assert(WorkspaceActivation.Parse(["--settings", "--preview"]).Settings);
        });
        Check("installer activation stays separate from presentation and arbitrary native paths", () =>
        {
            const string key = "AmplifierUnified-0123456789abcdef";
            var selected = ClientActivation.Parse(["--register-installation", key]);
            Assert(selected.InstallationKey == key && selected == ClientActivation.Parse(selected.Arguments()));
            Reject(() => WorkspaceActivation.Parse(selected.Arguments()));
            foreach (var args in new string[][] {
                ["--register-installation"], ["--register-installation", @"C:\evil.exe"],
                ["--register-installation", key, "--background"], ["--register-installation", key, "--preview"],
                ["--register-installation", key, "--computer", first.Id], ["--register-installation", key + "\n"],
                ["--register-setup-result", @"C:\setup.json"] })
                Reject(() => ClientActivation.Parse(args));
            Assert(ClientActivation.Parse(["--background"]).Workspace.Background);
            var background = ClientActivation.Parse(["--background-installation", key]);
            Assert(background.InstallationKey == key && background.Workspace.Background
                && ClientActivation.Parse(background.Arguments()) == background);
        });
        Check("setup registration requires a completed result, never a pending or failed operation", () =>
        {
            JsonElement Result(string status, bool ok = true, int schemaVersion = 1) =>
                JsonSerializer.SerializeToElement(new { schemaVersion, ok, status, root = @"C:\Amplifier" });
            Assert(InstallerResult.Root(Result("installed")) == @"C:\Amplifier");
            Assert(InstallerResult.Root(Result("ready")) == @"C:\Amplifier");
            foreach (var value in new[] { Result("waiting"), Result("unknown"), Result("ready", false), Result("ready", true, 2) })
            {
                var refused = false;
                try { InstallerResult.Root(value); } catch (InvalidDataException) { refused = true; }
                Assert(refused);
            }
        });
        Check("browser sessions are stable per connection and never shared across accounts", () =>
        {
            var key = WorkspacePolicy.SessionKey(first);
            Assert(key.Length == 64 && key.All(char.IsAsciiHexDigit));
            Assert(key == WorkspacePolicy.SessionKey(first with { Name = "Renamed", Address = "https://ONE.example:443/" }));
            Assert(key != WorkspacePolicy.SessionKey(first with { Id = other.Id }));
            Assert(key != WorkspacePolicy.SessionKey(first with { HostIdentity = "replacement" }));
            Assert(key != WorkspacePolicy.SessionKey(first with { Address = other.Address }));
        });
        Check("web navigation cannot become native execution or another embedded origin", () =>
        {
            var origin = new Endpoint(first.Address);
            Assert(WorkspacePolicy.Classify(origin, new Uri("https://one.example/?chat=a#b")) == WorkspaceNavigation.Inside);
            foreach (var address in new[] { "https://one.example:444/", "https://two.example/", "http://one.example/" })
                Assert(WorkspacePolicy.Classify(origin, new Uri(address)) == WorkspaceNavigation.Browser);
            foreach (var address in new[] { "file:///C:/private", "javascript:alert(1)", "ms-settings:test", "https://user@one.example/" })
                Assert(WorkspacePolicy.Classify(origin, new Uri(address)) == WorkspaceNavigation.Refuse);
        });
        Check("Tempo starts hidden only when no preferences exist", () =>
        {
            Assert(Preferences.ForNewUser().HideTempo);
            Assert(!JsonSerializer.Deserialize<Preferences>("{}", Json.Options)!.HideTempo);
            Assert(!JsonSerializer.Deserialize<Preferences>("{\"hideTempo\":false}", Json.Options)!.HideTempo);
            Assert(JsonSerializer.Deserialize<Preferences>("{\"hideTempo\":true}", Json.Options)!.HideTempo);
        });
        var installation = new LocalInstallation(first.Id, "AmplifierUnified-0123456789abcdef", @"C:\Amplifier", @"C:\Amplifier\bin\amplifier-unified.exe", @"C:\Amplifier\app", "https://localhost:8000");
        JsonElement Observation(string root, string launcher, string home, string origin, string state, bool ready, bool registered = true)
            => JsonSerializer.SerializeToElement(new { schemaVersion = 1, ok = ready, root, launcher, home,
                network = new { origin }, service = new { registered, ready, health = new { service = state, ok = ready } } });
        Check("local service observation is bound to the installer identity and authenticated health", () =>
        {
            var observation = Observation(installation.Root, installation.Launcher, installation.Home, installation.Origin, "running", true);
            var parsed = LocalServiceObservation.Read(observation, installation.Root, installation.Launcher, installation.Home, installation.Origin);
            Assert(parsed.Ready && parsed.State == "running");
            foreach (var changed in new[] {
                Observation(@"C:\Another", installation.Launcher, installation.Home, installation.Origin, "running", true),
                Observation(installation.Root, @"C:\Another\launcher.exe", installation.Home, installation.Origin, "running", true),
                Observation(installation.Root, installation.Launcher, @"C:\OtherData", installation.Origin, "running", true),
                Observation(installation.Root, installation.Launcher, installation.Home, "https://other.example", "running", true),
                Observation(installation.Root, installation.Launcher, installation.Home, "http://localhost:8000", "running", true),
                Observation(installation.Root, installation.Launcher, installation.Home, installation.Origin, "stopped", true),
                Observation(installation.Root, installation.Launcher, installation.Home, installation.Origin, "running", true, false) })
            {
                var refused = false;
                try { LocalServiceObservation.Read(changed, installation.Root, installation.Launcher, installation.Home, installation.Origin); }
                catch (InvalidDataException) { refused = true; }
                Assert(refused);
            }
        });
        Check("uncertain local operations survive reload and cannot replay on the wrong observation", () =>
        {
            var pending = LocalServiceIntent.Begin(installation, "stop");
            var saved = JsonSerializer.Deserialize<LocalInstallation>(JsonSerializer.Serialize(pending, Json.Options), Json.Options)!;
            Assert(saved == pending);
            Reject(() => LocalServiceIntent.Begin(saved, "stop")); Reject(() => LocalServiceIntent.Begin(saved, "start"));
            Reject(() => LocalServiceIntent.Reconcile(saved, new(@"C:\Other", installation.Origin, "stopped", false)));
            Reject(() => LocalServiceIntent.Reconcile(saved, new(installation.Home, "https://other.example", "stopped", false)));
            Assert(LocalServiceIntent.Reconcile(saved, new(installation.Home, installation.Origin, "running", true)) == saved);
            Assert(LocalServiceIntent.Reconcile(saved, new(installation.Home, installation.Origin, "unknown", false)) == saved);
            Assert(LocalServiceIntent.Reconcile(saved, new(installation.Home, installation.Origin, "stopped", false)).PendingAction == null);
            var starting = LocalServiceIntent.Begin(installation, "start");
            Assert(LocalServiceIntent.Reconcile(starting, new(installation.Home, installation.Origin, "running", false)) == starting);
            Assert(LocalServiceIntent.Reconcile(starting, new(installation.Home, installation.Origin, "running", true)).PendingAction == null);
        });
        return count;
    }
}
