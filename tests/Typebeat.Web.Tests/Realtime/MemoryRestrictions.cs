using Typebeat.Web.Realtime;

namespace Typebeat.Web.Tests.Realtime;

/// <summary>The registry tests' <see cref="IUserRestrictions"/>: whoever is in the set is restricted, as of the call.</summary>
internal sealed class MemoryRestrictions : IUserRestrictions
{
    private readonly HashSet<int> restricted = new();

    public void Restrict(int userId)
    {
        lock (restricted)
            restricted.Add(userId);
    }

    public Task<bool> IsRestrictedAsync(int userId)
    {
        lock (restricted)
            return Task.FromResult(restricted.Contains(userId));
    }
}
