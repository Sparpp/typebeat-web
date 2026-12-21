using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Typebeat.Web.Auth;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// An emailed code is six digits, so two accounts holding the SAME code at once is ordinary. A
/// hash unique across the table would turn that into a failed insert and a 500. A code is only
/// ever looked up by its account and purpose (<see cref="EmailCodeService"/>).
/// </summary>
public class EmailCodeCollisionTest
{
    [Test]
    public async Task TwoAccounts_CanHoldTheSameCode_AndEachVerifiesItsOwn()
    {
        var codes = WebsiteFixture.Services.GetRequiredService<EmailCodeService>();

        long first = await WebsiteFixture.SeedUserAsync("code twin one", "code-twin-one@example.com", "codetwin-123456", verified: true);
        long second = await WebsiteFixture.SeedUserAsync("code twin two", "code-twin-two@example.com", "codetwin-123456", verified: true);

        string code = (await codes.IssueAsync(first, "login")).Code!;

        await using (var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString))
        {
            // The second account is dealt the same six digits.
            Assert.DoesNotThrowAsync(() => conn.ExecuteAsync(
                "INSERT INTO email_tokens (user_id, token_hash, purpose, expires_at) VALUES (@second, @hash, 'login', now() + interval '10 minutes')",
                new { second, hash = TokenService.Hash(code) }));
        }

        Assert.Multiple(async () =>
        {
            Assert.That((await codes.VerifyAsync(first, "login", code)).Status, Is.EqualTo(EmailCodeService.VerifyStatus.Success));
            Assert.That((await codes.VerifyAsync(second, "login", code)).Status, Is.EqualTo(EmailCodeService.VerifyStatus.Success));
        });
    }
}
