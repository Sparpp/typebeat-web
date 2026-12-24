using Dapper;
using Typebeat.Web.Data;

namespace Typebeat.Web.Songs;

/// <summary>
/// Startup sweep that gives a song to every mapset uploaded before there were songs (091_songs.sql), as an upload with no
/// pick gets one (<see cref="SongStore.AssignAsync"/>), and reads the words again of those read in an older way
/// (<see cref="SongText.PhrasesVersion"/>). Reads the lyrics already in the database, so it runs after PaceBackfill, which
/// fills them.
/// </summary>
public static class SongBackfill
{
    public static async Task RunAsync(Db db, ILogger logger, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        // In the order they came, so that a map finds the song of the ones before it. filename IS NOT NULL = the difficulty
        // is live in the current version.
        var candidates = (await conn.QueryAsync<(long SetId, string?[] Lyrics)>(new CommandDefinition(
            """
            SELECT s.id, array_agg(b.lyrics) || array_agg(b.lyrics_original)
            FROM beatmapsets s
            JOIN beatmaps b ON b.set_id = s.id AND b.filename IS NOT NULL
            LEFT JOIN beatmapset_phrases p ON p.set_id = s.id
            WHERE s.song_id IS NULL OR p.version IS DISTINCT FROM @version
            GROUP BY s.id
            ORDER BY s.id
            """,
            new { version = (short)SongText.PhrasesVersion }, cancellationToken: ct))).ToList();

        if (candidates.Count == 0)
            return;

        int failed = 0;

        foreach (var (setId, lyrics) in candidates)
        {
            try
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                await SongStore.AssignAsync(conn, setId, lyrics, ct);
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning(ex, "Song backfill failed for beatmap set {SetId}; will retry next startup.", setId);
            }
        }

        logger.LogInformation("Song backfill: {Done}/{Candidates} sets have a song ({Failed} errored).", candidates.Count - failed, candidates.Count, failed);
    }
}
