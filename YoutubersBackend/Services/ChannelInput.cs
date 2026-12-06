using System;
using System.Text.RegularExpressions;

namespace YoutubersBackend.Services;

/// <summary>
/// What the admin typed for a new channel: a channel id (UC...), a handle (@name)
/// or a youtube.com address of either.
/// </summary>
public static class ChannelInput
{
    // handle without the @: 3-30 letters, digits, underscores, hyphens, periods and middle dots
    private static readonly Regex HandleRegex = new(@"^[\p{L}\p{N}_.\-·]{3,30}$", RegexOptions.Compiled);

    /// <summary>
    /// Exactly one of <paramref name="channelId"/> and <paramref name="handle"/> (without the @) is set on success.
    /// </summary>
    public static bool TryParse(string? input, out string? channelId, out string? handle)
    {
        channelId = null;
        handle = null;

        var value = input?.Trim();

        if (string.IsNullOrEmpty(value))
            return false;

        if (ChannelStore.IsValidChannelId(value))
        {
            channelId = value;
            return true;
        }

        if (value.StartsWith('@'))
            return TryParseHandle(value[1..], out handle);

        // youtube.com/@name/videos, https://www.youtube.com/channel/UC... and the like
        var url = value.Contains("://", StringComparison.Ordinal) ? value : "https://" + value;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !(uri.Host == "youtube.com" || uri.Host.EndsWith(".youtube.com", StringComparison.Ordinal)))
            return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0)
            return false;

        var first = Uri.UnescapeDataString(segments[0]);

        if (first.StartsWith('@'))
            return TryParseHandle(first[1..], out handle);

        if (segments.Length >= 2
            && first.Equals("channel", StringComparison.OrdinalIgnoreCase)
            && ChannelStore.IsValidChannelId(segments[1]))
        {
            channelId = segments[1];
            return true;
        }

        return false;
    }

    private static bool TryParseHandle(string name, out string? handle)
    {
        handle = HandleRegex.IsMatch(name) ? name : null;

        return handle != null;
    }
}
