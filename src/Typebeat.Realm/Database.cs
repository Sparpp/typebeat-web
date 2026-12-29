using System.Collections;

namespace Realms
{
    internal sealed class Table
    {
        public readonly ModelInfo Info;
        public readonly List<RealmObjectBase> Items = new List<RealmObjectBase>();
        public readonly Dictionary<object, RealmObjectBase> ByKey = new Dictionary<object, RealmObjectBase>();

        public Table(ModelInfo info)
        {
            Info = info;
        }

        public object? KeyOf(RealmObjectBase item) => Info.PrimaryKey?.Get(item);

        public void Insert(RealmObjectBase item, int index = -1)
        {
            if (index < 0 || index > Items.Count)
                Items.Add(item);
            else
                Items.Insert(index, item);

            if (KeyOf(item) is object key)
                ByKey[key] = item;
        }

        public int Delete(RealmObjectBase item)
        {
            int index = Items.IndexOf(item);
            if (index >= 0) Items.RemoveAt(index);

            if (KeyOf(item) is object key && ByKey.TryGetValue(key, out var existing) && ReferenceEquals(existing, item))
                ByKey.Remove(key);

            return index;
        }

        /// <summary>
        /// Items are copied on enumeration so callers can add or remove while iterating a query.
        /// </summary>
        public IEnumerable<T> Live<T>() => new DeferredEnumerable<T>(() => Items.ToArray().Cast<T>());
    }

    internal sealed class WriteLog
    {
        public readonly List<RealmObjectBase> Added = new List<RealmObjectBase>();
        public readonly List<(RealmObjectBase Item, int Index)> Removed = new List<(RealmObjectBase, int)>();

        /// <summary>The links and lists that removing an object changed, with what they were.</summary>
        public readonly List<(object Item, ModelProperty Property, object? Value)> Unlinked = new List<(object, ModelProperty, object?)>();
    }

    /// <summary>
    /// One in-memory database per path, shared by every <see cref="Realm"/> instance opened on it.
    /// The browser runs the game on a single thread, so there is no locking here.
    /// </summary>
    internal sealed class Database
    {
        private static readonly Dictionary<string, Database> open = new Dictionary<string, Database>();

        public readonly string Path;
        public readonly Realm Instance;
        public ulong SchemaVersion;

        /// <summary>
        /// Increments on every committed write, so cached query snapshots know when to refresh.
        /// </summary>
        public long Version;

        public WriteLog? Current;

        private readonly Dictionary<Type, Table> tables = new Dictionary<Type, Table>();


        private Database(string path, RealmConfigurationBase config)
        {
            Path = path;
            SchemaVersion = config.SchemaVersion;
            Instance = new Realm(this, config, true);
        }

        public static Database Open(RealmConfigurationBase config)
        {
            string path = config.DatabasePath;

            if (!open.TryGetValue(path, out var db))
            {
                open[path] = db = new Database(path, config);

                try
                {
                    var data = BrowserStore.Load?.Invoke(path);
                    if (data != null) Persistence.Load(db, data);
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"Realm stand-in: could not read {path}, starting fresh. {e}");
                    db.tables.Clear();
                }
            }

            return db;
        }

        public static bool Close(string path) => open.Remove(path);

        public IEnumerable<Table> Tables => tables.Values;

        public Table TableFor(Type type)
        {
            if (!tables.TryGetValue(type, out var table))
                tables[type] = table = new Table(ModelInfo.For(type));
            return table;
        }

        public bool HasTable(Type type) => tables.ContainsKey(type);

        #region Writes

        public void Begin()
        {
            if (Current != null)
                throw new InvalidOperationException("The Realm is already in a write transaction");

            Current = new WriteLog();
        }

        public void Commit()
        {
            if (Current == null)
                throw new InvalidOperationException("No write transaction is open.");

            manageReachableObjects();
            Current = null;
            Version++;

            BrowserStore.Changed?.Invoke(Path, () => Persistence.Save(this));
            Subscription.Schedule(this);
        }

        public void Rollback()
        {
            var tx = Current;
            if (tx == null) return;

            Current = null;

            foreach (var item in tx.Added)
            {
                TableFor(item.GetType()).Delete(item);
                item.Owner = null;
            }

            foreach (var (item, index) in Enumerable.Reverse(tx.Removed))
            {
                if (tx.Added.Contains(item)) continue;

                markRemoved(item, false);

                if (!ModelInfo.For(item.GetType()).Embedded)
                    TableFor(item.GetType()).Insert(item, index);
            }

            foreach (var (item, property, value) in Enumerable.Reverse(tx.Unlinked))
                property.Set(item, value);
        }

