using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;
using Typebeat.Web.Data;

namespace Typebeat.Web.Auth;

public sealed record TokenPair(string AccessToken, string RefreshToken, long ExpiresInSeconds);

/// <summary>What the game on /play is signed in with (<see cref="TokenService.ForSessionAsync"/>).</summary>
public sealed record SessionToken(string AccessToken, long ExpiresInSeconds);

/// <param name="Verified">Whether the account's email is verified (<c>users.verified_at</c> set).</param>
/// <param name="DiscordSatisfied">Whether it has a linked Discord or Google account or is exempt (<see cref="DiscordRequirement"/>).</param>
/// <param name="WebClient">Whether this is the game on /play: its token was issued from a website session.</param>
public sealed record AuthedUser(long Id, string Username, string CountryCode, bool IsAdmin, bool Restricted, bool MapReviewer = false,
    string? AvatarKey = null, bool PreferOriginalMetadata = false, bool CountryChosen = false, bool Verified = true,
    bool DiscordSatisfied = true, bool WebClient = false)
{
    /// <summary>Whether this user can promote pending sets to ranked (and back) on the website.</summary>
    public bool CanReviewMaps => IsAdmin || MapReviewer;
}

/// <summary>
/// Opaque bearer tokens: 32 random bytes, base64url on the wire, SHA-256 hashed at rest.
///
/// Refresh contract (the client logs the user out on ANY non-5xx auth failure, so this must
/// never reject a token a live client can legitimately hold):
///  - access tokens live 24h (client treats expires_in &lt;= 30 as already invalid);
///  - refresh tokens live 30 days and ROTATE on use;
///  - the PREVIOUS refresh token stays valid for a 60s grace window after rotation, so a
///    client retry racing a successful rotation still succeeds;
///  - after that it stays valid only while no pair it gave has been used: the answer that carried
///    them may never have arrived, and then the client still holds nothing else.
/// </summary>
public sealed class TokenService(Db db)
{
    public const long ACCESS_LIFETIME_SECONDS = 86_400;
    public const int REFRESH_LIFETIME_DAYS = 30;
    public const int ROTATION_GRACE_SECONDS = 60;

    /// <summary>
    /// How much life a /play token must have left for <see cref="ForSessionAsync"/> to keep it. Well
    /// above the 30 seconds under which the game counts a token as spent and asks for another.
    /// </summary>
    public const long SESSION_TOKEN_MARGIN_SECONDS = 3_600;

    /// <summary>
    /// Mints a fresh access/refresh pair. <paramref name="accessLifetimeSeconds"/> defaults to the
    /// standard 24h; the website passes a longer value for a "remember me" session (the cookie life
    /// tracks <see cref="TokenPair.ExpiresInSeconds"/>, so a 30-day token yields a 30-day cookie).
    /// The token itself is unchanged, still 32 random bytes hashed at rest, only its expiry moves.
    /// <paramref name="webSession"/> is true only where a website sign-in has just been proven (the
    /// emailed code, a password reset's code, Google): the session cookie resolves no other token.
    /// </summary>
    public async Task<TokenPair> IssueAsync(long userId, long accessLifetimeSeconds = ACCESS_LIFETIME_SECONDS, bool webSession = false)
    {
        await using var conn = await db.OpenAsync();
        return await issueAsync(conn, transaction: null, userId, accessLifetimeSeconds, webSession, replaces: null);
    }

    /// <param name="replaces">The token whose refresh token this pair is given for, or null at a sign-in.</param>
    private static async Task<TokenPair> issueAsync(
        NpgsqlConnection conn, NpgsqlTransaction? transaction, long userId, long accessLifetimeSeconds, bool webSession, long? replaces)
    {
        (string access, byte[] accessHash) = newToken();
        (string refresh, byte[] refreshHash) = newToken();

        await conn.ExecuteAsync(
            """
            INSERT INTO oauth_tokens (user_id, access_hash, refresh_hash, access_expires_at, refresh_expires_at, web_session, replaces)
            VALUES (@userId, @accessHash, @refreshHash,
                    now() + make_interval(secs => @accessLifetime),
                    now() + make_interval(days => @refreshDays), @webSession, @replaces)
            """,
            new { userId, accessHash, refreshHash, accessLifetime = (double)accessLifetimeSeconds, refreshDays = REFRESH_LIFETIME_DAYS, webSession, replaces },
            transaction);

        return new TokenPair(access, refresh, accessLifetimeSeconds);
    }

