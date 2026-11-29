using Amplifier.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class LocalHostChecks
{
    public static async Task<int> RunAsync()
    {
        var checks = 0;
        void Assert(bool value) { if (!value) throw new InvalidDataException("Local setup check failed."); }
        async Task Reject(Func<Task> action) { var refused = false;try { await action(); } catch (Exception) { refused = true; }Assert(refused);checks++; }
        var root = Path.Combine(Path.GetTempPath(), "amplifier-host-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert(LocalHostPackage.Read(root, "windows-x86_64") == null);checks++;
            var folder = Path.Combine(root, "support", "host");Directory.CreateDirectory(folder);
            var source = new string('a', 40);
            var archive = Encoding.UTF8.GetBytes("fixture host bytes never executed");
            var setup = Encoding.UTF8.GetBytes("MZfixture setup never executed");
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new { product = "amplifier-unified", version = "1.2.3", source, target = "windows-x86_64" });
            string Hash(byte[] raw) => Convert.ToHexStringLower(SHA256.HashData(raw));
            var delivery = new { schema_version = 1, version = "1.2.3", source, target = "windows-x86_64",
                asset_name = "amplifier-unified-1.2.3-windows-x86_64.zip", archive_sha256 = Hash(archive), manifest_sha256 = Hash(manifest) };
            var native = new { schema_version = 1, version = "1.2.3", source, asset_name = "AmplifierUnifiedSetup-1.2.3-windows-x64.exe", sha256 = Hash(setup), bytes = setup.Length };
            File.WriteAllBytes(Path.Combine(folder, "host.zip"), archive);File.WriteAllBytes(Path.Combine(folder, "Setup.exe"), setup);
            File.WriteAllBytes(Path.Combine(folder, "host.manifest.json"), manifest);
            File.WriteAllText(Path.Combine(folder, "delivery.json"), JsonSerializer.Serialize(delivery));
            File.WriteAllText(Path.Combine(folder, "setup.json"), JsonSerializer.Serialize(native));
            var package = LocalHostPackage.Read(root, "windows-x86_64")!;
            await package.VerifyAsync(default);checks++;
            foreach (var name in new[] { "host.zip", "Setup.exe", "host.manifest.json" })
            {
                var path = Path.Combine(folder, name);var saved = File.ReadAllBytes(path);File.AppendAllText(path, "changed");
                await Reject(() => package.VerifyAsync(default));File.WriteAllBytes(path, saved);
            }
            await Reject(() => Task.FromResult(LocalHostPackage.Read(root, "windows-aarch64")));
            var planFile = Path.Combine(folder, "setup.json");var plan = JsonNode.Parse(File.ReadAllText(planFile))!.AsObject();
            var original = plan.ToJsonString();
            foreach (var field in new[] { "version", "source", "asset_name", "sha256" })
            {
                plan[field] = "different";File.WriteAllText(planFile, plan.ToJsonString());
                await Reject(() => Task.FromResult(LocalHostPackage.Read(root, "windows-x86_64")));
                plan = JsonNode.Parse(original)!.AsObject();
            }
            File.WriteAllText(planFile, original);
            // Existing native hosts may be newer; readiness is identity-bound,
            // not a reason to reinstall the version inside the companion.
            var installed = Path.Combine(root, "installed");
            var observed = JsonSerializer.Serialize(new {
                schemaVersion = 1, ok = true, status = "current", root = installed, home = Path.Combine(installed, "app"),
                version = "2.0.0", revision = new string('b', 40), launcher = Path.Combine(installed, "bin", "amplifier-unified.exe"),
                service = new { requested = true, registered = true, ready = true, health = new { ok = true, responding = true, processVerified = true } },
                network = new { origin = "https://localhost:23456", caFingerprint = string.Join(":", Enumerable.Repeat("AB", 32)) }, browserTrustVerified = false });
            var parsed = LocalHostObservation.Parse(observed, installed);
            Assert(parsed.Ready && parsed.Version == "2.0.0" && parsed.CaFingerprint == string.Concat(Enumerable.Repeat("ab", 32)));checks++;
            await Reject(() => Task.FromResult(LocalHostObservation.Parse(observed, Path.Combine(root, "another"))));
            foreach (var change in new[] {
                observed.Replace("https://localhost:23456", "http://localhost:23456"),
                observed.Replace("https://localhost:23456", "https://other.example"),
                observed.Replace("\"processVerified\":true", "\"processVerified\":false"),
                observed.Replace("\"responding\":true", "\"responding\":false"),
                observed.Replace("\"registered\":true", "\"registered\":false"),
                observed.Replace("\"browserTrustVerified\":false", "\"browserTrustVerified\":true") })
                await Reject(() => Task.FromResult(LocalHostObservation.Parse(change, installed)));
            var stopped = observed.Replace("\"ok\":true", "\"ok\":false").Replace("\"ready\":true", "\"ready\":false");
            Assert(!LocalHostObservation.Parse(stopped, installed).Ready);checks++;
            Console.WriteLine($"PASS {checks} local host package, tamper, readiness and reuse checks");
            return checks;
        }
        finally { Directory.Delete(root, true); }
    }
}
