using System.Text.Json;
using System.Text.Json.Serialization;
using Streaik.Vercel.Models;

namespace Streaik.Tools;

/// <summary>Attachment preprocessing directive, never a callable function.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ExtractionDefinition : HostedToolDefinition
{
    public const string Kind = "extraction";
    [JsonPropertyName("execution")] public string? Execution { get; init; }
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
public sealed class AttachmentExtraction(ExtractionDefinition definition, string model,
    Func<ExtractionRequest, CancellationToken, Task<ExtractionResponse>> extract)
{
    private readonly Dictionary<DecisionFilePart, string> results = [];

    public async Task<string> ReplaceAsync(DecisionFilePart file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (results.TryGetValue(file, out var previous)) return previous;
        var request = definition.Request(model, [file]);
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
        return results[file] = $"{file.Filename ?? "attachment"}\n{JsonSerializer.Serialize(values)}";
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
