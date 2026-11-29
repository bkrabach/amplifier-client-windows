using Amplifier.Core;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class ConnectionHelperChecks
{
    public static async Task<int> RunAsync()
    {
        var checks = 0;
        void Assert(bool value) { if (!value) throw new InvalidDataException("Connection helper check failed.");checks++; }
        async Task Reject(Func<Task> action) { var refused = false;try { await action(); } catch (Exception) { refused = true; }Assert(refused); }
        var temporary = Path.Combine(Path.GetTempPath(), "amplifier-connection-tests-" + Guid.NewGuid().ToString("N"));Directory.CreateDirectory(temporary);
        try
        {
            var source = new string('a', 40);var manifest = Encoding.UTF8.GetBytes("inventory fixture; never executed");
            string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
            async Task<LocalHostPackage> Archive(string[] names, bool link = false)
            {
                var folder = Path.Combine(temporary, Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "host.zip");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    foreach (var name in names)
                    {
                        var entry = archive.CreateEntry(name);if (link && name != "bundle.json") entry.ExternalAttributes = 0xa000 << 16;
                        using var stream = entry.Open();stream.Write(name == "bundle.json" ? manifest : "fake interpreter"u8);
                    }
                }
                return new(folder, "1.2.3", source, Hash(await File.ReadAllBytesAsync(path)), Hash(manifest), new string('b', 64), 1);
            }
            var good = await Archive(["bundle.json", "python/python.exe"]);
            var destination = Path.Combine(temporary, "accepted");
            var interpreter = await HostHelperArchive.ExtractAsync(good, destination, default);
            Assert(interpreter == Path.Combine(destination, "python", "python.exe") && File.ReadAllText(interpreter) == "fake interpreter");
            await Reject(() => HostHelperArchive.ExtractAsync(good, destination, default));
            await Reject(() => HostHelperArchive.ExtractAsync(good with { ArchiveHash = new string('c', 64) }, Path.Combine(temporary, "wronghash"), default));
            await Reject(() => HostHelperArchive.ExtractAsync(good with { ManifestHash = new string('c', 64) }, Path.Combine(temporary, "wrongmanifest"), default));
            foreach (var unsafeName in new[] { "../escape", "/absolute", "python\\escape", "python/CON", "python/file:stream", "python/trailing.", "python/", "python/../escape", "python/bad?file" })
            {
                var bad = await Archive(["bundle.json", "python/python.exe", unsafeName]);
                await Reject(() => HostHelperArchive.ExtractAsync(bad, Path.Combine(temporary, Guid.NewGuid().ToString("N")), default));
            }
            var duplicate = await Archive(["bundle.json", "python/python.exe", "Python/Python.exe"]);
            await Reject(() => HostHelperArchive.ExtractAsync(duplicate, Path.Combine(temporary, "duplicate"), default));
            var symlink = await Archive(["bundle.json", "python/python.exe"], link: true);
            await Reject(() => HostHelperArchive.ExtractAsync(symlink, Path.Combine(temporary, "link"), default));
            var noPython = await Archive(["bundle.json", "missing.txt"]);
            await Reject(() => HostHelperArchive.ExtractAsync(noPython, Path.Combine(temporary, "missing"), default));
            Assert(!Directory.Exists(Path.Combine(temporary, "missing")));
            var canceled = new CancellationTokenSource();canceled.Cancel();
            await Reject(() => HostHelperArchive.ExtractAsync(good, Path.Combine(temporary, "canceled"), canceled.Token));
            var digest = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
            Assert(ConnectionInspection.Code(digest) == "AAAQ-EAYE-AUDA-OCAJ-BIFQ-YDIO");
            var id = new string('a', 32);var origin = $"https://amplifier-{id}.local:8941";
            var inspectionText = JsonSerializer.Serialize(new { ok = true, origin, digest, comparisonCode = ConnectionInspection.Code(digest), trust = "not_requested" });
            var inspection = ConnectionInspection.Parse(inspectionText);Assert(inspection.Digest == digest && inspection.Endpoint.ToString() == origin);
            var trustedText = JsonSerializer.Serialize(new { ok = true, origin, digest, comparisonCode = inspection.ComparisonCode, trust = "present", installationId = id, rootSha256 = new string('d', 64), browserVerified = false });
            inspection.VerifyTrusted(trustedText);checks++;
            foreach (var bad in new[] { inspectionText.Replace("not_requested", "added"), inspectionText.Replace("https://", "http://"), inspectionText.Replace("amplifier-", "other-"), inspectionText.Replace(inspection.ComparisonCode, "WRONG-CODE") })
                await Reject(() => Task.FromResult(ConnectionInspection.Parse(bad)));
            foreach (var bad in new[] { trustedText.Replace("present", "not_added"), trustedText.Replace("\"ok\":true", "\"ok\":false"), trustedText.Replace("browserVerified\":false", "browserVerified\":true"), trustedText.Replace(digest, new string('b',64)), trustedText.Replace("8941", "8942") })
                await Reject(() => { inspection.VerifyTrusted(bad);return Task.CompletedTask; });
            Console.WriteLine($"PASS {checks} sealed helper extraction, confirmation and result-binding checks");
            return checks;
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }
}
