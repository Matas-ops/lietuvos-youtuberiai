using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using YoutubersBackend.DTOs.Youtube;
using YoutubersBackend.Models;

namespace YoutubersBackend.Services;

public sealed class ChannelCacheService
{
    private readonly ChannelStore _store;
    private readonly YoutubeScraperService _scraper;

    private readonly SemaphoreSlim _lock = new(1, 1);

    // guards everything below, the scraper calls back from several threads and admin edits come in between
    private readonly object _sync = new();

    // channels from the database, in database order
    private List<ChannelEntry> _entries = [];

    // last successful scrape of every channel, a failed scrape removes the channel until it succeeds again
    private readonly Dictionary<string, YoutubeChannelPage> _pages = new();

    private List<ChannelInfo> _channels = [];
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;
    private bool _isRefreshing;
    private int _scrapedCount;
    private int _totalCount;

    public ChannelCacheService(
        ChannelStore store,
        YoutubeScraperService scraper)
    {
        _store = store;
        _scraper = scraper;
    }

    public IReadOnlyList<ChannelInfo> Channels => _channels;

    public DateTimeOffset LastRefresh => _lastRefresh;

    public bool IsRefreshing => _isRefreshing;

    public int ScrapedCount => _scrapedCount;

    public int TotalCount => _totalCount;

    public async Task RefreshAsync()
    {
        // prevent concurrent refreshes
        if (!await _lock.WaitAsync(0))
            return;

        try
        {
            _isRefreshing = true;

            var entries = await _store.GetAllAsync();

            var channelIds = entries
                .Select(entry => entry.ChannelId)
                .ToList();

            lock (_sync)
            {
                _entries = entries;

                // channels deleted from the database
                foreach (var channelId in _pages.Keys.Except(channelIds).ToList())
                    _pages.Remove(channelId);

                _scrapedCount = 0;
                _totalCount = channelIds.Count;

                // channels not scraped yet in this run keep their data from the previous refresh
                Publish();
            }

            await _scraper.ScrapeChannelsAsync(channelIds, (channelId, page) =>
            {
                // publish a new snapshot after every channel
                lock (_sync)
                {
                    _scrapedCount++;
                    SetPage(channelId, page);
                }
            });

            _lastRefresh = DateTimeOffset.UtcNow;
        }
        finally
        {
            _isRefreshing = false;
            _lock.Release();
        }
    }

    /// <summary>
    /// Channels for the admin page, including the ones not scraped yet (no name and icon then).
    /// </summary>
    public List<AdminChannelInfo> GetAdminChannels()
    {
        lock (_sync)
        {
            return _entries
                .Select(entry =>
                {
                    _pages.TryGetValue(entry.ChannelId, out var page);

                    return new AdminChannelInfo
                    {
                        ChannelId = entry.ChannelId,
                        Tags = entry.Tags,
                        Name = page == null ? null : NameOf(page),
                        IconUrl = page?.AvatarUrl
                    };
                })
                .ToList();
        }
    }

    // ---------- changes made from the admin page, already saved to the database ----------

    // the channel only shows up publicly once ScrapeChannelAsync is done
    public void AddChannel(ChannelEntry entry)
    {
        lock (_sync)
        {
            _entries.RemoveAll(existing => existing.ChannelId == entry.ChannelId);
            _entries.Add(entry);

            Publish();
        }
    }

    public void SetTags(ChannelEntry entry)
    {
        lock (_sync)
        {
            var index = _entries.FindIndex(existing => existing.ChannelId == entry.ChannelId);

            if (index >= 0)
                _entries[index] = entry;
            else
                _entries.Add(entry);

            Publish();
        }
    }

    public void RemoveChannel(string channelId)
    {
        lock (_sync)
        {
            _entries.RemoveAll(existing => existing.ChannelId == channelId);
            _pages.Remove(channelId);

            Publish();
        }
    }

    // scrapes a single channel outside of the full refresh, used right after adding one
    public Task ScrapeChannelAsync(string channelId)
    {
        return _scraper.ScrapeChannelsAsync([channelId], (id, page) =>
        {
            lock (_sync)
                SetPage(id, page);
        });
    }

    // ---------- helpers, called under _sync ----------

    private void SetPage(string channelId, YoutubeChannelPage? page)
    {
        // scraped but failed, drop it like before
        if (page == null)
        {
            _pages.Remove(channelId);
        }
        else
        {
            // the page was read but the upload feed wasn't, keep the date from the previous scrape
            if (!page.LastUploadChecked && _pages.TryGetValue(channelId, out var previous))
            {
                page = new YoutubeChannelPage
                {
                    Title = page.Title,
                    AvatarUrl = page.AvatarUrl,
                    LastUploadAt = previous.LastUploadAt,
                    LastUploadChecked = previous.LastUploadChecked
                };
            }

            _pages[channelId] = page;
        }

        Publish();
    }

    private void Publish()
    {
        var result = new List<ChannelInfo>(_entries.Count);

        foreach (var entry in _entries)
        {
            if (!_pages.TryGetValue(entry.ChannelId, out var page))
                continue;

            result.Add(new ChannelInfo
            {
                ChannelId = entry.ChannelId,
                Name = NameOf(page),
                IconUrl = page.AvatarUrl,
                Tags = entry.Tags,
                LastUploadAt = page.LastUploadAt
            });
        }

        _channels = result;
    }

    private static string NameOf(YoutubeChannelPage page)
    {
        return string.IsNullOrWhiteSpace(page.Title) ? "Unknown" : page.Title;
    }
}
