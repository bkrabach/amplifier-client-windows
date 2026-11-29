using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Amplifier.Core;

/// Selected delivery inside the native distribution; never a dependency installer.
public sealed record LocalHostPackage(string Folder, string Version, string Source,
    string ArchiveHash, string ManifestHash, string SetupHash, long SetupBytes)
{
    public string Archive => Path.Combine(Folder, "host.zip");
    public string Setup => Path.Combine(Folder, "Setup.exe");
    public static LocalHostPackage? Read(string applicationDirectory, string target)
    {
        var folder = Path.GetFullPath(Path.Combine(applicationDirectory, "support", "host"));
        if (!Directory.Exists(folder)) return null; // Ordinary client-only distribution.
        if (target != "windows-x86_64") throw new InvalidDataException("Local setup is not available for this kind of PC yet.");
        using var delivery = Document(Path.Combine(folder, "delivery.json"), 32768);
        var d = delivery.RootElement;
        Fields(d, "schema_version", "version", "source", "target", "asset_name", "archive_sha256", "manifest_sha256");
        var version = Text(d, "version");var source = Text(d, "source");
        if (d.GetProperty("schema_version").GetInt32() != 1 || !VersionPattern.IsMatch(version)
            || !RevisionPattern.IsMatch(source) || Text(d, "target") != target
            || Text(d, "asset_name") != $"amplifier-unified-{version}-{target}.zip")
            throw new InvalidDataException("The included host does not match this installation.");
        using var setup = Document(Path.Combine(folder, "setup.json"), 32768);
        var s = setup.RootElement;
        Fields(s, "schema_version", "asset_name", "version", "source", "sha256", "bytes");
        var size = s.GetProperty("bytes").GetInt64();
        if (s.GetProperty("schema_version").GetInt32() != 1 || Text(s, "version") != version
            || Text(s, "source") != source || Text(s, "asset_name") != $"AmplifierUnifiedSetup-{version}-windows-x64.exe"
            || size <= 0 || size > 16 * 1024 * 1024)
            throw new InvalidDataException("The included setup and host are different releases.");
        return new(folder, version, source, Hash(d, "archive_sha256"), Hash(d, "manifest_sha256"), Hash(s, "sha256"), size);
    }

    public async Task VerifyAsync(CancellationToken cancellation)
    {
        await VerifyFile(Archive, ArchiveHash, 8L * 1024 * 1024 * 1024, cancellation);
        await VerifyFile(Setup, SetupHash, SetupBytes, cancellation, exact: true);
        await VerifyFile(Path.Combine(Folder, "host.manifest.json"), ManifestHash, 32 * 1024 * 1024, cancellation);
        using var manifest = Document(Path.Combine(Folder, "host.manifest.json"), 32 * 1024 * 1024);
        var value = manifest.RootElement;
        if (Text(value, "version") != Version || Text(value, "source") != Source
            || Text(value, "target") != "windows-x86_64" || Text(value, "product") != "amplifier-unified")
            throw new InvalidDataException("The included host inventory belongs to a different release.");
        using var stream = File.OpenRead(Setup);
        if (stream.ReadByte() != 'M' || stream.ReadByte() != 'Z') throw new InvalidDataException("The included setup is not a Windows program.");
    }

    public static void OrdinaryPath(string path)
    {
        var full = Path.GetFullPath(path);
        for (var current = full; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Setup cannot use a linked installation path.");
    }
    private static async Task VerifyFile(string path, string expected, long limit, CancellationToken cancellation, bool exact = false)
    {
        OrdinaryPath(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > limit || (exact && stream.Length != limit))
            throw new InvalidDataException("An included setup file has changed.");
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation));
        if (hash != expected) throw new InvalidDataException("An included setup file has changed. Download Amplifier again.");
    }
    private static JsonDocument Document(string path, int limit)
    {
        OrdinaryPath(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > limit) throw new InvalidDataException("Setup information is too large.");
        return JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
    }
    internal static void Fields(JsonElement value, params string[] expected)
    {
        var actual = value.EnumerateObject().Select(x => x.Name).ToArray();
        if (actual.Length != expected.Length || !actual.Order().SequenceEqual(expected.Order()))
            throw new InvalidDataException("Setup information is incomplete or unsupported.");
    }
    internal static string Text(JsonElement value, string name) => value.GetProperty(name).GetString()
        ?? throw new InvalidDataException("Setup information is incomplete.");
    private static string Hash(JsonElement value, string name)
    {
        var hash = Text(value, name);
        if (!HashPattern.IsMatch(hash)) throw new InvalidDataException("Setup has no valid file verification.");
        return hash;
    }
    internal static readonly Regex VersionPattern = new("^[0-9]+\\.[0-9]+\\.[0-9]+$", RegexOptions.CultureInvariant);
    internal static readonly Regex RevisionPattern = new("^[a-f0-9]{40}$", RegexOptions.CultureInvariant);
    internal static readonly Regex HashPattern = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
}

public sealed record LocalHostObservation(bool Ready, string Version, string Revision, Endpoint Endpoint, string CaFingerprint)
{
    public static LocalHostObservation Parse(string json, string expectedRoot)
    {
        if (json.Length > 65536) throw new InvalidDataException("The local host returned too much setup information.");
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var value = document.RootElement;
        LocalHostPackage.Fields(value, "schemaVersion", "ok", "status", "root", "home", "version", "revision",
            "launcher", "service", "network", "browserTrustVerified");
        string Text(string name) => LocalHostPackage.Text(value, name);
        var root = Path.GetFullPath(expectedRoot);
        bool Same(string name, string path) => string.Equals(Path.GetFullPath(Text(name)), path, StringComparison.OrdinalIgnoreCase);
        var version = Text("version");var revision = Text("revision");
        if (value.GetProperty("schemaVersion").GetInt32() != 1 || Text("status") != "current"
            || !Same("root", root) || !Same("home", Path.Combine(root, "app"))
            || !Same("launcher", Path.Combine(root, "bin", "amplifier-unified.exe"))
            || !LocalHostPackage.VersionPattern.IsMatch(version) || !LocalHostPackage.RevisionPattern.IsMatch(revision)
            || value.GetProperty("browserTrustVerified").GetBoolean())
            throw new InvalidDataException("The setup result belongs to another installation.");
        var service = value.GetProperty("service");var health = service.GetProperty("health");
        var ready = service.GetProperty("ready").GetBoolean();
        if (value.GetProperty("ok").GetBoolean() != ready || !service.GetProperty("requested").GetBoolean()
            || (ready && (!service.GetProperty("registered").GetBoolean()
                || !health.GetProperty("ok").GetBoolean() || !health.GetProperty("responding").GetBoolean()
                || !health.GetProperty("processVerified").GetBoolean())))
            throw new InvalidDataException("The local host has not confirmed that it is ready.");
        var network = value.GetProperty("network");
        var endpoint = new Endpoint(LocalHostPackage.Text(network, "origin"));
        var fingerprint = LocalHostPackage.Text(network, "caFingerprint").Replace(":", "").ToLowerInvariant();
        if (endpoint.Origin.Scheme != "https" || endpoint.Origin.Host != "localhost"
            || !LocalHostPackage.HashPattern.IsMatch(fingerprint))
            throw new InvalidDataException("The local host returned an unexpected secure address.");
        return new(ready, version, revision, endpoint, fingerprint);
    }
}
