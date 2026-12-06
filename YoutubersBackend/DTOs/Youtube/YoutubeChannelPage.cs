using System;

namespace YoutubersBackend.DTOs.Youtube;

public sealed class YoutubeChannelPage
{
    public string Title { get; init; } = "";
    public string AvatarUrl { get; init; } = "";

    // newest video, short or stream; null when the channel has none or the feed couldn't be read
    public DateTimeOffset? LastUploadAt { get; init; }

    // false when reading the feed failed, the previous date is kept then
    public bool LastUploadChecked { get; init; }
}
