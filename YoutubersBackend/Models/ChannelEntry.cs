using System;
using System.Collections.Generic;
using System.Linq;

namespace YoutubersBackend.Models;

// a channel as stored in the database, before scraping
public sealed record ChannelEntry(string ChannelId, string[] Tags)
{
    // trimmed, without empty ones and duplicates, original order kept
    public static string[] NormalizeTags(IEnumerable<string?>? tags)
    {
        return (tags ?? [])
            .Select(tag => tag?.Trim() ?? "")
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // the comma separated form used by the old Google Sheet and the admin page input
    public static string[] ParseTags(string? tags)
    {
        return NormalizeTags((tags ?? "").Split(','));
    }
}
