using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using YoutubersBackend.Models;

namespace YoutubersBackend.Services;

/// <summary>
/// Channels kept in SQLite, table "channels" with the YouTube channel id as the primary key
/// and columns tags (JSON array), created_at and updated_at, see Database/schema.sql.
/// </summary>
public sealed class ChannelStore
{
    private const string DefaultConnectionString = "Data Source=youtubers.db";

    // UC + 22 characters
    private static readonly Regex ChannelIdRegex = new("^UC[A-Za-z0-9_-]{22}$", RegexOptions.Compiled);

    private static readonly string SchemaPath = Path.Combine(AppContext.BaseDirectory, "Database", "schema.sql");

    private readonly string _connectionString;

    // the schema is applied on first use, so a broken database only breaks the calls and not the whole app;
    // failures aren't cached, fixing the file or its permissions doesn't need a restart
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public ChannelStore(IConfiguration configuration)
    {
        var configured = configuration.GetConnectionString("Channels");

        var builder = new SqliteConnectionStringBuilder(
            string.IsNullOrWhiteSpace(configured) ? DefaultConnectionString : configured)
        {
            // wait for a concurrent writer instead of failing right away
            DefaultTimeout = 30
        };

        _connectionString = builder.ToString();
    }

    public static bool IsValidChannelId(string? channelId)
    {
        return channelId != null && ChannelIdRegex.IsMatch(channelId);
    }

    public async Task<List<ChannelEntry>> GetAllAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT channel_id, tags FROM channels ORDER BY channel_id";

        var entries = new List<ChannelEntry>();

        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
            entries.Add(new ChannelEntry(reader.GetString(0), ReadTags(reader.GetString(1))));

        return entries;
    }

    /// <returns>false when the channel is already there</returns>
    public async Task<bool> AddAsync(ChannelEntry entry)
    {
        await using var connection = await OpenAsync();

        return await InsertAsync(connection, null, entry);
    }

    /// <returns>false when there is no such channel</returns>
    public async Task<bool> UpdateTagsAsync(ChannelEntry entry)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();

        command.CommandText = """
            UPDATE channels
            SET tags = $tags, updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
            WHERE channel_id = $channelId
            """;
        command.Parameters.AddWithValue("$channelId", entry.ChannelId);
        command.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(entry.Tags));

        return await command.ExecuteNonQueryAsync() > 0;
    }

    /// <returns>false when there is no such channel</returns>
    public async Task<bool> DeleteAsync(string channelId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();

        command.CommandText = "DELETE FROM channels WHERE channel_id = $channelId";
        command.Parameters.AddWithValue("$channelId", channelId);

        return await command.ExecuteNonQueryAsync() > 0;
    }

    /// <summary>
    /// Adds the channels that are not stored yet, the ones already there are left untouched,
    /// so running the import again can't overwrite changes made from the admin page.
    /// </summary>
    /// <returns>how many channels were added</returns>
    public async Task<int> ImportAsync(IReadOnlyCollection<ChannelEntry> entries)
    {
        await using var connection = await OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();

        var added = 0;

        foreach (var entry in entries)
        {
            if (await InsertAsync(connection, transaction, entry))
                added++;
        }

        await transaction.CommitAsync();

        return added;
    }

    private static async Task<bool> InsertAsync(SqliteConnection connection, SqliteTransaction? transaction, ChannelEntry entry)
    {
        await using var command = connection.CreateCommand();

        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO channels (channel_id, tags) VALUES ($channelId, $tags)
            ON CONFLICT (channel_id) DO NOTHING
            """;
        command.Parameters.AddWithValue("$channelId", entry.ChannelId);
        command.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(entry.Tags));

        return await command.ExecuteNonQueryAsync() > 0;
    }

    private static string[] ReadTags(string json)
    {
        return ChannelEntry.NormalizeTags(JsonSerializer.Deserialize<string?[]>(json));
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        if (!_initialized)
            await InitializeAsync();

        var connection = new SqliteConnection(_connectionString);

        try
        {
            await connection.OpenAsync();

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync()
    {
        await _initLock.WaitAsync();

        try
        {
            if (_initialized)
                return;

            // SQLite creates the file but not the folder it's in
            var dataSource = new SqliteConnectionStringBuilder(_connectionString).DataSource;

            if (!string.IsNullOrEmpty(dataSource) && dataSource != ":memory:")
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(dataSource));

                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
            }

            var schema = await File.ReadAllTextAsync(SchemaPath);

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();

            await using var command = connection.CreateCommand();
            command.CommandText = schema;
            await command.ExecuteNonQueryAsync();

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }
}
