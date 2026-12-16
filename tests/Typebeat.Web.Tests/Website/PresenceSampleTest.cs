using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Typebeat.Web.Data;
using Typebeat.Web.Realtime.Metadata;
using Typebeat.Web.Social;
using Typebeat.Web.Tests.Realtime;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// <see cref="PresenceSampler.SampleOnceAsync"/> against the website fixture's database, with a registry
/// of its own. Samples are taken for an instant in a past year, so the host's own sampler, which writes
/// the current minute, never shares a row with them.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PresenceSampleTest
{
    private static readonly DateTimeOffset sampled_at = new(2001, 2, 3, 4, 5, 0, TimeSpan.Zero);

    private NpgsqlDataSource dataSource = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() => dataSource = NpgsqlDataSource.Create(WebsiteFixture.ConnectionString);

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await using (var conn = await dataSource.OpenConnectionAsync())
            await conn.ExecuteAsync("DELETE FROM presence_samples WHERE sampled_at = @sampled_at", new { sampled_at });

        await dataSource.DisposeAsync();
    }

    [Test]
    public async Task ASample_IsWrittenToTheTable()
    {
        var registry = new PresenceRegistry(
            WebsiteFixture.Services.GetRequiredService<IMetadataFanout>(),
            WebsiteFixture.Services.GetRequiredService<IFriendships>(),
            new MemoryRestrictions());

        await registry.ConnectedAsync(900_001, "p1");
        await registry.UpdateStatusAsync("p1", UserStatus.Online);
        await registry.UpdateActivityAsync("p1", new UserActivity.ChoosingBeatmap());
        await registry.ConnectedAsync(900_002, "p2");
        await registry.UpdateStatusAsync("p2", UserStatus.Offline);

        var db = new Db(dataSource);

        Assert.That(await PresenceSampler.SampleOnceAsync(db, null, sampled_at), Is.Null, "no registry, nothing written");

        await using var conn = await dataSource.OpenConnectionAsync();
        Assert.That(await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM presence_samples WHERE sampled_at = @sampled_at", new { sampled_at }), Is.Zero);

        await PresenceSampler.SampleOnceAsync(db, registry, sampled_at);

        var row = await conn.QuerySingleAsync<(int Online, int Connected, string ByActivity)>(
            "SELECT online, connected, by_activity::text FROM presence_samples WHERE sampled_at = @sampled_at", new { sampled_at });

        Assert.Multiple(() =>
        {
            Assert.That(row.Online, Is.EqualTo(1));
            Assert.That(row.Connected, Is.EqualTo(2));
            Assert.That(row.ByActivity, Is.EqualTo("{\"choosing_beatmap\": 1}"));
        });
    }
}
