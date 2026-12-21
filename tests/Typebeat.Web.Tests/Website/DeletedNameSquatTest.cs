using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Typebeat.Web.Auth;
using Typebeat.Web.Data;
using Typebeat.Web.Pages.Settings;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// Erasing an account renames it <c>deleted_&lt;id&gt;</c> with the address
/// <c>deleted_&lt;id&gt;@deleted.invalid</c> (<see cref="SettingsQueries.AnonymizeAsync"/>), both
/// unique columns. Ids are sequential and public, so neither may be registered, or anyone could
/// make a living account's erasure fail on the unique index.
/// </summary>
public class DeletedNameSquatTest
{
    [Test]
    public async Task TheNamesAnErasedAccountTakes_CannotBeRegistered_SoErasureStillWorks()
    {
        var db = WebsiteFixture.Services.GetRequiredService<Db>();
        var passwords = WebsiteFixture.Services.GetRequiredService<PasswordService>();

        long victim = await WebsiteFixture.SeedUserAsync("squat victim", "squat-victim@example.com", "squatvictim-123456", verified: true);

        var byName = await AccountCreation.CreateAsync(db, passwords, $"deleted_{victim}", "squat-by-name@example.com", "squatter-123456");
        var byEmail = await AccountCreation.CreateAsync(db, passwords, "squat by email", $"deleted_{victim}@deleted.invalid", "squatter-123456");

        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        Assert.DoesNotThrowAsync(() => SettingsQueries.AnonymizeAsync(conn, victim, tx), "the victim can still erase their account");
        await tx.CommitAsync();

        Assert.Multiple(() =>
        {
            Assert.That(byName.Succeeded, Is.False, "deleted_<id> is not a username anyone can register");
            Assert.That(byEmail.Succeeded, Is.False, "nor is an address at deleted.invalid");
        });
    }
}
