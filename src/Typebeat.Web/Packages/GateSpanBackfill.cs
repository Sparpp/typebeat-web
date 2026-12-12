using Dapper;
using Typebeat.Web.Data;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Packages;

/// <summary>
/// Startup fill for <c>beatmaps.gate_span_s</c> (067_gate_span.sql), the play-time gate's span, in
/// the shape of <see cref="HitLengthBackfill"/>: each live difficulty whose value is still NULL has
/// its .osu looked up through its set's current version manifest, reparsed and measured
/// (<see cref="ParsedDifficulty.GateSpanS"/>). A row that fails (missing blob, parse error) is
/// logged and left NULL, so the next boot retries it and until then the gate keeps reading
/// <c>drain_length_s</c>, the bound it applied before backlog 554.
///
/// <para>
/// It writes this one column and nothing else, and only into NULL rows: ingest writes the column
/// for every upload, so a filled row is always the current .osu's, and a second run is a no-op.
/// It runs before <see cref="Scoring.EarlyFinishGateRefund"/>, which can only reconsider a row once
/// its map has a gate span.
/// </para>
/// </summary>
public static class GateSpanBackfill
{
    public static async Task<int> RunAsync(Db db, IFileStore fileStore, ILogger logger, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        var missing = (await conn.QueryAsync<(long BeatmapId, string Filename, byte[] Sha256, string ChecksumMd5)>(
                """
                SELECT b.id AS BeatmapId, b.filename AS Filename, vf.sha256 AS Sha256, b.checksum_md5 AS ChecksumMd5
                FROM beatmaps b
                JOIN beatmapsets s ON s.id = b.set_id
                JOIN set_versions sv ON sv.set_id = s.id AND sv.version_no = s.current_version
                JOIN version_files vf ON vf.version_id = sv.id AND vf.filename = b.filename
                WHERE b.gate_span_s IS NULL
                """))
            .ToList();

        if (missing.Count == 0)
            return 0;

        int measured = 0;

        foreach (var row in missing)
        {
            try
            {
                byte[] content;

                await using (var blob = await fileStore.OpenBlobReadAsync(row.Sha256, ct))
                using (var buffer = new MemoryStream())
                {
                    await blob.CopyToAsync(buffer, ct);
                    content = buffer.ToArray();
                }

                var diff = BeatmapPackageParser.ParseDifficulty(row.Filename, content);

                // Only onto the .osu that was read, and only while still NULL: a re-upload landing
                // in between has written its own value already, and must not be overwritten with
                // the old map's.
                measured += await conn.ExecuteAsync(
                    """
                    UPDATE beatmaps
                    SET gate_span_s = @gateSpanS
                    WHERE id = @id AND checksum_md5 = @checksumMd5 AND gate_span_s IS NULL
                    """,
                    new { id = row.BeatmapId, gateSpanS = diff.GateSpanS, checksumMd5 = row.ChecksumMd5 });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Gate span backfill failed for beatmap {BeatmapId} ({Filename}); will retry next startup.", row.BeatmapId, row.Filename);
            }
        }

        logger.LogInformation("Gate span backfill: {Measured}/{Missing} beatmaps measured.", measured, missing.Count);

        return measured;
    }
}
