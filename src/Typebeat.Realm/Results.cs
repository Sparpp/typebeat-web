using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Realms.Schema;

namespace Realms
{
    public delegate void NotificationCallbackDelegate<in T>(IRealmCollection<T> sender, ChangeSet? changes);

    public interface IRealmCollection<out T> : IReadOnlyList<T>, INotifyCollectionChanged, INotifyPropertyChanged
    {
        int IndexOf(object? item);
        bool Contains(object? item);
        bool IsValid { get; }
        Realm Realm { get; }
        ObjectSchema? ObjectSchema { get; }
        bool IsFrozen { get; }
        IRealmCollection<T> Freeze();
        IDisposable SubscribeForNotifications(NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathCollection = null);
    }

    public class ChangeSet
    {
        public int[] InsertedIndices { get; }
        public int[] ModifiedIndices { get; }
        public int[] NewModifiedIndices { get; }
        public int[] DeletedIndices { get; }
        public Move[] Moves { get; }
        public bool IsCleared { get; }

        internal ChangeSet(int[] inserted, int[] modified, int[] newModified, int[] deleted, bool cleared = false)
        {
            InsertedIndices = inserted;
            ModifiedIndices = modified;
            NewModifiedIndices = newModified;
            DeletedIndices = deleted;
            Moves = Array.Empty<Move>();
            IsCleared = cleared;
        }

        internal bool Empty => InsertedIndices.Length == 0 && ModifiedIndices.Length == 0 && DeletedIndices.Length == 0 && !IsCleared;

        public readonly struct Move
        {
            public int From { get; }
            public int To { get; }

            internal Move(int from, int to)
            {
                From = from;
                To = to;
            }
        }
    }

    public class KeyPathsCollection : IEnumerable<KeyPath>
    {
        private readonly KeyPath[] paths;

        private KeyPathsCollection(KeyPath[] paths)
        {
            this.paths = paths;
        }

        public static KeyPathsCollection Of(params KeyPath[] paths) => new KeyPathsCollection(paths);

        public static KeyPathsCollection Shallow => new KeyPathsCollection(Array.Empty<KeyPath>());

        public static KeyPathsCollection Full => new KeyPathsCollection(Array.Empty<KeyPath>());

        public static KeyPathsCollection Default => Full;

        public static implicit operator KeyPathsCollection(string[] paths) => new KeyPathsCollection(paths.Select(p => new KeyPath(p)).ToArray());

        public static implicit operator KeyPathsCollection(List<string> paths) => new KeyPathsCollection(paths.Select(p => new KeyPath(p)).ToArray());

        public IEnumerator<KeyPath> GetEnumerator() => ((IEnumerable<KeyPath>)paths).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public readonly struct KeyPath
    {
        public string? Path { get; }

        public KeyPath(string path)
        {
            Path = path;
        }

        public static implicit operator KeyPath(string path) => new KeyPath(path);
    }

    /// <summary>
    /// A query over the in-memory store that also behaves as a live <see cref="IRealmCollection{T}"/>.
    /// </summary>
    internal sealed class RealmResults<T> : IOrderedQueryable<T>, IRealmCollection<T>
    {
        internal readonly Database? Db;
        private readonly IQueryable<T> query;
        private readonly T[]? frozen;

        private T[]? snapshot;
        private long snapshotVersion = -1;

        public RealmResults(Database? db, IQueryable<T> query, T[]? frozen = null)
        {
            Db = db;
            this.query = query;
            this.frozen = frozen;
        }

        public Type ElementType => typeof(T);
        public Expression Expression => query.Expression;
        public IQueryProvider Provider => new ResultsProvider(Db, query.Provider);

        internal T[] Snapshot
        {
            get
            {
                if (frozen != null) return frozen;

                long version = Db?.Version ?? 0;

                if (snapshot == null || snapshotVersion != version)
                {
                    snapshot = query.ToArray();
                    snapshotVersion = version;
                }

                return snapshot;
            }
        }

        internal void SetSnapshot(T[] items)
        {
            snapshot = items;
            snapshotVersion = Db?.Version ?? 0;
        }

        public IEnumerator<T> GetEnumerator() => frozen != null ? ((IEnumerable<T>)frozen).GetEnumerator() : query.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public int Count => Snapshot.Length;

        public T this[int index] => Snapshot[index];

        public int IndexOf(object? item) => item is T t ? Array.IndexOf(Snapshot, t) : -1;

        public bool Contains(object? item) => IndexOf(item) >= 0;

        public bool IsValid => true;

