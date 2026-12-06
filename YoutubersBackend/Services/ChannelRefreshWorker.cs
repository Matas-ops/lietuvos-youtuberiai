using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace YoutubersBackend.Services;

public sealed class ChannelRefreshWorker : BackgroundService
{
    private readonly ChannelCacheService _cache;
    private readonly ILogger<ChannelRefreshWorker> _logger;

    public ChannelRefreshWorker(ChannelCacheService cache, ILogger<ChannelRefreshWorker> logger)
    {
        _cache = cache;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RefreshAsync();

        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RefreshAsync();
        }
    }

    // a failed refresh (database unreachable, misconfigured) would otherwise stop the whole app
    private async Task RefreshAsync()
    {
        try
        {
            await _cache.RefreshAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scheduled channel refresh failed");
        }
    }
}
