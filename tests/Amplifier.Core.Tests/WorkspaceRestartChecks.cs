using Amplifier.Core;
using System.Text.Json;

internal static class WorkspaceRestartChecks
{
    public static async Task<int> Run()
    {
        var count = 0;
        async Task Check(string name, Func<Task> run) { await run(); count++; Console.WriteLine("PASS " + name); }
        void Assert(bool value) { if (!value) throw new Exception("Workspace restart assertion failed."); }
        var first = new Registration("11111111111111111111111111111111", "https://one.example", "First", "host-one");
        var second = new Registration("22222222222222222222222222222222", "https://two.example", "Second", "host-two");
        WorkspaceViewState View(Registration registration) => new(Guid.NewGuid().ToString("N"), registration.Id, WorkspacePolicy.SessionKey(registration));
        WorkspaceWindowState Window(params WorkspaceViewState[] views) => new(true, views.FirstOrDefault()?.Id, views.ToList(), 20, 30, 900, 700, false);
        await Check("restart metadata preserves independent and hidden view identities through atomic preferences", () => {
            var a = View(first); var hidden = View(second); var another = View(first);
            var state = new WorkspaceRestartState(Guid.NewGuid().ToString("N"), [Window(a, hidden), Window(another) with { ChatWorkspace = false, Maximized = true, FullScreen = true }]);
            var folder = Path.Combine(Path.GetTempPath(), "amplifier-restart-" + Guid.NewGuid().ToString("N"));
            try
            {
                var path = Path.Combine(folder, "preferences.json");
                AtomicFile.Write(path, new Preferences { Services = [first, second], WorkspaceRestart = state });
                var restored = AtomicFile.Read(path, Preferences.ForNewUser);
                Assert(restored.WorkspaceRestart!.Matches(restored.Services));
                Assert(restored.WorkspaceRestart.Windows.SelectMany(x => x.Views).Select(x => x.Id).SequenceEqual(new[] { a.Id, hidden.Id, another.Id }));
                Assert(restored.WorkspaceRestart.Windows[0].ActiveViewId == a.Id && restored.WorkspaceRestart.Windows[1].Maximized);
                Assert(!restored.WorkspaceRestart.Windows[1].ChatWorkspace && restored.WorkspaceRestart.Windows[1].FullScreen && View(first).Id != a.Id);
                var text = File.ReadAllText(path);
                Assert(!text.Contains("draft") && !text.Contains("destination") && !text.Contains("requestId\":\"https"));
            }
            finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            return Task.CompletedTask;
        });
        await Check("restart metadata cannot retarget changed or forgotten registrations", () => {
            var state = new WorkspaceRestartState(Guid.NewGuid().ToString("N"), [Window(View(first))]);
            Assert(state.Matches([first with { Name = "Renamed" }]));
            Assert(!state.Matches([]));
            Assert(!state.Matches([first with { Address = second.Address }]));
            Assert(!state.Matches([first with { HostIdentity = "replacement" }]));
            Assert(!state.Matches([first with { Id = second.Id }]));
            var settings = state with { Windows = [Window() with { SettingsRegistrationId = first.Id, SettingsSessionKey = WorkspacePolicy.SessionKey(first), OfflineSettings = WorkspaceSettingsSection.Updates }] };
            Assert(settings.Matches([first]));
            Assert(!settings.Matches([first with { Address = second.Address }]));
            Assert(new WorkspaceRestartState(Guid.NewGuid().ToString("N"), []).Matches([first]));
            return Task.CompletedTask;
        });
        await Check("restart rejects duplicate view IDs, absent selection and invalid geometry", () => {
            var view = View(first); var window = Window(view);
            var state = new WorkspaceRestartState(Guid.NewGuid().ToString("N"), [window]);
            Assert(!(state with { Windows = [window, window] }).Matches([first]));
            Assert(!(state with { Windows = [window with { ActiveViewId = Guid.NewGuid().ToString("N") }] }).Matches([first]));
            Assert(!(state with { Windows = [window with { Width = double.NaN }] }).Matches([first]));
            Assert(!(state with { Windows = [window with { Views = [view, View(first)] }] }).Matches([first]));
            Assert(!(state with { RequestId = state.RequestId.ToUpperInvariant() + "!" }).Matches([first]));
            return Task.CompletedTask;
        });
        await Check("removed or rebound registration does not discard unrelated saved windows", () => {
            var a = View(first); var b = View(second);
            var snapshot = new WorkspaceRestartState(Guid.NewGuid().ToString("N"), [Window(a), Window(b) with { FullScreen = true }]);
            foreach (var catalog in new List<Registration>[] { [second], [first with { Address = "https://replacement.example" }, second], [first with { HostIdentity = "replacement" }, second] })
            {
                var restored = snapshot.RetainedFor(catalog);
                Assert(restored.Count == 1 && restored[0].ActiveViewId == b.Id && restored[0].FullScreen);
                Assert(restored[0].Views.Single() == b);
            }
            Assert(snapshot.Windows.Count == 2 && snapshot.Windows[0].Views.Single() == a);
            return Task.CompletedTask;
        });
        await Check("obsolete visible view keeps valid hidden views behind a neutral chooser", () => {
            var a = View(first); var b = View(second);
            var snapshot = new WorkspaceRestartState(Guid.NewGuid().ToString("N"), [Window(a,b)]);
            var restored = snapshot.RetainedFor([second]).Single();
            Assert(restored.ActiveViewId == null && restored.Views.SequenceEqual(new[] { b }));
            Assert(restored.SettingsRegistrationId == null && restored.OfflineSettings == WorkspaceSettingsSection.General);
            Assert(new WorkspaceRestartState(snapshot.RequestId, [restored]).Matches([second]));
            var stillVisible = snapshot.RetainedFor([first]).Single();
            Assert(stillVisible.ActiveViewId == a.Id && stillVisible.Views.SequenceEqual(new[] { a }) && stillVisible.OfflineSettings == null);
            return Task.CompletedTask;
        });
        await Check("changed offline Settings binding becomes neutral without selecting another computer", () => {
            var snapshot = new WorkspaceRestartState(Guid.NewGuid().ToString("N"), [Window() with {
                SettingsRegistrationId = first.Id, SettingsSessionKey = WorkspacePolicy.SessionKey(first), OfflineSettings = WorkspaceSettingsSection.Updates }]);
            var restored = snapshot.RetainedFor([second]).Single();
            Assert(restored.Views.Count == 0 && restored.ActiveViewId == null && restored.SettingsRegistrationId == null
                && restored.SettingsSessionKey == null && restored.OfflineSettings == WorkspaceSettingsSection.Updates);
            var corrupt = snapshot with { Windows = [Window(View(second)) with { Width = double.NaN }] };
            Assert(corrupt.RetainedFor([second]).Count == 0);
            return Task.CompletedTask;
        });
        await Check("readiness accepts only exact correlated bounded receipts", () => {
            var view = View(first).Id; var document = Guid.NewGuid().ToString("N"); var request = Guid.NewGuid().ToString("N");
            string Receipt(bool ready) => JsonSerializer.Serialize(new { type = "amplifier-view-restart", version = 1, viewId = view, document, requestId = request, ready });
            var ready = Receipt(true);
            Assert(ViewRestartReceipt.Read(ready, view, document, request) == true);
            Assert(ViewRestartReceipt.Read(ready, view, Guid.NewGuid().ToString("N"), request) == null);
            Assert(ViewRestartReceipt.Read(ready, Guid.NewGuid().ToString("N"), document, request) == null);
            Assert(ViewRestartReceipt.Read(ready, view, document, Guid.NewGuid().ToString("N")) == null);
            Assert(ViewRestartReceipt.Read(ready[..^1] + ",\"draft\":\"private\"}", view, document, request) == null);
            Assert(ViewRestartReceipt.Read(ready[..^1] + ",\"ready\":true}", view, document, request) == null);
            Assert(ViewRestartReceipt.Read(Receipt(false)[..^1] + ",\"reason\":\"unsaved-editor\"}", view, document, request) == false);
            Assert(ViewRestartReceipt.Read(Receipt(false)[..^1] + ",\"reason\":\"raw exception\"}", view, document, request) == null);
            Assert(ViewRestartReceipt.Read(new string(' ', 1025), view, document, request) == null);
            return Task.CompletedTask;
        });
        await Check("every retained view confirms before native metadata is saved", async () => {
            var views = new[] { new FakeView(), new FakeView(), new FakeView() };
            var preparation = new WorkspaceRestartPreparation(views); var saves = 0;
            Assert(await preparation.Prepare(() => true, () => { Assert(views.All(x => x.Ready)); saves++; }, default));
            Assert(preparation.StillReady && saves == 1 && views.All(x => x.Request == preparation.RequestId && x.Cancels == 0));
            views[1].Current = false;
            Assert(!preparation.StillReady);
            await preparation.Cancel();
            Assert(!preparation.Ready && views.All(x => x.Cancels == 1 && !x.Ready));
        });
        await Check("one refused hidden view resumes every attempted view without preparing later views", async () => {
            var firstView = new FakeView(); var refused = new FakeView { Accept = false }; var untouched = new FakeView();
            var preparation = new WorkspaceRestartPreparation([firstView, refused, untouched]); var saves = 0;
            Assert(!await preparation.Prepare(() => true, () => saves++, default));
            Assert(saves == 0 && firstView.Cancels == 1 && refused.Cancels == 1 && untouched.Request == null);
            Assert(!firstView.Ready && !preparation.StillReady);
        });
        await Check("atomic save failure resumes all views and never claims readiness", async () => {
            var view = new FakeView(); var preparation = new WorkspaceRestartPreparation([view]);
            try { await preparation.Prepare(() => true, () => throw new IOException("synthetic write refusal"), default); throw new Exception("Expected save refusal."); }
            catch (IOException) { }
            Assert(!preparation.StillReady && view.Cancels == 1 && !view.Ready);
        });
        await Check("cancellation during preparation resumes already prepared and in-flight views", async () => {
            using var cancellation = new CancellationTokenSource();
            var firstView = new FakeView(); var waiting = new FakeView { Waiting = true };
            var preparation = new WorkspaceRestartPreparation([firstView, waiting]); var saves = 0;
            var pending = preparation.Prepare(() => true, () => saves++, cancellation.Token);
            await waiting.Entered.Task;
            cancellation.Cancel();
            try { await pending; throw new Exception("Expected cancellation."); } catch (OperationCanceledException) { }
            Assert(saves == 0 && firstView.Cancels == 1 && waiting.Cancels == 1 && !preparation.StillReady);
        });
        await Check("registration or document changes invalidate otherwise successful preparation", async () => {
            var view = new FakeView(); var checks = 0; var saves = 0;
            var preparation = new WorkspaceRestartPreparation([view]);
            Assert(!await preparation.Prepare(() => ++checks == 1, () => saves++, default));
            Assert(saves == 0 && view.Cancels == 1 && !preparation.StillReady);
        });
        await Check("a failed cancellation receiver cannot strand other prepared views", async () => {
            var firstView = new FakeView { CancelFails = true }; var secondView = new FakeView();
            var preparation = new WorkspaceRestartPreparation([firstView, secondView]);
            Assert(await preparation.Prepare(() => true, () => { }, default));
            await preparation.Cancel();
            Assert(!preparation.StillReady && firstView.Cancels == 1 && secondView.Cancels == 1);
        });
        return count;
    }
    private sealed class FakeView : IRestartView
    {
        public string ViewId { get; } = Guid.NewGuid().ToString("N");
        public bool Accept = true, Ready, Current = true, Waiting, CancelFails;
        public int Cancels;
        public string? Request;
        public TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<bool> PrepareRestart(string requestId, CancellationToken cancellation)
        {
            Request = requestId; Entered.TrySetResult(true);
            if (Waiting) await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            Ready = Accept;
            return Ready;
        }
        public bool RestartReady(string requestId) => Ready && Current && Request == requestId;
        public Task CancelRestart(string requestId)
        {
            if (Request != requestId) throw new Exception("Wrong cancelled request.");
            Cancels++; Ready = false;
            return CancelFails ? Task.FromException(new IOException("synthetic lost document")) : Task.CompletedTask;
        }
    }
}
