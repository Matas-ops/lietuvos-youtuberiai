namespace YoutubersBackend.Models;

// a channel as shown on the admin page, name and icon are null until it's scraped
public sealed class AdminChannelInfo
{
    public required string ChannelId { get; init; }
    public required string[] Tags { get; init; }
    public string? Name { get; init; }
    public string? IconUrl { get; init; }
}
