using System.Net;
using Dapper;
using Newtonsoft.Json.Linq;
using Npgsql;
using Typebeat.Web.Endpoints;

namespace Typebeat.Web.Tests.Website;

/// <summary>The bot's map report feed (backlog 534): private to the bot's key, and only what is past its cursor.</summary>
[TestFixture]
[NonParallelizable]
public class BuddyReportFeedTest
{
    [Test]
    public async Task ReportsPastTheCursorAreServedToTheBotAlone()
    {
        const string key = "buddy-report-key";

        await PublicSiteSeed.EnsureSeededAsync();
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();

        long[] ids = (await conn.QueryAsync<long>(
            """
            INSERT INTO reports (set_id, reporter_id, reason)
            VALUES (@setId, NULL, 'seen already'), (@setId, @reporterId, 'stolen map'), (@setId, NULL, 'wrong lyrics')
            RETURNING id
            """,
            new { setId = PublicSiteSeed.PendingId, reporterId = PublicSiteSeed.TypistOneId })).ToArray();

        using var factory = WebsiteFixture.CreateSecondaryHost(builder => builder.UseSetting("TYPEBEAT_BUDDY_KEY", key));
        using var client = factory.CreateDefaultClient(WebsiteFixture.BaseAddress);
        string url = $"/api/v2/reports/recent?after_id={ids[0]}";

        using (var keyless = await client.GetAsync(url))
            Assert.That(keyless.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(BuddyEndpoints.KEY_HEADER, key);
        using var response = await client.SendAsync(request);
        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        string? reporter = await conn.ExecuteScalarAsync<string>("SELECT username::text FROM users WHERE id = @id", new { id = PublicSiteSeed.TypistOneId });

        Assert.Multiple(() =>
        {
            Assert.That(body["cursor"]!.Value<long>(), Is.EqualTo(ids[2]));
            Assert.That(body["reports"]!.Select(r => ((string?)r["reason"], (string?)r["reporter"], (long)r["setId"]!)), Is.EqualTo(new[]
            {
                ("stolen map", reporter, PublicSiteSeed.PendingId),
                ("wrong lyrics", (string?)null, PublicSiteSeed.PendingId),
            }));
        });
    }
}
