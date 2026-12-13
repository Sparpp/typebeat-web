using Dapper;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Realtime.Metadata;

/// <summary>
/// The beatmap change feed (backlog 560, 071_beatmapset_changes.sql): what the metadata hub tells the
/// game about sets that changed, so a game holding a copy looks it up again and is offered UPDATE
/// without the set being selected. The game's side is <c>OnlineMetadataClient</c> (it keeps its queue
/// position across launches) and <c>BeatmapOnlineChangeIngest</c> (it looks up every set it holds that a
/// change names).
///
/// <list type="bullet">
/// <item><see cref="RecordAsync"/> writes one row, in the transaction that makes the change.</item>
/// <item><see cref="PollAsync"/>, every few seconds (<see cref="BeatmapChangeFeedPoller"/>), moves
/// <see cref="HeadAsync"/> past every row committed since and sends <c>BeatmapSetsUpdated</c> to every
/// connection with the sets players can see.</item>
/// <item><see cref="ChangesSinceAsync"/> is the hub's <c>GetChangesSince</c>: a reconnecting game
/// catches up from the position it kept, a page at a time, never past the head.</item>
/// </list>
///
/// <para>Only sets players can see are ever named: a published status (<see cref="BeatmapsetEndpoints.PublishedSql"/>)
/// whose owner is not restricted, decided when the feed reads, not when the row was written. A set
/// hidden, deleted, taken down or restricted since is left out of every broadcast and page, and its
/// rows still move the head, so no position stalls behind it.</para>
///
/// <para>Writers serialise on one advisory lock taken just before the insert, which must be the last
/// statement before their commit: a writer allocates its id only after the one before it has committed
/// or rolled back, so ids become visible in order, and a missing id (a rollback) can never appear later.
/// That is what lets the head move to the highest id it sees.</para>
/// </summary>
public sealed class BeatmapChangeFeed(Db db, IMetadataFanout fanout, ILogger<BeatmapChangeFeed> logger)
{
    /// <summary>The most rows one poll reads, and one catch-up page holds.</summary>
    public const int PAGE_SIZE = 500;

    private const string visible_sql = $"bs.status IN {BeatmapsetEndpoints.PublishedSql} AND NOT u.restricted";

    private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

    /// <summary>-1 until the first read of the table.</summary>
    private int head = -1;

