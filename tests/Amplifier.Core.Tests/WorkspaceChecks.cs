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
        return count;
    }
}
