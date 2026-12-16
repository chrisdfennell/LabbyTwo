using LabbyTwo.Core;
using LabbyTwo.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace LabbyTwo.Storage;

/// <summary>
/// Reads and writes the three tables that define the whole app. Everything is cached in
/// memory (a home lab has tens of rows, not thousands) and <see cref="Changed"/> fires on
/// every write so the nav and any open page re-render without a restart.
/// </summary>
public sealed class ConfigStore(Db db, IDataProtectionProvider protection, IServiceProvider services, ILogger<ConfigStore> log)
{
    // The registry is looked up on first use rather than taken in the constructor, because
    // the registry is built from every provider and a provider may need this store: the
    // status page plugin's does, for its buttons. Taken eagerly, that is a cycle, and one
    // the container cannot see — providers are registered through factories — so instead
    // of refusing to start it deadlocked, silently, after "Scanning plugins". Only the
    // secret-field lookups below need the registry, and nothing reaches them during
    // startup, by which point every provider exists.
    private Registry Registry => field ??= services.GetRequiredService<Registry>();

    private readonly IDataProtector _protector = protection.CreateProtector("LabbyTwo.ConnectionSecrets");
    private readonly SemaphoreSlim _lock = new(1, 1);

    // Versioned rather than plain fields: see VersionedCache for the load that used to
    // store rows from before a write that had already invalidated them.
    private readonly VersionedCache<List<Connection>> _connections = new();
    private readonly VersionedCache<List<Tab>> _tabs = new();
    private readonly VersionedCache<List<Widget>> _widgets = new();

    /// <summary>Raised after any mutation. Components subscribe to refresh themselves.</summary>
    public event Action? Changed;

    /// <summary>
    /// Drops the caches that a change could have affected and tells everyone.
    ///
    /// Which ones matters more than it looks. Rebuilding the connection cache decrypts
    /// every stored password, so dropping it because a widget moved made dragging a card
    /// on a busy dashboard take tens of seconds: the reorder writes every card on the tab,
    /// and each write was invalidating everything and prompting a full reload.
    /// </summary>
    private void Invalidate(bool connections = true, bool tabs = true, bool widgets = true)
    {
        if (connections)
            _connections.Invalidate();
        if (tabs)
            _tabs.Invalidate();
        if (widgets)
            _widgets.Invalidate();

        Changed?.Invoke();
    }

    // ---------- Connections ----------

