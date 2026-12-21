using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Typebeat.Web.Data;

namespace Typebeat.Web.Auth;

/// <summary>
/// Records where signed-in accounts are used from (migrations 060 and 078): the client address, the
/// client instance (a game install's x-client-instance header, or a website cookie), the computer's
/// id (the game's x-client-device header) and the user agent, one row per (account, address,
/// instance, device) up to <see cref="MaxRowsPerUser"/> of them. Only resolved users are recorded,
/// never anonymous traffic, and a key already written in the last <see cref="RefreshInterval"/>
/// costs nothing.
///
/// <para>
/// This only records. Nothing here compares accounts or acts on what it writes.
/// </para>
///
/// <para>
/// Rows of unrestricted accounts are dropped once unused for <see cref="Retention"/>; a restricted
/// account's rows are kept while the restriction stands.
/// </para>
/// </summary>
public static partial class SignInHistory
{
    /// <summary>The header a game install sends its instance id in.</summary>
    public const string InstanceHeader = "x-client-instance";

    /// <summary>
    /// The header the game sends its computer's id in: a one-way code that stays the same when the
    /// game is reinstalled. Described in the privacy policy (Pages/Legal/Privacy.cshtml).
    /// </summary>
    public const string DeviceHeader = "x-client-device";

    /// <summary>The website's instance cookie, set on signed-in browsers that have none.</summary>
    public const string InstanceCookie = "typebeat_ci";

    /// <summary>How long a written key is left alone before it is refreshed again.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);

    /// <summary>How long an unrestricted account's unused row is kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    private static readonly TimeSpan prune_interval = TimeSpan.FromHours(6);

    private const int max_user_agent = 256;

    /// <summary>
    /// How many places an account has on record in full. The instance and the device are headers the
    /// caller writes, so without a ceiling any request could add a row. Past it a new place is kept
    /// by its network alone (<see cref="AuthExtensions.GetRateLimitIp"/>), one row each. A phone or a
    /// home line that keeps changing address adds a few places a day, so an ordinary account stays
    /// under it for the whole <see cref="Retention"/>.
    /// </summary>
    public const int MaxRowsPerUser = 2000;

    private static readonly ConcurrentDictionary<(long UserId, string Ip, string Instance, string Device), DateTime> recently_written = new();

    private static DateTime lastPrune = DateTime.MinValue;

    [GeneratedRegex("^[A-Za-z0-9-]{16,64}$")]
    private static partial Regex instancePattern();

    /// <summary>Whether <paramref name="value"/> is a well-formed instance or device id (anything else is ignored).</summary>
    public static bool IsValidInstance(string? value) => !string.IsNullOrEmpty(value) && instancePattern().IsMatch(value);

    /// <summary>
    /// The middleware. Runs after the session and bearer resolution so it sees the user, and before
    /// the handler, so the instance cookie can still be set. A failure here never fails the request.
    /// </summary>
    public static IApplicationBuilder UseSignInHistory(this IApplicationBuilder app)
        => app.Use(async (ctx, next) =>
        {
            var user = ctx.SessionUser() ?? ctx.ResolvedBearer();

            if (user is { Restricted: false })
            {
                try
                {
                    await RecordAsync(ctx, user.Id);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    ctx.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(SignInHistory))
                       .LogDebug(e, "Sign-in history write failed for user {UserId}.", user.Id);
                }
            }

            await next(ctx);
        });

    /// <summary>Records <paramref name="userId"/> against this request's address, instance and device.</summary>
    public static async Task RecordAsync(HttpContext ctx, long userId)
    {
        string ip = ctx.GetClientIp();

        if (ip == AuthExtensions.UnknownClientIp)
            return;

        var place = (userId, ip, instanceOf(ctx), deviceOf(ctx));
        var now = DateTime.UtcNow;

        if (!due(place, now))
            return;

        string userAgent = ctx.Request.Headers.UserAgent.ToString();
        if (userAgent.Length > max_user_agent)
            userAgent = userAgent[..max_user_agent];

        var db = ctx.RequestServices.GetRequiredService<Db>();
        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        if (!await writeAsync(conn, place, userAgent, MaxRowsPerUser))
        {
            // At the ceiling: not on record, so not remembered as written either.
            recently_written.TryRemove(place, out _);

            var network = (userId, ctx.GetRateLimitIp(), string.Empty, string.Empty);

            if (due(network, now))
                await writeAsync(conn, network, userAgent, int.MaxValue);
        }

        if (now - lastPrune > prune_interval)
        {
            lastPrune = now;
            await conn.ExecuteAsync(
                """
                DELETE FROM sign_ins s USING users u
                WHERE u.id = s.user_id AND NOT u.restricted AND s.last_seen < now() - @retention
                """,
                new { retention = Retention });
            pruneMemo(now);
        }
    }

    /// <summary>Whether <paramref name="place"/> has not been written lately; if so it counts as written from here.</summary>
    private static bool due((long UserId, string Ip, string Instance, string Device) place, DateTime now)
    {
        if (recently_written.TryGetValue(place, out var last) && now - last < RefreshInterval)
            return false;

        recently_written[place] = now;
        return true;
    }

    /// <summary>
    /// Adds or refreshes one row; false when it would be a new one and the account already has
    /// <paramref name="ceiling"/> of them.
    /// </summary>
    private static async Task<bool> writeAsync(NpgsqlConnection conn, (long UserId, string Ip, string Instance, string Device) place, string userAgent, int ceiling)
        => await conn.ExecuteAsync(
            """
            INSERT INTO sign_ins (user_id, ip, instance, device, user_agent)
            SELECT @userId, @ip, @instance, @device, @userAgent
            WHERE (SELECT count(*) FROM sign_ins WHERE user_id = @userId) < @ceiling
               OR EXISTS (SELECT 1 FROM sign_ins WHERE user_id = @userId AND ip = @ip AND instance = @instance AND device = @device)
            ON CONFLICT (user_id, ip, instance, device) DO UPDATE
                SET last_seen = now(), hits = sign_ins.hits + 1, user_agent = EXCLUDED.user_agent
            """,
            new { userId = place.UserId, ip = place.Ip, instance = place.Instance, device = place.Device, userAgent, ceiling }) > 0;

    /// <summary>
    /// The request's instance: the game's header, else the website cookie. A signed-in website
    /// session with no cookie is given one here (a signed-in response is private and never cached,
    /// so the Set-Cookie cannot leak into a shared cache entry).
    /// </summary>
    private static string instanceOf(HttpContext ctx)
    {
        string header = ctx.Request.Headers[InstanceHeader].ToString();

        if (IsValidInstance(header))
            return header;

        if (ctx.Request.Cookies.TryGetValue(InstanceCookie, out string? cookie) && IsValidInstance(cookie))
            return cookie!;

        if (ctx.SessionUser() is null)
            return string.Empty;

        string issued = Guid.NewGuid().ToString("N");
        ctx.Response.Cookies.Append(InstanceCookie, issued, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = TimeSpan.FromDays(730),
        });
        return issued;
    }

    /// <summary>The request's device id, or '' for a browser or a game that sent none.</summary>
    private static string deviceOf(HttpContext ctx)
    {
        string header = ctx.Request.Headers[DeviceHeader].ToString();
        return IsValidInstance(header) ? header : string.Empty;
    }

    private static void pruneMemo(DateTime now)
    {
        foreach (var entry in recently_written)
        {
            if (now - entry.Value >= RefreshInterval)
                recently_written.TryRemove(entry.Key, out _);
        }
    }
}
