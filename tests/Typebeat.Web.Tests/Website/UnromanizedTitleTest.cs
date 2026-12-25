using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Tests.Website;

/// <summary>A map whose romanized title and artist are empty goes by its original ones wherever the site names it.</summary>
public class UnromanizedTitleTest
{
    private const string title = "夜に駆ける", artist = "ヨアソビ";

    [Test]
    public async Task TheOriginalNameIsShown_AndNamesTheDownload()
    {
        long setId = await insertSetAsync();

        string page = await getAsync($"/beatmapsets/{setId}");
        string listing = await getAsync("/beatmapsets?q=" + Uri.EscapeDataString(title));

        using var download = await WebsiteFixture.Client.GetAsync($"/beatmapsets/{setId}/download");

        Assert.Multiple(() =>
        {
            Assert.That(page, Does.Contain($"<title>{artist} - {title}"));
            Assert.That(page, Does.Match($"<h1 class=\"set-header__title\">\\s*{title}"));
            Assert.That(listing, Does.Contain($">{title}</a>").And.Contain($">by {artist}</span>"));
            Assert.That(download.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(download.Content.Headers.ContentDisposition?.FileNameStar, Is.EqualTo($"{artist} - {title}.typb"));
        });
    }

    private static async Task<string> getAsync(string url)
    {
        using var response = await WebsiteFixture.Client.GetAsync(url);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), url);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    private static async Task<long> insertSetAsync()
    {
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        long setId = await conn.ExecuteScalarAsync<long>(
            """
            WITH listed AS (
                INSERT INTO beatmapsets (owner_id, title_unicode, artist_unicode, status, preview_key, submitted_at, updated_at)
                VALUES (@owner, @title, @artist, 'ranked', 'previews/none.mp3', '2021-02-01', '2021-02-01') RETURNING id
            )
            INSERT INTO beatmaps (set_id, version_name, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            SELECT id, 'easy', md5('unromanized'), 90, 90, 2, 'map.osu' FROM listed RETURNING set_id
            """, new { owner = WebsiteFixture.SeededUserId, title, artist });

        string key = StoreKeys.Package(setId, 1);
        await conn.ExecuteAsync(
            "INSERT INTO set_versions (set_id, version_no, uploader_id, package_key) VALUES (@setId, 1, @owner, @key)",
            new { setId, owner = WebsiteFixture.SeededUserId, key });
        await WebsiteFixture.Services.GetRequiredService<IFileStore>().WriteObjectAsync(key, new MemoryStream([1, 2, 3]));

        return setId;
    }
}
