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
                ["--computer", first.Id, "--chat", new string('x', 201)], [null!] })
                Reject(() => WorkspaceActivation.Parse(args));
            Assert(WorkspaceActivation.Parse(["--background"]).Background);
            Assert(WorkspaceActivation.Parse(["--settings", "--preview"]).Settings);
        });
        Check("chat activation and direct destinations share the client's bounded ID rule", () =>
        {
            var maximum = new string('x', 200);
            Assert(WorkspaceActivation.Parse(["--computer", first.Id, "--chat", maximum]).ChatId == maximum);
            Assert(WorkspacePolicy.ChatDestination(first, maximum).Query == "?chat=" + maximum);
            foreach (var invalid in new[] { "", new string('x', 201), "bad\0id", "bad\nid", "bad\u007fid" })
            {
                Reject(() => WorkspaceActivation.Parse(["--computer", first.Id, "--chat", invalid]));
                Reject(() => WorkspacePolicy.ChatDestination(first, invalid));
            }
            Reject(() => WorkspacePolicy.ChatDestination(first, null!));
            var encoded = WorkspacePolicy.ChatDestination(first, "/odd & name?#");
            Assert(encoded.Query == "?chat=%2Fodd%20%26%20name%3F%23");
            Assert(encoded.AbsolutePath == "/" && encoded.Fragment == "" && encoded.UserInfo == "");
            Assert(WorkspacePolicy.Classify(new Endpoint(first.Address), encoded) == WorkspaceNavigation.Inside);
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
        Check("six settings groups use captured ordinary host editors without changing connection authority", () =>
        {
            var sections = Enum.GetValues<WorkspaceSettingsSection>();
            Assert(sections.Select(WorkspacePolicy.SettingsTitle).SequenceEqual(new[] {
                "General", "AI & tools", "Computers & connections", "Appearance & notifications", "Updates & repair", "Privacy & data" }));
            var pages = new[] { "chat-input", "ai-connections", "computers", "appearance", "updates", "privacy" };
            Assert(WorkspacePolicy.SettingsDestination(first, first) == new Uri("https://one.example/?settings"));
            for (var i = 0; i < sections.Length; i++)
            {
                var destination = WorkspacePolicy.SettingsDestination(first, first with { Name = "Renamed", Paused = true }, sections[i]);
                Assert(destination == new Uri("https://one.example/?settings=" + pages[i]));
                Assert(WorkspacePolicy.Classify(new Endpoint(first.Address), destination) == WorkspaceNavigation.Inside);
            }
            foreach (var replacement in new Registration?[] { null, other, first with { Address = other.Address }, first with { HostIdentity = "replacement" } })
                Reject(() => WorkspacePolicy.SettingsDestination(first, replacement, WorkspaceSettingsSection.Updates));
            Reject(() => WorkspacePolicy.SettingsDestination(first, first, (WorkspaceSettingsSection)99));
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
        var running = new LocalServiceObservation(installation.Home, installation.Origin, "running", true);
        var stopped = new LocalServiceObservation(installation.Home, installation.Origin, "stopped", false);
        Check("current service state does not manufacture the outcome of an uncertain command", () =>
        {
            var pending = LocalServiceIntent.Begin(installation, "stop", running);
            var saved = JsonSerializer.Deserialize<LocalInstallation>(JsonSerializer.Serialize(pending, Json.Options), Json.Options)!;
            Assert(saved == pending);
            Reject(() => LocalServiceIntent.Reconcile(saved, new(@"C:\Other", installation.Origin, "stopped", false)));
            Reject(() => LocalServiceIntent.Reconcile(saved, new(installation.Home, "https://other.example", "stopped", false)));
            Assert(LocalServiceIntent.Reconcile(saved, running) == saved);
            Assert(LocalServiceIntent.Reconcile(saved, new(installation.Home, installation.Origin, "unknown", false)) == saved);
            Assert(LocalServiceIntent.Reconcile(saved, stopped) == saved);
            Assert(LocalServiceIntent.Reconcile(saved, stopped, "stop").PendingAction == null);
            var starting = LocalServiceIntent.Begin(installation, "start", stopped);
            Assert(LocalServiceIntent.Reconcile(starting, new(installation.Home, installation.Origin, "running", false), "start") == starting);
            Assert(LocalServiceIntent.Reconcile(starting, running) == starting);
            Assert(LocalServiceIntent.Reconcile(starting, running, "start").PendingAction == null);
        });
        Check("new explicit service intent uses current proof and retains an earlier unknown outcome", () =>
        {
            var pending = LocalServiceIntent.Begin(installation, "restart", running);
            var saved = JsonSerializer.Deserialize<LocalInstallation>(JsonSerializer.Serialize(pending, Json.Options), Json.Options)!;
            Assert(saved == pending && LocalServiceIntent.Reconcile(saved, running) == saved);
            Assert(LocalServiceIntent.Reconcile(saved, running, "start") == saved);
            Assert(LocalServiceIntent.Reconcile(saved, stopped, "restart") == saved);
            Assert(LocalServiceIntent.Reconcile(saved, running, "restart").PendingAction == null);
            var stopping = LocalServiceIntent.Begin(saved, "stop", running);
            Assert(stopping.PendingAction == "stop" && stopping.LastUnconfirmedAction == "restart");
            var completed = LocalServiceIntent.Reconcile(stopping, stopped, "stop");
            Assert(completed.PendingAction == null && completed.LastUnconfirmedAction == "restart");
            var next = LocalServiceIntent.Begin(completed, "start", stopped);
            Assert(next.LastUnconfirmedAction == "restart");
            Assert(JsonSerializer.Deserialize<LocalInstallation>(JsonSerializer.Serialize(next, Json.Options), Json.Options) == next);
            Assert(LocalServiceIntent.Begin(next, "restart", running).LastUnconfirmedAction == "start");
            foreach (var action in new[] { "start", "stop", "restart" })
            {
                Reject(() => LocalServiceIntent.Begin(saved, action, new(@"C:\Other", installation.Origin, "running", true)));
                Reject(() => LocalServiceIntent.Begin(saved, action, new(installation.Home, "https://other.example", "running", true)));
                foreach (var state in new[] { "unknown", "starting", "stopping", "failed", "running" })
                    Reject(() => LocalServiceIntent.Begin(saved, action, new(installation.Home, installation.Origin, state, false)));
            }
            Reject(() => LocalServiceIntent.Begin(saved, "start", running));
            Reject(() => LocalServiceIntent.Begin(saved, "stop", stopped));
            Reject(() => LocalServiceIntent.Begin(saved, "restart", stopped));
            Reject(() => LocalServiceIntent.Begin(installation, "repair", running));
        });
        Check("selection generations fence delayed local success and failure after a remote selection", () =>
        {
            foreach (var failed in new[] { false, true })
            {
                var selection = new WorkspaceSelection();
                var local = selection.Begin();
                var pending = new TaskCompletionSource<bool>();
                var selected = "remote";
                async Task Complete()
                {
                    try { await pending.Task; if (selection.Current(local)) selected = "local"; }
                    catch { if (selection.Current(local)) selected = "local-failure"; }
                }
                var completion = Complete();
                var remote = selection.Begin();
                if (failed) pending.SetException(new IOException("late local observation")); else pending.SetResult(true);
                completion.GetAwaiter().GetResult();
                Assert(selection.Current(remote) && !selection.Current(local) && selected == "remote");
                selection.Close(); Assert(!selection.Current(remote));
            }
        });
        Check("browser entry must be fenced both before issuance and after its delayed reply", () =>
        {
            var selection = new WorkspaceSelection();
            var local = selection.Begin(); var issued = 0; var navigated = 0;
            var pending = new TaskCompletionSource<bool>();
            async Task Entry()
            {
                if (!selection.Current(local)) return;
                issued++;
                await pending.Task;
                if (selection.Current(local)) navigated++;
            }
            var entry = Entry(); selection.Begin(); pending.SetResult(true);
            entry.GetAwaiter().GetResult();
            Entry().GetAwaiter().GetResult();
            Assert(issued == 1 && navigated == 0);
        });
        return count;
    }
}
