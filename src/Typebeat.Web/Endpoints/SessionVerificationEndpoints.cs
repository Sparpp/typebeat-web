using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Email;
using Typebeat.Web.Pages;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// Email verification in the game: the session verification osu-web serves the client (APIAccess,
/// SecondFactorAuthForm, VerifySessionRequest, ReissueVerificationCodeRequest), backed by the
/// website's email codes. An account whose email is not verified yet (<c>users.verified_at</c> NULL)
/// signs in as before, but GET /me names the <see cref="Method"/> to verify by, which puts the client
/// on its code form, and every other signed-in route answers <see cref="Required"/> until a code is
/// accepted. The routes that stay open meanwhile are the ones osu-web leaves open: /me, the
/// notifications endpoint, and the two below.
///
/// <list type="bullet">
/// <item>POST /api/v2/session/verify, form field <c>verification_key</c>: 204 once the code is
/// accepted, which sets <c>verified_at</c>, or when the account is already verified; 422
/// <c>{"error"}</c> otherwise, with the website /verify page's own message.</item>
/// <item>POST /api/v2/session/verify/reissue: emails a fresh code through <see cref="EmailCodeFlow"/>
/// under its limits, 200 <c>{"message"}</c>; 429 <c>{"error"}</c> when the limits refuse; 422 with no
/// body for an account already verified.</item>
/// </list>
///
/// <para>The codes are the <see cref="Purpose"/> ones the website checks to confirm an email, the
/// same an account is sent when it registers, so the code from that email works here too.</para>
/// </summary>
public static class SessionVerificationEndpoints
{
    /// <summary>The client's <c>SessionVerificationMethod.EmailMessage</c> on the wire.</summary>
    public const string Method = "mail";

    /// <summary>The email code purpose this flow checks and issues.</summary>
    public const string Purpose = "verify";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v2/session/verify", VerifyAsync).RequireBearer(allowUnverified: true);
        app.MapPost("/api/v2/session/verify/reissue", ReissueAsync).RequireBearer(allowUnverified: true);
    }

    /// <summary>
    /// osu-web's answer to an unverified session on any other route: 401 with the method to verify by.
    /// The game does not send its queued requests while it waits for the code (APIAccess holds them in
    /// RequiresSecondFactorAuth), so only a request made directly, or a hub connecting, meets it.
    /// </summary>
    public static IResult Required() => WireJson.Ok(new { method = Method }, StatusCodes.Status401Unauthorized);

    /// <summary>
    /// Called by GET /me for an unverified account, whose code form says a code was sent: emails one
    /// through <see cref="EmailCodeFlow"/> unless one that can still be entered is already out (as
    /// osu-web mails a session only when it has none). Never fails /me: a refused or failed send
    /// leaves the form's reissue link.
    /// </summary>
    public static async Task EnsureCodeSentAsync(HttpContext ctx, AuthedUser user, Db db, EmailCodeService codes, IEmailSender email, ILogger logger)
    {
        try
        {
            if (await codes.HasLiveCodeAsync(user.Id, Purpose, ctx.RequestAborted))
                return;

            await EmailCodeFlow.IssueAndSendAsync(codes, email, await emailOfAsync(db, user.Id, ctx.RequestAborted), user.Id, Purpose, ctx.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to send a verification code to user {UserId}", user.Id);
        }
    }

    private static async Task<IResult> VerifyAsync(HttpContext ctx, Db db, EmailCodeService codes)
    {
        var user = ctx.AuthedUser();

        if (user.Verified)
            return Results.NoContent();

        var form = ctx.Request.HasFormContentType ? await ctx.Request.ReadFormAsync(ctx.RequestAborted) : null;

        // osu-web drops every space from the key before checking it.
        string key = (form?["verification_key"].ToString() ?? string.Empty).Replace(" ", string.Empty);

        var result = await codes.VerifyAsync(user.Id, Purpose, key, ctx.RequestAborted);

        if (result.Status != EmailCodeService.VerifyStatus.Success)
            return WireJson.Error(StatusCodes.Status422UnprocessableEntity, VerifyModel.CodeRefusal(result));

        await using var conn = await db.OpenAsync(ctx.RequestAborted);
        await conn.ExecuteAsync("UPDATE users SET verified_at = now() WHERE id = @id AND verified_at IS NULL", new { id = user.Id });

        return Results.NoContent();
    }

    private static async Task<IResult> ReissueAsync(HttpContext ctx, Db db, EmailCodeService codes, IEmailSender email, ILoggerFactory loggers)
    {
        var user = ctx.AuthedUser();

        if (user.Verified)
            return Results.StatusCode(StatusCodes.Status422UnprocessableEntity);

        try
        {
            var result = await EmailCodeFlow.IssueAndSendAsync(codes, email, await emailOfAsync(db, user.Id, ctx.RequestAborted), user.Id, Purpose, ctx.RequestAborted);

            return result.Status == EmailCodeService.IssueStatus.Sent
                ? WireJson.Ok(new { message = VerifyModel.ResendStatus(result.Status) })
                : WireJson.Error(StatusCodes.Status429TooManyRequests, VerifyModel.ResendStatus(result.Status));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggers.CreateLogger(typeof(SessionVerificationEndpoints)).LogError(ex, "Failed to resend a verification code to user {UserId}", user.Id);
            return WireJson.Error(StatusCodes.Status503ServiceUnavailable, VerifyModel.SendFailed);
        }
    }

    private static async Task<string> emailOfAsync(Db db, long userId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await conn.QuerySingleAsync<string>("SELECT email FROM users WHERE id = @userId", new { userId });
    }
}