        private void requireWrite()
        {
            if (Current == null)
                throw new InvalidOperationException("Cannot modify managed objects outside of a write transaction.");
        }

        private bool isStored(RealmObjectBase item) => item.Owner == this && !item.Removed && item.Row == null;

        public RealmObjectBase Add(RealmObjectBase item, bool update)
        {
            requireWrite();

            if (isStored(item))
                return item;

            if (item.Row is RealmObjectBase row && isStored(row))
                return row;

            var info = ModelInfo.For(item.GetType());
            if (info.Embedded)
                throw new InvalidOperationException("Embedded objects can only be added through their parent.");

            var table = TableFor(item.GetType());

            if (table.KeyOf(item) is object key && table.ByKey.TryGetValue(key, out var existing) && !ReferenceEquals(existing, item))
            {
                if (!update)
                    throw new InvalidOperationException($"A {info.Type.Name} with primary key {key} already exists.");

                copyInto(existing, item, update);
                item.Owner = this;
                item.Row = existing;
                return existing;
            }

            item.Owner = this;
            item.Removed = false;
            item.Row = null;
            ownLists(item, info);
            table.Insert(item);
            Current!.Added.Add(item);

            manageChildren(item, update);
            return item;
        }

        /// <summary>
        /// In Realm an object's lists are new ones once it is stored. Whoever holds a list it was made with (a score that was
        /// cloned to be saved shares its files with the clone) does not change what is stored by adding to it.
        /// </summary>
        private static void ownLists(RealmObjectBase item, ModelInfo info)
        {
            foreach (var p in info.Properties)
            {
                if (p.Kind is not (PropertyKind.ValueList or PropertyKind.ObjectList or PropertyKind.EmbeddedList) || p.GetList(item) is not IList list)
                    continue;

                p.Set(item, copyOf(list));
            }
        }

        private static IList copyOf(IList list)
        {
            var copy = (IList)Activator.CreateInstance(list.GetType())!;
            foreach (var element in list) copy.Add(element);
            return copy;
        }

        private void copyInto(RealmObjectBase target, RealmObjectBase source, bool update)
        {
            foreach (var p in ModelInfo.For(target.GetType()).Properties)
            {
                if (p == ModelInfo.For(target.GetType()).PrimaryKey) continue;

                switch (p.Kind)
                {
                    case PropertyKind.ValueList:
                    case PropertyKind.ObjectList:
                    case PropertyKind.EmbeddedList:
                        var from = p.GetList(source);
                        var to = p.GetList(target);
                        if (to == null || from == null || ReferenceEquals(to, from)) break;

                        var values = from.Cast<object?>().ToArray();
                        to.Clear();
                        foreach (var v in values) to.Add(v);
                        break;

                    default:
                        p.Set(target, p.Get(source));
                        break;
                }
            }

            manageChildren(target, update);
        }

        private void manageChildren(object item, bool update)
        {
            foreach (var p in ModelInfo.For(item.GetType()).Properties)
            {
                switch (p.Kind)
                {
                    case PropertyKind.Object:
                        if (p.Get(item) is RealmObjectBase child && !isStored(child))
                        {
                            var managed = Add(child, update);
                            if (!ReferenceEquals(managed, child)) p.Set(item, managed);
                        }

                        break;

                    case PropertyKind.Embedded:
                        if (p.Get(item) is RealmObjectBase embedded)
                        {
                            embedded.Owner = this;
                            embedded.Removed = false;
                            manageChildren(embedded, update);
                        }

                        break;

                    case PropertyKind.ObjectList:
                        if (p.GetList(item) is IList list)
                        {
                            for (int i = 0; i < list.Count; i++)
                            {
                                if (list[i] is RealmObjectBase element && !isStored(element))
                                {
                                    var managed = Add(element, update);
                                    if (!ReferenceEquals(managed, element)) list[i] = managed;
                                }
                            }
                        }

                        break;

                    case PropertyKind.EmbeddedList:
                        if (p.GetList(item) is IList embeddedList)
                        {
                            foreach (var element in embeddedList.OfType<RealmObjectBase>())
                            {
                                element.Owner = this;
                                element.Removed = false;
                                manageChildren(element, update);
                            }
                        }

                        break;
                }
            }
        }

