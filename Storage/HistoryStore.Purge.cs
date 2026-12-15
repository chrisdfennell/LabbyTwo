using System.Collections.Concurrent;
using System.Diagnostics;

namespace LabbyTwo.Storage;

/// <summary>
/// Removing the history of a deleted connection, a batch at a time (issue #109).
///
/// It used to go in the delete itself, one DELETE per table. A connection's samples lie
/// interleaved with every other connection's, a sweep at a time, so deleting weeks of them
/// rewrote nearly every page of the table in one statement — and on a busy NAS held the
/// only write lock past the ten-second busy timeout. The monitor, the alerts and the next
/// delete all failed with "database is locked" behind it.
/// </summary>
public sealed partial class HistoryStore
{
    /// <summary>
    /// Rows per transaction. Scattered rows cost a page each, so this is a few hundred page
    /// writes: well under a second on a slow disk, where the busy timeout is ten.
    /// </summary>
    private const int PurgeBatch = 500;

    // Every statement checks the connection is still gone, inside its own transaction: an
    // undo that lands mid-purge stops it at the next batch instead of losing the rest.
    private static readonly string[] PurgeSql =
    [
        """
        DELETE FROM samples WHERE rowid IN (
            SELECT rowid FROM samples WHERE connection_id = $c
                AND NOT EXISTS (SELECT 1 FROM connections WHERE id = $c) LIMIT $n)
        """,
        """
        DELETE FROM samples_hourly WHERE connection_id = $c AND (metric, hour_ts) IN (
            SELECT metric, hour_ts FROM samples_hourly WHERE connection_id = $c
                AND NOT EXISTS (SELECT 1 FROM connections WHERE id = $c) LIMIT $n)
        """,
        """
        DELETE FROM status_events WHERE id IN (
            SELECT id FROM status_events WHERE connection_id = $c
                AND NOT EXISTS (SELECT 1 FROM connections WHERE id = $c) LIMIT $n)
        """,
        """
        DELETE FROM history_policy WHERE connection_id = $c
            AND NOT EXISTS (SELECT 1 FROM connections WHERE id = $c)
        """,
    ];

    /// <summary>Connections deleted whose purge is still waiting, so the sweep leaves what an undo could want.</summary>
    private readonly ConcurrentDictionary<string, byte> _purgePending = new();

    /// <summary>
    /// Purges these connections' history after <paramref name="delay"/>, on the thread pool.
    /// The delay is the undo: until it is up the history is still there for an undo to
    /// bring back with the connection. Fire and forget — if it fails, or the app stops first,
    /// <see cref="PurgeOrphansAsync"/> finishes the job on the next rollup.
    /// </summary>
    public Task PurgeLater(IReadOnlyCollection<string> connectionIds, TimeSpan delay)
    {
        foreach (var id in connectionIds)
            _purgePending[id] = 0;

        return Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay);
                foreach (var id in connectionIds)
                    await PurgeConnectionAsync(id);
            }
            finally
            {
                foreach (var id in connectionIds)
                    _purgePending.TryRemove(id, out _);
            }
        });
    }

    /// <summary>
    /// Deletes one connection's samples, summaries, status events and history policy, a
    /// batch per transaction, taking turns with the monitor's writes and pausing between
    /// batches as long as each took — as the rollup does. Does nothing while the connection
    /// exists. Returns the rows deleted.
    /// </summary>
    public async Task<long> PurgeConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        long deleted = 0;
        await using var connection = await db.OpenAsync(ct);
        foreach (var sql in PurgeSql)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$c", connectionId);
            cmd.Parameters.AddWithValue("$n", PurgeBatch);
            while (true)
            {
                var clock = Stopwatch.StartNew();
                int rows;
                await _writes.WaitAsync(ct);
                try
                {
                    rows = await cmd.ExecuteNonQueryAsync(ct);
                }
                finally
                {
                    _writes.Release();
                }
                deleted += rows;
                if (rows < PurgeBatch)
                    break;
                await Task.Delay(clock.Elapsed > MinimumPause ? clock.Elapsed : MinimumPause, ct);
            }
        }

        // The policy is cached, and would otherwise be written back by the next save.
        _policy = null;
        return deleted;
    }

    /// <summary>
    /// Purges history left behind by a connection that no longer exists — a purge the app
    /// stopped before it finished, or a sweep that recorded a reading just after the delete.
    /// Skips the ones still waiting out their undo. Returns the rows deleted.
    /// </summary>
    public async Task<long> PurgeOrphansAsync(CancellationToken ct = default)
    {
        var orphans = new HashSet<string>();
        await using (var connection = await db.OpenAsync(ct))
        {
            // A seek per connection id down each table's index, not a scan of the rows.
            foreach (var table in (string[])["samples", "samples_hourly", "status_events", "history_policy"])
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = $"""
                    WITH RECURSIVE ids(c) AS (
                        SELECT MIN(connection_id) FROM {table}
                        UNION ALL
                        SELECT (SELECT MIN(connection_id) FROM {table} WHERE connection_id > ids.c) FROM ids WHERE c IS NOT NULL)
                    SELECT c FROM ids WHERE c IS NOT NULL AND c NOT IN (SELECT id FROM connections)
                    """;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    orphans.Add(reader.GetString(0));
            }
        }

        long deleted = 0;
        foreach (var id in orphans.Where(id => !_purgePending.ContainsKey(id)))
            deleted += await PurgeConnectionAsync(id, ct);
        return deleted;
    }
}
