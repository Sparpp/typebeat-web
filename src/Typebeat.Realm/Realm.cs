using Realms.Schema;

namespace Realms
{
    public abstract class RealmConfigurationBase
    {
        public static string DefaultRealmName => "default.realm";

        public string DatabasePath { get; protected set; }

        public ulong SchemaVersion { get; set; }

        public string? FallbackPipePath { get; set; }

        public bool IsReadOnly { get; set; }

        public bool IsDynamic { get; set; }

        public byte[]? EncryptionKey { get; set; }

        public Type[]? Schema { get; set; }

        protected RealmConfigurationBase(string path)
        {
            DatabasePath = path;
        }
    }

    public class RealmConfiguration : RealmConfigurationBase
    {
        public delegate void MigrationCallbackDelegate(Migration migration, ulong oldSchemaVersion);

        public delegate bool ShouldCompactDelegate(ulong totalBytes, ulong bytesUsed);

        public MigrationCallbackDelegate? MigrationCallback { get; set; }

        public ShouldCompactDelegate? ShouldCompactOnLaunch { get; set; }

        public bool ShouldDeleteIfMigrationNeeded { get; set; }

        public RealmConfiguration(string? optionalPath = null)
            : base(optionalPath ?? DefaultRealmName)
        {
        }
    }

    public class InMemoryConfiguration : RealmConfigurationBase
    {
        public string Identifier { get; }

        public InMemoryConfiguration(string identifier)
            : base("memory:" + identifier)
        {
            Identifier = identifier;
        }
    }

    public class Transaction : IDisposable
    {
        private readonly Database db;
        private bool done;

        internal Transaction(Database db)
        {
            this.db = db;
            db.Begin();
        }

        public TransactionState State => done ? TransactionState.Committed : TransactionState.Running;

        public void Commit()
        {
            if (done) throw new InvalidOperationException("Transaction was already closed.");

            done = true;
            db.Commit();
        }

        public void Rollback()
        {
            if (done) return;

            done = true;
            db.Rollback();
        }

        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            Commit();
            return Task.CompletedTask;
        }

