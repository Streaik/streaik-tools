using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Tools.Tests;

public sealed class FileReadTests
{
    [Fact]
    public async Task Standalone_only_replaces_supported_complete_files_and_observes_cancellation()
    {
        var read = new AttachmentExtraction(null, "unused", (_, _) => throw new InvalidOperationException(), true);
        var file = AttachmentExtraction.Inline("data:text/plain;base64,SGk=", null, "note.txt");
        Assert.Equal("note.txt\nHi", await read.ReplaceAsync(file, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.ReplaceAsync(file, new CancellationToken(true)));
        Assert.Null(await read.ReplaceAsync(AttachmentExtraction.Inline("data:image/png;base64,AQID", null, "image.png"), default));
        await Assert.ThrowsAsync<JsonException>(() => read.ReplaceAsync(AttachmentExtraction.Inline("AQID", null, "broken.pdf", true), default));
        await Assert.ThrowsAsync<JsonException>(() => read.ReplaceAsync(new DecisionFilePart("text/plain",
            new DecisionFileText(new string('x', Streaik.Decoders.DocumentDecoder.MaxTextCharacters + 1))), default));
    }
}
