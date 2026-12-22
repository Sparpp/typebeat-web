using Microsoft.AspNetCore.Antiforgery;
using Newtonsoft.Json;
using Typebeat.Web.Auth;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// The website's sign-in for the game on /play (src/Typebeat.Play): whoever is signed in on the site
/// is signed in there, and signing out in either place signs out of both. The page (session.js) asks
/// when it opens, when the player comes back to its tab and when the game needs another token. It
/// authenticates with the session cookie and an antiforgery header, like the other /play routes.
/// </summary>
public static class PlaySessionEndpoints
{
    public const string Path = "/play/session";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost(Path, SyncAsync).RequireRateLimiting(RateLimits.PlaySession);
        app.MapDelete(Path, SignOutAsync).RequireRateLimiting(RateLimits.PlaySession);
    }

    private sealed class SyncRequest
    {
        /// <summary>The token the game is signed in with now, if any.</summary>
        [JsonProperty("token")]
        public string? Token { get; set; }
    }

    // ---------------------------------------------------------------------------------------------
    // POST /play/session: what the game should be signed in with. Body: { "token": <string?> }, the
    // one it has. Response: { "access_token", "expires_in", "user_id", "username", "error" }, the same
    // token while it is still good, all null when nobody is signed in on the site. An account the game
    // may not sign in to (DiscordRequirement) gets the error and no token.
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> SyncAsync(HttpContext ctx, TokenService tokens, DiscordRequirement discord, IAntiforgery antiforgery)
    {
        if (!await antiforgery.IsRequestValidAsync(ctx))
            return WireJson.Error(StatusCodes.Status400BadRequest, "invalid antiforgery token");

        var user = ctx.SessionUser();
        string? session = ctx.Request.Cookies[SessionCookieAuth.CookieName];
        SessionToken? token = null;
        string? error = user is not null && discord.Blocks(user) ? DiscordRequirement.SIGN_IN_MESSAGE : null;

        if (user is not null && session is not null && error is null)
        {
            SyncRequest? request;

            try
            {
                using var reader = new StreamReader(ctx.Request.Body);
                request = JsonConvert.DeserializeObject<SyncRequest>(await reader.ReadToEndAsync(ctx.RequestAborted));
            }
            catch (JsonException)
            {
                return WireJson.Error(StatusCodes.Status400BadRequest, "invalid request body");
            }

            token = await tokens.ForSessionAsync(session, request?.Token);
        }

        return WireJson.Ok(new
        {
            access_token = token?.AccessToken,
            expires_in = token?.ExpiresInSeconds,
            user_id = token is null && error is null ? null : user?.Id,
            username = token is null && error is null ? null : user?.Username,
            error,
        });
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE /play/session: the game's Sign out, which signs out of the website (as POST /logout does).
    // ---------------------------------------------------------------------------------------------
    private static async Task<IResult> SignOutAsync(HttpContext ctx, TokenService tokens, IAntiforgery antiforgery)
    {
        if (!await antiforgery.IsRequestValidAsync(ctx))
            return WireJson.Error(StatusCodes.Status400BadRequest, "invalid antiforgery token");

        await SessionCookieAuth.SignOutAsync(ctx, tokens);
        return Results.NoContent();
    }
}