        /// <summary>
        /// Realm adds an unmanaged object as soon as a managed object or list refers to it.
        /// Without property interception that is done at commit, by walking what is stored.
        /// </summary>
        private void manageReachableObjects()
        {
            foreach (var table in tables.Values.ToArray())
            {
                if (table.Info.Properties.All(p => p.Kind == PropertyKind.Value || p.Kind == PropertyKind.ValueList))
                    continue;

                foreach (var item in table.Items.ToArray())
                    manageChildren(item, true);
            }
        }

        public void Remove(RealmObjectBase item)
        {
            requireWrite();

            if (item.Owner != this || item.Removed)
                throw new ArgumentException("Object is not managed by this Realm.");

            if (ModelInfo.For(item.GetType()).Embedded)
            {
                Current!.Removed.Add((item, -1));
                detachEmbedded(item);
                markRemoved(item, true);
                return;
            }

            int index = TableFor(item.GetType()).Delete(item);
            Current!.Removed.Add((item, index));
            markRemoved(item, true);
            unlink(item);
        }

        private static void markRemoved(RealmObjectBase item, bool removed)
        {
            item.Removed = removed;

            foreach (var p in ModelInfo.For(item.GetType()).Properties)
            {
                if (p.Kind == PropertyKind.Embedded && p.Get(item) is RealmObjectBase embedded)
                    markRemoved(embedded, removed);
                else if (p.Kind == PropertyKind.EmbeddedList && p.GetList(item) is IList list)
                    foreach (var e in list.OfType<RealmObjectBase>())
                        markRemoved(e, removed);
            }
        }

        /// <summary>
        /// Removing an object clears links to it, as Realm does.
        /// </summary>
        private void unlink(RealmObjectBase removed)
        {
            var type = removed.GetType();

            foreach (var table in tables.Values)
            {
                if (!table.Info.Properties.Any(p => p.Kind is PropertyKind.Object or PropertyKind.ObjectList or PropertyKind.Embedded or PropertyKind.EmbeddedList))
                    continue;

                foreach (var item in table.Items)
                    unlinkFrom(item, removed, type);
            }
        }

        /// <summary>
        /// Takes an object out of a list, which is another one from then on: whoever is going through it goes through all of
        /// it, as Realm lets them while it is written to.
        /// </summary>
        private void takeOut(object item, ModelProperty property, IList list, RealmObjectBase removed)
        {
            var rest = copyOf(list);
            while (rest.Contains(removed)) rest.Remove(removed);
            setLink(item, property, rest);
        }

        private void setLink(object item, ModelProperty property, object? value)
        {
            Current!.Unlinked.Add((item, property, property.Get(item)));
            property.Set(item, value);
        }

        private void unlinkFrom(object item, RealmObjectBase removed, Type removedType)
        {
            foreach (var p in ModelInfo.For(item.GetType()).Properties)
            {
                switch (p.Kind)
                {
                    case PropertyKind.Object:
                        if (p.ValueType.IsAssignableFrom(removedType) && ReferenceEquals(p.Get(item), removed))
                            setLink(item, p, null);
                        break;

                    case PropertyKind.ObjectList:
                        if (p.ElementType!.IsAssignableFrom(removedType) && p.GetList(item) is IList list && list.Contains(removed))
                            takeOut(item, p, list, removed);
                        break;

                    case PropertyKind.Embedded:
                        if (p.Get(item) is RealmObjectBase embedded)
                            unlinkFrom(embedded, removed, removedType);
                        break;

                    case PropertyKind.EmbeddedList:
                        if (p.GetList(item) is IList embeddedList)
                            foreach (var e in embeddedList.OfType<RealmObjectBase>())
                                unlinkFrom(e, removed, removedType);
                        break;
                }
            }
        }

        private void detachEmbedded(RealmObjectBase embedded)
        {
            foreach (var table in tables.Values)
            {
                foreach (var item in table.Items)
                    detachEmbeddedFrom(item, embedded);
            }
        }

        private bool detachEmbeddedFrom(object item, RealmObjectBase embedded)
        {
            foreach (var p in ModelInfo.For(item.GetType()).Properties)
            {
                if (p.Kind == PropertyKind.Embedded)
                {
                    var value = p.Get(item);
                    if (ReferenceEquals(value, embedded))
                    {
                        setLink(item, p, null);
                        return true;
                    }

                    if (value != null && detachEmbeddedFrom(value, embedded)) return true;
                }
                else if (p.Kind == PropertyKind.EmbeddedList && p.GetList(item) is IList list)
                {
                    if (list.Contains(embedded))
                    {
                        takeOut(item, p, list, embedded);
                        return true;
                    }

                    foreach (var e in list)
                        if (e != null && detachEmbeddedFrom(e, embedded)) return true;
                }
            }

            return false;
        }

