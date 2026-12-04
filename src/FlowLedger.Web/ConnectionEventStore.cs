using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FlowLedger.Web;

public sealed record ConnectionEvent(DateTimeOffset Timestamp, string Host, string App, string Route, string Rule, ulong Down, ulong Up, string AppPath = "");

public sealed record DrillAppRow(string App, uint Count, ulong Down, ulong Up, string LastSeen, string AppPath = "");
public sealed record DrillHostRow(string Host, uint Count, ulong Down, ulong Up, string LastSeen);
public sealed record DrillRecentRow(string Timestamp, string Host, string App, string Rule, ulong Down, ulong Up);

/// <summary>Local connection-event ledger: one bounded SQLite file, loopback tool only.
/// Keeps per-event rows for drill-down queries; pruned to the retention window.</summary>
public sealed class ConnectionEventStore(string path)
{
    private const int RetentionDays = 30;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool initialized;

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowLedger", "connections.db");

    public async Task InsertAsync(IReadOnlyList<ConnectionEvent> events)
    {
        if (events.Count == 0) { return; }
        await gate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                EnsureInitialized();
                using var connection = Open();
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO connections (ts, host, app, route, rule, down, up, app_path) VALUES ($ts, $host, $app, $route, $rule, $down, $up, $path);";
                var ts = command.Parameters.Add("$ts", SqliteType.Text);
                var host = command.Parameters.Add("$host", SqliteType.Text);
                var appP = command.Parameters.Add("$app", SqliteType.Text);
                var route = command.Parameters.Add("$route", SqliteType.Text);
                var rule = command.Parameters.Add("$rule", SqliteType.Text);
                var down = command.Parameters.Add("$down", SqliteType.Integer);
                var up = command.Parameters.Add("$up", SqliteType.Integer);
                var path = command.Parameters.Add("$path", SqliteType.Text);
                foreach (var item in events)
                {
                    ts.Value = item.Timestamp.ToString("O", CultureInfo.InvariantCulture);
                    host.Value = item.Host;
                    appP.Value = item.App;
                    route.Value = item.Route;
                    rule.Value = item.Rule;
                    down.Value = (long)item.Down;
                    up.Value = (long)item.Up;
                    path.Value = item.AppPath;
                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            });
        }
        finally { gate.Release(); }
    }

    public sealed record OverviewRow(string Host, string App, string Route, long Unix, ulong Down, ulong Up);

    public sealed record OverviewTotals(uint Connections, ulong Traffic, uint Domains, uint Apps, uint Routes);

    public async Task<IReadOnlyList<OverviewRow>> ReadSinceAsync(DateTimeOffset since)
    {
        await gate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                EnsureInitialized();
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT ts, host, app, route, down, up FROM connections WHERE ts >= $since ORDER BY ts;";
                // Use the earliest possible wall time as the index bound, then compare instants.
                var lowerBound = since.ToOffset(TimeSpan.FromHours(-14));
                command.Parameters.AddWithValue("$since", lowerBound.ToString("O", CultureInfo.InvariantCulture));
                using var reader = command.ExecuteReader();
                var rows = new List<OverviewRow>();
                while (reader.Read())
                {
                    var ts = DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
                    if (ts < since) { continue; }
                    rows.Add(new OverviewRow(reader.GetString(1), reader.GetString(2), reader.GetString(3),
                        ts.ToUnixTimeSeconds(), (ulong)reader.GetInt64(4), (ulong)reader.GetInt64(5)));
                }

                return rows as IReadOnlyList<OverviewRow>;
            });
        }
        finally { gate.Release(); }
    }

    public async Task PruneAsync()
    {
        await gate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                EnsureInitialized();
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM connections WHERE ts < $cutoff;";
                command.Parameters.AddWithValue("$cutoff", DateTimeOffset.Now.AddDays(-RetentionDays).ToString("O", CultureInfo.InvariantCulture));
                command.ExecuteNonQuery();
            });
        }
        finally { gate.Release(); }
    }

    public async Task<(IReadOnlyList<DrillAppRow> Apps, IReadOnlyList<DrillRecentRow> Recent, ulong Down, ulong Up, uint Count)> QueryDomainAsync(string host)
    {
        await gate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                EnsureInitialized();
                using var connection = Open();
                var apps = QueryAggregate(connection,
                    "SELECT app, COUNT(*), SUM(down), SUM(up), MAX(ts), app_path FROM connections WHERE host = $k GROUP BY app ORDER BY SUM(down) + SUM(up) DESC LIMIT 20;", host)
                    .Select(row => new DrillAppRow(row.Key, row.Count, row.Down, row.Up, row.Last, row.AppPath)).ToList();
                var recent = QueryRecent(connection,
                    "SELECT ts, host, app, rule, down, up FROM connections WHERE host = $k ORDER BY ts DESC LIMIT 30;", host)
                    .Select(row => new DrillRecentRow(row.Timestamp, row.Host, row.App, row.Rule, row.Down, row.Up)).ToList();
                var totals = Single(connection, "SELECT COUNT(*), COALESCE(SUM(down),0), COALESCE(SUM(up),0) FROM connections WHERE host = $k;", host);
                return (apps as IReadOnlyList<DrillAppRow>, recent as IReadOnlyList<DrillRecentRow>, totals.Down, totals.Up, totals.Count);
            });
        }
        finally { gate.Release(); }
    }

    public async Task<(IReadOnlyList<DrillHostRow> Hosts, IReadOnlyList<DrillRecentRow> Recent, ulong Down, ulong Up, uint Count)> QueryAppAsync(string app)
    {
        await gate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                EnsureInitialized();
                using var connection = Open();
                var hosts = QueryAggregate(connection,
                    "SELECT host, COUNT(*), SUM(down), SUM(up), MAX(ts) FROM connections WHERE app = $k GROUP BY host ORDER BY SUM(down) + SUM(up) DESC LIMIT 30;", app)
                    .Select(row => new DrillHostRow(row.Key, row.Count, row.Down, row.Up, row.Last)).ToList();
                var recent = QueryRecent(connection,
                    "SELECT ts, host, app, rule, down, up FROM connections WHERE app = $k ORDER BY ts DESC LIMIT 30;", app)
                    .Select(row => new DrillRecentRow(row.Timestamp, row.Host, row.App, row.Rule, row.Down, row.Up)).ToList();
                var totals = Single(connection, "SELECT COUNT(*), COALESCE(SUM(down),0), COALESCE(SUM(up),0) FROM connections WHERE app = $k;", app);
                return (hosts as IReadOnlyList<DrillHostRow>, recent as IReadOnlyList<DrillRecentRow>, totals.Down, totals.Up, totals.Count);
            });
        }
        finally { gate.Release(); }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        return connection;
    }

    private void EnsureInitialized()
    {
        if (initialized) { return; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS connections (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              ts TEXT NOT NULL,
              host TEXT NOT NULL,
              app TEXT NOT NULL,
              route TEXT NOT NULL,
              rule TEXT NOT NULL,
              down INTEGER NOT NULL,
              up INTEGER NOT NULL,
              app_path TEXT NOT NULL DEFAULT '');
            CREATE INDEX IF NOT EXISTS idx_conn_ts ON connections(ts);
            CREATE INDEX IF NOT EXISTS idx_conn_host ON connections(host);
            CREATE INDEX IF NOT EXISTS idx_conn_app ON connections(app);
            """;
        command.ExecuteNonQuery();
        // Migrate databases created before app_path existed.
        using (var migrate = connection.CreateCommand())
        {
            migrate.CommandText = "ALTER TABLE connections ADD COLUMN app_path TEXT NOT NULL DEFAULT '';";
            try { migrate.ExecuteNonQuery(); } catch (SqliteException) { /* column already exists */ }
        }
        initialized = true;
    }

    private static List<(string Key, uint Count, ulong Down, ulong Up, string Last, string AppPath)> QueryAggregate(
        SqliteConnection connection, string sql, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$k", key);
        using var reader = command.ExecuteReader();
        var rows = new List<(string Key, uint Count, ulong Down, ulong Up, string Last, string AppPath)>();
        while (reader.Read())
        {
            var appPath = reader.FieldCount > 5 ? reader.GetString(5) : "";
            rows.Add((reader.GetString(0), (uint)reader.GetInt64(1), (ulong)reader.GetInt64(2), (ulong)reader.GetInt64(3), reader.GetString(4), appPath));
        }

        return rows;
    }

    private static List<(string Timestamp, string Host, string App, string Rule, ulong Down, ulong Up)> QueryRecent(
        SqliteConnection connection, string sql, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$k", key);
        using var reader = command.ExecuteReader();
        var rows = new List<(string Timestamp, string Host, string App, string Rule, ulong Down, ulong Up)>();
        while (reader.Read())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                (ulong)reader.GetInt64(4), (ulong)reader.GetInt64(5)));
        }

        return rows;
    }

    private static (uint Count, ulong Down, ulong Up) Single(SqliteConnection connection, string sql, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$k", key);
        using var reader = command.ExecuteReader();
        reader.Read();
        return ((uint)reader.GetInt64(0), (ulong)reader.GetInt64(1), (ulong)reader.GetInt64(2));
    }
}
