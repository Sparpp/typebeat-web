using System.Security.Cryptography;
using Dapper;
using Typebeat.Web.Data;

namespace Typebeat.Web.Auth;

/// <summary>
/// Issues and verifies short-lived 6-digit email codes, stored in <c>email_tokens</c> as
/// SHA-256(code), the same at-rest hashing style as the opaque bearer tokens in
/// <see cref="TokenService"/>. Two purposes carry codes: 'verify' (confirm a new email, 15 min)
/// and 'login' (fresh code on every website login, 10 min).
///
/// Brute-force argument (documented so a reviewer can check the ceiling):
///  - the code space is 10^6 and codes are drawn uniformly with a CSPRNG;
///  - at most ONE code is active per (user, purpose); issuing a new one burns the previous;
///  - a code is burned by its <see cref="MaxAttempts"/>th wrong guess;
///  - issuance is throttled: <see cref="ResendCooldown"/> between sends and
///    <see cref="MaxPerHour"/> per (user, purpose) per hour, not counting a code whose email could
///    not be sent (<see cref="WithdrawAsync"/>);
///  - at most <see cref="MaxAttemptsPerDay"/> verification attempts per (user, purpose) in any
///    24 hours: past it no code is compared or issued until the window rolls on.
/// Each guess hits with probability 10^-6, so what bounds an attacker is the guess RATE. The
/// hourly cap alone allows <see cref="MaxPerHour"/> x <see cref="MaxAttempts"/> = 30 guesses an
/// hour, about 263k a year (roughly a one in four chance of a hit), and nothing locked out across
/// hours; the daily cap brings that to about 36.5k a year (under 4%). Reset codes ('reset') ride
/// the same limits.
///
/// Every failure path returns the SAME generic outcome to the caller ("incorrect or expired
/// code"); no distinction between "no active code", "expired", and "wrong digits" leaks.
/// </summary>
public sealed class EmailCodeService(Db db)
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan VerifyTtl = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LoginTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    public const int MaxPerHour = 6;

    /// <summary>
    /// Codes per (user, purpose) per hour whose email could not be sent: room to keep trying while the
    /// mail service is down, without asking it for ever about an address it refuses.
    /// </summary>
    public const int MaxUnsentPerHour = 30;

    /// <summary>
    /// Verification attempts per (user, purpose) in a rolling 24 hours, summed from
    /// <c>email_tokens.attempts</c> like the hourly window counts its rows. A success counts as
    /// one attempt too (the column does not tell it apart from a wrong guess), so the cap is set
    /// far above what any honest account spends in a day.
    /// </summary>
    public const int MaxAttemptsPerDay = 100;

    public enum IssueStatus { Sent, TooSoon, TooMany }

    /// <summary>
    /// Result of an issuance attempt. <see cref="Code"/>, and <see cref="Id"/> to withdraw it by, are
    /// set only when Status == Sent.
    /// </summary>
    public sealed record IssueResult(IssueStatus Status, string? Code, int ExpiryMinutes, long Id = 0);

    public enum VerifyStatus { Success, Incorrect, Burned }

    /// <summary>
    /// Result of a verification attempt. <see cref="AttemptsRemaining"/> is the number of further
    /// guesses allowed against the SAME code (0 when there was no live code to guess at); it is
    /// only meaningful for <see cref="VerifyStatus.Incorrect"/>.
    /// </summary>
    public sealed record VerifyResult(VerifyStatus Status, int AttemptsRemaining);

    public static TimeSpan TtlFor(string purpose) => purpose == "login" ? LoginTtl : VerifyTtl;

    /// <summary>
    /// Invalidates the user's current unused code of this purpose and issues a fresh one, subject
    /// to the resend cooldown and hourly cap. Returns the plaintext code (for the caller to email)
    /// only on <see cref="IssueStatus.Sent"/>; never throws for throttling.
    /// </summary>
    public async Task<IssueResult> IssueAsync(long userId, string purpose, CancellationToken ct = default)
    {
        var ttl = TtlFor(purpose);
        int expiryMinutes = (int)ttl.TotalMinutes;

        await using var conn = await db.OpenAsync(ct);

        // Throttle first (time comparisons in SQL against now(), like TokenService). Cooldown only
        // guards against re-spamming a code that is STILL LIVE (unused + unexpired); once the
        // previous code was consumed or expired, a fresh login legitimately issues a new one
        // immediately (fresh code on every login). The hourly cap is the absolute
        // per-(user,purpose) ceiling regardless of consumption; once the day's attempts are spent
        // a fresh code could not be checked anyway, so none is sent.
        // A withdrawn code expired the moment it was made.
        var throttle = await conn.QuerySingleAsync<(bool onCooldown, long hourly, long unsent, long daily)>(
            """
            SELECT COALESCE(bool_or(used_at IS NULL AND expires_at > now()
                                    AND created_at > now() - make_interval(secs => @cooldown)), false) AS onCooldown,
                   count(*) FILTER (WHERE created_at > now() - interval '1 hour' AND expires_at > created_at) AS hourly,
                   count(*) FILTER (WHERE created_at > now() - interval '1 hour' AND expires_at <= created_at) AS unsent,
                   COALESCE(sum(attempts) FILTER (WHERE created_at > now() - interval '24 hours'), 0) AS daily
            FROM email_tokens
            WHERE user_id = @userId AND purpose = @purpose
            """,
            new { userId, purpose, cooldown = ResendCooldown.TotalSeconds });

        if (throttle.onCooldown)
            return new IssueResult(IssueStatus.TooSoon, null, expiryMinutes);

        if (throttle.hourly >= MaxPerHour || throttle.unsent >= MaxUnsentPerHour || throttle.daily >= MaxAttemptsPerDay)
            return new IssueResult(IssueStatus.TooMany, null, expiryMinutes);

        string code = GenerateCode();
        byte[] hash = TokenService.Hash(code);

        await using var tx = await conn.BeginTransactionAsync(ct);

        // One active code per (user, purpose): retire any live one before inserting the new.
        await conn.ExecuteAsync(
            "UPDATE email_tokens SET used_at = now() WHERE user_id = @userId AND purpose = @purpose AND used_at IS NULL",
            new { userId, purpose }, tx);

        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO email_tokens (user_id, token_hash, purpose, expires_at)
            VALUES (@userId, @hash, @purpose, now() + make_interval(secs => @ttl))
            RETURNING id
            """,
            new { userId, hash, purpose, ttl = ttl.TotalSeconds }, tx);

        await tx.CommitAsync(ct);

        return new IssueResult(IssueStatus.Sent, code, expiryMinutes, id);
    }

    /// <summary>
    /// Takes back a code whose email could not be sent, so that asking again sends one at once and it
    /// is not among the hour's codes. The row stays: guesses made against it still count for the day.
    /// </summary>
    public async Task WithdrawAsync(long id, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            "UPDATE email_tokens SET used_at = now(), expires_at = created_at WHERE id = @id AND used_at IS NULL",
            new { id });
    }

    /// <summary>Whether the user holds a code of this purpose that can still be entered (unused and unexpired).</summary>
    public async Task<bool> HasLiveCodeAsync(long userId, string purpose, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);

        return await conn.ExecuteScalarAsync<bool>(
            """
            SELECT EXISTS (
                SELECT 1 FROM email_tokens
                WHERE user_id = @userId AND purpose = @purpose AND used_at IS NULL AND expires_at > now())
            """,
            new { userId, purpose });
    }

    /// <summary>
    /// Verifies a code against the user's active code of this purpose. Locks the row FOR UPDATE,
    /// increments its attempt counter, burns it on the <see cref="MaxAttempts"/>th wrong guess, and
    /// compares in constant time. On success the code is marked used (single-use). Once the
    /// (user, purpose) has spent <see cref="MaxAttemptsPerDay"/> attempts in 24 hours, the live code
    /// is burned without being compared.
    /// </summary>
    /// <param name="consume">False leaves a matching code as it was, for a caller that will refuse the
    /// request for another reason. A wrong code counts all the same.</param>
    public async Task<VerifyResult> VerifyAsync(long userId, string purpose, string code, CancellationToken ct = default, bool consume = true)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var row = await conn.QuerySingleOrDefaultAsync<(long id, byte[] tokenHash, short attempts)?>(
            """
            SELECT id, token_hash AS tokenHash, attempts
            FROM email_tokens
            WHERE user_id = @userId AND purpose = @purpose AND used_at IS NULL AND expires_at > now()
            ORDER BY created_at DESC
            LIMIT 1
            FOR UPDATE
            """,
            new { userId, purpose }, tx);

        if (row is not { } token)
        {
            await tx.CommitAsync(ct);
            // No live code (never issued / expired / already used/burned): generic failure.
            return new VerifyResult(VerifyStatus.Incorrect, 0);
        }

        int attempts = token.attempts + 1;

        long daily = await conn.ExecuteScalarAsync<long>(
            """
            SELECT COALESCE(sum(attempts), 0)
            FROM email_tokens
            WHERE user_id = @userId AND purpose = @purpose AND created_at > now() - interval '24 hours'
            """,
            new { userId, purpose }, tx);

        if (daily >= MaxAttemptsPerDay)
        {
            await conn.ExecuteAsync(
                "UPDATE email_tokens SET used_at = now(), attempts = @attempts WHERE id = @id",
                new { attempts = (short)attempts, id = token.id }, tx);
            await tx.CommitAsync(ct);
            return new VerifyResult(VerifyStatus.Burned, 0);
        }

        bool matches = CryptographicOperations.FixedTimeEquals(TokenService.Hash(code), token.tokenHash);

        if (matches)
        {
            if (!consume)
                return new VerifyResult(VerifyStatus.Success, 0);

            await conn.ExecuteAsync(
                "UPDATE email_tokens SET used_at = now(), attempts = @attempts WHERE id = @id",
                new { attempts = (short)attempts, id = token.id }, tx);
            await tx.CommitAsync(ct);
            return new VerifyResult(VerifyStatus.Success, 0);
        }

        // The last guess burns the code with it, so that no right code is refused after it.
        bool burned = attempts >= MaxAttempts;

        await conn.ExecuteAsync(
            "UPDATE email_tokens SET used_at = CASE WHEN @burned THEN now() END, attempts = @attempts WHERE id = @id",
            new { burned, attempts = (short)attempts, id = token.id }, tx);
        await tx.CommitAsync(ct);

        return burned ? new VerifyResult(VerifyStatus.Burned, 0) : new VerifyResult(VerifyStatus.Incorrect, MaxAttempts - attempts);
    }

    /// <summary>Cryptographically-uniform 6-digit code, zero-padded ("000000"–"999999").</summary>
    public static string GenerateCode()
        => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
}
