using Realms.Schema;

namespace Realms
{
    /// <summary>
    /// Migrations only run against databases written by an older client. The browser store starts fresh,
    /// so these exist for the client's migration code to compile and are never reached.
    /// </summary>
    public class Migration
    {
        public Realm OldRealm => throw new NotSupportedException();
        public Realm NewRealm => throw new NotSupportedException();

        public bool RemoveType(string typeName) => false;

        public void RenameProperty(string typeName, string oldPropertyName, string newPropertyName)
        {
        }
    }

    public readonly struct DynamicObjectApi
    {
        private readonly RealmObjectBase owner;

        internal DynamicObjectApi(RealmObjectBase owner)
        {
            this.owner = owner;
        }

        public T Get<T>(string propertyName)
        {
            var value = ModelInfo.For(owner.GetType()).Find(propertyName)?.Get(owner)
                        ?? owner.GetType().GetProperty(propertyName)?.GetValue(owner);
            return value is T t ? t : default!;
        }

        public RealmValue Get(string propertyName) => RealmValue.Create(Get<object>(propertyName));

        public bool TryGet(string propertyName, out RealmValue value)
        {
            value = Get(propertyName);
            return true;
        }

        public void Set(string propertyName, RealmValue value) => ModelInfo.For(owner.GetType()).Find(propertyName)?.Set(owner, value.AsAny());

        public IList<T> GetList<T>(string propertyName) => Get<IList<T>>(propertyName);

        public IQueryable<IRealmObjectBase> GetBacklinks(string propertyName) => Array.Empty<IRealmObjectBase>().AsQueryable();
    }

    public enum RealmValueType
    {
        Null,
        Int,
        Bool,
        String,
        Data,
        Date,
        Float,
        Double,
        Decimal128,
        ObjectId,
        Guid,
        Object,
    }

