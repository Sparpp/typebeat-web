using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Typebeat.Web.Auth;

/// <summary>
/// "Link Discord account" configuration: <c>TYPEBEAT_DISCORD_CLIENT_ID</c> and
/// <c>TYPEBEAT_DISCORD_CLIENT_SECRET</c>, both from a Discord application's OAuth2 page
/// (deploy/README.md). With either unset (or empty, which is how compose passes an unset key) no new
/// link can be made: the button is hidden and /auth/discord/callback 404s. Accounts already linked
/// stay shown, and can still be unlinked. <c>TYPEBEAT_DISCORD_MIN_AGE_DAYS</c> is how old a Discord
/// account has to be to be linked; unset is any age.
/// </summary>
public sealed record DiscordOAuthOptions(string? ClientId, string? ClientSecret, TimeSpan MinimumAge = default)
{
    public bool Enabled => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public static DiscordOAuthOptions FromConfiguration(IConfiguration config)
        => new(config["TYPEBEAT_DISCORD_CLIENT_ID"]?.Trim(), config["TYPEBEAT_DISCORD_CLIENT_SECRET"]?.Trim(),
            int.TryParse(config["TYPEBEAT_DISCORD_MIN_AGE_DAYS"], out int days) && days > 0 ? TimeSpan.FromDays(days) : default);
}

/// <param name="Id">The Discord account id: stable, and what identifies the account.</param>
/// <param name="Username">The Discord username at the time of linking.</param>
public sealed record DiscordIdentity(string Id, string Username);

/// <summary>
/// Proves which Discord account a signed-in user owns, so it can be shown on their profile. It is the
/// authorization-code flow with PKCE, by hand for the reasons <see cref="GoogleOidc"/> gives, and
/// only ever a LINK: Discord is not a way to sign in. Discord has no ID token, so the code is redeemed
/// for an access token, which is used for one read of /users/@me and then dropped, never stored. The
/// only scope asked for is <c>identify</c>, which leaves out the email address.
/// </summary>
public sealed class DiscordOAuth(DiscordOAuthOptions options, IHttpClientFactory httpClients, ILogger<DiscordOAuth> logger)
{
    public const string CallbackPath = "/auth/discord/callback";

    private const string authorization_endpoint = "https://discord.com/oauth2/authorize";
    private const string token_endpoint = "https://discord.com/api/v10/oauth2/token";
    private const string me_endpoint = "https://discord.com/api/v10/users/@me";

    // Discord asks every API client to name itself in this form.
    private const string user_agent = "DiscordBot (https://typebeat.sh, 1.0)";

    public bool Enabled => options.Enabled;

    public TimeSpan MinimumAge => options.MinimumAge;

    public static string RedirectUri(HttpRequest request) => $"{request.Scheme}://{request.Host}{CallbackPath}";

    /// <summary>Starts a link for <paramref name="userId"/>: sets the flow cookie and returns the Discord URL to redirect the browser to.</summary>
    public string Begin(HttpContext ctx, DiscordCookies cookies, long userId)
    {
        string state = GoogleOidc.RandomToken();
        string verifier = GoogleOidc.RandomToken();

        cookies.IssueFlow(ctx, new DiscordCookies.Flow(state, verifier, userId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

        return QueryHelpers.AddQueryString(authorization_endpoint, new Dictionary<string, string?>
        {
            ["client_id"] = options.ClientId,
            ["redirect_uri"] = RedirectUri(ctx.Request),
            ["response_type"] = "code",
            ["scope"] = "identify",
            ["state"] = state,
            ["code_challenge"] = GoogleOidc.PkceChallenge(verifier),
            ["code_challenge_method"] = "S256",
            // Always show the consent screen, which names the Discord account about to be linked and
            // offers to switch: without it a repeat link silently takes whichever one is signed in.
            ["prompt"] = "consent",
        });
    }

    /// <summary>Redeems an authorization code for the account it belongs to. Null on any failure, which is logged and never shown.</summary>
    public async Task<DiscordIdentity?> ExchangeAsync(string code, string redirectUri, string verifier, CancellationToken ct)
    {
        try
        {
            using var client = httpClients.CreateClient(nameof(DiscordOAuth));
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(user_agent);

            using var tokenResponse = await client.PostAsync(token_endpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = options.ClientId!,
                ["client_secret"] = options.ClientSecret!,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = verifier,
            }), ct);

            string tokenBody = await tokenResponse.Content.ReadAsStringAsync(ct);
            if (!tokenResponse.IsSuccessStatusCode)
            {
                // Discord's error body is {error, error_description}: no secrets, safe to log.
                logger.LogWarning("Discord token exchange failed with {Status}: {Body}", (int)tokenResponse.StatusCode, tokenBody);
                return null;
            }

            if (readString(tokenBody, "access_token") is not { } accessToken)
            {
                logger.LogWarning("Discord token response carried no access_token");
                return null;
            }

            using var me = new HttpRequestMessage(HttpMethod.Get, me_endpoint);
            me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var meResponse = await client.SendAsync(me, ct);
            if (!meResponse.IsSuccessStatusCode)
            {
                logger.LogWarning("Reading the Discord account failed with {Status}", (int)meResponse.StatusCode);
                return null;
            }

            string meBody = await meResponse.Content.ReadAsStringAsync(ct);

            // The id goes into a link, so it must be the plain number Discord documents.
            if (readString(meBody, "id") is not { } id || !ulong.TryParse(id, System.Globalization.NumberStyles.None, null, out _)
                || readString(meBody, "username") is not { Length: > 0 } username)
            {
                logger.LogWarning("Discord's account response had no usable id and username");
                return null;
            }

            return new DiscordIdentity(id, username);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Discord link failed");
            return null;
        }
    }

    private static string? readString(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
