using Microsoft.AspNetCore.SignalR;
using Sentry;

namespace Typebeat.Web.Ops;

/// <summary>
/// The Sentry options the app runs with once a DSN is configured (Program.cs, TYPEBEAT_SENTRY_DSN).
/// </summary>
public static class ErrorTracking
{
    public static void Configure(SentryOptions o, string dsn)
    {
        o.Dsn = dsn;
        o.TracesSampleRate = 0;
        o.SendDefaultPii = false;

        // A HubException is how a hub answers a normal refusal: a wrong room password, an OUT feature
        // (the Realtime/Multiplayer exception types), a replaced connection (StaleConnectionFilter).
        // SignalR logs every exception a hub method throws at Error, so without this filter each one is
        // a Sentry event beside the real faults. The game's server filters them the same way.
        o.AddExceptionFilterForType<HubException>();
    }
}
