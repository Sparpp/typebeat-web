using Microsoft.AspNetCore.SignalR;

namespace Typebeat.Web.Realtime;

/// <summary>
/// Refuses a hub call that arrives on a connection a newer one has replaced (see
/// <see cref="UserConnections"/>). The game's server does the same through its connection limiter;
/// the message reaches the client as the HubException's text.
/// </summary>
public sealed class StaleConnectionFilter(UserConnections connections) : IHubFilter
{
    public const string REPLACED_MESSAGE = "This connection has been replaced by a newer one.";

    public ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var context = invocationContext.Context;

        if (!connections.IsCurrent(invocationContext.Hub.GetType(), context.GetUserId(), context.ConnectionId))
            throw new HubException(REPLACED_MESSAGE);

        return next(invocationContext);
    }
}
