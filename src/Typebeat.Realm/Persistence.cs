using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace Realms
{
    /// <summary>
    /// Saves and restores a <see cref="Database"/> as JSON. References between stored objects are written
    /// as ids; embedded objects are written inline.
    /// </summary>
    internal static class Persistence
    {
        private const int format = 1;

        public static byte[] Save(Database db)
        {
            var ids = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);

            foreach (var table in db.Tables)
                foreach (var item in table.Items)
                    ids[item] = ids.Count;

            using var stream = new MemoryStream();

            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("format", format);
                writer.WriteNumber("schema", db.SchemaVersion);
                writer.WriteStartArray("tables");

                foreach (var table in db.Tables)
                {
                    if (table.Items.Count == 0) continue;

                    writer.WriteStartObject();
                    writer.WriteString("type", table.Info.Type.FullName);
                    writer.WriteStartArray("items");

                    foreach (var item in table.Items)
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("$id", ids[item]);
                        writeProperties(writer, item, ids);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        private static void writeProperties(Utf8JsonWriter writer, object item, Dictionary<object, int> ids)
        {
            foreach (var p in ModelInfo.For(item.GetType()).Properties)
            {
                var value = p.Get(item);
                writer.WritePropertyName(p.Name);

                switch (p.Kind)
                {
                    case PropertyKind.Value:
                        writeValue(writer, value);
                        break;

                    case PropertyKind.Object:
                        writeReference(writer, value, ids);
                        break;

                    case PropertyKind.Embedded:
                        writeEmbedded(writer, value, ids);
                        break;

                    case PropertyKind.ValueList:
                    case PropertyKind.ObjectList:
                    case PropertyKind.EmbeddedList:
                        if (value is not IList list)
                        {
                            writer.WriteNullValue();
                            break;
                        }

                        writer.WriteStartArray();

                        foreach (var element in list)
                        {
                            if (p.Kind == PropertyKind.ValueList) writeValue(writer, element);
                            else if (p.Kind == PropertyKind.ObjectList) writeReference(writer, element, ids);
                            else writeEmbedded(writer, element, ids);
                        }

                        writer.WriteEndArray();
                        break;
                }
            }
        }

        private static void writeEmbedded(Utf8JsonWriter writer, object? value, Dictionary<object, int> ids)
        {
            if (value == null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStartObject();
            writeProperties(writer, value, ids);
            writer.WriteEndObject();
        }

        private static void writeReference(Utf8JsonWriter writer, object? value, Dictionary<object, int> ids)
        {
            if (value != null && ids.TryGetValue(value, out int id))
                writer.WriteNumberValue(id);
            else
                writer.WriteNullValue();
        }

        private static void writeValue(Utf8JsonWriter writer, object? value)
        {
            switch (value)
            {
                case null: writer.WriteNullValue(); break;
                case string s: writer.WriteStringValue(s); break;
                case bool b: writer.WriteBooleanValue(b); break;
                case Guid g: writer.WriteStringValue(g); break;
                case DateTimeOffset d: writer.WriteStringValue(d.ToString("O", CultureInfo.InvariantCulture)); break;
                case DateTime dt: writer.WriteStringValue(dt.ToString("O", CultureInfo.InvariantCulture)); break;
                case byte[] bytes: writer.WriteBase64StringValue(bytes); break;
                case float f: writer.WriteNumberValue(f); break;
                case double d: writer.WriteNumberValue(d); break;
                case decimal m: writer.WriteStringValue(m.ToString(CultureInfo.InvariantCulture)); break;
                case char c: writer.WriteStringValue(c.ToString()); break;
                case Enum e: writer.WriteNumberValue(Convert.ToInt64(e, CultureInfo.InvariantCulture)); break;
                case RealmValue rv: writeValue(writer, rv.AsAny()); break;
                default: writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            }
        }

        public static void Load(Database db, byte[] data)
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;

            if (root.GetProperty("format").GetInt32() != format)
                throw new InvalidDataException("Unknown store format.");

            var types = AppDomain.CurrentDomain.GetAssemblies()
                                 .SelectMany(a =>
                                 {
                                     try { return a.GetTypes(); }
                                     catch { return Array.Empty<Type>(); }
                                 })
                                 .Where(ModelInfo.IsModel)
                                 .GroupBy(t => t.FullName!)
                                 .ToDictionary(g => g.Key, g => g.First());

            var byId = new Dictionary<int, RealmObjectBase>();
            var pending = new List<(RealmObjectBase Item, JsonElement Json)>();

            foreach (var tableJson in root.GetProperty("tables").EnumerateArray())
            {
                if (!types.TryGetValue(tableJson.GetProperty("type").GetString()!, out var type))
                    continue;

                var table = db.TableFor(type);

                foreach (var itemJson in tableJson.GetProperty("items").EnumerateArray())
                {
                    var item = (RealmObjectBase)Activator.CreateInstance(type, true)!;
                    item.Owner = db;
                    readValues(item, itemJson);
                    byId[itemJson.GetProperty("$id").GetInt32()] = item;
                    pending.Add((item, itemJson));
                    table.Insert(item);
                }
            }

            foreach (var (item, json) in pending)
                readLinks(db, item, json, byId);

            db.SchemaVersion = root.GetProperty("schema").GetUInt64();
        }

        private static void readValues(object item, JsonElement json)
        {
            foreach (var p in ModelInfo.For(item.GetType()).Properties)
            {
                if (!json.TryGetProperty(p.Name, out var value)) continue;

                if (p.Kind == PropertyKind.Value)
                    p.Set(item, readValue(value, p.ValueType));
                else if (p.Kind == PropertyKind.ValueList && p.GetList(item) is IList list && value.ValueKind == JsonValueKind.Array)
                {
                    list.Clear();
                    foreach (var element in value.EnumerateArray())
                        list.Add(readValue(element, p.ElementType!));
                }
            }
        }

        private static void readLinks(Database db, object item, JsonElement json, Dictionary<int, RealmObjectBase> byId)
        {
            foreach (var p in ModelInfo.For(item.GetType()).Properties)
            {
                if (!json.TryGetProperty(p.Name, out var value)) continue;

                switch (p.Kind)
                {
                    case PropertyKind.Object:
                        p.Set(item, value.ValueKind == JsonValueKind.Number ? byId.GetValueOrDefault(value.GetInt32()) : null);
                        break;

                    case PropertyKind.Embedded:
                        p.Set(item, value.ValueKind == JsonValueKind.Object ? readEmbedded(db, p.ValueType, value, byId) : null);
                        break;

                    case PropertyKind.ObjectList:
                    case PropertyKind.EmbeddedList:
                        if (p.GetList(item) is not IList list || value.ValueKind != JsonValueKind.Array) break;

                        list.Clear();

                        foreach (var element in value.EnumerateArray())
                        {
                            if (p.Kind == PropertyKind.ObjectList)
                            {
                                if (element.ValueKind == JsonValueKind.Number && byId.TryGetValue(element.GetInt32(), out var linked))
                                    list.Add(linked);
                            }
                            else if (element.ValueKind == JsonValueKind.Object)
                            {
                                var embedded = readEmbedded(db, p.ElementType!, element, byId);

                                // A score's replay used to be saved twice, the second time without its file.
                                if (ModelInfo.For(p.ElementType!).Properties.All(q => q.Kind != PropertyKind.Object || q.Get(embedded) != null))
                                    list.Add(embedded);
                            }
                        }

                        break;
                }
            }
        }

        private static RealmObjectBase readEmbedded(Database db, Type type, JsonElement json, Dictionary<int, RealmObjectBase> byId)
        {
            var item = (RealmObjectBase)Activator.CreateInstance(type, true)!;
            item.Owner = db;
            readValues(item, json);
            readLinks(db, item, json, byId);
            return item;
        }

        private static object? readValue(JsonElement json, Type type)
        {
            if (json.ValueKind == JsonValueKind.Null) return null;

            var t = Nullable.GetUnderlyingType(type) ?? type;

            if (t == typeof(string)) return json.GetString();
            if (t == typeof(bool)) return json.GetBoolean();
            if (t == typeof(Guid)) return json.GetGuid();
            if (t == typeof(DateTimeOffset)) return DateTimeOffset.Parse(json.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            if (t == typeof(DateTime)) return DateTime.Parse(json.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            if (t == typeof(byte[])) return json.GetBytesFromBase64();
            if (t == typeof(float)) return json.GetSingle();
            if (t == typeof(double)) return json.GetDouble();
            if (t == typeof(decimal)) return decimal.Parse(json.GetString()!, CultureInfo.InvariantCulture);
            if (t == typeof(char)) return json.GetString()![0];
            if (t.IsEnum) return Enum.ToObject(t, json.GetInt64());
            if (t == typeof(RealmValue)) return RealmValue.Create(json.ValueKind == JsonValueKind.String ? json.GetString() : json.GetDouble());

            return Convert.ChangeType(json.GetInt64(), t, CultureInfo.InvariantCulture);
        }
    }
}
