using Typebeat.Web.Realtime;
using Typebeat.Web.Realtime.Spectator;

namespace Typebeat.Web.Tests.Realtime;

/// <summary>One connection per user per hub (<see cref="UserConnections"/>): a newer one replaces the older.</summary>
public class UserConnectionsTest
{
    private sealed class OtherHub;

    [Test]
    public void ANewerConnection_ReplacesTheOlder_AndOnlyTheCurrentOneUnregisters()
    {
        var connections = new UserConnections();
        var hub = typeof(SpectatorHub);

        Assert.Multiple(() =>
        {
            Assert.That(connections.Register(hub, 1, "a"), Is.Null);
            Assert.That(connections.Register(hub, 1, "a"), Is.Null, "the same connection again replaces nothing");
            Assert.That(connections.Register(hub, 1, "b"), Is.EqualTo("a"));
            Assert.That(connections.IsCurrent(hub, 1, "a"), Is.False);
            Assert.That(connections.IsCurrent(hub, 1, "b"), Is.True);
            Assert.That(connections.Unregister(hub, 1, "a"), Is.False, "the replaced one was already cleaned up");
            Assert.That(connections.Unregister(hub, 1, "b"), Is.True);
            Assert.That(connections.IsCurrent(hub, 1, "b"), Is.False);
        });
    }

    [Test]
    public void TheGameOnPlay_NeverReplacesAnInstalledGame()
    {
        var connections = new UserConnections();
        var hub = typeof(SpectatorHub);

        Assert.Multiple(() =>
        {
            Assert.That(connections.Register(hub, 1, "tab", webClient: true), Is.Null);
            Assert.That(connections.Register(hub, 1, "other tab", webClient: true), Is.EqualTo("tab"));
            Assert.That(connections.HeldByInstalledGame(hub, 1), Is.False);
            Assert.That(connections.Register(hub, 1, "installed"), Is.EqualTo("other tab"));
            Assert.That(connections.HeldByInstalledGame(hub, 1), Is.True);
            Assert.That(connections.Register(hub, 1, "tab again", webClient: true), Is.Null);
            Assert.That(connections.CurrentOf(hub, 1), Is.EqualTo("installed"));
        });
    }

    [Test]
    public void HubsAndUsers_AreIndependent()
    {
        var connections = new UserConnections();

        connections.Register(typeof(SpectatorHub), 1, "a");

        Assert.Multiple(() =>
        {
            Assert.That(connections.Register(typeof(OtherHub), 1, "x"), Is.Null);
            Assert.That(connections.Register(typeof(SpectatorHub), 2, "y"), Is.Null);
            Assert.That(connections.IsCurrent(typeof(SpectatorHub), 1, "a"), Is.True);
        });
    }
}
