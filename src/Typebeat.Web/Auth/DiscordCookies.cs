using Microsoft.AspNetCore.DataProtection;

namespace Typebeat.Web.Auth;

/// <summary>
/// The flow cookie the Discord link carries to Discord and back (<see cref="ProtectedCookie"/>):
/// the state, the PKCE verifier and the id of the signed-in user who pressed "Link". Set by
/// <see cref="DiscordOAuth.Begin"/>, read and cleared once by the callback.
/// </summary>
public sealed class DiscordCookies(IDataProtectionProvider provider)
{
    public const string FlowCookieName = "typebeat_discord";

    // As Google's: long enough to sign in to Discord and read its consent screen, no more.
    public static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);

    private readonly IDataProtector protector = provider.CreateProtector("typebeat.discord.flow.v1");

    public sealed record Flow(string State, string Verifier, long UserId, long IssuedUnix);

    public void IssueFlow(HttpContext ctx, Flow flow) => ProtectedCookie.Issue(ctx, FlowCookieName, protector, flow, FlowLifetime);

    public Flow? ReadFlow(HttpContext ctx) => ProtectedCookie.Read<Flow>(ctx, FlowCookieName, protector, f => f.IssuedUnix, FlowLifetime);

    public void ClearFlow(HttpContext ctx) => ProtectedCookie.Clear(ctx, FlowCookieName);
}
