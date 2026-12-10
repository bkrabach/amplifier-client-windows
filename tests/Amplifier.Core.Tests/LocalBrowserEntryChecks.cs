using Amplifier.Core;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

internal static class LocalBrowserEntryChecks
{
    public static async Task<int> Run()
    {
        var count = 0;
        const string origin = "https://localhost:8443";
        var ticket = new string('a', 43);
        var url = origin + "/login#ticket=" + ticket;
        byte[] Reply(string target) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { schemaVersion = 1, url = target }));
        void Check(string name, Action body) { body(); count++; Console.WriteLine("PASS " + name); }
        void Assert(bool value) { if (!value) throw new Exception("Native browser-entry assertion failed."); }
        void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException error)
            {
                Assert(!error.Message.Contains(ticket, StringComparison.Ordinal) && error.InnerException == null); return;
            }
            throw new Exception("Expected private browser-entry refusal.");
        }
        Check("native entry accepts only the exact saved HTTPS origin and one-use URL", () =>
        {
            Assert(LocalBrowserEntry.Read(Reply(url), origin).AbsoluteUri == url);
            foreach (var numeric in new[] { "https://127.0.0.1:8443", "https://[::1]:8443" })
            {
                var numericEntry = numeric + "/login#ticket=" + ticket;
                Assert(LocalBrowserEntry.Read(Reply(numericEntry), numeric).AbsoluteUri == numericEntry);
            }
            foreach (var changed in new[] {
                "https://127.0.0.1:8443/login#ticket=" + ticket,
                origin + "/login?next=/#ticket=" + ticket, origin + "/login/#ticket=" + ticket,
                origin + "/other#ticket=" + ticket, origin + "/login#ticket=" + ticket + "&next=/",
                origin + "/login#ticket=" + ticket[..42], origin + "/login#ticket=" + ticket[..42] + "%",
                "http://localhost:8443/login#ticket=" + ticket, "https://user@localhost:8443/login#ticket=" + ticket,
                "https://localhost:8444/login#ticket=" + ticket, "https://other.example/login#ticket=" + ticket })
                Reject(() => LocalBrowserEntry.Read(Reply(changed), origin));
            Reject(() => LocalBrowserEntry.Read(Reply("https://other.example/login#ticket=" + ticket), "https://other.example"));
        });
        Check("native entry requires exactly one bounded JSON result with its exact schema", () =>
        {
            foreach (var invalid in new[] {
                "", "[]", "null", "{}", "{\"schemaVersion\":2,\"url\":\"" + url + "\"}",
                "{\"schemaVersion\":\"1\",\"url\":\"" + url + "\"}",
                "{\"schemaVersion\":1,\"url\":\"" + url + "\",\"url\":\"" + url + "\"}",
                "{\"schemaVersion\":1,\"url\":\"" + url + "\",\"extra\":true}",
                "{\"schemaVersion\":1,\"url\":7}", "{\"schemaVersion\":1,\"url\":null}",
                Encoding.UTF8.GetString(Reply(url)) + "{}", "diagnostic\n" + Encoding.UTF8.GetString(Reply(url)) })
                Reject(() => LocalBrowserEntry.Read(Encoding.UTF8.GetBytes(invalid), origin));
            var maximum = Encoding.UTF8.GetString(Reply(url)).PadRight(LocalBrowserEntry.MaximumBytes);
            Assert(LocalBrowserEntry.Read(Encoding.UTF8.GetBytes(maximum), origin).AbsoluteUri == url);
            Reject(() => LocalBrowserEntry.Read(Encoding.UTF8.GetBytes(maximum + " "), origin));
            Reject(() => LocalBrowserEntry.Read(new byte[] { 0xff, 0xfe }, origin));
        });
        Check("one-use entry fragments never become ordinary navigation or external browser destinations", () =>
        {
            foreach (var target in new[] { url, origin + "/login#x=1&ticket=" + ticket,
                origin + "/login#%74icket=" + ticket, "https://other.example/login#ticket=" + ticket })
                Assert(LocalBrowserEntry.HasTicket(new Uri(target))
                    && WorkspacePolicy.Classify(new Endpoint(origin), new Uri(target)) == WorkspaceNavigation.Refuse);
            Assert(LocalBrowserEntry.IsEntryRoute(new Uri(origin + "/login")));
            Assert(LocalBrowserEntry.IsEntryRoute(new Uri(origin + "/api/browser-entry/redeem")));
            Assert(!LocalBrowserEntry.IsEntryRoute(new Uri(origin + "/connect/sign-in?first=1")));
            Assert(!LocalBrowserEntry.HasTicket(new Uri(origin + "/?chat=one#message-two")));
        });
        Check("native entry arguments retain exact bound home and relative path query and fragment", () =>
        {
            var installation = new LocalInstallation("id", "key", @"C:\Amplifier", @"C:\Amplifier\bin\amplifier-unified.exe", @"C:\Amplifier\app", origin);
            var destination = new Uri(origin + "/?chat=one%26two#message-three");
            Assert(LocalBrowserEntry.Arguments(installation, destination).SequenceEqual(new[] {
                "--data-dir", installation.Home, "open", "--native-json", "--next", "/?chat=one%26two#message-three" }));
            Assert(LocalBrowserEntry.Arguments(installation with { PendingAction = "restart" }, destination)
                .SequenceEqual(LocalBrowserEntry.Arguments(installation, destination)));
            Reject(() => LocalBrowserEntry.Arguments(installation, new Uri("https://other.example/")));
            Reject(() => LocalBrowserEntry.Arguments(installation, new Uri(url)));
        });
        using (var receiver = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None))
        {
            using var sender = new AnonymousPipeClientStream(PipeDirection.Out, receiver.ClientSafePipeHandle);
            var reading = LocalBrowserEntry.ReadAsync(receiver, origin);
            var bytes = Reply(url);
            await sender.WriteAsync(bytes.AsMemory(0, 9));
            Assert(!reading.IsCompleted);
            await sender.WriteAsync(bytes.AsMemory(9)); sender.Dispose();
            Assert((await reading.WaitAsync(TimeSpan.FromSeconds(5))).AbsoluteUri == url);
            count++; Console.WriteLine("PASS private entry pipe waits for the complete bounded reply");
        }
        using (var oversized = new MemoryStream(new byte[LocalBrowserEntry.MaximumBytes * 3]))
        {
            try { await LocalBrowserEntry.ReadAsync(oversized, origin); throw new Exception("Expected oversized reply refusal."); }
            catch (InvalidDataException) { Assert(oversized.Position == oversized.Length); }
            count++; Console.WriteLine("PASS oversized private entry output is drained and refused without a partial result");
        }
        return count;
    }
}
