using LabbyTwo.Core;
using LabbyTwo.Storage;

namespace LabbyTwo.Services;

/// <summary>
/// Deleting a tab, a card or a connection, with the way back captured first.
///
/// One place rather than three, because the interesting part of each of these is not the
/// delete — it is knowing what else the delete takes with it. A tab takes its cards and
/// its notes; a connection takes its history and cuts every card that was bound to it
/// loose. Written at each call site, those details would be got right once and then drift
/// the first time somebody changes what a delete cascades to.
/// </summary>
public sealed class Deletions(ConfigStore config, NotesStore notes, UndoService undo, HistoryStore history)
{
    public Task WidgetAsync(Widget widget, CancellationToken ct = default) => WidgetAsync(widget, "", ct);

    /// <summary>
    /// Deletes a card or block, with an undo. A Markdown one is also kept for "Recently
    /// deleted" (see <see cref="WidgetHistoryStore"/>), under <paramref name="by"/>, for
    /// when the undo has long gone.
    /// </summary>
    public async Task WidgetAsync(Widget widget, string by, CancellationToken ct = default)
    {
        // A section on a custom page can hold notes of its own, kept under the block's id
        // (see PageBlocks.SectionTab). They go with it, and come back with it.
        var written = widget.Type == PageBlocks.Section ? await notes.ForTabAsync(widget.Id, ct) : [];

        await config.DeleteWidgetAsync(widget.Id, by, ct);
        foreach (var note in written)
            await notes.DeleteAsync(note.Id, ct);

        // A card is only its own row, so putting it back is the row going back. Sort comes
        // with it, which is what lands it in the slot it came out of rather than at the end.
        undo.Add(Describe("card", widget.Title), async token =>
        {
            await config.SaveWidgetAsync(widget, token);
            foreach (var note in written)
                await notes.RestoreAsync(note, token);
        });
    }

    public async Task TabAsync(Tab tab, CancellationToken ct = default)
    {
        var widgets = await config.WidgetsForTabAsync(tab.Id, ct);
        var written = (await notes.ForTabAsync(tab.Id, ct)).ToList();

        // And the notes of any notes sections on it, which the store deletes with the tab.
        foreach (var section in widgets.Where(widget => widget.Type == PageBlocks.Section))
            written.AddRange(await notes.ForTabAsync(section.Id, ct));

        await config.DeleteTabAsync(tab.Id, ct);

        undo.Add(Describe("tab", tab.Name), async token =>
        {
            await config.SaveTabAsync(tab, token);

            foreach (var widget in widgets)
                await config.SaveWidgetAsync(widget, token);

            // Restore rather than Save: Save stamps updated_at with now and writes sort 0,
            // which is right for an edit and would silently reshuffle a notes tab here.
            foreach (var note in written)
                await notes.RestoreAsync(note, token);
        });
    }

    public Task ConnectionAsync(Connection connection, CancellationToken ct = default) =>
        ConnectionsAsync([connection], ct);

    /// <summary>
    /// One or twenty, down one path. A bulk delete that skipped the capture would be the
    /// one delete in the app with no way back, which is precisely backwards: deleting
    /// twenty things at once is when you most want one.
    /// </summary>
    public async Task ConnectionsAsync(IReadOnlyCollection<Connection> connections, CancellationToken ct = default)
    {
        if (connections.Count == 0)
            return;

        var ids = connections.Select(connection => connection.Id).ToHashSet();

        // Deleting a connection un-binds the cards that used it rather than removing them,
        // so they survive as "the connection this widget used is gone". Undo therefore has
        // to re-bind them, or it puts the connections back and leaves the dashboard still
        // covered in that message — an undo that visibly does not undo. Which card went
        // with which connection is recorded, not just that it was bound to something.
        var bound = (await config.WidgetsAsync(ct))
            .Where(widget => widget.ConnectionId is { } id && ids.Contains(id))
            .Select(widget => (Widget: widget.Id, Connection: widget.ConnectionId!))
            .ToList();

        // Not before the undo has lapsed, so an undo brings the history back as well; and
        // in batches, in the background, because weeks of it is minutes of work on a busy NAS.
        // Queued before the delete, so the rollup's orphan sweep never sees these as orphans
        // in between; if the delete then fails, the purge finds them still there and stops.
        _ = history.PurgeLater(ids, PurgeDelay);

        await config.DeleteConnectionsAsync(ids, ct);

        var one = connections.Count == 1;

        undo.Add(
            one ? Describe("connection", connections.First().Name)
                : $"Deleted {connections.Count} connections.",
            async token =>
            {
                foreach (var connection in connections)
                    await config.SaveConnectionAsync(connection, token);

                if (bound.Count == 0)
                    return;

                var widgets = await config.WidgetsAsync(token);
                foreach (var (widgetId, connectionId) in bound)
                {
                    if (widgets.FirstOrDefault(widget => widget.Id == widgetId) is { } widget)
                        await config.SaveWidgetAsync(widget with { ConnectionId = connectionId }, token);
                }
            });
    }

    /// <summary>
    /// The undo window, and time on top for an undo that is still waiting on the database
    /// when the window closes. A restore that lands later still stops the purge at its next
    /// batch; it just finds some of the history gone.
    /// </summary>
    internal static readonly TimeSpan PurgeDelay = UndoService.Window + TimeSpan.FromSeconds(30);

    private static string Describe(string kind, string name) =>
        name is { Length: > 0 }
            ? $"Deleted the “{name}” {kind}."
            : $"Deleted a {kind}.";
}
