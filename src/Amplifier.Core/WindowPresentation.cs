using System.Text.Json;

namespace Amplifier.Core;

/// The window bridge accepts presentation only. Transport/frame identity stays with the native view.
public readonly record struct WindowRect(double X, double Y, double Width, double Height)
{
    public bool Contains(WindowRect other) => other.X >= X && other.Y >= Y
        && other.X + other.Width <= X + Width + .5 && other.Y + other.Height <= Y + Height + .5;
}

public sealed record WindowSettings(WorkspaceSettingsSection? Group);
public sealed record WindowPresentationMessage(string Type, IReadOnlyList<WindowRect> DragRegions, string? Background, WindowRect? Anchor,
    bool CurrentViewport = true, WindowSettings? Settings = null);

public static class WindowPresentation
{
    /// CSS area not occupied by native caption pixels. DPI conversion happens
    /// once at the native measurement boundary; browser zoom is independent.
    public static WindowRect? TitleArea(double viewWidth, double viewHeight, double captionWidth, double zoom, bool fullScreen)
    {
        if (fullScreen || !double.IsFinite(viewWidth) || !double.IsFinite(viewHeight) || !double.IsFinite(captionWidth)
            || !double.IsFinite(zoom) || zoom <= 0 || captionWidth <= 0 || viewWidth <= captionWidth || viewHeight < 36) return null;
        return new(0, 0, (viewWidth - captionWidth) / zoom, 36 / zoom);
    }

    public static WindowPresentationMessage? Read(string json, long revision, double width, double height, WindowRect? titleArea, int version = 1)
    {
        if (version is not (1 or 2 or 3) || json.Length > 16384 || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return null;
        try
        {
            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 6 });
            var value = parsed.RootElement;
            if (value.ValueKind != JsonValueKind.Object || value.GetProperty("version").GetInt32() != version
                || value.GetProperty("revision").GetInt64() != revision) return null;
            var type = value.GetProperty("type").GetString();
            var viewport = new WindowRect(0, 0, width, height);
            if (type == "computers" && Keys(value, "version", "revision", "type", "anchor"))
            {
                var anchor = Rect(value.GetProperty("anchor"));
                return anchor is { } rect && viewport.Contains(rect) ? new(type, [], null, rect) : null;
            }
            if (type != "layout" || !(version == 1
                ? Keys(value, "version", "revision", "type", "viewport", "dragRegions", "background")
                : Keys(value, "version", "revision", "type", "viewport", "dragRegions", "background", "settings"))) return null;
            WindowSettings? settings = null;
            if (version >= 2 && value.GetProperty("settings") is var mounted && mounted.ValueKind != JsonValueKind.Null)
            {
                if (!Keys(mounted, "group")) return null;
                var group = mounted.GetProperty("group");
                WorkspaceSettingsSection? section = group.ValueKind == JsonValueKind.Null ? null : group.GetString() switch {
                    "general" => WorkspaceSettingsSection.General, "ai" => WorkspaceSettingsSection.AI,
                    "computers" => WorkspaceSettingsSection.Computers, "appearance" => WorkspaceSettingsSection.Appearance,
                    "updates" => WorkspaceSettingsSection.Updates, "privacy" => WorkspaceSettingsSection.Privacy,
                    _ => throw new FormatException("Invalid Settings group.")
                };
                settings = new(section);
            }
            var reported = value.GetProperty("viewport");
            if (!Keys(reported, "width", "height") || !Number(reported, "width", out var reportedWidth)
                || !Number(reported, "height", out var reportedHeight) || reportedWidth <= 0 || reportedHeight <= 0) return null;
            var currentViewport = Math.Abs(width - reportedWidth) <= 2 && Math.Abs(height - reportedHeight) <= 2;
            var reportedViewport = new WindowRect(0, 0, reportedWidth, reportedHeight);
            var regions = value.GetProperty("dragRegions");
            if (regions.ValueKind != JsonValueKind.Array || regions.GetArrayLength() > 64) return null;
            var result = new List<WindowRect>();
            foreach (var item in regions.EnumerateArray())
            {
                var rect = Rect(item);
                if (rect is null || !reportedViewport.Contains(rect.Value)
                    || (currentViewport && (titleArea is null || !titleArea.Value.Contains(rect.Value)))) return null;
                result.Add(rect.Value);
            }
            var background = value.GetProperty("background");
            var color = background.ValueKind == JsonValueKind.Null ? null : background.GetString();
            if (color != null && (color.Length != 7 || color[0] != '#' || !color.AsSpan(1).ToArray().All(char.IsAsciiHexDigit))) return null;
            // A resize can reach native layout before Chromium's viewport. Keep
            // that well-formed response inert until the ordinary resize callback
            // sends the current one; do not revoke the document's adapter.
            return new(type, currentViewport ? result : [], currentViewport ? color : null, null, currentViewport,
                currentViewport ? settings : null);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException) { return null; }
    }

    private static bool Keys(JsonElement value, params string[] names) => value.ValueKind == JsonValueKind.Object
        && value.EnumerateObject().Count() == names.Length && names.All(name => value.TryGetProperty(name, out _));
    private static bool Number(JsonElement value, string name, out double number)
    {
        number = 0;
        return value.GetProperty(name).TryGetDouble(out number) && double.IsFinite(number);
    }
    private static WindowRect? Rect(JsonElement value)
    {
        if (!Keys(value, "x", "y", "width", "height") || !Number(value, "x", out var x) || !Number(value, "y", out var y)
            || !Number(value, "width", out var width) || !Number(value, "height", out var height)
            || x < 0 || y < 0 || width <= 0 || height <= 0) return null;
        return new(x, y, width, height);
    }
}