        public void RemoveAll(Type type)
        {
            requireWrite();

            if (!tables.TryGetValue(type, out var table)) return;

            foreach (var item in table.Items.ToArray())
                Remove(item);
        }

        public void RemoveEverything()
        {
            requireWrite();

            foreach (var table in tables.Values.ToArray())
                RemoveAll(table.Info.Type);
        }

        #endregion

        public RealmObjectBase? Find(Type type, object? key)
        {
            if (key == null || !tables.TryGetValue(type, out var table)) return null;

            return table.ByKey.GetValueOrDefault(key);
        }

        /// <summary>
        /// Who refers to what, by type and property, while <see cref="WhileUnchanged{T}"/> runs.
        /// </summary>
        private Dictionary<(Type, string), object>? referrers;

        /// <summary>
        /// Runs something that only reads and may ask many objects for what refers to them, for which every stored object is
        /// then gone through once instead of once per question.
        /// </summary>
        public T WhileUnchanged<T>(Func<T> read)
        {
            if (referrers != null) return read();

            referrers = new Dictionary<(Type, string), object>();

            try
            {
                return read();
            }
            finally
            {
                referrers = null;
            }
        }

        /// <summary>
        /// Objects of type <typeparamref name="T"/>, stored or embedded anywhere, whose property <paramref name="property"/> refers to <paramref name="target"/>.
        /// </summary>
        public IEnumerable<T> FindReferrers<T>(RealmObjectBase target, string property)
        {
            if (referrers != null)
            {
                if (!referrers.TryGetValue((typeof(T), property), out object? all))
                    referrers[(typeof(T), property)] = all = allReferrers<T>(property);

                return ((Dictionary<object, List<T>>)all).GetValueOrDefault(target) ?? [];
            }

            var results = new List<T>();

            foreach (var (item, linked) in linksOf<T>(property))
            {
                if (ReferenceEquals(linked, target) && !(results.Count > 0 && ReferenceEquals(results[^1], item)))
                    results.Add(item);
            }

            return results;
        }

        private Dictionary<object, List<T>> allReferrers<T>(string property)
        {
            var all = new Dictionary<object, List<T>>(ReferenceEqualityComparer.Instance);

            foreach (var (item, linked) in linksOf<T>(property))
            {
                if (!all.TryGetValue(linked, out var results))
                    all[linked] = results = new List<T>();

                if (!(results.Count > 0 && ReferenceEquals(results[^1], item)))
                    results.Add(item);
            }

            return all;
        }

        /// <summary>Every link that objects of type <typeparamref name="T"/>, stored or embedded anywhere, have in a property.</summary>
        private IEnumerable<(T Item, object Linked)> linksOf<T>(string property)
        {
            bool embedded = typeof(IEmbeddedObject).IsAssignableFrom(typeof(T));

            foreach (var table in tables.Values.ToArray())
            {
                if (!embedded && !typeof(T).IsAssignableFrom(table.Info.Type)) continue;

                foreach (var stored in table.Items.ToArray())
                {
                    foreach (object item in embedded ? embeddedIn(stored) : [stored])
                    {
                        if (item is not T match || ModelInfo.For(item.GetType()).Find(property) is not ModelProperty p) continue;

                        if (p.Kind == PropertyKind.ObjectList)
                        {
                            foreach (object? linked in p.GetList(item) ?? Array.Empty<object>())
                                if (linked != null) yield return (match, linked);
                        }
                        else if (p.Get(item) is object linked)
                            yield return (match, linked);
                    }
                }
            }
        }

        private static IEnumerable<object> embeddedIn(object item)
        {
            foreach (var p in ModelInfo.For(item.GetType()).Properties)
            {
                if (p.Kind == PropertyKind.Embedded && p.Get(item) is object value)
                {
                    yield return value;
                    foreach (object e in embeddedIn(value)) yield return e;
                }
                else if (p.Kind == PropertyKind.EmbeddedList && p.GetList(item) is IList list)
                {
                    foreach (object? element in list)
                    {
                        if (element == null) continue;

                        yield return element;
                        foreach (object e in embeddedIn(element)) yield return e;
                    }
                }
            }
        }
    }
}
