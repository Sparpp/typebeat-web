using System.Text.Json;
using Dapper;
using Typebeat.Web.Data;

namespace Typebeat.Web.Realtime.Metadata;

/// <summary>
/// One presence sample: distinct users online and shown to others, distinct users with any metadata
/// connection, and the online ones by activity kind (a kind nobody is in is absent).
/// </summary>
public sealed record PresenceSnapshot(int Online, int Connected, IReadOnlyDictionary<string, int> OnlineByActivity)
{
    /// <summary>The kind an activity is counted under. No activity is <c>idle</c>.</summary>
    public static string KindOf(UserActivity? activity) => activity switch
    {
        null => "idle",
        UserActivity.ChoosingBeatmap => "choosing_beatmap",
        UserActivity.InSoloGame => "playing",
        UserActivity.InMultiplayerGame => "playing_multiplayer",
        UserActivity.SpectatingMultiplayerGame => "spectating_multiplayer",
        UserActivity.InPlaylistGame => "playing_playlist",
        UserActivity.PlayingDailyChallenge => "playing_daily_challenge",
        UserActivity.SpectatingUser => "spectating",
        UserActivity.WatchingReplay => "watching_replay",
        UserActivity.SearchingForLobby => "searching_for_lobby",
        UserActivity.InLobby => "in_lobby",
        UserActivity.TestingBeatmap => "testing",
        UserActivity.ModdingBeatmap => "modding",
        UserActivity.ReviewingBeatmap => "reviewing",
        UserActivity.EditingBeatmap => "editing",
        UserActivity.InDailyChallengeLobby => "daily_challenge_lobby",
        _ => "other",
    };
}

/// <summary>
/// Records how many players are online, once a minute on the minute, into <c>presence_samples</c>
/// (<c>075_presence_samples.sql</c>), from <see cref="PresenceRegistry"/>. Nothing reads the table
/// yet. A failed sample is logged and the next minute tries again; with no registry nothing is
/// written. Each sample is the public static <see cref="SampleOnceAsync"/>, so a test drives it
/// directly.
/// </summary>
public sealed class PresenceSampler(Db db, IServiceProvider services, ILogger<PresenceSampler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var registry = services.GetService<PresenceRegistry>();

        if (registry == null)
        {
            logger.LogInformation("Presence samples: no presence registry, not sampling.");
            return;
        }

        try
        {
            DateTimeOffset last = DateTimeOffset.MinValue;

            while (true)
            {
                var at = NextMinute(DateTimeOffset.UtcNow);

                // A timer that fires a little early must not take the same minute twice.
                if (at <= last)
                    at = last.AddMinutes(1);

                var wait = at - DateTimeOffset.UtcNow;

                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, stoppingToken);

                last = at;

                try
                {
                    await SampleOnceAsync(db, registry, at, stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "Presence samples: sample for {At} failed.", at);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>The first whole UTC minute after <paramref name="now"/>.</summary>
    public static DateTimeOffset NextMinute(DateTimeOffset now)
    {
        long ticks = now.UtcTicks;
        return new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMinute, TimeSpan.Zero).AddMinutes(1);
    }

    /// <summary>
    /// Takes one sample for <paramref name="sampledAt"/> and writes it. The registry's gate is released
    /// before the database is opened. A row already there for the same instant (another instance during
    /// a deploy) is kept. Returns the sample, or null when there is no registry and nothing was written.
    /// </summary>
    public static async Task<PresenceSnapshot?> SampleOnceAsync(Db db, PresenceRegistry? registry, DateTimeOffset sampledAt, CancellationToken ct = default)
    {
        if (registry == null)
            return null;

        var snapshot = await registry.SnapshotAsync(ct);

        await using var conn = await db.OpenAsync(ct);

        await conn.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO presence_samples (sampled_at, online, connected, by_activity)
            VALUES (@sampledAt, @online, @connected, @byActivity::jsonb)
            ON CONFLICT (sampled_at) DO NOTHING
            """,
            new
            {
                sampledAt = sampledAt.ToUniversalTime(),
                online = snapshot.Online,
                connected = snapshot.Connected,
                byActivity = JsonSerializer.Serialize(snapshot.OnlineByActivity),
            },
            cancellationToken: ct));

        return snapshot;
    }
}
