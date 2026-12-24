using System.Collections;
using System.ComponentModel;
using System.Reflection;
using Realms.Schema;

namespace Realms
{
    public interface IRealmObjectBase
    {
        Realm? Realm { get; }
        bool IsManaged { get; }
        bool IsValid { get; }
        bool IsFrozen { get; }
        ObjectSchema? ObjectSchema { get; }
        DynamicObjectApi DynamicApi { get; }
        int BacklinksCount { get; }
    }

    public interface IRealmObject : IRealmObjectBase
    {
    }

    public interface IEmbeddedObject : IRealmObjectBase
    {
    }

    public interface IAsymmetricObject : IRealmObjectBase
    {
    }

    /// <summary>
    /// The base of every model. A model is "managed" while it belongs to an in-memory <see cref="Database"/>;
    /// there is no native row behind it, so the managed object is the stored object.
    /// </summary>
    public abstract class RealmObjectBase : IRealmObjectBase, INotifyPropertyChanged
    {
        internal Database? Owner;
        internal bool Removed;

        /// <summary>
        /// The stored object with this one's key, when that was there before this one was added. Realm makes an object that
        /// is added a second time a handle on the row that is there; here, whatever links to it is linked to the row.
        /// </summary>
        internal RealmObjectBase? Row;

        [Ignored]
        public Realm? Realm => Owner == null || Removed ? null : Owner.Instance;

        [Ignored]
        public bool IsManaged => Owner != null;

        [Ignored]
        public bool IsValid => !Removed;

        [Ignored]
        public bool IsFrozen => false;

        [Ignored]
        public ObjectSchema? ObjectSchema => null;

        [Ignored]
        public DynamicObjectApi DynamicApi => new DynamicObjectApi(this);

        [Ignored]
        public int BacklinksCount => 0;

        public event PropertyChangedEventHandler? PropertyChanged;

        protected virtual void OnPropertyChanged(string? propertyName)
        {
        }

        protected void RaisePropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            OnPropertyChanged(propertyName);
        }

        /// <summary>
        /// The objects of type <typeparamref name="T"/> whose property named by this object's
        /// <see cref="BacklinkAttribute"/> refers to this object.
        /// </summary>
        protected IQueryable<T> GetBacklinks<T>(string propertyName)
            where T : IRealmObjectBase
        {
            var property = GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            string source = property?.GetCustomAttribute<BacklinkAttribute>()?.Property
                            ?? throw new InvalidOperationException($"{GetType().Name}.{propertyName} is not a backlink.");

            if (Owner == null || Removed)
                return Array.Empty<T>().AsQueryable();

            var db = Owner;
            var self = this;
            return new EnumerableQuery<T>(new DeferredEnumerable<T>(() => db.FindReferrers<T>(self, source)));
        }

        public RealmValue GetValue(string propertyName) => RealmValue.Create(ModelInfo.For(GetType()).Find(propertyName)?.Get(this));

        public void SetValue(string propertyName, RealmValue value) => ModelInfo.For(GetType()).Find(propertyName)?.Set(this, value.AsAny());

        public void SetValueUnique(string propertyName, RealmValue value) => SetValue(propertyName, value);

