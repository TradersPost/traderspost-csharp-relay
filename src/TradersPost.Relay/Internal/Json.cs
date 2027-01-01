using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TradersPost.Relay.Internal;

/// <summary>Writes messages of the stream. What this server does not know in them goes on as it came.</summary>
internal static class Json
{
    private static readonly JsonWriterOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The object with other values for some names. A value of null leaves the name out.</summary>
    public static byte[] With(JsonElement source, params (string Name, object? Value)[] others)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, Plain))
        {
            writer.WriteStartObject();
            if (source.ValueKind == JsonValueKind.Object)
            {
                foreach (var one in source.EnumerateObject().Where(one => !others.Any(other => one.NameEquals(other.Name))))
                {
                    one.WriteTo(writer);
                }
            }

            foreach (var (name, value) in others.Where(other => other.Value is not null))
            {
                writer.WritePropertyName(name);
                Write(writer, value!);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>A string of an object, or an empty one.</summary>
    public static string Text(JsonElement from, string name) => from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    /// <summary>A value of an object that is one itself, or one without anything.</summary>
    public static JsonElement Object(JsonElement from, string name) => from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : default;

    /// <summary>A JSON object, or null when it is none.</summary>
    public static JsonElement? Read(ReadOnlyMemory<byte> text)
    {
        try
        {
            var read = JsonSerializer.Deserialize<JsonElement>(text.Span);

            return read.ValueKind == JsonValueKind.Object ? read : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Write(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case string text:
                writer.WriteStringValue(text);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            case IEnumerable<string> texts:
                writer.WriteStartArray();
                foreach (var text in texts)
                {
                    writer.WriteStringValue(text);
                }

                writer.WriteEndArray();
                break;
            default:
                throw new ArgumentException("It cannot be written.", nameof(value));
        }
    }
}
