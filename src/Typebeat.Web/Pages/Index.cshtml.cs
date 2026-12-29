using Dapper;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Caching.Memory;
using Typebeat.Web.Caching;
using Typebeat.Web.Data;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Pages;

/// <summary>
/// Landing page: hero (slogan, live stats line, download/sign-up CTAs) plus a "newest maps" strip
/// (ranked and unranked sets only: a set still awaiting review is browsable but not front-page
/// material, owner's call 2026-10-02, and a WIP one, still being worked on, is not either; the
/// stats line still counts both as available)
/// of up to 8 published sets rendered with the shared card partial, by the day they were first ranked,
/// loved or published as unranked (100_ranked_date.sql), so a map that waited for its review comes up on its day. The download button links to
/// the /download page, which picks the platform; it only shows when at least one platform's build
/// is actually stored, otherwise a signed-out visitor gets the sign-up CTA in its place.
///
/// <para>Output-cached for anonymous visitors for 60 s (backlog 366, Caching/CachePolicies.cs):
/// the stats line counts every score row, which grows with every play. A signed-in view is not cached, so
/// that count is kept for as long (<see cref="CacheEviction.ScoresTotalMemoTtl"/>).</para>
/// </summary>
[OutputCache(PolicyName = CachePolicies.Landing)]
public sealed class IndexModel(Db db, GameInstallers installers, IConfiguration config, CacheEviction eviction) : TypebeatPageModel
{
    public long Players { get; private set; }
    public long ScoresTotal { get; private set; }
    public long Maps { get; private set; }

    /// <summary>True when SOME platform's game build is configured and present; gates the hero download button.</summary>
    public bool GameDownloadAvailable { get; private set; }

    /// <summary>Set after an account-deletion redirect (?deleted=1) to show a farewell note.</summary>
    public bool AccountDeleted { get; private set; }

    public IReadOnlyList<BeatmapsetCardModel> NewestSets { get; private set; } = [];

    public async Task OnGetAsync()
    {
        AccountDeleted = HttpContext.Request.Query.ContainsKey("deleted");

        GameDownloadAvailable = await AnyGameDownloadAvailableAsync(config, installers.ExistsAsync, HttpContext.RequestAborted);

        await using var conn = await db.OpenAsync(HttpContext.RequestAborted);

        // Restricted mappers' sets are invisible site-wide (mirroring their 404ing profiles), so they don't count either. Players are everyone who
        // ever registered: a deleted account keeps its row, so it still counts (Ops/InactiveAccounts.cs).
        (Players, Maps) = await conn.QuerySingleAsync<(long, long)>(
            $"""
            SELECT (SELECT count(*) FROM users)                                          AS players,
                   (SELECT count(*)
                    FROM beatmapsets s
                    JOIN users u ON u.id = s.owner_id
                    WHERE s.status IN {Endpoints.BeatmapsetEndpoints.PublishedSql} AND NOT u.restricted)        AS maps
            """);

        ScoresTotal = await eviction.Memo.GetOrCreateAsync(eviction.ScoresTotalKey, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheEviction.ScoresTotalMemoTtl;
            return conn.ExecuteScalarAsync<long>("SELECT count(*) FROM scores");
        });

        NewestSets = (await conn.QueryAsync<BeatmapsetCardModel>(
            BeatmapsetCardSql.Page(BeatmapsetCardSql.Select,
                "WHERE s.status IN ('unranked', 'ranked', 'loved') AND (NOT u.restricted OR s.owner_id = @viewerId)",
                "ORDER BY s.released_at DESC, s.id DESC", 8),
            new { viewerId = CurrentUser?.Id ?? 0 })).ToList();
    }

    /// <summary>
    /// True as soon as ANY platform's build is both configured and stored. The hero CTA just sends
    /// the visitor to /download, which does the per-platform work, so asking about Windows alone
    /// hid the front-page entry point whenever only a Linux or macOS build was published.
    ///
    /// Deliberately not <see cref="DownloadModel"/>'s resolver: that one opens each object to get a
    /// byte length for its size caption, and the hero has no size to show. Existence is the cheaper
    /// question, and the loop stops at the first platform that answers yes rather than probing all
    /// three on every request. An unset key is skipped, never treated as an answer.
    ///
    /// Public and static purely so it can be pinned without booting a second test host.
    /// </summary>
    public static Task<bool> AnyGameDownloadAvailableAsync(IConfiguration config, IFileStore store, CancellationToken ct = default)
        => AnyGameDownloadAvailableAsync(config, (fileName, token) => store.ObjectExistsAsync(StoreKeys.Download(fileName), token), ct);

    /// <summary>
    /// The same loop over any existence check: the page passes <see cref="GameInstallers.ExistsAsync"/>,
    /// which is the local store when the public bucket is off and the bucket (cached) then the
    /// local store when it is on (backlog 364).
    /// </summary>
    public static async Task<bool> AnyGameDownloadAvailableAsync(
        IConfiguration config, Func<string, CancellationToken, Task<bool>> installerExists, CancellationToken ct = default)
    {
        foreach (string configKey in GameDownloadKeys.All)
        {
            string? fileName = config[configKey];

            if (!string.IsNullOrEmpty(fileName) && await installerExists(fileName, ct))
                return true;
        }

        return false;
    }
}