    /// <summary>
    /// Exchanges a refresh token for a fresh pair, or returns null if it is unknown, expired,
    /// or revoked. Each exchange INSERTS a new token row; previously issued access tokens
    /// live out their natural expiry, so a rotation can never log out a live client. The used
    /// refresh token is marked consumed on first use but remains exchangeable within a short
    /// grace window (each use minting an independent pair), so a client retry racing a
    /// successful rotation also never gets logged out. It also remains exchangeable until a pair it
    /// gave is used for the first time (<see cref="ResolveAsync"/>, or a refresh in turn), so an
    /// answer that got lost costs nobody the sign-in. Using it up and giving the new pair happen
    /// together or not at all. With <paramref name="needsDiscord"/>, an account
    /// without a linked Discord account (<see cref="DiscordRequirement"/>) gets null too.
    /// </summary>
    public async Task<TokenPair?> RefreshAsync(string refreshToken, bool needsDiscord = false)
    {
        byte[] hash = Hash(refreshToken);

        await using var conn = await db.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();

        // Single statement: consume-or-reuse. Sets consumed_at on first use; matches again only
        // while inside the grace window or while no pair it gave has been used.
        var used = await conn.QuerySingleOrDefaultAsync<UsedToken>(
            $"""
            UPDATE oauth_tokens
            SET consumed_at = COALESCE(consumed_at, now())
            WHERE refresh_hash = @hash
              AND revoked_at IS NULL
              AND refresh_expires_at > now()
              AND (consumed_at IS NULL OR consumed_at > now() - make_interval(secs => @grace)
                   OR EXISTS (SELECT 1 FROM oauth_tokens given WHERE given.replaces = oauth_tokens.id AND given.revoked_at IS NULL))
              AND (NOT @needsDiscord OR EXISTS (SELECT 1 FROM users u WHERE u.id = oauth_tokens.user_id AND {DiscordRequirement.SATISFIED_SQL}))
            RETURNING id, user_id AS userId, replaces, consumed_at = now() AS firstUse
            """,
            new { hash, grace = (double)ROTATION_GRACE_SECONDS, needsDiscord }, transaction);

        if (used is null)
            return null;

        await markArrivedAsync(conn, used.Replaces, transaction);

        // A reuse in the grace window when an earlier pair is in use already: this one says nothing about the refresh token.
        bool waiting = used.FirstUse
                       || await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM oauth_tokens WHERE replaces = @Id)", new { used.Id }, transaction);

