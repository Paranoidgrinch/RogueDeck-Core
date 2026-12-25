using System.Text.Json;
using System.Text.Json.Serialization;

namespace RogueDeck.Run;

// { "Entries": [ { "Value": …, "Weight": n }, … ] } — a pool as the serializer would write it by itself. It has a
// converter for one reason: ONE DOCUMENT WRITES THE SAME POOL OVER AND OVER. Every encounter names its spoils in full,
// so a game of 31 MB carried 255 pools of which 56 were different, and reading it built a hundred thousand reward
// entries that already existed. While a document is read (Sharing), a pool whose text was met before IS the one built
// then. A pool never changes once it is built, and neither does what it holds, so nobody can tell — except by the time
// the document takes to load and the memory it stands in.
public sealed class RunPoolJsonConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) =>
        typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(RunPool<>);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(
            typeof(RunPoolJsonConverter<>).MakeGenericType(typeToConvert.GetGenericArguments()))!;

    // The pools of the document being read on this thread; null while nothing is shared. A document is read in one
    // synchronous call, so the thread is the document's.
    [ThreadStatic]
    internal static Dictionary<(Type, string), object>? Shared;

    // Reads one document with its equal pools shared; they are remembered no longer than that.
    public static T Sharing<T>(Func<T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var outer = Shared;
        Shared = [];
        try
        {
            return read();
        }
        finally
        {
            Shared = outer;
        }
    }
}

public sealed class RunPoolJsonConverter<T> : JsonConverter<RunPool<T>>
{
    public override RunPool<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (RunPoolJsonConverterFactory.Shared is not { } shared)
            return ReadPool(ref reader, options);

        using var document = JsonDocument.ParseValue(ref reader);
        var key = (typeof(T), document.RootElement.GetRawText());
        if (shared.TryGetValue(key, out var known))
            return (RunPool<T>)known;
        var again = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(key.Item2),
            new JsonReaderOptions { MaxDepth = options.MaxDepth });
        again.Read();
        var pool = ReadPool(ref again, options);
        shared[key] = pool;
        return pool;
    }

    private static RunPool<T> ReadPool(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("A pool must be an object.");
        IReadOnlyList<RunPool<T>.Entry>? entries = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var isEntries = reader.ValueTextEquals(nameof(RunPool<T>.Entries));
            reader.Read();
            if (isEntries)
                entries = JsonSerializer.Deserialize<IReadOnlyList<RunPool<T>.Entry>>(ref reader, options);
            else
                reader.Skip();
        }
        return new RunPool<T>(entries ?? throw new JsonException("A pool is missing its 'Entries'."));
    }

    public override void Write(Utf8JsonWriter writer, RunPool<T> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WritePropertyName(nameof(RunPool<T>.Entries));
        JsonSerializer.Serialize(writer, value.Entries, options);
        writer.WriteEndObject();
    }
}