        public IList<T> GetListValue<T>(string propertyName) => (IList<T>)ModelInfo.For(GetType()).Find(propertyName)!.Get(this)!;
    }

    public abstract class RealmObject : RealmObjectBase, IRealmObject
    {
    }

    public abstract class EmbeddedObject : RealmObjectBase, IEmbeddedObject
    {
    }

    public abstract class AsymmetricObject : RealmObjectBase, IAsymmetricObject
    {
    }

    internal sealed class DeferredEnumerable<T> : IEnumerable<T>
    {
        private readonly Func<IEnumerable<T>> source;

        public DeferredEnumerable(Func<IEnumerable<T>> source)
        {
            this.source = source;
        }

        public IEnumerator<T> GetEnumerator() => source().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal enum PropertyKind
    {
        Value,
        Object,
        Embedded,
        ValueList,
        ObjectList,
        EmbeddedList,
    }

    internal sealed class ModelProperty
    {
        public readonly PropertyInfo Info;
        public readonly PropertyKind Kind;
        public readonly Type ValueType;
        public readonly Type? ElementType;
        private readonly FieldInfo? backingField;
        private readonly MethodInfo? setter;

        public string Name => Info.Name;

        public ModelProperty(PropertyInfo info, PropertyKind kind, Type valueType, Type? elementType, FieldInfo? backingField)
        {
            Info = info;
            Kind = kind;
            ValueType = valueType;
            ElementType = elementType;
            this.backingField = backingField;
            setter = info.GetSetMethod(true);
        }

        public object? Get(object target) => backingField != null ? backingField.GetValue(target) : Info.GetValue(target);

        public void Set(object target, object? value)
        {
            if (setter != null)
                setter.Invoke(target, new[] { value });
            else
                backingField?.SetValue(target, value);
        }

        public IList? GetList(object target) => Get(target) as IList;
    }

    internal sealed class ModelInfo
    {
        private static readonly Dictionary<Type, ModelInfo> cache = new Dictionary<Type, ModelInfo>();

        public readonly Type Type;
        public readonly bool Embedded;
        public readonly ModelProperty? PrimaryKey;
        public readonly ModelProperty[] Properties;
        private readonly Dictionary<string, ModelProperty> byName;

        public static ModelInfo For(Type type)
        {
            lock (cache)
            {
                if (!cache.TryGetValue(type, out var info))
                    cache[type] = info = new ModelInfo(type);
                return info;
            }
        }

        public static bool IsModel(Type type) => typeof(RealmObjectBase).IsAssignableFrom(type);

        public ModelProperty? Find(string name) => byName.GetValueOrDefault(name);

        private ModelInfo(Type type)
        {
            Type = type;
            Embedded = typeof(IEmbeddedObject).IsAssignableFrom(type);

            var properties = new List<ModelProperty>();

            for (var t = type; t != null && t != typeof(RealmObjectBase) && t != typeof(object); t = t.BaseType)
            {
                foreach (var p in t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (p.GetIndexParameters().Length > 0) continue;
                    if (p.IsDefined(typeof(IgnoredAttribute), true) || p.IsDefined(typeof(BacklinkAttribute), true)) continue;
                    if (properties.Any(existing => existing.Name == p.Name)) continue;

                    // Realm stores automatic properties only; computed ones are left alone.
                    var field = t.GetField($"<{p.Name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (field == null) continue;

                    var kind = classify(p.PropertyType, out var element);
                    if (kind == null) continue;

                    properties.Add(new ModelProperty(p, kind.Value, p.PropertyType, element, field));
                }
            }

            Properties = properties.ToArray();
            byName = Properties.ToDictionary(p => p.Name);
            PrimaryKey = Properties.FirstOrDefault(p => p.Info.IsDefined(typeof(PrimaryKeyAttribute), true));
        }

        private static PropertyKind? classify(Type type, out Type? element)
        {
            element = null;

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IList<>))
            {
                element = type.GetGenericArguments()[0];
                if (typeof(IEmbeddedObject).IsAssignableFrom(element)) return PropertyKind.EmbeddedList;
                if (typeof(IRealmObjectBase).IsAssignableFrom(element)) return PropertyKind.ObjectList;
                return IsValue(element) ? PropertyKind.ValueList : null;
            }

            if (typeof(IEmbeddedObject).IsAssignableFrom(type)) return PropertyKind.Embedded;
            if (typeof(IRealmObjectBase).IsAssignableFrom(type)) return PropertyKind.Object;
            return IsValue(type) ? PropertyKind.Value : null;
        }

        public static bool IsValue(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid)
                   || type == typeof(DateTimeOffset) || type == typeof(DateTime) || type == typeof(byte[]) || type == typeof(RealmValue);
        }
    }
}