        var pair = await issueAsync(conn, transaction, used.UserId, ACCESS_LIFETIME_SECONDS, webSession: false, replaces: waiting ? used.Id : null);
        await transaction.CommitAsync();
        return pair;
    }

    private sealed record UsedToken(long Id, long UserId, long? Replaces, bool FirstUse);

    /// <summary>A pair given for the refresh token of <paramref name="replaced"/> was used, so that token is not needed again.</summary>
    private static async Task markArrivedAsync(NpgsqlConnection conn, long? replaced, NpgsqlTransaction? transaction = null)
    {
        if (replaced is not null)
            await conn.ExecuteAsync("UPDATE oauth_tokens SET replaces = NULL WHERE replaces = @replaced", new { replaced }, transaction);
    }

    /// <summary>
    /// The access token the game on /play signs in with, for whoever <paramref name="sessionToken"/>
    /// (the website's cookie) signs in: <paramref name="current"/>, the one the game already has, when
    /// it came from this same session and has a while left, else a new one. Null when the session is
    /// over. The token ends when the session is signed out (<see cref="RevokeByAccessTokenAsync"/>),
    /// not when it merely expires, so a play in progress is never cut off. There is no refresh token
    /// to hand out: the page asks here again instead.
    /// </summary>
    public async Task<SessionToken?> ForSessionAsync(string sessionToken, string? current)
    {
        byte[] sessionHash = Hash(sessionToken);

        await using var conn = await db.OpenAsync();

        if (!string.IsNullOrEmpty(current))
        {
            long? remaining = await conn.ExecuteScalarAsync<long?>(
                """
                SELECT floor(extract(epoch FROM t.access_expires_at - now()))::bigint
                FROM oauth_tokens t
                JOIN oauth_tokens s ON s.id = t.session_id
                WHERE t.access_hash = @currentHash
                  AND t.revoked_at IS NULL
                  AND t.access_expires_at > now() + make_interval(secs => @margin)
                  AND s.access_hash = @sessionHash
                  AND s.revoked_at IS NULL
                  AND s.access_expires_at > now()
                """,
                new { currentHash = Hash(current), sessionHash, margin = (double)SESSION_TOKEN_MARGIN_SECONDS });

            if (remaining is long seconds)
                return new SessionToken(current, seconds);
        }

        (string access, byte[] accessHash) = newToken();
        // The column is NOT NULL and unique, so the unused half is a random hash that expires at once.
        (_, byte[] refreshHash) = newToken();

        int issued = await conn.ExecuteAsync(
            """
            INSERT INTO oauth_tokens (user_id, access_hash, refresh_hash, access_expires_at, refresh_expires_at, session_id)
            SELECT s.user_id, @accessHash, @refreshHash, now() + make_interval(secs => @lifetime), now(), s.id
            FROM oauth_tokens s
            WHERE s.access_hash = @sessionHash
              AND s.web_session
              AND s.revoked_at IS NULL
              AND s.access_expires_at > now()
            """,
            new { accessHash, refreshHash, lifetime = (double)ACCESS_LIFETIME_SECONDS, sessionHash });

        return issued == 1 ? new SessionToken(access, ACCESS_LIFETIME_SECONDS) : null;
    }

    /// <summary>
    /// Resolves a bearer access token to its (non-restricted) user, or null. With
    /// <paramref name="webSessionOnly"/>, only a token a website sign-in minted (the session cookie).
    /// </summary>
    public async Task<AuthedUser?> ResolveAsync(string accessToken, bool webSessionOnly = false)
    {
        byte[] hash = Hash(accessToken);

        await using var conn = await db.OpenAsync();

        var (user, replaces) = (await conn.QueryAsync<AuthedUser, long?, (AuthedUser?, long?)>(
            $"""
            SELECT u.id, u.username, u.country_code AS countryCode, u.is_admin AS isAdmin, u.restricted,
                   u.map_reviewer AS mapReviewer, u.avatar_key AS avatarKey,
                   u.prefer_original_metadata AS preferOriginalMetadata,
                   u.country_chosen AS countryChosen, u.verified_at IS NOT NULL AS verified,
                   {DiscordRequirement.SATISFIED_SQL} AS discordSatisfied,
                   t.session_id IS NOT NULL AS webClient,
                   t.replaces
            FROM oauth_tokens t
            JOIN users u ON u.id = t.user_id
            WHERE t.access_hash = @hash
              AND t.revoked_at IS NULL
              AND t.access_expires_at > now()
              AND (t.web_session OR NOT @webSessionOnly)
              AND u.deleted_at IS NULL
            """,
            (found, replaced) => (found, replaced),
            new { hash, webSessionOnly }, splitOn: "replaces")).SingleOrDefault();

        await markArrivedAsync(conn, replaces);
        return user;
    }

    /// <summary>
    /// Revokes the token row holding this access token (website logout) and the /play tokens issued
    /// from it. A no-op for unknown tokens; never touches the user's other sessions.
    /// </summary>
    public async Task RevokeByAccessTokenAsync(string accessToken)
    {
        byte[] hash = Hash(accessToken);

        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync(
            """
            UPDATE oauth_tokens SET revoked_at = now()
            WHERE revoked_at IS NULL
              AND (access_hash = @hash OR session_id = (SELECT id FROM oauth_tokens WHERE access_hash = @hash))
            """,
            new { hash });
    }

    public async Task RevokeAllForUserAsync(long userId)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("UPDATE oauth_tokens SET revoked_at = now() WHERE user_id = @userId AND revoked_at IS NULL", new { userId });
    }

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static (string token, byte[] hash) newToken()
    {
        Span<byte> raw = stackalloc byte[32];
        RandomNumberGenerator.Fill(raw);

        string token = Convert.ToBase64String(raw).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return (token, Hash(token));
    }
}
