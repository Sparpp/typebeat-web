namespace Typebeat.Web.Auth;

/// <summary>
/// How many accounts one address may make in a sliding window. A try that is refused before there is an account
/// (the name is taken, a field is malformed) does not use up a sign-up: it is given back and counted against a
/// higher number of its own. In memory and per process, like <see cref="FixedWindowLimiter"/>.
/// </summary>
/// <param name="signUps">Accounts an address may make in one window.</param>
/// <param name="refusedTries">Refused tries it has beside them.</param>
/// <param name="window">How long either counts.</param>
/// <param name="clock">Defaults to the system clock; tests pass their own.</param>
public sealed class SignUpAllowance(int signUps, int refusedTries, TimeSpan window, TimeProvider? clock = null)
{
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Uses> addresses = new();
    private readonly object gate = new();
    private DateTimeOffset nextSweep;

    /// <summary>The same allowance for the game's sign-up form and the website's, each with its own.</summary>
    public static SignUpAllowance PerHour() => new(3, 12, TimeSpan.FromHours(1));

    /// <summary>Takes a sign-up for this address before anything is looked at, or answers false when either number is used up.</summary>
    public bool Take(string address)
    {
        var now = clock.GetUtcNow();

        lock (gate)
        {
            sweep(now);

            if (!addresses.TryGetValue(address, out var uses))
                addresses[address] = uses = new Uses();

            uses.Expire(now - window);

            if (uses.SignUps.Count >= signUps || uses.Refused.Count >= refusedTries)
                return false;

            uses.SignUps.Add(now);
            return true;
        }
    }

    /// <summary>The try that <see cref="Take"/> allowed made no account: its sign-up is given back.</summary>
    public void Refused(string address)
    {
        lock (gate)
        {
            if (!addresses.TryGetValue(address, out var uses))
                addresses[address] = uses = new Uses();

            if (uses.SignUps.Count > 0)
                uses.SignUps.RemoveAt(uses.SignUps.Count - 1);

            uses.Refused.Add(clock.GetUtcNow());
        }
    }

    /// <summary>Drops the addresses whose tries have all run out, at most once per window.</summary>
    private void sweep(DateTimeOffset now)
    {
        if (now < nextSweep)
            return;

        nextSweep = now + window;

        foreach (var (address, uses) in addresses)
        {
            uses.Expire(now - window);

            if (uses.SignUps.Count == 0 && uses.Refused.Count == 0)
                addresses.Remove(address);
        }
    }

    private sealed class Uses
    {
        public readonly List<DateTimeOffset> SignUps = [];
        public readonly List<DateTimeOffset> Refused = [];

        public void Expire(DateTimeOffset before)
        {
            SignUps.RemoveAll(at => at <= before);
            Refused.RemoveAll(at => at <= before);
        }
    }
}
