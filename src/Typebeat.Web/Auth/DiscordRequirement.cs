using Dapper;
using Npgsql;

namespace Typebeat.Web.Auth;

/// <summary>
/// The rule that an account needs a linked Discord account to rank scores, upload maps, comment, chat,
/// play multiplayer, and submit or answer map reviews, and to sign in to the game at all (<see cref="Endpoints.OAuthEndpoints"/>). On
/// with <c>TYPEBEAT_REQUIRE_DISCORD=on</c>; off when unset, and while Discord linking itself is not
/// configured, since nobody could then meet it. Signing in to the website, browsing and downloading
/// never ask for it. An account with a linked Google account counts as linked, and so does one exempted by
/// hand (<c>users.discord_exempt</c>). Uploading maps and profile pictures, and submitting or answering map reviews,
/// is stricter: there Google does not count (<see cref="BlocksUploadsAsync"/>).
///
/// <para>A play that would have ranked is not refused: it is stored unranked and held, see
/// <see cref="Scoring.HeldScores"/>. The first start with it on signs every game out once, see
/// <see cref="GameSignOut"/>.</para>
/// </summary>
public sealed record DiscordRequirement(bool Required)
{
    /// <summary>What an account without a linked Discord is told on the website and by every refusal but the game's sign-in.</summary>
    public const string MESSAGE = "Link your Discord account to access all features";

    /// <summary>
    /// What the game's sign-in and sign-up forms show for an account without a linked Discord, and what
    /// uploading a map or a profile picture answers one.
    /// </summary>
    public const string SIGN_IN_MESSAGE = "You must link your account to Discord on the website in settings!";

    /// <summary>
    /// Whether a <c>users</c> row aliased <c>u</c> has a linked Discord or Google account or is exempt. The one
    /// definition, embedded by every query that asks.
    /// </summary>
    public const string SATISFIED_SQL =
        "(u.discord_exempt OR EXISTS (SELECT 1 FROM user_external_logins dl WHERE dl.user_id = u.id AND dl.provider IN ('discord', 'google')))";

    public static DiscordRequirement FromConfiguration(IConfiguration config, DiscordOAuthOptions discord)
        => new(discord.Enabled && config["TYPEBEAT_REQUIRE_DISCORD"]?.Trim().ToLowerInvariant() is ("on" or "true" or "1"));

    /// <summary>Whether this account has to link a Discord account first.</summary>
    public bool Blocks(AuthedUser user) => Required && !user.DiscordSatisfied;

    /// <summary>Whether this account has to link a Discord account, a Google one not counting, before it uploads maps or profile pictures.</summary>
    public async Task<bool> BlocksUploadsAsync(NpgsqlConnection conn, long userId)
        => Required && !await HasDiscordAsync(conn, userId);

    /// <summary>Whether this account has a linked Discord account, a Google one not counting, or is exempt.</summary>
    public static Task<bool> HasDiscordAsync(NpgsqlConnection conn, long userId)
        => conn.ExecuteScalarAsync<bool>(
            """
            SELECT u.discord_exempt OR EXISTS (SELECT 1 FROM user_external_logins dl WHERE dl.user_id = u.id AND dl.provider = 'discord')
            FROM users u WHERE u.id = @userId
            """,
            new { userId });
}
