using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using CsvHelper;
using Microsoft.Extensions.Configuration;
using YoutubersBackend.DTOs.GoogleSheets;
using YoutubersBackend.Models;

namespace YoutubersBackend.Services;

// only used to import the channels once from the old Google Sheet, the database is the source afterwards
public sealed class GoogleSheetsService
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;

    public GoogleSheetsService(HttpClient httpClient, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _configuration = configuration;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_configuration["GoogleSheets:CsvUrl"]);

    public async Task<List<GoogleSheetChannelRow>> GetChannelsAsync()
    {
        var csvUrl = _configuration["GoogleSheets:CsvUrl"]!;

        var csv = await _httpClient.GetStringAsync(csvUrl);

        using var reader = new StringReader(csv);
        using var csvReader = new CsvReader(reader, CultureInfo.InvariantCulture);

        csvReader.Context.RegisterClassMap<GoogleSheetChannelRowMapper>();

        return csvReader.GetRecords<GoogleSheetChannelRow>().ToList();
    }

    /// <summary>
    /// Sheet rows as database entries: empty rows skipped, tags of repeated ids merged,
    /// ids that don't look like channel ids returned separately.
    /// </summary>
    public async Task<(List<ChannelEntry> Entries, List<string> InvalidIds)> GetChannelEntriesAsync()
    {
        var rows = await GetChannelsAsync();

        var tagsById = new Dictionary<string, List<string>>();
        var invalidIds = new List<string>();

        foreach (var row in rows)
        {
            var channelId = row.ChannelId?.Trim();

            if (string.IsNullOrWhiteSpace(channelId))
                continue;

            if (!ChannelStore.IsValidChannelId(channelId))
            {
                invalidIds.Add(channelId);
                continue;
            }

            if (!tagsById.TryGetValue(channelId, out var tags))
                tagsById[channelId] = tags = [];

            tags.AddRange(ChannelEntry.ParseTags(row.Tags));
        }

        var entries = tagsById
            .Select(pair => new ChannelEntry(pair.Key, ChannelEntry.NormalizeTags(pair.Value)))
            .ToList();

        return (entries, invalidIds);
    }
}
