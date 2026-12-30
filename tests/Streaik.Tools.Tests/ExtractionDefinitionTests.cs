using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Tools.Tests;

public sealed class ExtractionDefinitionTests
{
    [Theory]
    [InlineData("{\"structureId\":\"local\"}")]
    [InlineData("{\"fields\":{}}")]
    [InlineData("{\"fields\":{\"x\":{\"type\":\"boolean\"}}}")]
    [InlineData("{\"fields\":{\"x\":{\"type\":\"text\"}},\"maxOutputTokens\":0}")]
    [InlineData("{\"fields\":{\"x\":{\"type\":\"text\"}},\"structureId\":\"local\"}")]
    [InlineData("{\"fields\":{\"x\":{\"type\":\"text\"}},\"referenceDate\":\"2025-02-29\"}")]
    public void Rejects_invalid_options(string json) => Assert.ThrowsAny<JsonException>(() =>
        HostedToolsJson.ParseNamedOptions("extraction", JsonSerializer.Deserialize<JsonElement>(json)));

    [Fact]
    public async Task Is_not_callable_and_observes_cancellation_even_after_a_response()
    {
        var tool = Assert.IsType<ExtractionDefinition>(HostedToolsJson.ParseNamedOptions("extraction",
            JsonSerializer.Deserialize<JsonElement>("""{"execution":"client","fields":{"Amount":{"type":"number","decimals":2}}}""")));
        Assert.Empty(ResourceReadDefinition.ExecutableTools([tool]));
        using var source = new CancellationTokenSource();
        var extraction = new AttachmentExtraction(tool, "fixture/chat", (request, ct) =>
        {
            Assert.Equal(source.Token, ct);
            Assert.Equal("fixture/chat", request.Model);
            Assert.Equal(2, Assert.IsType<ExtractionNumberField>(request.Fields["Amount"]).Decimals);
            source.Cancel();
            return Task.FromResult(new ExtractionResponse { Answers = [], Warnings = [] });
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extraction.ReplaceAsync(
            AttachmentExtraction.Inline("data:image/png;base64,AQID", null, "scan.png"), source.Token));
    }
}