        public void Dispose() => Rollback();
    }

    public enum TransactionState
    {
        Running,
        Committed,
        RolledBack,
    }

    public sealed class Realm : IDisposable
    {
        internal readonly Database Db;
        private readonly bool shared;
        private bool closed;

        public RealmConfigurationBase Config { get; }

        internal Realm(Database db, RealmConfigurationBase config, bool shared = false)
        {
            Db = db;
            Config = config;
            this.shared = shared;
        }

        public static Realm GetInstance(string databasePath) => GetInstance(new RealmConfiguration(databasePath));

        public static Realm GetInstance(RealmConfigurationBase? config = null)
        {
            config ??= new RealmConfiguration();
            var db = Database.Open(config);
            return new Realm(db, config);
        }

        public static Task<Realm> GetInstanceAsync(RealmConfigurationBase? config = null, CancellationToken cancellationToken = default)
            => Task.FromResult(GetInstance(config));

        public static bool Compact(RealmConfigurationBase? config = null) => true;

        public static void DeleteRealm(RealmConfigurationBase configuration) => Database.Close(configuration.DatabasePath);

        public bool IsClosed => closed;

        public bool IsFrozen => false;

        public bool IsInTransaction => Db.Current != null;

        public RealmSchema Schema => new RealmSchema();

        public Dynamic DynamicApi => new Dynamic(this);

        public SynchronizationContext? SynchronizationContext => System.Threading.SynchronizationContext.Current;

        public IQueryable<T> All<T>()
            where T : IRealmObject
            => new RealmResults<T>(Db, new EnumerableQuery<T>(Db.TableFor(typeof(T)).Live<T>()));

        public T? Find<T>(string? primaryKey) where T : IRealmObject => find<T>(primaryKey);

        public T? Find<T>(long? primaryKey) where T : IRealmObject => find<T>(primaryKey);

        public T? Find<T>(Guid? primaryKey) where T : IRealmObject => find<T>(primaryKey);

        private T? find<T>(object? key)
        {
            if (key == null) return default;

            var found = Db.Find(typeof(T), key);
            if (found != null) return (T)(object)found;

            // Keys compare by value, but an int key looked up as long (or the reverse) should still match.
            var keyType = ModelInfo.For(typeof(T)).PrimaryKey?.ValueType;
            if (keyType != null && keyType != key.GetType() && key is IConvertible)
            {
                try
                {
                    var converted = Convert.ChangeType(key, Nullable.GetUnderlyingType(keyType) ?? keyType);
                    found = Db.Find(typeof(T), converted);
                    if (found != null) return (T)(object)found;
                }
                catch (InvalidCastException)
                {
                }
            }

            return default;
        }

        public T Add<T>(T obj, bool update = false)
            where T : IRealmObject
        {
            ArgumentNullException.ThrowIfNull(obj);
            return (T)(object)Db.Add((RealmObjectBase)(object)obj, update);
        }

        public void Add<T>(IEnumerable<T> objs, bool update = false)
            where T : IRealmObject
        {
            foreach (var obj in objs)
                Add(obj, update);
        }

        public void Remove(IRealmObjectBase obj) => Db.Remove((RealmObjectBase)obj);

        public void RemoveRange<T>(IQueryable<T> range)
            where T : IRealmObjectBase
        {
            foreach (var item in range.ToArray())
                Remove(item);
        }

        public void RemoveAll<T>()
            where T : IRealmObject
            => Db.RemoveAll(typeof(T));

        public void RemoveAll() => Db.RemoveEverything();

        public Transaction BeginWrite() => new Transaction(Db);

        public Task<Transaction> BeginWriteAsync(CancellationToken cancellationToken = default) => Task.FromResult(BeginWrite());

        public void Write(Action action)
        {
            if (Db.Current != null)
            {
                action();
                return;
            }

            using (var transaction = BeginWrite())
            {
                action();
                transaction.Commit();
            }
        }

        public T Write<T>(Func<T> function)
        {
            if (Db.Current != null)
                return function();

            using (var transaction = BeginWrite())
            {
                var result = function();
                transaction.Commit();
                return result;
            }
        }

        public Task WriteAsync(Action action, CancellationToken cancellationToken = default)
        {
            Write(action);
            return Task.CompletedTask;
        }

        public Task<T> WriteAsync<T>(Func<T> function, CancellationToken cancellationToken = default) => Task.FromResult(Write(function));

        /// <summary>
        /// Delivers pending change notifications. Returns whether there were any.
        /// </summary>
        public bool Refresh() => Subscription.Deliver(Db);

        public Task<bool> RefreshAsync() => Task.FromResult(Refresh());

        public Realm Freeze() => this;

        public void WriteCopy(RealmConfigurationBase config) => throw new NotSupportedException("Copying a Realm is not supported in the browser.");

        public bool IsSameInstance(Realm other) => ReferenceEquals(Db, other.Db);

        public void Dispose()
        {
            if (!shared)
                closed = true;
        }

        public sealed class Dynamic
        {
            private readonly Realm realm;

            internal Dynamic(Realm realm)
            {
                this.realm = realm;
            }

            public IQueryable<IRealmObject> All(string className)
            {
                var table = realm.Db.Tables.FirstOrDefault(t => t.Info.Type.Name == className || t.Info.Type.FullName == className);
                return table == null ? Array.Empty<IRealmObject>().AsQueryable() : table.Live<IRealmObject>().AsQueryable();
            }

            public void RemoveAll(string className)
            {
                var table = realm.Db.Tables.FirstOrDefault(t => t.Info.Type.Name == className);
                if (table != null) realm.Db.RemoveAll(table.Info.Type);
            }
        }
    }
}