        public Realm Realm => Db?.Instance ?? throw new InvalidOperationException("This collection does not belong to a Realm.");

        public ObjectSchema? ObjectSchema => null;

        public bool IsFrozen => frozen != null;

        public IRealmCollection<T> Freeze() => new RealmResults<T>(Db, query, Snapshot.ToArray());

        public IDisposable SubscribeForNotifications(NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathCollection = null)
            => Subscription.Add(Db, this, callback);

        public event NotifyCollectionChangedEventHandler? CollectionChanged
        {
            add { }
            remove { }
        }

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { }
            remove { }
        }
    }

    internal sealed class ResultsProvider : IQueryProvider
    {
        private readonly Database? db;
        private readonly IQueryProvider inner;

        public ResultsProvider(Database? db, IQueryProvider inner)
        {
            this.db = db;
            this.inner = inner;
        }

        public IQueryable CreateQuery(Expression expression)
        {
            var created = inner.CreateQuery(expression);
            var type = typeof(RealmResults<>).MakeGenericType(created.ElementType);
            var queryType = typeof(IQueryable<>).MakeGenericType(created.ElementType);
            return (IQueryable)Activator.CreateInstance(type, db, created, null)!;
        }

        public IQueryable<TElement> CreateQuery<TElement>(Expression expression) => new RealmResults<TElement>(db, inner.CreateQuery<TElement>(expression));

        public object? Execute(Expression expression) => inner.Execute(expression);

        public TResult Execute<TResult>(Expression expression) => inner.Execute<TResult>(expression);
    }

    /// <summary>
    /// A change subscription. Deliveries are diffed against the previous result list and posted to the
    /// synchronisation context the subscription was made on, after each committed write.
    /// </summary>
    internal abstract class Subscription : IDisposable
    {
        // The browser has one database and one thread, so every subscription is checked after any commit.
        private static readonly List<Subscription> all = new List<Subscription>();
        private static bool scheduled;

        protected readonly SynchronizationContext? Context;
        public bool Disposed { get; private set; }
        protected bool Initialised;

        protected Subscription()
        {
            Context = SynchronizationContext.Current;
        }

        public static IDisposable Add<T>(Database? db, RealmResults<T> results, NotificationCallbackDelegate<T> callback)
        {
            var subscription = new Subscription<T>(results, callback);
            all.Add(subscription);
            Schedule(db);
            return subscription;
        }

        public static void Schedule(Database? db)
        {
            if (scheduled) return;

            scheduled = true;

            var context = all.LastOrDefault(s => s.Context != null && !s.Disposed)?.Context ?? SynchronizationContext.Current;

            if (context != null)
                context.Post(_ => Deliver(db), null);
            else
                ThreadPool.QueueUserWorkItem(_ => Deliver(db));
        }

        public static bool Deliver(Database? db)
        {
            scheduled = false;

            bool any = PropertyWatch.Deliver();
            var hashes = new ValueHashes();

            foreach (var subscription in all.ToArray())
            {
                if (subscription.Disposed) continue;

                try
                {
                    any |= subscription.Check(hashes);
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"Realm stand-in: a change notification failed: {e}");
                }
            }

            all.RemoveAll(s => s.Disposed);
            return any;
        }

        protected abstract bool Check(ValueHashes hashes);

