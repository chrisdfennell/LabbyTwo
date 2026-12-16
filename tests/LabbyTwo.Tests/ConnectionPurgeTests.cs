using System.Diagnostics;
using LabbyTwo.Core;
using LabbyTwo.Services;
using LabbyTwo.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace LabbyTwo.Tests;

/// <summary>
/// Deleting a connection on a busy host (issue #109). Its history used to go in the same
/// command as the row, one DELETE per table: on a NAS with weeks of samples that statement
/// held the only write lock past the ten-second busy timeout, and the monitor, the alerts
/// and the next delete all failed with "database is locked".
/// </summary>
public sealed class ConnectionPurgeTests : IDisposable
{
    private readonly string _directory = TestHost.TempDirectory();
    private readonly ServiceProvider _services;

    public ConnectionPurgeTests()
    {
        _services = TestHost.Build(_directory);
        Db.EnsureSchemaAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestHost.Teardown(_services, _directory);

    private Db Db => _services.GetRequiredService<Db>();
    private ConfigStore Config => _services.GetRequiredService<ConfigStore>();
    private HistoryStore History => _services.GetRequiredService<HistoryStore>();

    private async Task<Connection> ConnectionAsync(string id)
    {
        var connection = new Connection { Id = id, Provider = "http", Name = id };
        await Config.SaveConnectionAsync(connection);
        return connection;
    }

    /// <summary>Rows of every history table for one connection: samples, summaries, events and its policy.</summary>
    private async Task SeedHistoryAsync(string id, int samples)
    {
        await using var connection = await Db.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO samples (connection_id, metric, ts, value) VALUES ($c, $m, $t, 1)";
        cmd.Parameters.AddWithValue("$c", id);
        var metric = cmd.Parameters.Add("$m", SqliteType.Text);
        var ts = cmd.Parameters.Add("$t", SqliteType.Integer);
        for (var i = 0; i < samples; i++)
        {
            metric.Value = $"m{i % 4}";
            ts.Value = 1_700_000_000L + i;
            await cmd.ExecuteNonQueryAsync();
        }

        var rest = connection.CreateCommand();
        rest.CommandText = """
            INSERT INTO samples_hourly (connection_id, metric, hour_ts, min, max, avg, count, last_ts, last_value)
                VALUES ($c, 'm0', 1699999200, 1, 1, 1, 1, 1699999200, 1), ($c, 'm1', 1699999200, 1, 1, 1, 1, 1699999200, 1);
            INSERT INTO status_events (connection_id, ts, is_up, message) VALUES ($c, 1700000000, 0, 'down'), ($c, 1700000060, 1, '');
            INSERT INTO history_policy (connection_id, metric, raw_days, record) VALUES ($c, '', 3, 1);
            """;
        rest.Parameters.AddWithValue("$c", id);
        await rest.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private async Task<long> RowsAsync(string id)
    {
        await using var connection = await Db.OpenAsync();
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM samples WHERE connection_id = $c)
                 + (SELECT COUNT(*) FROM samples_hourly WHERE connection_id = $c)
                 + (SELECT COUNT(*) FROM status_events WHERE connection_id = $c)
                 + (SELECT COUNT(*) FROM history_policy WHERE connection_id = $c)
            """;
        cmd.Parameters.AddWithValue("$c", id);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task DeletingAConnectionRemovesTheRowAtOnceAndLeavesItsHistoryForThePurge()
    {
        await ConnectionAsync("nas");
        await Config.SaveTabAsync(new Tab { Id = "tab", Slug = "home", Name = "Home" });
        await Config.SaveWidgetAsync(new Widget { Id = "w", TabId = "tab", Type = "metric", ConnectionId = "nas" });
        await SeedHistoryAsync("nas", 10);

        await Config.DeleteConnectionAsync("nas");

        Assert.Empty(await Config.ConnectionsAsync());
        Assert.Null((await Config.WidgetsAsync()).Single().ConnectionId);
        // The history is the slow part, and it is no longer in the delete.
        Assert.Equal(10 + 2 + 2 + 1, await RowsAsync("nas"));

        Assert.Equal(15, await History.PurgeConnectionAsync("nas"));
        Assert.Equal(0, await RowsAsync("nas"));
    }

    [Fact]
    public async Task ADeleteWaitsForAnotherWriterRatherThanFailing()
    {
        await ConnectionAsync("nas");

        // The long writer: holds the write lock for a second and a half, as the old purge
        // did for far longer.
        await using var holder = await Db.OpenAsync();
        var tx = (SqliteTransaction)await holder.BeginTransactionAsync();
        var release = Task.Run(async () =>
        {
            await Task.Delay(1500);
            await tx.CommitAsync();
        });

        // The second writer, which with no busy timeout got SQLITE_BUSY at once.
        var clock = Stopwatch.StartNew();
        await Config.DeleteConnectionAsync("nas");
        await release;

        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1), $"The delete did not wait: {clock.Elapsed}");
        Assert.Empty(await Config.ConnectionsAsync());
    }

    [Fact]
    public async Task ThePurgeGoesInSmallBatchesThatOtherWritersFitBetween()
    {
        const int rows = 60_000;
        await ConnectionAsync("big");
        await ConnectionAsync("other");
        await SeedHistoryAsync("big", rows);
        await SeedHistoryAsync("other", 10);
        await Config.DeleteConnectionAsync("big");

        // A writer far less patient than the app's own ten seconds. One statement deleting
        // all 60,000 rows would have kept it out; batches let it in between them.
        await using var writer = new SqliteConnection(Db.ConnectionString);
        await writer.OpenAsync();
        await using (var pragma = writer.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout = 2000";
            await pragma.ExecuteNonQueryAsync();
        }
        var insert = writer.CreateCommand();
        insert.CommandText = "INSERT INTO samples (connection_id, metric, ts, value) VALUES ('other', 'live', 1, 1)";

        var purge = History.PurgeConnectionAsync("big");
        var writes = 0;
        while (!purge.IsCompleted)
        {
            await insert.ExecuteNonQueryAsync();
            writes++;
            await Task.Delay(1);
        }

        Assert.Equal(rows + 5, await purge);
        Assert.True(writes > 1, "The purge finished before the writer could start; the test proved nothing.");
        Assert.Equal(0, await RowsAsync("big"));
        Assert.Equal(15 + writes, await RowsAsync("other"));
    }

    [Fact]
    public async Task AConnectionThatCameBackIsNotPurged()
    {
        var nas = await ConnectionAsync("nas");
        await SeedHistoryAsync("nas", 10);
        await Config.DeleteConnectionAsync("nas");

        // Undone before the purge got to it.
        await Config.SaveConnectionAsync(nas);

        Assert.Equal(0, await History.PurgeConnectionAsync("nas"));
        Assert.Equal(15, await RowsAsync("nas"));
    }

    [Fact]
    public async Task ThePurgeWaitsItsTurnThenRunsInTheBackground()
    {
        await ConnectionAsync("nas");
        await SeedHistoryAsync("nas", 10);
        await Config.DeleteConnectionAsync("nas");

        var later = History.PurgeLater(["nas"], TimeSpan.FromMilliseconds(300));
        Assert.Equal(15, await RowsAsync("nas"));

        await later;
        Assert.Equal(0, await RowsAsync("nas"));
    }

    [Fact]
    public async Task HistoryLeftByAnInterruptedPurgeIsSweptButAPendingOneIsLeftAlone()
    {
        // "ghost" lost its purge to a restart; "recent" was just deleted and can still be undone.
        await ConnectionAsync("kept");
        await SeedHistoryAsync("kept", 10);
        await SeedHistoryAsync("ghost", 10);
        await SeedHistoryAsync("recent", 10);
        var pending = History.PurgeLater(["recent"], TimeSpan.FromMinutes(5));

        Assert.Equal(15, await History.PurgeOrphansAsync());

        Assert.Equal(0, await RowsAsync("ghost"));
        Assert.Equal(15, await RowsAsync("recent"));
        Assert.Equal(15, await RowsAsync("kept"));
        Assert.False(pending.IsCompleted);
    }
}
