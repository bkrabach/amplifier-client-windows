using System.Text.Json;
using System.Text.RegularExpressions;

namespace Amplifier.Core;

/// Facts returned by the canonical host connection validator; no trust is implied.
public sealed record ConnectionInspection(Endpoint Endpoint, string Digest, string ComparisonCode)
{
    public static ConnectionInspection Parse(string text)
    {
        using var document = Result(text);
        var value = document.RootElement;
        LocalHostPackage.Fields(value, "ok", "origin", "digest", "comparisonCode", "trust");
        var endpoint = new Endpoint(LocalHostPackage.Text(value, "origin"));
        var digest = LocalHostPackage.Text(value, "digest");var code = LocalHostPackage.Text(value, "comparisonCode");
        if (LocalHostPackage.Text(value, "trust") != "not_requested" || endpoint.Origin.Scheme != "https"
            || !Regex.IsMatch(endpoint.Origin.Host, "^amplifier-[a-f0-9]{32}\\.local$", RegexOptions.CultureInvariant)
            || !LocalHostPackage.HashPattern.IsMatch(digest) || code != Code(digest))
            throw new InvalidDataException("The connection helper returned an unexpected host.");
        return new(endpoint, digest, code);
    }
    public void VerifyTrusted(string text)
    {
        using var document = Result(text);var value = document.RootElement;
        LocalHostPackage.Fields(value, "ok", "origin", "digest", "comparisonCode", "trust", "installationId", "rootSha256", "browserVerified");
        if (LocalHostPackage.Text(value, "origin") != Endpoint.ToString() || LocalHostPackage.Text(value, "digest") != Digest
            || LocalHostPackage.Text(value, "comparisonCode") != ComparisonCode
            || LocalHostPackage.Text(value, "trust") is not ("added" or "present")
            || LocalHostPackage.Text(value, "installationId") != Endpoint.Origin.Host[10..^6]
            || !LocalHostPackage.HashPattern.IsMatch(LocalHostPackage.Text(value, "rootSha256"))
            || value.GetProperty("browserVerified").GetBoolean())
            throw new InvalidDataException("The connection result does not match the computer you confirmed.");
    }
    private static JsonDocument Result(string text)
    {
        if (text.Length > 65536) throw new InvalidDataException("The connection helper returned too much information.");
        var document = JsonDocument.Parse(text.Trim().Split('\n')[^1], new JsonDocumentOptions { MaxDepth = 16 });
        if (!document.RootElement.GetProperty("ok").GetBoolean())
        {
            var message = document.RootElement.TryGetProperty("message", out var detail) ? detail.GetString() : null;
            document.Dispose();throw new InvalidDataException(message ?? "Windows did not confirm this secure connection. Your saved services are unchanged.");
        }
        return document;
    }
    public static string Code(string digest)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = Convert.FromHexString(digest)[..15];var result = new System.Text.StringBuilder();
        var bits = 0;var buffer = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;bits += 8;
            while (bits >= 5) { bits -= 5;result.Append(alphabet[(buffer >> bits) & 31]); }
        }
        return string.Join("-", Enumerable.Range(0, 6).Select(i => result.ToString(i * 4, 4)));
    }
}
