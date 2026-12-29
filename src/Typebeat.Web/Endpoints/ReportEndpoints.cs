using Dapper;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Wire;

namespace Typebeat.Web.Endpoints;

/// <summary>
/// <c>POST /api/v2/reports</c>, osu-web's report route, for the one kind the game sends: a chat message
/// (<c>ChatReportRequest</c>: <c>reportable_type=message</c>, <c>reportable_id</c>, <c>reason</c>, <c>comments</c>).
/// The report is stored beside the map reports (<c>reports</c>, 106_global_chat.sql), so it reaches the operator on
/// the same feed (<see cref="BuddyEndpoints"/>), and answered with osu-web's 204.
///
/// <para>A message is reported by anyone who can read it: in a private conversation, its two players; any other
/// message, any signed-in player. Reporting the same message again keeps the first report. The reason is one of the
/// game's <c>ChatReportReason</c> names (anything else is stored as <c>Other</c>), and the reporter's words are kept
/// up to <see cref="MAX_COMMENTS_LENGTH"/> characters. The budget is the map report form's
/// (<see cref="RateLimits.Report"/>), shared with it.</para>
/// </summary>
public static class ReportEndpoints
{
    public const string Path = "/api/v2/reports";

    /// <summary>The reasons the game offers, by the names it sends.</summary>
    public static readonly string[] Reasons = ["Insults", "Spam", "UnwantedContent", "Nonsense", "Other"];

    public const int MAX_COMMENTS_LENGTH = 2000;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost(Path, ReportAsync).RequireBearer().RequireRateLimiting(RateLimits.Report);
    }

    private static async Task<IResult> ReportAsync(HttpContext ctx, Db db)
    {
        var form = ctx.Request.HasFormContentType ? await ctx.Request.ReadFormAsync(ctx.RequestAborted) : null;
        string? param(string name) => form != null && form.TryGetValue(name, out var value) ? value.ToString() : ctx.Request.Query[name].ToString();

        if (param("reportable_type") != "message" || !long.TryParse(param("reportable_id"), out long messageId))
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");

        long reporterId = ctx.AuthedUser().Id;

        await using var conn = await db.OpenAsync(ctx.RequestAborted);

        bool readable = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (
                SELECT 1 FROM chat_messages m
                JOIN chat_channels c ON c.id = m.channel_id
                WHERE m.id = @messageId AND (c.type <> 'PM' OR @reporterId IN (c.pm_low_id, c.pm_high_id)))
            """,
            new { messageId, reporterId }, cancellationToken: ctx.RequestAborted));

        if (!readable)
            return WireJson.Error(StatusCodes.Status404NotFound, "not found");

        string reason = Reasons.FirstOrDefault(r => r == param("reason")) ?? "Other";
        string comments = (param("comments") ?? string.Empty).Trim();

        if (comments.Length > MAX_COMMENTS_LENGTH)
            comments = comments[..(char.IsHighSurrogate(comments[MAX_COMMENTS_LENGTH - 1]) ? MAX_COMMENTS_LENGTH - 1 : MAX_COMMENTS_LENGTH)];

        await conn.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO reports (message_id, reporter_id, reason, comments)
            VALUES (@messageId, @reporterId, @reason, @comments)
            ON CONFLICT (message_id, reporter_id) WHERE message_id IS NOT NULL DO NOTHING
            """,
            new { messageId, reporterId, reason, comments }, cancellationToken: ctx.RequestAborted));

        return Results.NoContent();
    }
}
