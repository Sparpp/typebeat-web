using System.Net;
using System.Reflection;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Endpoints;
using typebeat.Game.Online.API;
using typebeat.Game.Online.API.Requests;
using typebeat.Game.Online.API.Requests.Responses;

namespace Typebeat.WireCompat;

/// <summary>
/// Email verification on the game's wire: /me names the method through the client's own <see cref="APIMe"/>, and the
/// client's own <see cref="VerifySessionRequest"/> is refused with a message the client decodes and accepted with
/// the emailed code, after which /me names no method and the client goes online.
/// </summary>
[TestFixture]
public class SessionVerificationWireTest
{
    private const BindingFlags nested = BindingFlags.NonPublic | BindingFlags.Public;

    [Test]
    public async Task TheClientsOwnRequests_ReadTheMethod_AndVerifyWithTheEmailedCode()
    {
        long userId;

        await using (var conn = new NpgsqlConnection(ServerFixture.ConnectionString))
        {
            userId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO users (username, email, password_hash, country_code)
                VALUES ('wc_unverified', 'wc_unverified@example.com', 'x', 'US')
                RETURNING id
                """);
            await conn.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@userId)", new { userId });
        }

        var (bearer, _) = await ServerFixture.IssueTokenAsync(userId);

        var before = await GameRequests.PerformAsync(new GetMeRequest(), bearer);

        var (wrongStatus, wrongBody, _) = await GameRequests.SendAsync(new VerifySessionRequest("not-the-code"), bearer);

        // The code /me sent went to the log sender, out of this test's reach: replace it with one the test can read.
        await using (var conn = new NpgsqlConnection(ServerFixture.ConnectionString))
            await conn.ExecuteAsync("DELETE FROM email_tokens WHERE user_id = @userId", new { userId });

        var issued = await ServerFixture.Factory.Services.GetRequiredService<EmailCodeService>().IssueAsync(userId, SessionVerificationEndpoints.Purpose);
        var (rightStatus, _, _) = await GameRequests.SendAsync(new VerifySessionRequest(issued.Code!), bearer);

        var after = await GameRequests.PerformAsync(new GetMeRequest(), bearer);

        Assert.Multiple(() =>
        {
            Assert.That(before.SessionVerificationMethod, Is.EqualTo(SessionVerificationMethod.EmailMessage), "the client holds its code form");

            Assert.That(wrongStatus, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(wrongBody, Does.Contain(@"""error"""), "APIRequest.Fail decodes a message only from a body naming an error");
            Assert.That(readThroughGameType(typeof(APIRequest), "DisplayableError", "ErrorMessage", wrongBody), Is.Not.Empty,
                "the message the client's form shows");
            Assert.That(readThroughGameType(typeof(VerifySessionRequest), "VerificationFailureResponse", "RequiredSessionVerificationMethod", wrongBody), Is.Null,
                "no other method is demanded, so the client keeps the email form");

            Assert.That(rightStatus, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(after.SessionVerificationMethod, Is.Null, "a verified account goes online");
        });
    }

    /// <summary>Reads <paramref name="body"/> through one of the client's own (private) response types.</summary>
    private static object? readThroughGameType(Type owner, string typeName, string property, string body)
    {
        var type = owner.GetNestedType(typeName, nested) ?? throw new InvalidOperationException($"the client has no {owner.Name}.{typeName}");
        object parsed = JsonConvert.DeserializeObject(body, type)!;
        return type.GetProperty(property)!.GetValue(parsed);
    }
}
