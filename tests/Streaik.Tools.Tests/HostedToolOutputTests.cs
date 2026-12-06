using System.Net;
using System.Text.Json;

namespace Streaik.Tools.Tests;

public sealed class HostedToolOutputTests
{
    [Fact]
    public void Mixed_result_keeps_text_links_and_structure_without_embedded_payloads()
    {
        using var raw = JsonDocument.Parse("""
            {"isError":true,"content":[
              {"type":"text","text":"The requested item was unavailable."},
              {"type":"resource_link","uri":"https://example.test/video.mp4","mimeType":"video/mp4"},
              {"type":"image","mimeType":"image/png","data":"IMAGE_BYTES"},
              {"type":"audio","mimeType":"audio/mp3","data":"AUDIO_BYTES"},
              {"type":"video","mimeType":"video/mp4","data":"VIDEO_BYTES"},
              {"type":"resource","resource":{"uri":"report:latest","mimeType":"application/pdf","blob":"PDF_BYTES"}},
              {"type":"text","text":"Preview: ![photo](data:image/png;base64,INLINE_BYTES)"}
            ],"structuredContent":{"count":1,"id":"a1b2","asset":{"encoding":"base64","data":"SKILL_BYTES","path":"asset.bin"}}}
            """);
        var projected = HostedToolOutput.Text(raw.RootElement);
        Assert.Contains("IMAGE_BYTES", raw.RootElement.GetRawText());
        Assert.DoesNotContain("_BYTES", projected);
        Assert.Contains("Video returned by tool; payload omitted.", projected);
        using var model = JsonDocument.Parse(projected);
        var root = model.RootElement;
        Assert.True(root.GetProperty("isError").GetBoolean());
        Assert.Equal("The requested item was unavailable.", root.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("https://example.test/video.mp4", root.GetProperty("content")[1].GetProperty("uri").GetString());
        Assert.Equal("report:latest", root.GetProperty("content")[5].GetProperty("resource").GetProperty("uri").GetString());
        Assert.Equal(1, root.GetProperty("structuredContent").GetProperty("count").GetInt32());
        Assert.Equal("a1b2", root.GetProperty("structuredContent").GetProperty("id").GetString());
        Assert.Equal("asset.bin", root.GetProperty("structuredContent").GetProperty("asset").GetProperty("path").GetString());
        Assert.Equal(projected, HostedToolOutput.Serialized(projected));
    }

    [Fact]
    public void Resource_read_keeps_text_and_cursors_and_omits_binary_only_resources()
    {
        var projected = HostedToolOutput.Serialized("""
            {"contents":[
              {"uri":"resource:csv","mimeType":"text/csv","text":"item,amount","_meta":{"nextCursor":"page-2"}},
              {"uri":"resource:csv","mimeType":"text/csv","blob":"DUPLICATE_BYTES"},
              {"uri":"resource:binary","mimeType":"application/octet-stream","blob":"ONLY_BYTES","_meta":{"nextCursor":"page-3"}},
              {"uri":"resource:svg","mimeType":"image/svg+xml","text":"IMAGE_BYTES"}
            ],"_meta":{"nextCursor":"page-4"}}
            """);
        Assert.DoesNotContain("_BYTES", projected);
        using var model = JsonDocument.Parse(projected);
        var root = model.RootElement;
        var resources = root.GetProperty("contents");
        Assert.Equal(3, resources.GetArrayLength());
        Assert.Equal("item,amount", resources[0].GetProperty("text").GetString());
        Assert.Equal("page-2", resources[0].GetProperty("_meta").GetProperty("nextCursor").GetString());
        Assert.Equal("Embedded payload omitted.", resources[1].GetProperty("text").GetString());
        Assert.Equal("page-3", resources[1].GetProperty("_meta").GetProperty("nextCursor").GetString());
        Assert.Equal("page-4", root.GetProperty("_meta").GetProperty("nextCursor").GetString());
        Assert.Equal(projected, HostedToolOutput.Serialized(projected));
    }

    [Fact]
    public async Task Hosted_failures_have_safe_diagnostics_and_caller_cancellation_is_not_mapped()
    {
        var auth = await Assert.ThrowsAsync<HostedToolFailure>(() => HostedToolFailure.RunAsync<int>(
            () => throw new HttpRequestException("private diagnostic", null, HttpStatusCode.Unauthorized), CancellationToken.None));
        Assert.Equal(403, auth.Status);
        Assert.Contains("server's credentials", auth.Message);
        Assert.DoesNotContain("private", auth.Message);

        var timeout = await Assert.ThrowsAsync<HostedToolFailure>(() => HostedToolFailure.RunAsync<int>(
            () => throw new OperationCanceledException(), CancellationToken.None));
        Assert.Equal(504, timeout.Status);

        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HostedToolFailure.RunAsync(
            () => Task.FromCanceled<int>(aborted.Token), aborted.Token));
    }
}
