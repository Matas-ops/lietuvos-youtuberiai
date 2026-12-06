using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YoutubersBackend.Logging;
using YoutubersBackend.Models;
using YoutubersBackend.Services;

namespace YoutubersBackend;

public class Program
{
    private const int MaxTags = 20;
    private const int MaxTagLength = 40;

    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);

        // recent logs are kept in memory for the admin page
        var logStore = new InMemoryLogStore(capacity: 2000);
        builder.Services.AddSingleton(logStore);
        builder.Logging.AddProvider(new InMemoryLoggerProvider(logStore));

        // HTTP client for the one-time Google Sheets import
        builder.Services.AddHttpClient();

        // Application services
        builder.Services.AddSingleton<ChannelStore>();
        builder.Services.AddSingleton<GoogleSheetsService>();
        builder.Services.AddSingleton<YoutubeScraperService>();
        builder.Services.AddSingleton<ChannelCacheService>();
        builder.Services.AddSingleton<AdminAuthService>();
        builder.Services.AddHostedService<ChannelRefreshWorker>();

        // the client address comes from X-Forwarded-For, but only when the frontend container sent it
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;

            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();

            foreach (var proxy in TrustedProxies())
                options.KnownProxies.Add(proxy);
        });

        var app = builder.Build();

        app.UseForwardedHeaders();

        // hash the admin password and drop it from the environment before anything else starts
        app.Services.GetRequiredService<AdminAuthService>();

        // -------------------------
        // API endpoints
        // -------------------------

        app.MapGet("/api/health", () =>
        {
            return Results.Ok(new
            {
                status = "Healthy",
                time = DateTimeOffset.UtcNow
            });
        });

        app.MapGet("/api/channels", (ChannelCacheService cache) =>
        {
            return Results.Ok(new
            {
                totalChannels = cache.Channels.Count,
                lastRefresh = cache.LastRefresh,
                isRefreshing = cache.IsRefreshing,
                progress = new
                {
                    scraped = cache.ScrapedCount,
                    total = cache.TotalCount
                },
                channels = cache.Channels
            });
        });

        // -------------------------
        // Admin endpoints
        // -------------------------

        app.MapPost("/api/admin/login", async (HttpContext context, AdminAuthService auth, ILogger<Program> logger) =>
        {
            if (!auth.IsEnabled)
                return Results.Json(new { error = "Administratoriaus prisijungimas išjungtas: nenustatytas ADMIN_PASSWORD" }, statusCode: 503);

            var clientIp = GetClientIp(context);

            if (!auth.TryStartLoginAttempt(clientIp, out var retryAfter))
            {
                context.Response.Headers.RetryAfter =
                    ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

                // debug only, so hammering the endpoint can't flood the log; real password checks are logged below
                logger.LogDebug("Admin login attempt from {ClientIp} refused, retry after {RetryAfter}", clientIp, retryAfter);

                return Results.Json(new { error = "Palaukite prieš bandydami prisijungti dar kartą" }, statusCode: 429);
            }

            var session = await auth.TryLoginAsync(context.Request.Body, context.RequestAborted);

            if (session == null)
            {
                logger.LogWarning("Failed admin login from {ClientIp}", clientIp);

                return Results.Json(new { error = "Neteisingas slaptažodis" }, statusCode: 401);
            }

            logger.LogInformation("Admin logged in from {ClientIp}", clientIp);

            return Results.Ok(session);
        });

        var admin = app.MapGroup("/api/admin").AddEndpointFilter(async (context, next) =>
        {
            var auth = context.HttpContext.RequestServices.GetRequiredService<AdminAuthService>();

            if (!auth.IsAuthorized(context.HttpContext.Request))
                return Results.Json(new { error = "Neprisijungta" }, statusCode: 401);

            return await next(context);
        });

        admin.MapGet("/status", (ChannelCacheService cache) =>
        {
            return Results.Ok(new
            {
                totalChannels = cache.Channels.Count,
                lastRefresh = cache.LastRefresh,
                isRefreshing = cache.IsRefreshing,
                progress = new
                {
                    scraped = cache.ScrapedCount,
                    total = cache.TotalCount
                }
            });
        });

        // a full refresh takes minutes, so it runs in the background and progress is read from /status
        admin.MapPost("/refresh", (ChannelCacheService cache, ILogger<Program> logger) =>
        {
            if (cache.IsRefreshing)
                return Results.Json(new { error = "Atnaujinimas jau vykdomas" }, statusCode: 409);

            logger.LogInformation("Manual channel refresh triggered by admin");

            StartRefresh(cache, logger);

            return Results.Accepted(value: new { status = "Started" });
        });

        // -------------------------
        // Channel management, the database is the source of the channel list
        // -------------------------

        var channels = admin.MapGroup("/channels").AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            // unwritable or corrupt database file, missing schema script and the like
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();

                logger.LogError(ex, "Channel database request failed");

                return Results.Json(new { error = "Duomenų bazė nepasiekiama" }, statusCode: 503);
            }
        });

        channels.MapGet("", (ChannelCacheService cache) =>
        {
            return Results.Ok(cache.GetAdminChannels());
        });

        // the channel is given by its id, its @handle or a youtube.com address of either, see ChannelInput
        channels.MapPost("", async (ChannelRequest request, ChannelStore store, ChannelCacheService cache,
            YoutubeScraperService scraper, HttpContext context, ILogger<Program> logger) =>
        {
            if (!ChannelInput.TryParse(request.ChannelId, out var channelId, out var handle))
                return Results.Json(new { error = "Netinkamas kanalas: įveskite kanalo ID (UC…, 24 simboliai) arba @žymę" }, statusCode: 400);

            if (ValidateTags(request.Tags) is { } tagsError)
                return tagsError;

            if (handle != null)
            {
                try
                {
                    // opens the channel page in a browser, takes a few seconds
                    channelId = await scraper.ResolveHandleAsync(handle, context.RequestAborted);
                }
                catch (OpenQA.Selenium.WebDriverException ex)
                {
                    logger.LogError(ex, "Looking up channel @{Handle} failed", handle);

                    return Results.Json(new { error = "Nepavyko pasiekti YouTube, bandykite vėliau" }, statusCode: 502);
                }

                if (channelId == null)
                    return Results.Json(new { error = $"Kanalas @{handle} nerastas" }, statusCode: 404);

                logger.LogInformation("Channel @{Handle} is {ChannelId}", handle, channelId);
            }

            var entry = new ChannelEntry(channelId!, ChannelEntry.NormalizeTags(request.Tags));

            if (!await store.AddAsync(entry))
                return Results.Json(new { error = "Toks kanalas jau yra" }, statusCode: 409);

            cache.AddChannel(entry);

            logger.LogInformation("Channel {ChannelId} added by admin", entry.ChannelId);

            // shows up publicly once scraped, takes a few seconds
            _ = Task.Run(async () =>
            {
                try
                {
                    await cache.ScrapeChannelAsync(entry.ChannelId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Scraping new channel {ChannelId} failed", entry.ChannelId);
                }
            });

            return Results.Created($"/api/admin/channels/{entry.ChannelId}", entry);
        });

        channels.MapPut("/{channelId}", async (string channelId, ChannelRequest request, ChannelStore store, ChannelCacheService cache, ILogger<Program> logger) =>
        {
            if (!ChannelStore.IsValidChannelId(channelId))
                return Results.Json(new { error = "Netinkamas kanalo ID" }, statusCode: 400);

            if (ValidateTags(request.Tags) is { } tagsError)
                return tagsError;

            var entry = new ChannelEntry(channelId, ChannelEntry.NormalizeTags(request.Tags));

            if (!await store.UpdateTagsAsync(entry))
                return Results.Json(new { error = "Kanalas nerastas" }, statusCode: 404);

            cache.SetTags(entry);

            logger.LogInformation("Tags of channel {ChannelId} changed by admin", channelId);

            return Results.Ok(entry);
        });

        channels.MapDelete("/{channelId}", async (string channelId, ChannelStore store, ChannelCacheService cache, ILogger<Program> logger) =>
        {
            if (!ChannelStore.IsValidChannelId(channelId))
                return Results.Json(new { error = "Netinkamas kanalo ID" }, statusCode: 400);

            if (!await store.DeleteAsync(channelId))
                return Results.Json(new { error = "Kanalas nerastas" }, statusCode: 404);

            cache.RemoveChannel(channelId);

            logger.LogInformation("Channel {ChannelId} deleted by admin", channelId);

            return Results.NoContent();
        });

        // one-time migration from the old Google Sheet, channels already in the database are left as they are
        channels.MapPost("/import", async (GoogleSheetsService sheets, ChannelStore store, ChannelCacheService cache, ILogger<Program> logger) =>
        {
            if (!sheets.IsConfigured)
                return Results.Json(new { error = "Nenustatytas GoogleSheets:CsvUrl" }, statusCode: 400);

            List<ChannelEntry> entries;
            List<string> invalidIds;

            try
            {
                (entries, invalidIds) = await sheets.GetChannelEntriesAsync();
            }
            catch (Exception ex) when (ex is HttpRequestException or CsvHelper.CsvHelperException)
            {
                logger.LogError(ex, "Reading the Google Sheet failed");

                return Results.Json(new { error = "Nepavyko nuskaityti Google Sheets" }, statusCode: 502);
            }

            var imported = await store.ImportAsync(entries);

            foreach (var invalidId in invalidIds)
                logger.LogWarning("Google Sheet row with invalid channel id {ChannelId} skipped", invalidId);

            logger.LogInformation(
                "Imported {Imported} channels from Google Sheets, {Existing} were already in the database",
                imported, entries.Count - imported);

            // the new channels need a scrape before they show up
            var refreshStarted = imported > 0 && !cache.IsRefreshing;

            if (refreshStarted)
                StartRefresh(cache, logger);

            return Results.Ok(new
            {
                imported,
                existing = entries.Count - imported,
                invalidIds,
                refreshStarted
            });
        });

        admin.MapGet("/logs", (InMemoryLogStore logs, long? afterId) =>
        {
            return Results.Ok(logs.GetAfter(afterId ?? 0));
        });

        admin.MapPost("/logout", (HttpContext context, AdminAuthService auth) =>
        {
            auth.Logout(context.Request);

            return Results.Ok(new { status = "LoggedOut" });
        });

        app.Run();
    }

    private static void StartRefresh(ChannelCacheService cache, ILogger logger)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await cache.RefreshAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Manual channel refresh failed");
            }
        });
    }

    // null when fine
    private static IResult? ValidateTags(string[]? tags)
    {
        var normalized = ChannelEntry.NormalizeTags(tags);

        if (normalized.Length > MaxTags)
            return Results.Json(new { error = $"Per daug žymų, daugiausiai {MaxTags}" }, statusCode: 400);

        if (normalized.Any(tag => tag.Length > MaxTagLength))
            return Results.Json(new { error = $"Žyma per ilga, daugiausiai {MaxTagLength} simbolių" }, statusCode: 400);

        return null;
    }

    // already the real client address when the request came through the frontend, see UseForwardedHeaders
    private static string GetClientIp(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;

        if (address == null)
            return "unknown";

        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    // comma separated addresses in TRUSTED_PROXIES, nobody is trusted when it's not set
    private static IPAddress[] TrustedProxies()
    {
        var value = Environment.GetEnvironmentVariable("TRUSTED_PROXIES") ?? "";

        return Array.ConvertAll(
            value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            IPAddress.Parse);
    }

    private sealed record ChannelRequest(string? ChannelId, string[]? Tags);
}
