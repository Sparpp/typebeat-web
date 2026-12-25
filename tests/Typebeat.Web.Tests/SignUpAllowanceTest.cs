using Typebeat.Web.Auth;

namespace Typebeat.Web.Tests;

/// <summary>What a sign-up try costs an address: one that makes an account, and one that is refused before there is any.</summary>
public class SignUpAllowanceTest
{
    private static readonly TimeSpan window = TimeSpan.FromHours(1);

    [Test]
    public void ARefusedTry_DoesNotUseUpASignUp()
    {
        var allowance = new SignUpAllowance(3, 12, window, new ManualClock());

        for (int i = 0; i < 5; i++)
        {
            Assert.That(allowance.Take("a"), Is.True, $"refused try {i}");
            allowance.Refused("a");
        }

        for (int i = 0; i < 3; i++)
            Assert.That(allowance.Take("a"), Is.True, $"sign-up {i}");

        Assert.Multiple(() =>
        {
            Assert.That(allowance.Take("a"), Is.False, "three accounts were made");
            Assert.That(allowance.Take("b"), Is.True, "another address has its own");
        });
    }

    [Test]
    public void RefusedTries_HaveANumberOfTheirOwn_AndBothRunOut()
    {
        var clock = new ManualClock();
        var allowance = new SignUpAllowance(3, 12, window, clock);

        for (int i = 0; i < 12; i++)
        {
            Assert.That(allowance.Take("a"), Is.True, $"refused try {i}");
            allowance.Refused("a");
        }

        Assert.That(allowance.Take("a"), Is.False);

        clock.Advance(window);

        Assert.That(allowance.Take("a"), Is.True);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
