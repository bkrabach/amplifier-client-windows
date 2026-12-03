using System.Security.Cryptography;
using System.Text.Json;

namespace Amplifier.Core;

/// The installed owner supplies one transient entry, never a stored web credential.
public static class LocalBrowserEntry
{
    public const int MaximumBytes = 4096;
    private const string InvalidReply = "Amplifier did not confirm a private sign-in entry.";

    private static Endpoint Origin(string savedOrigin)
    {
        var endpoint = new Endpoint(savedOrigin);
        if (endpoint.Origin.Scheme != "https" || endpoint.ToString() != savedOrigin
            || endpoint.Origin.Host is not ("localhost" or "127.0.0.1" or "[::1]"))
            throw new InvalidDataException(InvalidReply);
        return endpoint;
    }

    public static string[] Arguments(LocalInstallation installation, Uri destination)
    {
        if (installation.PendingAction != null
            || WorkspacePolicy.Classify(Origin(installation.Origin), destination) != WorkspaceNavigation.Inside)
            throw new InvalidDataException("The local workspace is not ready for sign-in.");
        return ["--data-dir", installation.Home, "open", "--native-json", "--next",
            destination.PathAndQuery + destination.Fragment];
    }

    public static Uri Read(ReadOnlyMemory<byte> bytes, string savedOrigin)
    {
        try
        {
            if (bytes.Length == 0 || bytes.Length > MaximumBytes) throw new InvalidDataException();
            _ = Origin(savedOrigin);
            using var document = JsonDocument.Parse(bytes);
            var value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            var names = value.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Length != 2 || names.Count(x => x == "schemaVersion") != 1 || names.Count(x => x == "url") != 1
                || !value.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1
                || value.GetProperty("url").ValueKind != JsonValueKind.String)
                throw new InvalidDataException();
            var url = value.GetProperty("url").GetString()!;
            var prefix = savedOrigin + "/login#ticket=";
            if (!url.StartsWith(prefix, StringComparison.Ordinal) || url.Length != prefix.Length + 43
                || !url[prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new InvalidDataException();
            // Every URI field is exact; never turn a numeric transport address
            // into the saved browser origin after a grant has been issued.
            return new Uri(url, UriKind.Absolute);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or InvalidOperationException or FormatException)
        { throw new InvalidDataException(InvalidReply); }
    }

    public static async Task<Uri> ReadAsync(Stream pipe, string savedOrigin)
    {
        var bytes = new byte[MaximumBytes];
        var buffer = new byte[1024];
        var length = 0; var overflow = false;
        try
        {
            int count;
            while ((count = await pipe.ReadAsync(buffer)) != 0)
            {
                var keep = Math.Min(count, MaximumBytes - length);
                buffer.AsSpan(0, keep).CopyTo(bytes.AsSpan(length)); length += keep;
                overflow |= keep != count;
            }
            // Drain oversized replies as well; do not block or kill the child.
            if (overflow) throw new InvalidDataException(InvalidReply);
            return Read(bytes.AsMemory(0, length), savedOrigin);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); CryptographicOperations.ZeroMemory(buffer); }
    }

    public static bool HasTicket(Uri url) => url.IsAbsoluteUri && url.Fragment.Length > 1
        && url.Fragment[1..].Split('&').Any(field =>
            Uri.UnescapeDataString(field.Split('=', 2)[0]) == "ticket");

    public static bool IsEntryRoute(Uri url) => HasTicket(url)
        || url.AbsolutePath is "/login" or "/api/browser-entry/redeem";
}