    public readonly struct RealmValue : IEquatable<RealmValue>
    {
        private readonly object? value;

        private RealmValue(object? value)
        {
            this.value = value;
        }

        internal static RealmValue Create(object? value) => new RealmValue(value);

        public static RealmValue Null => default;

        public RealmValueType Type => value switch
        {
            null => RealmValueType.Null,
            int or long or short or byte => RealmValueType.Int,
            bool => RealmValueType.Bool,
            string => RealmValueType.String,
            byte[] => RealmValueType.Data,
            DateTimeOffset => RealmValueType.Date,
            float => RealmValueType.Float,
            double => RealmValueType.Double,
            decimal => RealmValueType.Decimal128,
            Guid => RealmValueType.Guid,
            _ => RealmValueType.Object,
        };

        public object? AsAny() => value;

        public T As<T>() => value is T t ? t : (T)Convert.ChangeType(value, typeof(T))!;

        public bool Equals(RealmValue other) => Equals(value, other.value);

        public override bool Equals(object? obj) => obj is RealmValue other && Equals(other);

        public override int GetHashCode() => value?.GetHashCode() ?? 0;

        public override string ToString() => value?.ToString() ?? "<null>";

        public static implicit operator RealmValue(string? v) => new RealmValue(v);
        public static implicit operator RealmValue(bool v) => new RealmValue(v);
        public static implicit operator RealmValue(bool? v) => new RealmValue(v);
        public static implicit operator RealmValue(int v) => new RealmValue(v);
        public static implicit operator RealmValue(int? v) => new RealmValue(v);
        public static implicit operator RealmValue(long v) => new RealmValue(v);
        public static implicit operator RealmValue(long? v) => new RealmValue(v);
        public static implicit operator RealmValue(float v) => new RealmValue(v);
        public static implicit operator RealmValue(float? v) => new RealmValue(v);
        public static implicit operator RealmValue(double v) => new RealmValue(v);
        public static implicit operator RealmValue(double? v) => new RealmValue(v);
        public static implicit operator RealmValue(decimal v) => new RealmValue(v);
        public static implicit operator RealmValue(DateTimeOffset v) => new RealmValue(v);
        public static implicit operator RealmValue(DateTimeOffset? v) => new RealmValue(v);
        public static implicit operator RealmValue(Guid v) => new RealmValue(v);
        public static implicit operator RealmValue(Guid? v) => new RealmValue(v);
        public static implicit operator RealmValue(byte[]? v) => new RealmValue(v);
        public static implicit operator RealmValue(RealmObjectBase? v) => new RealmValue(v);

        public static explicit operator string?(RealmValue v) => v.value as string;
        public static explicit operator bool(RealmValue v) => Convert.ToBoolean(v.value);
        public static explicit operator bool?(RealmValue v) => v.value == null ? null : Convert.ToBoolean(v.value);
        public static explicit operator int(RealmValue v) => Convert.ToInt32(v.value);
        public static explicit operator int?(RealmValue v) => v.value == null ? null : Convert.ToInt32(v.value);
        public static explicit operator long(RealmValue v) => Convert.ToInt64(v.value);
        public static explicit operator long?(RealmValue v) => v.value == null ? null : Convert.ToInt64(v.value);
        public static explicit operator float(RealmValue v) => Convert.ToSingle(v.value);
        public static explicit operator float?(RealmValue v) => v.value == null ? null : Convert.ToSingle(v.value);
        public static explicit operator double(RealmValue v) => Convert.ToDouble(v.value);
        public static explicit operator double?(RealmValue v) => v.value == null ? null : Convert.ToDouble(v.value);
        public static explicit operator DateTimeOffset(RealmValue v) => (DateTimeOffset)v.value!;
        public static explicit operator DateTimeOffset?(RealmValue v) => (DateTimeOffset?)v.value;
        public static explicit operator Guid(RealmValue v) => (Guid)v.value!;
        public static explicit operator Guid?(RealmValue v) => (Guid?)v.value;
        public static explicit operator byte[]?(RealmValue v) => v.value as byte[];
        public static explicit operator RealmObjectBase?(RealmValue v) => v.value as RealmObjectBase;

        public static bool operator ==(RealmValue left, RealmValue right) => left.Equals(right);
        public static bool operator !=(RealmValue left, RealmValue right) => !left.Equals(right);
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class WovenAttribute : Attribute
    {
        public WovenAttribute(Type helperType)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class WovenPropertyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class WovenAssemblyAttribute : Attribute
    {
    }
}

namespace Realms.Schema
{
    public enum PropertyType
    {
        Int = 0,
        Bool = 1,
        String = 2,
        Data = 3,
        Date = 4,
        Float = 5,
        Double = 6,
        Object = 7,
        RealmValue = 9,
        ObjectId = 10,
        Decimal = 11,
        Guid = 12,
        LinkingObjects = 8,
        Nullable = 64,
        Array = 128,
        Set = 256,
        Dictionary = 512,
    }

    public readonly struct Property
    {
        public string Name { get; init; }
        public PropertyType Type { get; init; }
        public string? ObjectType { get; init; }
        public bool IsPrimaryKey { get; init; }
    }

    public class ObjectSchema : IEnumerable<Property>
    {
        public string Name { get; init; } = string.Empty;

        public int Count => 0;

        public bool TryFindProperty(string name, out Property property)
        {
            property = default;
            return false;
        }

        public IEnumerator<Property> GetEnumerator() => Enumerable.Empty<Property>().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public class RealmSchema : IEnumerable<ObjectSchema>
    {
        public int Count => 0;

        public ObjectSchema? Find(string name) => null;

        public bool TryFindObjectSchema(string name, out ObjectSchema? schema)
        {
            schema = null;
            return false;
        }

        public static void AddDefaultTypes(IEnumerable<Type> types)
        {
        }

        public IEnumerator<ObjectSchema> GetEnumerator() => Enumerable.Empty<ObjectSchema>().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
