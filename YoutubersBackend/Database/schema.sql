-- Channel database schema (SQLite).
--
-- The backend runs this on first use, it only creates what is missing, so running it again is safe.
-- To set up a database by hand:
--   sqlite3 youtubers.db < schema.sql

-- readers don't block the writer, the setting is stored in the database file
PRAGMA journal_mode = WAL;

CREATE TABLE IF NOT EXISTS channels
(
    -- YouTube channel id, UC + 22 characters
    channel_id TEXT NOT NULL PRIMARY KEY
        CHECK (length(channel_id) = 24 AND channel_id GLOB 'UC*'),

    -- JSON array of strings, trimmed, without duplicates, in the order they were entered
    tags       TEXT NOT NULL DEFAULT '[]'
        CHECK (json_valid(tags) AND json_type(tags) = 'array'),

    -- UTC, ISO 8601
    created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
    updated_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
) WITHOUT ROWID;
