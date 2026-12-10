using Microsoft.AspNetCore.SignalR;

namespace Typebeat.Web.Realtime.Metadata;

/// <summary>
/// Where <see cref="PresenceRegistry"/> sends what it sends. Production goes through the hub context;
/// the registry's tests record.
/// </summary>
public interface IMetadataFanout
{
    IMetadataClient Connection(string connectionId);

    IMetadataClient Connections(IReadOnlyList<string> connectionIds);
}

/// <summary>The production <see cref="IMetadataFanout"/>, over the metadata hub's context.</summary>
public sealed class HubContextMetadataFanout(IHubContext<MetadataHub, IMetadataClient> hub) : IMetadataFanout
{
    public IMetadataClient Connection(string connectionId) => hub.Clients.Client(connectionId);

    public IMetadataClient Connections(IReadOnlyList<string> connectionIds) => hub.Clients.Clients(connectionIds);
}
