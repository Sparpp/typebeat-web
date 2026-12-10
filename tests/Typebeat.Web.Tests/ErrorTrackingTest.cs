using Microsoft.AspNetCore.SignalR;
using Sentry;
using Sentry.Extensibility;
using Sentry.Protocol.Envelopes;
using Typebeat.Web.Ops;
using Typebeat.Web.Realtime.Multiplayer;

namespace Typebeat.Web.Tests;

/// <summary>
/// The Sentry options the app runs with (<see cref="ErrorTracking"/>), through a real Sentry client on
/// a transport that only counts: a hub's normal refusal is no error event, a real fault still is.
/// </summary>
public class ErrorTrackingTest
{
    [Test]
    public void AHubRefusal_IsNotAnErrorEvent_ButAFaultStillIs()
    {
        var transport = new CountingTransport();
        var options = new SentryOptions();
        ErrorTracking.Configure(options, "https://public@sentry.invalid/1");
        options.Transport = transport;
        options.AutoSessionTracking = false;
        options.SendClientReports = false;

        using var client = new SentryClient(options);

        Assert.Multiple(() =>
        {
            Assert.That(client.CaptureException(new HubException("refused")), Is.EqualTo(SentryId.Empty));
            Assert.That(client.CaptureException(new InvalidPasswordException()), Is.EqualTo(SentryId.Empty), "the room refusals are HubExceptions");
            Assert.That(client.CaptureException(new InvalidStateException("Not ready.")), Is.EqualTo(SentryId.Empty));
            Assert.That(client.CaptureException(new InvalidOperationException("a real fault")), Is.Not.EqualTo(SentryId.Empty));
        });

        client.Flush(TimeSpan.FromSeconds(5));
        Assert.That(transport.Envelopes, Is.EqualTo(1), "only the fault is sent");
    }

    private sealed class CountingTransport : ITransport
    {
        private int envelopes;

        public int Envelopes => Volatile.Read(ref envelopes);

        public Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref envelopes);
            return Task.CompletedTask;
        }
    }
}
