using Dapper;
using Typebeat.Web.Data;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Packages;

/// <summary>
/// Where the beat falls in a set's preview clip (111_preview_beat.sql), from the timing of the map the clip was made for:
/// the clip's first downbeat, so that a pulse on every second beat lands on the stronger one, and the length of a beat.
/// </summary>
public static class PreviewBeat
{
    public static (double FirstBeatMs, double BeatLengthMs) Locate(ParsedDifficulty map, double clipStartMs)
    {
        var (time, beatLength) = map.TimingAt!(clipStartMs);
        double bar = beatLength * 4;

        return (((time - clipStartMs) % bar + bar) % bar, beatLength);
    }

    /// <summary>Null when the song could not be read. A preview point past the song's end is taken as it is, which only misplaces the beat.</summary>
    public static async Task<(double FirstBeatMs, double BeatLengthMs)?> FindAsync(ParsedDifficulty map, byte[]? audioSha256, IFileStore fileStore, ILogger logger, CancellationToken ct)
    {
        try
        {
            if (map.PreviewTime >= 0)
            {
                var beat = Locate(map, map.PreviewTime);
                // A package can hold any number.
                return double.IsFinite(beat.FirstBeatMs) ? beat : null;
            }

            if (audioSha256 == null)
                return null;

            await using var audio = await fileStore.OpenBlobReadAsync(audioSha256, ct);
            return Locate(map, await PreviewGenerator.UnsetStartMsAsync(audio, ct));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "No preview beat for {Filename}.", map.Filename);
            return null;
        }
    }

    /// <summary>Startup fill for the sets uploaded before migration 111, in the shape of <see cref="GateSpanBackfill"/>. One that fails is tried again at the next startup.</summary>
    public static async Task BackfillAsync(Db db, IFileStore fileStore, ILogger logger, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        var missing = (await conn.QueryAsync<(long SetId, int Version, string Filename, byte[] Sha256)>(
                """
                SELECT DISTINCT ON (s.id) s.id AS SetId, s.current_version AS Version, b.filename AS Filename, vf.sha256 AS Sha256
                FROM beatmapsets s
                JOIN beatmaps b ON b.set_id = s.id
                JOIN set_versions sv ON sv.set_id = s.id AND sv.version_no = s.current_version
                JOIN version_files vf ON vf.version_id = sv.id AND vf.filename = b.filename
                WHERE s.preview_key IS NOT NULL AND s.preview_first_beat_ms IS NULL
                ORDER BY s.id, b.id
                """))
            .ToList();

        int found = 0;

        foreach (var row in missing)
        {
            try
            {
                using var osu = new MemoryStream();

                await using (var blob = await fileStore.OpenBlobReadAsync(row.Sha256, ct))
                    await blob.CopyToAsync(osu, ct);

                var map = BeatmapPackageParser.ParseDifficulty(row.Filename, osu.ToArray());

                byte[]? audio = await conn.ExecuteScalarAsync<byte[]?>(
                    """
                    SELECT vf.sha256
                    FROM version_files vf
                    JOIN set_versions sv ON sv.id = vf.version_id
                    WHERE sv.set_id = @setId AND sv.version_no = @version AND lower(vf.filename) = lower(@audio)
                    LIMIT 1
                    """,
                    new { setId = row.SetId, version = row.Version, audio = BeatmapPackageParser.NormalizeFilename(map.AudioFilename ?? "") });

                if (await FindAsync(map, audio, fileStore, logger, ct) is not { } beat)
                    continue;

                // Not over what an upload in between has written.
                found += await conn.ExecuteAsync(
                    """
                    UPDATE beatmapsets SET preview_first_beat_ms = @FirstBeatMs, preview_beat_length_ms = @BeatLengthMs
                    WHERE id = @SetId AND current_version = @Version AND preview_first_beat_ms IS NULL
                    """,
                    new { beat.FirstBeatMs, beat.BeatLengthMs, row.SetId, row.Version });
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(e, "Preview beat backfill failed for set {SetId}; will retry next startup.", row.SetId);
            }
        }

        if (missing.Count > 0)
            logger.LogInformation("Preview beat backfill: {Found}/{Missing} sets.", found, missing.Count);
    }
}
