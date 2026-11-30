using System.Buffers;
using System.Text;
using MessagePack;
using MessagePack.Formatters;

namespace Typebeat.Web.Realtime;

/// <summary>
/// MIRROR of the game's <c>Online/API/ModSettingsDictionaryFormatter.cs</c>, byte for byte on the
/// wire. Its shape is the game's own and is kept as is, quirk included: the array header counts the
/// PAIRS, and each pair is written as two consecutive items (key, value), so the header understates
/// the item count by half. Both ends read it with this same formatter, so it round-trips; any other
/// reader would not. The game unwraps a bindable before writing a value
/// (<c>GetUnderlyingSettingValue</c>); a value on this side was read by
/// <see cref="PrimitiveObjectFormatter"/> and is already a primitive.
/// </summary>
public class ModSettingsDictionaryFormatter : IMessagePackFormatter<Dictionary<string, object>?>
{
    public void Serialize(ref MessagePackWriter writer, Dictionary<string, object>? value, MessagePackSerializerOptions options)
    {
        if (value == null) return;

        var primitiveFormatter = PrimitiveObjectFormatter.Instance;

        writer.WriteArrayHeader(value.Count);

        foreach (var kvp in value)
        {
            var stringBytes = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(kvp.Key));
            writer.WriteString(in stringBytes);

            primitiveFormatter.Serialize(ref writer, kvp.Value, options);
        }
    }

    public Dictionary<string, object> Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        var output = new Dictionary<string, object>();

        int itemCount = reader.ReadArrayHeader();

        for (int i = 0; i < itemCount; i++)
        {
            output[reader.ReadString()!] =
                PrimitiveObjectFormatter.Instance.Deserialize(ref reader, options)!;
        }

        return output;
    }
}
