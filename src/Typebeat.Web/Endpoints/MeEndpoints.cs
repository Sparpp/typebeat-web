using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Email;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// GET /api/v2/me/ and /api/v2/me/{ruleset}: the logged-in user fetch APIAccess issues at the
/// end of its connect sequence (GetMeRequest, Target "me/{ruleset?.ShortName}"). The ruleset
/// segment is ignored: there is only one ruleset. Returns the APIMe payload built by UserWire.
///
/// <para>The statistics block is the REAL one (<see cref="UserStatisticsWire"/>), the same object
/// the profile fetch serves, not the zeroed placeholder this used to send. The response lands in
/// the client's <c>api.LocalUser</c> and stays there for the session, so anything reading an
/// APIUser for the local player (UserPanel's rank text, for one) would otherwise print a
/// permanent "0 pp / unranked" that nothing ever corrects.</para>
///
/// <para>An account whose email is not verified yet is served too (osu-web leaves /me open to an
/// unverified session), with <c>session_verification_method</c> set, which puts the client on its
/// code form; see <see cref="SessionVerificationEndpoints"/>. An account that has to link a Discord
/// account first carries <c>discord_required</c> (<see cref="DiscordRequirement"/>).</para>
/// </summary>
public static class MeEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // GetMeRequest with a null ruleset targets "me/" (trailing slash); with a ruleset it
        // targets "me/typebeat". Both resolve to the same authed user.
        app.MapGet("/api/v2/me/", Handle).RequireBearer(allowUnverified: true);
        app.MapGet("/api/v2/me/{ruleset}", Handle).RequireBearer(allowUnverified: true);
    }

    private static async Task<IResult> Handle(HttpContext ctx, Db db, EmailCodeService codes, IEmailSender email, DiscordRequirement discord, ILoggerFactory loggers)
    {
        var user = ctx.AuthedUser();

        if (!user.Verified)
            await SessionVerificationEndpoints.EnsureCodeSentAsync(ctx, user, db, codes, email, loggers.CreateLogger(typeof(MeEndpoints)));

        // The game client fetches /me at every connect, which makes it the natural "last seen
        // in game" signal, same throttled touch the website's cookie auth applies.
        await LastVisit.TouchAsync(db, user.Id, ctx.RequestAborted);

        await using var conn = await db.OpenAsync(ctx.RequestAborted);
        var ranking = await UserStatisticsWire.ForUserAsync(conn, user.Id, DateTimeOffset.UtcNow, ctx.RequestAborted);

        return WireJson.Ok(UserWire.Me(user, ctx.Request.Scheme, ctx.Request.Host.Value ?? string.Empty, ranking,
            user.Verified ? null : SessionVerificationEndpoints.Method, discord.Blocks(user)));
    }
}
