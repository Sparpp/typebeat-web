using Dapper;
using Npgsql;
using Typebeat.Tools.Admin;
using Typebeat.Web.Pages.Settings;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The account history the database keeps by itself (migration 090): username changes and restrictions,
/// whoever makes them.
/// </summary>
public class AccountHistoryTest
{
    private NpgsqlConnection conn = null!;

    [SetUp]
    public async Task SetUp()
    {
        conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
    }

    [TearDown]
    public async Task TearDown() => await conn.DisposeAsync();

    [Test]
    public async Task EveryNewName_IsRecorded_ACaseChangeIncluded()
    {
        var (id, name) = await userAsync();

        await conn.ExecuteAsync("UPDATE users SET username = @to WHERE id = @id", new { id, to = name + "b" });
        await conn.ExecuteAsync("UPDATE users SET username = @to WHERE id = @id", new { id, to = name.ToUpperInvariant() + "b" });
        await conn.ExecuteAsync("UPDATE users SET username = username, description = 'x' WHERE id = @id", new { id });

        Assert.That(await namesAsync(id), Is.EqualTo(new[] { (name, name + "b"), (name + "b", name.ToUpperInvariant() + "b") }));
    }

    [Test]
    public async Task TheAdminTool_RecordsRestrictionsWithTheirReason()
    {
        var (id, name) = await userAsync();

        await setAsync(true, "restrict-user", name, "shared", "account");
        await setAsync(true, "restrict-user", name, "again"); // no change, no row
        await setAsync(false, "unrestrict-user", name);

        Assert.That(await restrictionsAsync(id), Is.EqualTo(new[] { (true, "shared account"), (false, (string?)null) }));

        async Task setAsync(bool restricted, params string[] args)
            => Assert.That(await Restrictions.SetAsync(conn, args, restricted, TextWriter.Null, TextWriter.Null), Is.Zero);
    }

    [Test]
    public async Task TheAdminTool_FindsAName_InAnyCase()
    {
        var (id, name) = await userAsync();
        string typed = name.ToUpperInvariant();

        Assert.That(await Restrictions.SetAsync(conn, ["restrict-user", typed], true, TextWriter.Null, TextWriter.Null), Is.Zero);
        Assert.That(await restrictionsAsync(id), Has.Count.EqualTo(1));

        // issue-token sits in the tool's Program, so the whole tool runs; the fixture points TYPEBEAT_DB at this database.
        object? exit = typeof(Restrictions).Assembly.EntryPoint!.Invoke(null, [new[] { "issue-token", typed }]);
        Assert.That(exit, Is.Zero);
        Assert.That(await conn.ExecuteScalarAsync<int>("SELECT count(*)::int FROM oauth_tokens WHERE user_id = @id", new { id }), Is.EqualTo(1));
    }

    [Test]
    public async Task ALoginThatMayOnlyRestrict_StillCan_AndItIsRecorded()
    {
        var (id, _) = await userAsync();
        string role = "t_" + Guid.NewGuid().ToString("N");

        // Rolled back, the role with it: roles belong to the whole server, not to this test's database.
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync(
            $"CREATE ROLE {role}; GRANT USAGE ON SCHEMA public TO {role}; GRANT SELECT (id), UPDATE (restricted) ON users TO {role}; SET LOCAL ROLE {role}",
            transaction: tx);
        await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id }, tx);
        await conn.ExecuteAsync("RESET ROLE", transaction: tx);

        Assert.That(await restrictionsAsync(id), Is.EqualTo(new[] { (true, (string?)null) }));
        await tx.RollbackAsync();
    }

    [Test]
    public async Task DeletingAnAccount_ForgetsItsNames_AndKeepsItsRestrictions()
    {
        var (id, name) = await userAsync();
        await conn.ExecuteAsync("UPDATE users SET username = @to, restricted = true WHERE id = @id", new { id, to = name + "b" });
        Assert.That(await namesAsync(id), Has.Count.EqualTo(1));

        await using (var tx = await conn.BeginTransactionAsync())
        {
            await SettingsQueries.AnonymizeAsync(conn, id, tx);
            await tx.CommitAsync();
        }

        Assert.That(await namesAsync(id), Is.Empty, "neither the old names nor the one it was deleted under");
        Assert.That(await restrictionsAsync(id), Has.Count.EqualTo(1));
    }

    private async Task<List<(string, string)>> namesAsync(long id)
        => (await conn.QueryAsync<(string, string)>("SELECT old_username, new_username FROM username_history WHERE user_id = @id ORDER BY id", new { id })).ToList();

    private async Task<List<(bool, string?)>> restrictionsAsync(long id)
        => (await conn.QueryAsync<(bool, string?)>("SELECT restricted, reason FROM restriction_history WHERE user_id = @id ORDER BY id", new { id })).ToList();

    private async Task<(long Id, string Name)> userAsync()
    {
        string name = "ah" + Guid.NewGuid().ToString("N")[..10];
        return (await conn.ExecuteScalarAsync<long>(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, @email, 'x', 'US') RETURNING id",
            new { name, email = name + "@example.com" }), name);
    }
}
