## Run

docker compose up --build -d

Type in 'localhost' in browser

## Channel database (SQLite)

The channel list lives in a SQLite database, table `channels`, one row per channel
(`channel_id` = YouTube channel id, `tags` = JSON array of strings). Channels are managed on the admin page.
A channel can be added by its id (`UC...`), its handle (`@Ieva_yt`) or its youtube.com address;
for a handle the backend opens the channel page in the browser it scrapes with to find the id.

The schema is in `YoutubersBackend/Database/schema.sql`. The backend applies it on first use, so no setup is needed;
it only creates what is missing, so it is also safe to run by hand: `sqlite3 youtubers.db < YoutubersBackend/Database/schema.sql`

- The database file is set by `ConnectionStrings:Channels` (default `Data Source=youtubers.db` next to where the backend runs).
- In Docker it is `/data/youtubers.db` in the `backend_data` volume, so it survives rebuilds.
  Backup: `docker compose stop backend && docker compose cp backend:/data/youtubers.db backup.db && docker compose start backend`
  (stopping first makes sure nothing is left in the `-wal` file).
- To move the channels from the old Google Sheet, set `GoogleSheets:CsvUrl` and press "Importuoti iš Google Sheets"
   on the admin page. Channels already in the database are left as they are.
