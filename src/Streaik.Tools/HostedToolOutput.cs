using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Streaik.Tools;

/// <summary>Projects a Streaik-hosted result for inference, not for display or approval receipts.</summary>
public static partial class HostedToolOutput
{
    private const string Omitted = "Embedded payload omitted.";

    public static string Text(JsonElement output)
    {
        if (output.ValueKind == JsonValueKind.String) return OmitDataUrls(output.GetString()!);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (output.ValueKind == JsonValueKind.Object) WriteResult(writer, output);
            else WriteValue(writer, output);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static string Serialized(string output)
    {
        if (output.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(output);
                return Text(doc.RootElement);
            }
            catch (JsonException) { }
        }
        return OmitDataUrls(output);
    }

    private static void WriteResult(Utf8JsonWriter writer, JsonElement output)
    {
        writer.WriteStartObject();
        foreach (var property in output.EnumerateObject())
        {
            writer.WritePropertyName(property.Name);
            if (property.Value.ValueKind != JsonValueKind.Array || property.Name is not ("content" or "contents"))
            {
                WriteValue(writer, property.Value);
                continue;
            }

            var read = property.NameEquals("contents");
            JsonElement Resource(JsonElement block) => read ? block : String(block, "type") == "resource" ? Field(block, "resource") : default;
            var textResources = new HashSet<(string? Uri, string? Mime)>();
            foreach (var block in property.Value.EnumerateArray())
            {
                var resource = Resource(block);
                if (String(resource, "uri") is { Length: > 0 } uri && String(resource, "blob") is null && String(resource, "text") is not null
                    && IsTextMime(Mime(resource))) textResources.Add((uri, Mime(resource)));
            }

            writer.WriteStartArray();
            foreach (var block in property.Value.EnumerateArray())
            {
                var resource = Resource(block);
                if (resource.ValueKind == JsonValueKind.Object)
                {
                    var hasBlob = String(resource, "blob") is not null;
                    if (hasBlob && String(resource, "text") is null && textResources.Contains((String(resource, "uri"), Mime(resource)))) continue;
                    var omitText = hasBlob || !IsTextMime(Mime(resource));
                    if (read) WriteObject(writer, resource, omitText);
                    else
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "resource");
                        writer.WritePropertyName("resource");
                        WriteObject(writer, resource, omitText);
                        foreach (var extra in block.EnumerateObject())
                        {
                            if (extra.Name is not ("annotations" or "_meta")) continue;
                            writer.WritePropertyName(extra.Name);
                            WriteValue(writer, extra.Value);
                        }
                        writer.WriteEndObject();
                    }
                }
                else if (!read && String(block, "type") is "text" or "resource_link") WriteValue(writer, block);
                else WriteNotice(writer, String(block, "type"), Mime(block));
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object: WriteObject(writer, value); break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteValue(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String: writer.WriteStringValue(OmitDataUrls(value.GetString()!)); break;
            default: value.WriteTo(writer); break;
        }
    }

    private static void WriteObject(Utf8JsonWriter writer, JsonElement value, bool omitText = false)
    {
        // Structured output stays structured. Remove explicitly marked payloads (including binary skill files),
        // not arbitrary strings or fields in a tool-defined schema.
        var mime = Mime(value);
        var encoded = string.Equals(String(value, "encoding"), "base64", StringComparison.OrdinalIgnoreCase);
        var omitData = Field(value, "data").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && (encoded || mime is not null && !IsTextMime(mime) || String(value, "type") is "image" or "audio" or "video" or "file" or "document");
        var omitBlob = Field(value, "blob").ValueKind == JsonValueKind.String
            && (omitText || mime is not null || String(value, "uri") is not null || encoded);
        writer.WriteStartObject();
        foreach (var property in value.EnumerateObject())
        {
            if (omitText && property.NameEquals("text") || omitBlob && property.NameEquals("blob")
                || omitData && (property.NameEquals("data") || property.NameEquals("encoding"))) continue;
            writer.WritePropertyName(property.Name);
            WriteValue(writer, property.Value);
        }
        if (omitText) writer.WriteString("text", Omitted);
        else if ((omitData || omitBlob) && Field(value, "payloadNotice").ValueKind == JsonValueKind.Undefined)
            writer.WriteString("payloadNotice", Omitted);
        writer.WriteEndObject();
    }

    private static void WriteNotice(Utf8JsonWriter writer, string? type, string? mime)
    {
        var kind = type switch
        {
            "image" => "Image", "audio" => "Audio", "video" => "Video", "file" or "document" => "Document",
            _ when mime?.StartsWith("video/", StringComparison.Ordinal) == true => "Video",
            _ => "Embedded content",
        };
        writer.WriteStartObject();
        writer.WriteString("type", "text");
        writer.WriteString("text", $"{kind} returned by tool; payload omitted.");
        writer.WriteEndObject();
    }

    private static string? Mime(JsonElement value) => String(value, "mimeType")?.Split(';', 2)[0].Trim().ToLowerInvariant();
    private static bool IsTextMime(string? mime) => string.IsNullOrEmpty(mime)
        || mime.StartsWith("text/", StringComparison.Ordinal) || mime.StartsWith("application/", StringComparison.Ordinal)
        && (mime.EndsWith("+json", StringComparison.Ordinal) || mime.EndsWith("+xml", StringComparison.Ordinal)
            || mime is "application/json" or "application/xml" or "application/yaml" or "application/javascript"
                or "application/x-javascript" or "application/graphql" or "application/sql");

    internal static string OmitDataUrls(string text) => text.Contains("data:", StringComparison.OrdinalIgnoreCase)
        ? DataUrl().Replace(text, Omitted) : text;

    // A data URI carries bytes unlike a normal URL, including when placed in a Markdown link.
    [GeneratedRegex("\\bdata:[^\\s,\\\"'<>)]*,[^\\s\\\"'<>)]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DataUrl();

    internal static JsonElement Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;
    internal static string? String(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
}
