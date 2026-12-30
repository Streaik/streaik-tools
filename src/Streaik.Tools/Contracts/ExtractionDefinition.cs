using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Streaik.Decoders;
using Streaik.Vercel.Models;

namespace Streaik.Tools;

/// <summary>Attachment preprocessing directive, never a callable function.</summary>
public abstract class AttachmentDirective : HostedToolDefinition
{
    [JsonPropertyName("execution")] public string? Execution { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class FileReadDefinition : AttachmentDirective
{
    public const string Kind = "file_read";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ExtractionDefinition : AttachmentDirective
{
    public const string Kind = "extraction";
    [JsonPropertyName("model")] public string? Model { get; init; }
    [JsonPropertyName("fields")] public required IReadOnlyDictionary<string, ExtractionField> Fields { get; init; }
    [JsonPropertyName("referenceDate")] public string? ReferenceDate { get; init; }
    [JsonPropertyName("reasoning")] public string? Reasoning { get; init; }
    [JsonPropertyName("maxOutputTokens"), JsonNumberHandling(JsonNumberHandling.Strict)] public int? MaxOutputTokens { get; init; }

    public ExtractionRequest Request(string currentModel, IReadOnlyList<DecisionStatePart> state)
    {
        var request = new ExtractionRequest { Model = Model ?? currentModel, Fields = Fields, State = state,
            ReferenceDate = ReferenceDate, Reasoning = Reasoning, MaxOutputTokens = MaxOutputTokens };
        ExtractionValidation.Validate(request);
        return request;
    }
}

/// <summary>One cache per execution and descriptor. Never retain documents across requests.</summary>
public sealed class AttachmentExtraction(ExtractionDefinition? definition, string model,
    Func<ExtractionRequest, CancellationToken, Task<ExtractionResponse>> extract, bool fileRead = false)
{
    private readonly Dictionary<DecisionFilePart, string> results = [];

    // Null leaves an unsupported standalone attachment in its original native representation.
    public async Task<string?> ReplaceAsync(DecisionFilePart file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (results.TryGetValue(file, out var previous)) return previous;
        var name = file.Filename ?? "attachment";
        DecisionStatePart state = file;
        if (fileRead)
        {
            var mime = DocumentMediaTypes.InferFromFileName(file.MediaType, file.Filename) ?? file.MediaType;
            if (!MediaTypeHeaderValue.TryParse(mime, out var type) || !DocumentDecoder.Default.Supports(type))
            {
                if (definition is null) return null;
                throw new JsonException("Extraction requires readable attachments.");
            }
            var bytes = Bytes(file.Data);
            var decoded = await DocumentDecoder.Default.TryDecodeAsync(bytes, mime, ct);
            ct.ThrowIfCancellationRequested();
            if (decoded is null) throw new JsonException("Could not read the complete document.");
            if (definition is null) return results[file] = $"{name}\n{decoded.Text}";
            state = new DecisionTextPart(decoded.Text);
        }
        if (definition is null) return null;
        var request = definition.Request(model, [state]);
        var response = await extract(request, ct);
        ct.ThrowIfCancellationRequested();
        if (response.Answers is null) throw new JsonException("Missing extraction answers.");
        ExtractionValidation.ValidateAnswers(request, response.Answers);
        var values = new Dictionary<string, object?>();
        foreach (var id in request.Fields.Keys)
            values[id] = response.Answers[id] switch
            {
                ExtractionScalarAnswer<string?> text => text.Value,
                ExtractionScalarAnswer<double?> number => number.Value,
                ExtractionListAnswer<string> strings => strings.Value,
                ExtractionListAnswer<double> numbers => numbers.Value,
                _ => throw new JsonException("Attachment extraction refused.")
            };
        return results[file] = $"{name}\n{JsonSerializer.Serialize(values)}";
    }

    private static byte[] Bytes(DecisionFileData data)
    {
        const int limit = DocumentDecoder.MaxInputBytes;
        if (data is DecisionFileText text && Encoding.UTF8.GetByteCount(text.Text) <= limit)
            return Encoding.UTF8.GetBytes(text.Text);
        if (data is DecisionFileBytes file && file.Data.Length <= (limit + 2) / 3 * 4)
        {
            try { return Convert.FromBase64String(file.Data); }
            catch (FormatException error) { throw new JsonException("Invalid attachment data.", error); }
        }
        throw new JsonException("Missing or oversized attachment data.");
    }

    public static DecisionFilePart Inline(string? data, string? mediaType, string? filename, bool raw = false)
    {
        if (data?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true && data.IndexOf(',') is var comma && comma > 5
            && data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            mediaType = data[5..data.IndexOf(';')];
            data = data[(comma + 1)..];
        }
        else if (!raw) throw new JsonException("Extraction requires inline attachment data.");
        if (string.IsNullOrWhiteSpace(data)) throw new JsonException("Missing attachment data.");
        return new DecisionFilePart(string.IsNullOrWhiteSpace(mediaType) ? "application/octet-stream" : mediaType,
            new DecisionFileBytes(data)) { Filename = filename };
    }
}
