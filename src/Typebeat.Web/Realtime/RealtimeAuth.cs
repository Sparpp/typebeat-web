using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Typebeat.Web.Auth;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Realtime;

/// <summary>
/// Authentication for the realtime hubs under <see cref="PathPrefix"/>. A hub connection signs in
/// with the same bearer token every wire endpoint takes, from the <c>Authorization</c> header (what
/// the game's SignalR client sends: <c>HubClientConnector</c> sets an AccessTokenProvider, which the
/// .NET client puts in the header of the negotiate request and of the WebSocket upgrade) or, failing
/// a header, from the <c>access_token</c> query parameter (what a SignalR client sends where it
/// cannot set headers). Both go through the rules of <see cref="AuthExtensions.ResolveBearerAsync"/>,
/// restricted players included, who resolve to nobody. Anything that resolves to nobody is answered
/// 401 before it reaches a hub, so no hub method ever runs unauthenticated. An account whose email
/// is not verified yet is refused as every signed-in API route refuses it
/// (<see cref="Endpoints.SessionVerificationEndpoints.Required"/>); the game retries its hubs once it
/// is verified.
///
/// <para>A resolved user becomes the request's <see cref="ClaimsPrincipal"/>: its id is the
/// <see cref="ClaimTypes.NameIdentifier"/>, which is SignalR's default user identifier (so
/// <c>Clients.User(id)</c> reaches that player), and its username the <see cref="ClaimTypes.Name"/>.</para>
/// </summary>
public static class RealtimeAuth
{
    public const string PathPrefix = "/signalr";

    public const string AccessTokenQuery = "access_token";

    /// <summary>Runs after <see cref="AuthExtensions.UseBearerResolution"/> and before the rate limiter.</summary>
    public static IApplicationBuilder UseRealtimeAuth(this IApplicationBuilder app)
        => app.Use(async (ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments(PathPrefix))
            {
                await next(ctx);
                return;
            }

            var user = await ResolveAsync(ctx);

            if (user is null)
            {
                await WireJson.Error(StatusCodes.Status401Unauthorized, "authentication failed").ExecuteAsync(ctx);
                return;
            }

            if (!user.Verified)
            {
                await Endpoints.SessionVerificationEndpoints.Required().ExecuteAsync(ctx);
                return;
            }

            ctx.User = PrincipalFor(user);
            await next(ctx);
        });

    /// <summary>The header when there is one (a bad header is not rescued by a query token), else the query.</summary>
    public static async Task<AuthedUser?> ResolveAsync(HttpContext ctx)
    {
        if (ctx.Request.Headers.ContainsKey("Authorization"))
            return await ctx.ResolveBearerAsync();

        string token = ctx.Request.Query[AccessTokenQuery].ToString();

        return token.Length == 0 ? null : await ctx.ResolveBearerTokenAsync(token);
    }

    public static ClaimsPrincipal PrincipalFor(AuthedUser user)
        => new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Name, user.Username),
        ], authenticationType: "typebeat-bearer"));

    /// <summary>
    /// The connection's user id, as the game's <c>int</c> user ids. Every hub connection has one,
    /// because <see cref="UseRealtimeAuth"/> refuses the rest before the hub sees them.
    /// </summary>
    public static int GetUserId(this HubCallerContext context)
        => int.Parse(context.UserIdentifier ?? throw new InvalidOperationException("Hub connection without a user."), CultureInfo.InvariantCulture);

    public static string GetUsername(this HubCallerContext context)
        => context.User?.FindFirst(ClaimTypes.Name)?.Value ?? string.Empty;
}
