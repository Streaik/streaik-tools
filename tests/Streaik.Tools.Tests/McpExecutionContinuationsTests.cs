using System.Text.Json;
using Streaik.Tools;
using Xunit;

namespace Streaik.Tools.Tests;

public sealed class McpExecutionContinuationsTests
{
    [Fact]
    public async Task Historical_or_concurrent_approval_cannot_dispatch_the_call_again()
    {
        var store = new McpExecutionContinuations<string, string>();
        var input = JsonSerializer.SerializeToElement(new { query = "current inventory" });
        var id = store.Issue("chat-a", input, "call-a");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;

        async Task<string> RunAsync(string call, bool approved)
        {
            Assert.Equal("call-a", call);
            Assert.True(approved);
            Interlocked.Increment(ref count);
            started.TrySetResult();
            await finish.Task;
            return "result";
        }

        Assert.Null(await store.ResolveAsync("chat-a", id, input, true, active: false, RunAsync));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.ResolveAsync("chat-b", id, input, true, active: true, RunAsync));
        Assert.Equal(0, count);

        var first = store.ResolveAsync("chat-a", id, input, true, active: true, RunAsync);
        await started.Task;
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.ResolveAsync("chat-a", id, input, true, active: true, RunAsync));
            Assert.Null(await store.ResolveAsync("chat-a", id, input, true, active: false, RunAsync));
        }
        finally { finish.TrySetResult(); }

        Assert.Equal("result", await first);
        Assert.Equal("result", await store.ResolveAsync("chat-a", id, input, true, active: false, RunAsync));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.ResolveAsync("chat-a", id, input, false, active: true, RunAsync));
        Assert.Equal(1, count);
    }
}
