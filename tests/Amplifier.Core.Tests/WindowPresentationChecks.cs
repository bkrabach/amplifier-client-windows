using Amplifier.Core;
using System.Text.Json;

internal static class WindowPresentationChecks
{
    public static int Run()
    {
        var count = 0;
        void Check(string name, Action action) { action(); count++; Console.WriteLine("PASS " + name); }
        void Assert(bool value) { if (!value) throw new Exception("Window presentation assertion failed."); }
        var title = new WindowRect(0, 0, 1000, 40);
        Check("caption reservation matches the drawn strip at all supported DPI scales and zooms", () => {
            foreach (var dpi in new[] { 1d, 1.25, 1.5, 2 })
            foreach (var width in new[] { 1200d, 3840d })
            foreach (var zoom in new[] { .8, 1, 1.25, 2 })
            {
                var viewDip = width / dpi;
                var measuredCaptionPixels = 138 * dpi;
                var area = WindowPresentation.TitleArea(viewDip, 800, measuredCaptionPixels / dpi, zoom, false);
                Assert(area == new WindowRect(0, 0, (viewDip - 138) / zoom, 36 / zoom));
                Assert(WindowPresentation.TitleArea(viewDip, 800, 138, zoom, true) == null);
            }
            foreach (var bad in new[] { 0d, -1, double.NaN, double.PositiveInfinity })
                Assert(WindowPresentation.TitleArea(1200, 800, 138, bad, false) == null);
            Assert(WindowPresentation.TitleArea(100, 800, 138, 1, false) == null);
        });
        Check("cold and reopened startup show an automatic opening state, never a primary computer picker", () => {
            foreach (var reopen in new[] { false, true })
            {
                var state = new WorkspaceStartup();
                Assert(state.Title == "Starting Amplifier…" && state.Busy && state.ShowComputerChoice);
                Assert(state.Detail.Contains("No action needed"));
                foreach (var stage in new[] { StartupStage.StartingLocalService, StartupStage.ConnectingLocal, StartupStage.LoadingWorkspace })
                {
                    state.Advance(stage);
                    Assert(state.Stage == stage && state.Busy && state.ShowComputerChoice);
                }
                state.Advance(StartupStage.Ready);
                Assert(!state.Busy && !state.ShowComputerChoice);
                state.Advance(StartupStage.ConnectingLocal);
                Assert(state.Stage == StartupStage.Ready);
                _ = reopen; // Both activation paths create a fresh presentation, not a saved operation.
            }
        });
        Check("startup deadlines stop activity without inventing progress or retrying commands", () => {
            foreach (var stage in new[] { StartupStage.Starting, StartupStage.StartingLocalService, StartupStage.ConnectingLocal, StartupStage.LoadingWorkspace })
            {
                var state = new WorkspaceStartup();
                state.Advance(stage);
                Assert(!state.CheckElapsed(WorkspaceStartup.StallAfter - TimeSpan.FromMilliseconds(1)));
                Assert(state.Stage == stage);
                Assert(state.CheckElapsed(WorkspaceStartup.StallAfter));
                Assert(state.Stage == StartupStage.Stalled && !state.Busy && state.ShowComputerChoice);
                state.Advance(StartupStage.LoadingWorkspace);
                Assert(state.Stage == StartupStage.Stalled);
                state.Advance(StartupStage.Ready);
                Assert(state.Stage == StartupStage.Ready);
            }
            var failed = new WorkspaceStartup();
            failed.Advance(StartupStage.Failed);
            Assert(!failed.Busy && !failed.CheckElapsed(TimeSpan.FromMinutes(5)));
            failed.Advance(StartupStage.Ready);
            Assert(failed.Stage == StartupStage.Failed);
        });
        object Rect(double x = 0, double y = 0, double width = 100, double height = 30) => new { x, y, width, height };
        string Layout(object[]? rectangles = null, object? background = null, long revision = 7)
            => JsonSerializer.Serialize(new { version = 1, type = "layout", revision, viewport = new { width = 1200, height = 800 }, dragRegions = rectangles ?? [Rect()], background = background ?? "#123456" });
        WindowPresentationMessage? Read(string value, WindowRect? area = null) => WindowPresentation.Read(value, 7, 1200, 800, area ?? title);
        Check("native header accepts only current bounded presentation messages", () => {
            var value = Read(Layout());
            Assert(value is { Type: "layout", Background: "#123456" } && value.DragRegions.Count == 1 && value.Anchor == null);
            var menu = Read(JsonSerializer.Serialize(new { version = 1, type = "computers", revision = 7, anchor = Rect(80, 3, 120, 32) }));
            Assert(menu is { Type: "computers", Anchor: not null } && menu.DragRegions.Count == 0);
            Assert(Read(Layout(revision: 6)) == null);
            foreach (var type in new[] { "service", "navigate", "close", "execute", "credentials" })
                Assert(Read(JsonSerializer.Serialize(new { version = 1, type, revision = 7, anchor = Rect() })) == null);
            Assert(Read(Layout().Replace("\"version\":1", "\"version\":2")) == null);
            Assert(Read(Layout().Replace("\"revision\":7", "\"revision\":7,\"extra\":true")) == null);
        });
        Check("native drag geometry cannot cover controls or escape the offered title area", () => {
            foreach (var rect in new[] { Rect(-1), Rect(y: -1), Rect(width: 0), Rect(height: 0), Rect(999, width: 5), Rect(y: 35, height: 10), Rect(y: 700) })
                Assert(Read(Layout([rect])) == null);
            Assert(Read(Layout(Enumerable.Repeat(Rect(), 65).ToArray())) == null);
            var resized = Read(Layout().Replace("\"width\":1200", "\"width\":800"));
            Assert(resized is { CurrentViewport: false, DragRegions.Count: 0, Background: null });
            Assert(WindowPresentation.Read(Layout([]), 7, 1200, 800, null) is not null);
            Assert(WindowPresentation.Read(Layout(), 7, 1200, 800, null) == null);
        });
        Check("a delayed viewport is inert without discarding the current document", () => {
            var delayed = WindowPresentation.Read(Layout([Rect(width: 900)]), 7, 800, 600, new(0, 0, 650, 36));
            Assert(delayed is { CurrentViewport: false, DragRegions.Count: 0, Background: null });
            Assert(Read(Layout()) is { CurrentViewport: true, DragRegions.Count: 1 });
            Assert(Read(Layout(background: "url(file:///private)").Replace("\"width\":1200", "\"width\":800")) == null);
            Assert(Read(Layout([Rect(width: 1500)]).Replace("\"width\":1200", "\"width\":800")) == null);
            Assert(Read(Layout().Replace("\"width\":1200", "\"width\":0")) == null);
        });
        Check("native theme and parser reject unbounded or executable data", () => {
            foreach (var color in new object[] { "red", "#abc", "#00000000", "url(file:///private)", "#12345Z", 4 })
                Assert(Read(Layout(background: color)) == null);
            foreach (var input in new[] { "null", "[]", "{", new string(' ', 16385), Layout().Replace("\"x\":0", "\"x\":1e300"), Layout().Replace("\"x\":0", "\"x\":\"0\"") })
                Assert(Read(input) == null);
            Assert(WindowPresentation.Read(Layout(), 7, double.NaN, 800, title) == null);
        });
        Check("version two reports only the mounted Settings group and keeps version one exact", () => {
            string V2(object? settings) => JsonSerializer.Serialize(new { version = 2, type = "layout", revision = 7,
                viewport = new { width = 1200, height = 800 }, dragRegions = new[] { Rect() }, background = "#123456", settings });
            WindowPresentationMessage? Read2(string json) => WindowPresentation.Read(json, 7, 1200, 800, title, version: 2);
            Assert(Read2(V2(null)) is { Settings: null, CurrentViewport: true });
            Assert(Read2(V2(new { group = (string?)null })) is { Settings.Group: null });
            var groups = new[] { "general", "ai", "computers", "appearance", "updates", "privacy" };
            for (var i = 0; i < groups.Length; i++)
                Assert(Read2(V2(new { group = groups[i] }))?.Settings?.Group == (WorkspaceSettingsSection)i);
            foreach (var invalid in new object[] { "general", new { group = "unknown" }, new { group = 1 }, new { },
                new { group = "ai", value = "secret" }, new { group = "updates", action = "start" } })
                Assert(Read2(V2(invalid)) == null);
            Assert(Read2(V2(new { group = "ai" }).Replace("\"group\":\"ai\"", "\"group\":\"ai\",\"group\":\"ai\"")) == null);
            Assert(Read(V2(null)) == null && Read2(Layout()) == null);
            Assert(Read2(V2(null).Replace("\"version\":2", "\"version\":3")) == null);
            Assert(Read2(V2(null).Replace(",\"settings\":null", "")) == null);
            Assert(Read2(V2(new { group = "privacy" }).Replace("\"revision\":7", "\"revision\":6")) == null);
            Assert(Read2(V2(new { group = "privacy" }).Replace("\"width\":1200", "\"width\":800")) is { CurrentViewport: false, Settings: null });
            var menu = JsonSerializer.Serialize(new { version = 2, type = "computers", revision = 7, anchor = Rect() });
            Assert(Read2(menu) is { Type: "computers", Settings: null });
            Assert(Read2(menu[..^1] + ",\"settings\":null}") == null);
        });
        Check("version three keeps layout fields exact and local maintenance is native state only", () => {
            var layout = JsonSerializer.Serialize(new { version = 3, type = "layout", revision = 7,
                viewport = new { width = 1200, height = 800 }, dragRegions = new[] { Rect() },
                background = "#123456", settings = new { group = "updates" } });
            WindowPresentationMessage? Read3(string json) => WindowPresentation.Read(json, 7, 1200, 800, title, version: 3);
            Assert(Read3(layout) is { Settings.Group: WorkspaceSettingsSection.Updates, CurrentViewport: true });
            Assert(Read3(layout[..^1] + ",\"localMaintenance\":true}") == null);
            Assert(Read3(layout.Replace("\"version\":3", "\"version\":2")) == null);
            Assert(Read3(layout.Replace("\"group\":\"updates\"", "\"group\":\"updates\",\"command\":\"update\"")) == null);
            Assert(Read3(layout.Replace("\"width\":1200", "\"width\":800")) is { CurrentViewport: false, Settings: null });
            Assert(Read3(JsonSerializer.Serialize(new { version = 3, type = "computers", revision = 7, anchor = Rect() }))
                is { Type: "computers", Settings: null });
        });
        return count;
    }
}
