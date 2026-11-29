using System.IO.Compression;
using System.Security.Cryptography;

namespace Amplifier.Core;

/// Temporary use of the release's exact included interpreter, never a host install.
/// The canonical Python validator remains the owner of the complete bundle schema.
public static class HostHelperArchive
{
    public static async Task<string> ExtractAsync(LocalHostPackage package, string destination, CancellationToken cancellation)
    {
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new InvalidDataException("The connection helper needs a new temporary folder.");
        LocalHostPackage.OrdinaryPath(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        LocalHostPackage.OrdinaryPath(package.Archive);
        await using var incoming = new FileStream(package.Archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (incoming.Length > 8L * 1024 * 1024 * 1024
            || Convert.ToHexStringLower(await SHA256.HashDataAsync(incoming, cancellation)) != package.ArchiveHash)
            throw new InvalidDataException("The included connection helper has changed. Download Amplifier again.");
        incoming.Position = 0;
        using var archive = new ZipArchive(incoming, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is 0 or > 200001) throw new InvalidDataException("The connection helper is too large.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);long total = 0;
        foreach (var entry in archive.Entries)
        {
            SafeName(entry.FullName);
            var kind = (entry.ExternalAttributes >> 16) & 0xf000;
            if (!names.Add(entry.FullName) || kind is not (0 or 0x8000)
                || (entry.ExternalAttributes & ((int)FileAttributes.ReparsePoint | (int)FileAttributes.Directory)) != 0)
                throw new InvalidDataException("The connection helper contains a link or duplicate file.");
            total = checked(total + entry.Length);
            if (total > 8L * 1024 * 1024 * 1024) throw new InvalidDataException("The connection helper is too large.");
        }
        var manifest = archive.GetEntry("bundle.json");
        if (manifest == null || manifest.Length > 16 * 1024 * 1024) throw new InvalidDataException("The connection helper inventory is missing.");
        await using (var content = manifest.Open())
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(content, cancellation)) != package.ManifestHash)
                throw new InvalidDataException("The connection helper is from another release.");
        Directory.CreateDirectory(destination);
        try
        {
            foreach (var entry in archive.Entries)
            {
                cancellation.ThrowIfCancellationRequested();
                var target = Path.Combine(destination, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var content = entry.Open();
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[65536];long count = 0;
                for (int length; (length = await content.ReadAsync(buffer, cancellation)) != 0;)
                {
                    count += length;
                    if (count > entry.Length) throw new InvalidDataException("A connection helper file exceeded its size.");
                    await output.WriteAsync(buffer.AsMemory(0, length), cancellation);
                }
                if (count != entry.Length) throw new InvalidDataException("A connection helper file is incomplete.");
            }
            var python = Path.Combine(destination, "python", "python.exe");
            if (!File.Exists(python)) throw new InvalidDataException("The included connection helper is missing.");
            return python;
        }
        catch { Directory.Delete(destination, recursive: true);throw; }
    }
    private static void SafeName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('\\') || name.Contains(':') || name.Contains('\0')
            || name.StartsWith('/') || name.Split('/').Any(part => part is "" or "." or ".."
                || part.EndsWith('.') || part.EndsWith(' ') || part.Any(c => c < 32 || "<>\"|?*".Contains(c))
                || Reserved.Contains(part.Split('.')[0])))
            throw new InvalidDataException("The connection helper contains an unsafe file path.");
    }
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
}