    /// <summary>
    /// Records a change to <paramref name="setId"/>. Call it as the LAST statement of the transaction
    /// that makes the change, just before its commit: it takes the feed's advisory lock, held to that
    /// commit (see the class remarks).
    /// </summary>
    public static async Task RecordAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction, long setId, CancellationToken ct = default)
    {
        await conn.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended('beatmapset-changes', 0))", transaction: transaction, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO beatmapset_changes (set_id) VALUES (@setId)", new { setId }, transaction, cancellationToken: ct));
    }

    /// <summary>The queue position up to which every change has been announced.</summary>
    public async Task<int> HeadAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref head) < 0)
        {
            await gate.WaitAsync(ct);

            try
            {
                await startAsync(ct);
            }
            finally
            {
                gate.Release();
            }
        }

        return Volatile.Read(ref head);
    }

    /// <summary>
    /// The hub's <c>GetChangesSince</c>. A negative <paramref name="queueId"/> (a game that has kept no
    /// position yet) is answered with the head and no sets, which the game stores. Otherwise the sets
    /// changed after <paramref name="queueId"/>, up to the head, a page at a time: the answer's position
    /// is the last row of a full page, or the head. A game's loop asks again until a page names no set,
    /// so a page only ever counts rows players can see, never stopping that loop early. A position past
    /// the head (one kept from a database since reset) is answered with the head, which heals it.
    /// </summary>
    public async Task<BeatmapUpdates> ChangesSinceAsync(int queueId, CancellationToken ct = default)
    {
        int settled = await HeadAsync(ct);

        if (queueId < 0 || queueId >= settled)
            return new BeatmapUpdates([], settled);

        await using var conn = await db.OpenAsync(ct);

        var rows = (await conn.QueryAsync<(int Id, long SetId)>(new CommandDefinition(
            $"""
             SELECT c.id AS Id, c.set_id AS SetId
             FROM beatmapset_changes c
             JOIN beatmapsets bs ON bs.id = c.set_id
             JOIN users u ON u.id = bs.owner_id
             WHERE c.id > @queueId AND c.id <= @settled AND {visible_sql}
             ORDER BY c.id
             LIMIT @limit
             """,
            new { queueId, settled, limit = PAGE_SIZE }, cancellationToken: ct))).ToList();

        int last = rows.Count == PAGE_SIZE ? rows[^1].Id : settled;
        return new BeatmapUpdates(rows.Select(r => (int)r.SetId).Distinct().ToArray(), last);
    }

    /// <summary>
    /// Moves the head past every row committed since the last poll and sends the sets players can see
    /// to every connection, a page per message. Returns what was sent, for tests.
    /// </summary>
    public async Task<IReadOnlyList<BeatmapUpdates>> PollAsync(CancellationToken ct = default)
    {
        var sent = new List<BeatmapUpdates>();

        await gate.WaitAsync(ct);

        try
        {
            await startAsync(ct);

            await using var conn = await db.OpenAsync(ct);

            while (true)
            {
                int from = Volatile.Read(ref head);

                var rows = (await conn.QueryAsync<(int Id, long SetId, bool Visible)>(new CommandDefinition(
                    $"""
                     SELECT c.id AS Id, c.set_id AS SetId, ({visible_sql}) AS Visible
                     FROM beatmapset_changes c
                     JOIN beatmapsets bs ON bs.id = c.set_id
                     JOIN users u ON u.id = bs.owner_id
                     WHERE c.id > @from
                     ORDER BY c.id
                     LIMIT @limit
                     """,
                    new { from, limit = PAGE_SIZE }, cancellationToken: ct))).ToList();

                if (rows.Count == 0)
                    break;

                int to = rows[^1].Id;
                int[] setIds = rows.Where(r => r.Visible).Select(r => (int)r.SetId).Distinct().ToArray();

                Volatile.Write(ref head, to);

                if (setIds.Length > 0)
                {
                    var updates = new BeatmapUpdates(setIds, to);
                    await fanout.All().BeatmapSetsUpdated(updates);
                    sent.Add(updates);

                    logger.LogInformation("Beatmap change feed: announced {Count} sets up to {QueueId}.", setIds.Length, to);
                }

                if (rows.Count < PAGE_SIZE)
                    break;
            }
        }
        finally
        {
            gate.Release();
        }

        return sent;
    }

    /// <summary>Reads the head off the table once, so changes made before this process started are left
    /// to the catch-up rather than broadcast again. Call with <see cref="gate"/> held.</summary>
    private async Task startAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref head) >= 0)
            return;

        await using var conn = await db.OpenAsync(ct);
        int max = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COALESCE(max(id), 0) FROM beatmapset_changes", cancellationToken: ct));

        Volatile.Write(ref head, max);
    }
}

/// <summary>Runs <see cref="BeatmapChangeFeed.PollAsync"/> every <see cref="Interval"/>.</summary>
public sealed class BeatmapChangeFeedPoller(BeatmapChangeFeed feed, ILogger<BeatmapChangeFeedPoller> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        try
        {
            // The head is read at start rather than at the first tick, so a change committed in the
            // meantime is broadcast like any other instead of being taken for one from before the start.
            try
            {
                await feed.HeadAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Beatmap change feed: could not read the head at start; the first poll will.");
            }

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await feed.PollAsync(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The next tick reads from the same head again, so nothing is lost.
                    logger.LogWarning(e, "Beatmap change feed: poll failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