    public async Task<IReadOnlyList<Connection>> ConnectionsAsync(CancellationToken ct = default)
    {
        if (_connections.Value is { } cached)
            return cached;
        await _lock.WaitAsync(ct);
        try
        {
            if (_connections.Value is { } loaded)
                return loaded;

            var version = _connections.Version;
            await using var connection = await db.OpenAsync(ct);
            var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                SELECT id, provider, name, icon, enabled, sort, settings, alerts, depends_on, silenced_until
                FROM connections
                ORDER BY sort, name
                """;
            var list = new List<Connection>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new Connection
                {
                    Id = reader.GetString(0),
                    Provider = reader.GetString(1),
                    Name = reader.GetString(2),
                    Icon = reader.GetString(3),
                    Enabled = reader.GetInt64(4) != 0,
                    Sort = reader.GetInt32(5),
                    Settings = Decrypt(reader.GetString(1), SettingsBag.FromJson(reader.GetString(6))),
                    AlertsEnabled = reader.GetInt64(7) != 0,
                    DependsOn = reader.IsDBNull(8) ? null : reader.GetString(8),
                    SilencedUntil = reader.IsDBNull(9)
                        || !DateTimeOffset.TryParse(reader.GetString(9), out var silenced)
                            ? null
                            : silenced,
                });
            }
            return _connections.Store(list, version);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<Connection?> ConnectionAsync(string? id, CancellationToken ct = default)
        => id is null ? null : (await ConnectionsAsync(ct)).FirstOrDefault(c => c.Id == id);

    /// <summary>
    /// Holds this connection's alerts until a moment, or clears the hold with null. Its own
    /// method rather than a field on the editor: silencing is something you do in a hurry,
    /// from the list, while the thing is already making noise.
    /// </summary>
    public async Task SilenceAsync(string id, DateTimeOffset? until, CancellationToken ct = default)
    {
        if (await ConnectionAsync(id, ct) is not { } connection)
            return;

        await SaveConnectionAsync(connection with { SilencedUntil = until }, ct);
    }

    public async Task SaveConnectionAsync(Connection value, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO connections
                (id, provider, name, icon, enabled, sort, settings, alerts, depends_on, silenced_until)
            VALUES
                ($id, $provider, $name, $icon, $enabled, $sort, $settings, $alerts, $depends, $silenced)
            ON CONFLICT(id) DO UPDATE SET
                provider = excluded.provider, name = excluded.name, icon = excluded.icon,
                enabled = excluded.enabled, sort = excluded.sort, settings = excluded.settings,
                alerts = excluded.alerts, depends_on = excluded.depends_on,
                silenced_until = excluded.silenced_until
            """;
        cmd.Parameters.AddWithValue("$id", value.Id);
        cmd.Parameters.AddWithValue("$provider", value.Provider);
        cmd.Parameters.AddWithValue("$name", value.Name);
        cmd.Parameters.AddWithValue("$icon", value.Icon);
        cmd.Parameters.AddWithValue("$enabled", value.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$sort", value.Sort);
        cmd.Parameters.AddWithValue("$settings", Encrypt(value.Provider, value.Settings).ToJson());
        cmd.Parameters.AddWithValue("$alerts", value.AlertsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$depends", (object?)value.DependsOn ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$silenced", (object?)value.SilencedUntil?.ToString("o") ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
        Invalidate();
    }

    public Task DeleteConnectionAsync(string id, CancellationToken ct = default) =>
        DeleteConnectionsAsync([id], ct);

    /// <summary>
    /// Deletes connections in one short transaction, so a bulk delete that fails deletes
    /// nothing. Their history is not touched: it can be weeks of rows, and deleting those
    /// here held the write lock long enough to lock out everything else (issue #109).
    /// <see cref="HistoryStore.PurgeLater"/> removes it in batches afterwards.
    /// </summary>
    public async Task DeleteConnectionsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        // Widgets bound to it lose the binding rather than vanishing, so the user sees
        // "connection missing" on the card instead of a silently emptier dashboard.
        cmd.CommandText = """
            DELETE FROM connections WHERE id = $id;
            UPDATE widgets SET connection_id = NULL WHERE connection_id = $id;
            """;
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var each in ids)
        {
            id.Value = each;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        Invalidate();
    }

    // ---------- Tabs ----------

    public async Task<IReadOnlyList<Tab>> TabsAsync(CancellationToken ct = default)
    {
        if (_tabs.Value is { } cached)
            return cached;

        // Under the same lock as the connections, which it did not used to take: a page
        // render and the monitor asking at the same moment each ran the query and raced to
        // store what they had read.
        await _lock.WaitAsync(ct);
        try
        {
            if (_tabs.Value is { } loaded)
                return loaded;

            var version = _tabs.Version;
            await using var connection = await db.OpenAsync(ct);
            var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT id, slug, name, icon, kind, sort, enabled, settings FROM tabs ORDER BY sort, name";
            var list = new List<Tab>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new Tab
                {
                    Id = reader.GetString(0),
                    Slug = reader.GetString(1),
                    Name = reader.GetString(2),
                    Icon = reader.GetString(3),
                    Kind = reader.GetString(4),
                    Sort = reader.GetInt32(5),
                    Enabled = reader.GetInt64(6) != 0,
                    Settings = SettingsBag.FromJson(reader.GetString(7)),
                });
            }
            return _tabs.Store(list, version);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<Tab?> TabBySlugAsync(string slug, CancellationToken ct = default)
        => (await TabsAsync(ct)).FirstOrDefault(t => string.Equals(t.Slug, slug, StringComparison.OrdinalIgnoreCase));

    public async Task<Tab?> TabAsync(string id, CancellationToken ct = default)
        => (await TabsAsync(ct)).FirstOrDefault(t => t.Id == id);

    public async Task SaveTabAsync(Tab value, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tabs (id, slug, name, icon, kind, sort, enabled, settings)
            VALUES ($id, $slug, $name, $icon, $kind, $sort, $enabled, $settings)
            ON CONFLICT(id) DO UPDATE SET
                slug = excluded.slug, name = excluded.name, icon = excluded.icon,
                kind = excluded.kind, sort = excluded.sort, enabled = excluded.enabled,
                settings = excluded.settings
            """;
        cmd.Parameters.AddWithValue("$id", value.Id);
        cmd.Parameters.AddWithValue("$slug", value.Slug);
        cmd.Parameters.AddWithValue("$name", value.Name);
        cmd.Parameters.AddWithValue("$icon", value.Icon);
        cmd.Parameters.AddWithValue("$kind", value.Kind);
        cmd.Parameters.AddWithValue("$sort", value.Sort);
        cmd.Parameters.AddWithValue("$enabled", value.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$settings", value.Settings.ToJson());
        await cmd.ExecuteNonQueryAsync(ct);
        Invalidate();
    }

    public async Task DeleteTabAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DELETE FROM tabs WHERE id = $id;
            -- A notes section on a custom page keeps its notes under the block's id, so
            -- they go with the blocks. Before the blocks, or there is nothing to find them by.
            DELETE FROM notes WHERE tab_id IN (SELECT id FROM widgets WHERE tab_id = $id);
            DELETE FROM widgets WHERE tab_id = $id;
            DELETE FROM notes WHERE tab_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
        Invalidate();
    }

    /// <summary>Moves a tab one place up or down in the nav.</summary>
    public async Task ReorderTabAsync(string id, int direction, CancellationToken ct = default)
    {
        var tabs = (await TabsAsync(ct)).OrderBy(t => t.Sort).ThenBy(t => t.Name).ToList();
        var index = tabs.FindIndex(t => t.Id == id);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= tabs.Count)
            return;
        (tabs[index], tabs[target]) = (tabs[target], tabs[index]);
        for (var i = 0; i < tabs.Count; i++)
            await SaveTabAsync(tabs[i] with { Sort = i }, ct);
    }

    /// <summary>How a one-click sort should arrange the nav.</summary>
    public enum TabOrder
    {
        /// <summary>By name.</summary>
        Alphabetical,

        /// <summary>Dashboards together, then notes, then the rest — each group by name.</summary>
        ByKind,
    }

    /// <summary>
    /// Puts the nav in order in one go. The arrows move one tab one place, which is the
    /// right tool for "this belongs above that" and a poor one for a nav that grew to
    /// fifteen entries in no particular order.
    ///
    /// Deliberately destructive of whatever arrangement was there — the caller is expected
    /// to have said so first, because a hand-built order is somebody's work and this
    /// cannot put it back.
    /// </summary>
    public async Task<int> SortTabsAsync(TabOrder order, CancellationToken ct = default)
    {
        var tabs = await TabsAsync(ct);

        var sorted = order == TabOrder.ByKind
            ? tabs.OrderBy(t => t.Kind, StringComparer.OrdinalIgnoreCase)
                  .ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
            : tabs.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        // Only the rows that actually move are written. A nav already in order should cost
        // nothing and, more to the point, should not announce a change to every open page.
        var moved = 0;
        for (var i = 0; i < sorted.Count; i++)
        {
            if (sorted[i].Sort == i)
                continue;
            await SaveTabAsync(sorted[i] with { Sort = i }, ct);
            moved++;
        }

        return moved;
    }

    /// <summary>Turns a display name into a URL slug that does not collide with an existing tab.</summary>
    public async Task<string> UniqueSlugAsync(string name, string? exceptId = null, CancellationToken ct = default)
    {
        var basis = new string([.. name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')])
            .Trim('-');
        while (basis.Contains("--"))
            basis = basis.Replace("--", "-");
        if (string.IsNullOrWhiteSpace(basis))
            basis = "tab";

        var tabs = await TabsAsync(ct);
        var candidate = basis;
        var suffix = 2;
        while (tabs.Any(t => t.Id != exceptId && string.Equals(t.Slug, candidate, StringComparison.OrdinalIgnoreCase)))
            candidate = $"{basis}-{suffix++}";
        return candidate;
    }

    // ---------- Widgets ----------

    public async Task<IReadOnlyList<Widget>> WidgetsAsync(CancellationToken ct = default)
    {
        if (_widgets.Value is { } cached)
            return cached;

        await _lock.WaitAsync(ct);
        try
        {
            if (_widgets.Value is { } loaded)
                return loaded;

            var version = _widgets.Version;
            await using var connection = await db.OpenAsync(ct);
            var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT id, tab_id, type, title, connection_id, sort, width, settings, height FROM widgets ORDER BY sort";
            var list = new List<Widget>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new Widget
                {
                    Id = reader.GetString(0),
                    TabId = reader.GetString(1),
                    Type = reader.GetString(2),
                    Title = reader.GetString(3),
                    ConnectionId = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Sort = reader.GetInt32(5),
                    Width = reader.GetInt32(6),
                    Settings = SettingsBag.FromJson(reader.GetString(7)),
                    Height = reader.GetInt32(8),
                });
            }
            return _widgets.Store(list, version);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<Widget>> WidgetsForTabAsync(string tabId, CancellationToken ct = default)
        => [.. (await WidgetsAsync(ct)).Where(w => w.TabId == tabId).OrderBy(w => w.Sort)];

    public Task SaveWidgetAsync(Widget value, CancellationToken ct = default) => SaveWidgetAsync(value, "", ct);

    /// <summary>
    /// Writes a card. For a Markdown card whose text this changes, what it said before is
    /// kept as a version in the same transaction (see <see cref="WidgetHistoryStore"/>) and
    /// its checklist ticks are carried over to the new text afterwards, wherever the save
    /// came from — the editor, a restored version, an import, an undo.
    /// <paramref name="by"/> is who is saving, which that version's successor will name.
    /// </summary>
    public async Task SaveWidgetAsync(Widget value, string by, CancellationToken ct = default)
    {
        var changedText = await WriteWidgetAsync(value, by, ct);
        Invalidate(connections: false, tabs: false);
        if (changedText && services.GetService<MarkdownChecklists>() is { } checklists)
        {
            await checklists.ReconcileAsync(ChecklistOwners.Widget(value.Id),
                value.Settings.Get(WidgetHistoryStore.ContentKey), ct);
        }
    }

    /// <summary>
    /// The write on its own. Reordering saves every card on the tab, and doing that
    /// through <see cref="SaveWidgetAsync"/> meant one cache drop, one event and one
    /// re-render *per card* — which is what made a drag feel broken rather than slow.
    /// </summary>
    /// <returns>
    /// Whether a Markdown card's text changed (and so a version was kept). Only a Markdown
    /// card opens a transaction for it; a drag rewriting every other card on the tab writes
    /// as it always did.
    /// </returns>
    private async Task<bool> WriteWidgetAsync(Widget value, string by, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = WidgetHistoryStore.Keeps(value)
            ? (SqliteTransaction)await connection.BeginTransactionAsync(ct)
            : null;
        var kept = transaction is not null && await WidgetHistoryStore.KeepAsync(connection, transaction, value.Id,
            value.Settings.Get(WidgetHistoryStore.ContentKey), by, WidgetHistoryStore.Edited, ct);
        var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO widgets (id, tab_id, type, title, connection_id, sort, width, height, settings)
            VALUES ($id, $tab, $type, $title, $conn, $sort, $width, $height, $settings)
            ON CONFLICT(id) DO UPDATE SET
                tab_id = excluded.tab_id, type = excluded.type, title = excluded.title,
                connection_id = excluded.connection_id, sort = excluded.sort,
                width = excluded.width, height = excluded.height, settings = excluded.settings
            """;
        cmd.Parameters.AddWithValue("$id", value.Id);
        cmd.Parameters.AddWithValue("$tab", value.TabId);
        cmd.Parameters.AddWithValue("$type", value.Type);
        cmd.Parameters.AddWithValue("$title", value.Title);
        cmd.Parameters.AddWithValue("$conn", (object?)value.ConnectionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sort", value.Sort);
        cmd.Parameters.AddWithValue("$width", value.Width);
        cmd.Parameters.AddWithValue("$height", value.Height);
        cmd.Parameters.AddWithValue("$settings", value.Settings.ToJson());
        await cmd.ExecuteNonQueryAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return kept;
    }

    public Task DeleteWidgetAsync(string id, CancellationToken ct = default) => DeleteWidgetAsync(id, "", ct);

    /// <summary>
    /// Deletes a card. A Markdown card is kept whole as a version first, so it can be
    /// brought back from "Recently deleted" with its history and ticks for
    /// <see cref="WidgetHistoryStore.DeletedFor"/>; any other card writes nothing extra
    /// (the keep only matches a Markdown card). <paramref name="by"/> is who deleted it.
    /// </summary>
    public async Task DeleteWidgetAsync(string id, string by, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await WidgetHistoryStore.KeepAsync(connection, transaction, id, "", by, WidgetHistoryStore.Deleted, ct);
        var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM widgets WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        Invalidate(connections: false, tabs: false);
    }

    public async Task ReorderWidgetAsync(string id, int direction, CancellationToken ct = default)
    {
        var widget = (await WidgetsAsync(ct)).FirstOrDefault(w => w.Id == id);
        if (widget is null)
            return;
        var siblings = (await WidgetsForTabAsync(widget.TabId, ct)).ToList();
        var index = siblings.FindIndex(w => w.Id == id);
        var target = index + direction;
        if (target < 0 || target >= siblings.Count)
            return;
        (siblings[index], siblings[target]) = (siblings[target], siblings[index]);

        // Written as one batch and announced once: the whole tab is renumbered here, and
        // saying so twelve times made the grid redraw twelve times before settling.
        for (var i = 0; i < siblings.Count; i++)
        {
            if (siblings[i].Sort != i)
                await WriteWidgetAsync(siblings[i] with { Sort = i }, "", ct);
        }

        Invalidate(connections: false, tabs: false);
    }

    /// <summary>
    /// Moves one widget to sit immediately before another on the same tab, which is what
    /// a drag lands on. Renumbers the whole tab rather than nudging one row, so a layout
    /// dragged around for a while cannot drift into ties that reorder themselves later.
    /// </summary>
    public async Task MoveWidgetAsync(string id, string? beforeId, CancellationToken ct = default)
    {
        var widget = (await WidgetsAsync(ct)).FirstOrDefault(w => w.Id == id);
        if (widget is null || id == beforeId)
            return;

        var siblings = (await WidgetsForTabAsync(widget.TabId, ct)).ToList();
        siblings.RemoveAll(w => w.Id == id);

        // A null target means "the end", which is also where an unknown id lands rather
        // than the move being silently dropped.
        var index = beforeId is null ? siblings.Count : siblings.FindIndex(w => w.Id == beforeId);
        siblings.Insert(index < 0 ? siblings.Count : index, widget);

        for (var i = 0; i < siblings.Count; i++)
        {
            if (siblings[i].Sort != i)
                await WriteWidgetAsync(siblings[i] with { Sort = i }, "", ct);
        }

        Invalidate(connections: false, tabs: false);
    }

    /// <summary>Next sort value for a tab, so a new widget lands at the end.</summary>
    public async Task<int> NextWidgetSortAsync(string tabId, CancellationToken ct = default)
        => (await WidgetsForTabAsync(tabId, ct)) is { Count: > 0 } existing ? existing.Max(w => w.Sort) + 1 : 0;

    // ---------- Secrets ----------

    // Password fields are encrypted with the app's data-protection key so a copied
    // database is not a pile of plaintext credentials. Keys live under the data volume,
    // so the DB and its keyring travel together.

    private SettingsBag Encrypt(string providerType, SettingsBag settings)
    {
        var provider = Registry.Provider(providerType);
        if (provider is null)
            return settings;
        var result = settings.Clone();
        foreach (var field in provider.Fields.Where(f => f.IsSecret))
        {
            if (result.TryGetValue(field.Key, out var value) && value.Length > 0 && !value.StartsWith(SecretPrefix))
                result[field.Key] = SecretPrefix + _protector.Protect(value);
        }
        return result;
    }

    private SettingsBag Decrypt(string providerType, SettingsBag settings)
    {
        var provider = Registry.Provider(providerType);
        if (provider is null)
            return settings;

        // Belt and braces with the check in Registry: this runs for every connection on
        // every reload, so if a provider ever does start throwing here, the failure is one
        // connection's credentials rather than every page in the app.
        IReadOnlyList<FieldSpec> fields;
        try
        {
            fields = provider.Fields;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Provider {Provider} could not list its fields, so its secrets were left encrypted", providerType);
            return settings;
        }

        foreach (var field in fields.Where(f => f.IsSecret))
        {
            if (!settings.TryGetValue(field.Key, out var value) || !value.StartsWith(SecretPrefix))
                continue;
            try
            {
                settings[field.Key] = _protector.Unprotect(value[SecretPrefix.Length..]);
            }
            catch (Exception ex)
            {
                // A rotated or lost keyring shouldn't take the whole page down — the
                // connection simply fails to authenticate and the user re-enters it.
                log.LogWarning(ex, "Could not decrypt {Field} for a {Provider} connection", field.Key, providerType);
                settings[field.Key] = "";
            }
        }
        return settings;
    }

    private const string SecretPrefix = "enc:";
}
