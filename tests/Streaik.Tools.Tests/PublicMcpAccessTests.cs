using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Streaik.Tools.Tests;

public sealed class PublicMcpAccessTests
{
    [Theory]
    [InlineData("https://public.example.com/mcp", false, true)]
    [InlineData("https://8.8.8.8/mcp", false, true)]
    [InlineData("http://public.example.com/mcp", true, false)]
    [InlineData("https://foo.local/mcp", true, false)]
    [InlineData("http://localhost:8123/mcp", false, false)]
    [InlineData("https://localhost:8123/mcp", false, false)]
    [InlineData("http://localhost:8123/mcp", true, true)]
    [InlineData("http://127.0.0.1:8123/mcp", true, true)]
    [InlineData("https://[::1]:8123/mcp", true, true)]
    [InlineData("https://[::ffff:127.0.0.1]/mcp", false, false)]
    [InlineData("https://192.168.1.2/mcp", true, false)]
    [InlineData("https://10.0.0.1/mcp", true, false)]
    [InlineData("https://100.64.1.1/mcp", true, false)]
    [InlineData("https://169.254.169.254/mcp", true, false)]
    [InlineData("https://168.63.129.16/mcp", true, false)]
    [InlineData("https://[fd00::1]/mcp", true, false)]
    [InlineData("https://[64:ff9b::a00:1]/mcp", true, false)]
    [InlineData("https://secret@public.example.com/mcp", false, false)]
    public async Task Public_default_accepts_only_public_https_or_opted_in_loopback(string url, bool localhost, bool allowed)
    {
        var policy = PublicMcpAccess.Create(localhost);
        var grant = await policy.AuthorizeMcp!("mcp", new Uri(url), ToolCaller.Direct, CancellationToken.None);
        Assert.Equal(allowed, grant is not null);
        if (grant is not null)
        {
            Assert.False(grant.AllowRequestAuthorization);
            Assert.Empty(grant.AllowedRequestHeaders);
            Assert.Null(grant.Authorization);
            Assert.Null(grant.Headers);
        }
    }

    [Fact]
    public async Task Local_transport_does_not_follow_a_redirect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri($"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/mcp");
        using var handler = Assert.IsType<SocketsHttpHandler>(PublicMcpAccess.Create(true).CreateMcpHandler!(endpoint));
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        using var client = new HttpClient(handler, disposeHandler: false);
        var redirect = client.GetAsync(endpoint, ct);
        using var connection = await listener.AcceptTcpClientAsync(ct);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        Assert.StartsWith("GET /mcp HTTP/", await reader.ReadLineAsync(ct));
        while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1/other\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
        using var response = await redirect;
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
    }
}
