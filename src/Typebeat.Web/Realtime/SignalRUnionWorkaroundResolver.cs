using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;

namespace Typebeat.Web.Realtime;

/// <summary>
/// MIRROR of the game's <c>Online/SignalRUnionWorkaroundResolver.cs</c>, whose <see cref="OPTIONS"/>
/// the game's <c>HubClientConnector</c> hands the MessagePack hub protocol. Every hub here is served
/// with these same options, so a union-typed member is written as its base union on both sides. The
/// redirect table is <see cref="SignalRWorkaroundTypes.BASE_TYPE_MAPPING"/>.
/// </summary>
public class SignalRUnionWorkaroundResolver : IFormatterResolver
{
    public static readonly MessagePackSerializerOptions OPTIONS =
        MessagePackSerializerOptions.Standard.WithResolver(new SignalRUnionWorkaroundResolver());

    private static readonly IReadOnlyDictionary<Type, IMessagePackFormatter> formatter_map = createFormatterMap();

    private static IReadOnlyDictionary<Type, IMessagePackFormatter> createFormatterMap()
    {
        IEnumerable<(Type derivedType, Type baseType)> baseMap = SignalRWorkaroundTypes.BASE_TYPE_MAPPING;

        baseMap = baseMap.Concat(baseMap.Select(t => (t.baseType, t.baseType)).Distinct());

        return new Dictionary<Type, IMessagePackFormatter>(baseMap.Select(t =>
        {
            var formatter = (IMessagePackFormatter)Activator.CreateInstance(typeof(TypeRedirectingFormatter<,>).MakeGenericType(t.derivedType, t.baseType))!;
            return new KeyValuePair<Type, IMessagePackFormatter>(t.derivedType, formatter);
        }));
    }

    public IMessagePackFormatter<T>? GetFormatter<T>()
    {
        if (formatter_map.TryGetValue(typeof(T), out var formatter))
            return (IMessagePackFormatter<T>)formatter;

        return StandardResolver.Instance.GetFormatter<T>();
    }

    public class TypeRedirectingFormatter<TActual, TBase> : IMessagePackFormatter<TActual>
    {
        private readonly IMessagePackFormatter<TBase> baseFormatter;

        public TypeRedirectingFormatter()
        {
            baseFormatter = StandardResolver.Instance.GetFormatter<TBase>()!;
        }

        public void Serialize(ref MessagePackWriter writer, TActual value, MessagePackSerializerOptions options) =>
            baseFormatter.Serialize(ref writer, (TBase)(object)value!, StandardResolver.Options);

        public TActual Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options) =>
            (TActual)(object)baseFormatter.Deserialize(ref reader, StandardResolver.Options)!;
    }
}