        public void Dispose() => Disposed = true;
    }

    /// <summary>
    /// The objects somebody listens to the properties of, with the values that were last seen of them.
    /// </summary>
    internal static class PropertyWatch
    {
        private static readonly Dictionary<RealmObjectBase, object?[]> watched = new Dictionary<RealmObjectBase, object?[]>(ReferenceEqualityComparer.Instance);

        public static void Start(RealmObjectBase item) => watched[item] = valuesOf(item);

        public static void Stop(RealmObjectBase item) => watched.Remove(item);

        private static IEnumerable<ModelProperty> propertiesOf(RealmObjectBase item)
            => ModelInfo.For(item.GetType()).Properties.Where(p => p.Kind is PropertyKind.Value or PropertyKind.Object or PropertyKind.Embedded);

        private static object?[] valuesOf(RealmObjectBase item) => propertiesOf(item).Select(p => p.Get(item)).ToArray();

        /// <summary>Tells of every property that changed. Returns whether there were any.</summary>
        public static bool Deliver()
        {
            bool any = false;

            foreach (var (item, before) in watched.ToArray())
            {
                if (item.Removed || !watched.ContainsKey(item)) continue;

                var now = valuesOf(item);
                watched[item] = now;

                var changed = propertiesOf(item).Where((p, i) => p.Kind == PropertyKind.Value ? !Equals(before[i], now[i]) : !ReferenceEquals(before[i], now[i]));

                foreach (var property in changed.ToArray())
                {
                    any = true;

                    try
                    {
                        item.ReportPropertyChanged(property.Name);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"Realm stand-in: a change notification failed: {e}");
                    }
                }
            }

            return any;
        }
    }

    internal sealed class Subscription<T> : Subscription
    {
        private readonly RealmResults<T> results;
        private readonly NotificationCallbackDelegate<T> callback;
        private T[] last = Array.Empty<T>();
        private int[] lastHashes = Array.Empty<int>();

        public Subscription(RealmResults<T> results, NotificationCallbackDelegate<T> callback)
        {
            this.results = results;
            this.callback = callback;
        }

        protected override bool Check(ValueHashes valueHashes)
        {
            var current = results.IsFrozen ? results.Snapshot : results.ToArray();
            var hashes = current.Select(item => valueHashes.Of(item)).ToArray();
            results.SetSnapshot(current);

            if (!Initialised)
            {
                Initialised = true;
                last = current;
                lastHashes = hashes;
                callback(results, null);
                return true;
            }

            var changes = diff(last, lastHashes, current, hashes);
            last = current;
            lastHashes = hashes;

            if (changes.Empty) return false;

            callback(results, changes);
            return true;
        }

        private static ChangeSet diff(T[] before, int[] beforeHashes, T[] after, int[] afterHashes)
        {
            var afterIndex = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < after.Length; i++)
                if (after[i] is object a) afterIndex.TryAdd(a, i);

            var beforeIndex = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < before.Length; i++)
                if (before[i] is object b) beforeIndex.TryAdd(b, i);

            // Where each object that is still there went, or -1.
            var kept = new int[before.Length];
            for (int i = 0; i < before.Length; i++)
                kept[i] = before[i] is object item && afterIndex.TryGetValue(item, out int j) ? j : -1;

            var inserted = moved(kept);

            var deleted = new List<int>();
            var modified = new List<int>();
            var newModified = new List<int>();

            for (int i = 0; i < before.Length; i++)
            {
                int j = kept[i];

                if (j < 0 || inserted.Contains(j))
                {
                    deleted.Add(i);
                    continue;
                }

                if (beforeHashes[i] != afterHashes[j])
                {
                    modified.Add(i);
                    newModified.Add(j);
                }
            }

            for (int j = 0; j < after.Length; j++)
                if (after[j] is not object item || !beforeIndex.ContainsKey(item))
                    inserted.Add(j);

            return new ChangeSet(inserted.Order().ToArray(), modified.ToArray(), newModified.ToArray(), deleted.ToArray(),
                cleared: before.Length > 0 && after.Length == 0);
        }

        /// <summary>
        /// The new indices of the objects that changed places, which Realm reports as deleted and inserted: those outside the
        /// longest run of objects that are still in the same order.
        /// </summary>
        /// <param name="kept">The new index of each object, in the old order; negative for one that is gone.</param>
        private static HashSet<int> moved(int[] kept)
        {
            var result = new HashSet<int>();
            int last = -1;
            bool sameOrder = true;

            foreach (int j in kept)
            {
                if (j < 0) continue;

                sameOrder &= j > last;
                last = j;
            }

            if (sameOrder) return result;

            // ends[n]: where the run of n + 1 objects ends that ends the earliest in the new order.
            var ends = new List<int>();
            var previous = new int[kept.Length];

            for (int i = 0; i < kept.Length; i++)
            {
                if (kept[i] < 0) continue;

                int n = ends.FindIndex(e => kept[e] >= kept[i]);
                if (n < 0) n = ends.Count;

                previous[i] = n > 0 ? ends[n - 1] : -1;

                if (n == ends.Count) ends.Add(i);
                else ends[n] = i;

                result.Add(kept[i]);
            }

            for (int i = ends[^1]; i >= 0; i = previous[i])
                result.Remove(kept[i]);

            return result;
        }
    }

    /// <summary>
    /// Hashes of objects' stored values, used to report modifications. As in Realm, an object also counts as modified when
    /// one it links to is (see <see cref="ModelProperty.Followed"/>). One instance serves one delivery, in which each object
    /// is read once: this goes through the whole library after every write, on the thread that draws.
    /// </summary>
    internal sealed class ValueHashes
    {
        private static long deliveries;

        private readonly long delivery = ++deliveries;

        public int Of(object? item)
        {
            if (item is not RealmObjectBase model) return item?.GetHashCode() ?? 0;

            if (model.Hashed.Delivery == delivery) return model.Hashed.Value;

            // Objects that link to each other in a circle come back here and find this.
            model.Hashed = (delivery, 0);

            int hash = model.Removed ? 1 : 0;

            foreach (var p in ModelInfo.For(model.GetType()).Properties)
            {
                switch (p.Kind)
                {
                    case PropertyKind.Value:
                        add(p.HashOf(model));
                        break;

                    case PropertyKind.Object:
                    case PropertyKind.Embedded:
                        add(ofLink(p, p.Get(model)));
                        break;

                    case PropertyKind.ValueList:
                    case PropertyKind.ObjectList:
                    case PropertyKind.EmbeddedList:
                        var list = p.GetList(model);
                        add(list?.Count ?? -1);

                        if (list == null || list.Count == 0) break;

                        foreach (var element in list)
                            add(p.Kind == PropertyKind.ValueList ? element?.GetHashCode() ?? 0 : ofLink(p, element));

                        break;
                }
            }

            model.Hashed = (delivery, hash);
            return hash;

            // One value that differs always makes another hash.
            void add(int value) => hash = unchecked((hash ^ value) * 16777619);
        }

        private int ofLink(ModelProperty property, object? linked)
        {
            if (linked == null) return 0;

            int identity = RuntimeHelpers.GetHashCode(linked);
            return property.Followed ? HashCode.Combine(identity, Of(linked)) : identity;
        }
    }

    public static class CollectionExtensions
    {
        public static IRealmCollection<T> AsRealmCollection<T>(this IQueryable<T> query)
            => query as IRealmCollection<T> ?? new RealmResults<T>(null, query);

        public static IRealmCollection<T> AsRealmCollection<T>(this IList<T> list)
            => new RealmResults<T>(ownerOf(list), new EnumerableQuery<T>(new DeferredEnumerable<T>(() => list.ToArray())));

        public static IRealmCollection<T> AsRealmCollection<T>(this ISet<T> set)
            => new RealmResults<T>(null, new EnumerableQuery<T>(new DeferredEnumerable<T>(() => set.ToArray())));

        public static IQueryable<T> AsRealmQueryable<T>(this IList<T> list)
            => new RealmResults<T>(ownerOf(list), new EnumerableQuery<T>(new DeferredEnumerable<T>(() => list.ToArray())));

        public static IQueryable<T> Filter<T>(this IQueryable<T> query, string predicate, params QueryArgument[] arguments)
        {
            var db = (query as RealmResults<T>)?.Db;
            var filtered = query.Where(QueryParser.Parse<T>(predicate, arguments));

            if (db == null) return new RealmResults<T>(null, filtered);

            // Settled as a whole before the first result, as in Realm. A "Usages.@count = 0" then goes through the database once.
            return new RealmResults<T>(db, new EnumerableQuery<T>(new DeferredEnumerable<T>(() => db.WhileUnchanged(() => filtered.ToArray()))));
        }

        public static IQueryable<T> Filter<T>(this IList<T> list, string predicate, params QueryArgument[] arguments)
            => list.AsRealmQueryable().Filter(predicate, arguments);

        public static IQueryable<T> Filter<T>(this ISet<T> set, string predicate, params QueryArgument[] arguments)
            => set.AsRealmCollection().AsQueryable().Filter(predicate, arguments);

        public static IDisposable SubscribeForNotifications<T>(this IQueryable<T> results, NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathCollection = null)
            => results.AsRealmCollection().SubscribeForNotifications(callback, keyPathCollection);

        public static IDisposable SubscribeForNotifications<T>(this IList<T> list, NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathCollection = null)
            => list.AsRealmCollection().SubscribeForNotifications(callback, keyPathCollection);

        public static IDisposable SubscribeForNotifications<T>(this ISet<T> set, NotificationCallbackDelegate<T> callback, KeyPathsCollection? keyPathCollection = null)
            => set.AsRealmCollection().SubscribeForNotifications(callback, keyPathCollection);

        public static void Move<T>(this IList<T> list, T item, int index)
        {
            int from = list.IndexOf(item);
            if (from < 0) return;

            list.RemoveAt(from);
            list.Insert(index, item);
        }

        public static void PopulateCollection<T>(ICollection<T> source, ICollection<T> target, bool update, bool skipDefaults)
        {
            if (ReferenceEquals(source, target)) return;

            foreach (var item in source)
                target.Add(item);
        }

        private static Database? ownerOf<T>(IList<T> list) => list.OfType<RealmObjectBase>().FirstOrDefault(o => o.Owner != null)?.Owner;
    }
}
