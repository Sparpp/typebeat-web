using MessagePack;

namespace Typebeat.Web.Realtime;

/// <summary>
/// MIRROR of the game's <c>Online/API/APIMod.cs</c>, its MessagePack half only: key 0 the acronym,
/// key 1 the settings through <see cref="ModSettingsDictionaryFormatter"/>. The server relays a
/// spectated play's mods as the client sent them, so no setting is interpreted here.
/// </summary>
[MessagePackObject]
public class APIMod
{
    [Key(0)]
    public string Acronym { get; set; } = string.Empty;

    [Key(1)]
    [MessagePackFormatter(typeof(ModSettingsDictionaryFormatter))]
    public Dictionary<string, object> Settings { get; set; } = new Dictionary<string, object>();
}
