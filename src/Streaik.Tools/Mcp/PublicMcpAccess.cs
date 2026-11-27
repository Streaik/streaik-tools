using System.Net;
using System.Net.Sockets;

namespace Streaik.Tools;

/// <summary>Credential-free access to public HTTPS MCP endpoints. Loopback is a separate local development opt-in.</summary>
public static class PublicMcpAccess
{
    public static HostedToolAccess Create(bool allowLoopback = false) => Create(allowLoopback, allowRequestCredentials: false);

    /// <summary>Optionally accepts credentials from the MCP descriptor, not ambient request credentials.</summary>
    public static HostedToolAccess Create(bool allowLoopback, bool allowRequestCredentials) => new(
        AuthorizeMcp: (_, endpoint, _, _) => ValueTask.FromResult(IsAllowed(endpoint, allowLoopback) ? new McpEndpointAccess
        {
            ToolNames = null,
            AllowResources = true,
            AllowHttp = IsLoopbackEndpoint(endpoint),
            AllowRequestAuthorization = allowRequestCredentials,
            AllowAllRequestHeaders = allowRequestCredentials,
            AllowUnreviewedResults = true
        } : null),
        CreateMcpHandler: endpoint => CreateHandler(endpoint, allowLoopback));

    internal static bool IsLoopbackEndpoint(Uri endpoint) => endpoint.IsAbsoluteUri
        && (Host(endpoint).Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(Host(endpoint), out var address) && IsLoopback(address));

    private static bool IsAllowed(Uri endpoint, bool allowLoopback)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Port <= 0 || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0) return false;
        if (IsLoopbackEndpoint(endpoint)) return allowLoopback && endpoint.Scheme is "http" or "https";
        if (endpoint.Scheme != Uri.UriSchemeHttps) return false;
        var host = Host(endpoint);
        if (IPAddress.TryParse(host, out var address)) return IsPublicAddress(address);
        return endpoint.HostNameType == UriHostNameType.Dns && host.Contains('.')
            && !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
    }

    private static HttpMessageHandler CreateHandler(Uri endpoint, bool allowLoopback)
    {
        if (!IsAllowed(endpoint, allowLoopback)) throw new UnauthorizedAccessException("This MCP destination is not permitted.");
        var host = Host(endpoint);
        var loopback = IsLoopbackEndpoint(endpoint);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (_, ct) =>
            {
                var addresses = IPAddress.TryParse(host, out var literal) ? [literal]
                    : loopback ? new[] { IPAddress.Loopback, IPAddress.IPv6Loopback }
                    : await Dns.GetHostAddressesAsync(host, ct);
                // Connect to the validated address directly, without a second DNS lookup. HTTP still uses the original host and TLS identity.
                foreach (var address in addresses.Select(Unmap).Where(loopback ? IsLoopback : IsPublicAddress))
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException) { socket.Dispose(); }
                    catch { socket.Dispose(); throw; }
                }
                throw new IOException("Could not connect to an allowed MCP destination.");
            }
        };
    }

    private static string Host(Uri endpoint) => endpoint.IdnHost.Trim('[', ']').TrimEnd('.');
    private static IPAddress Unmap(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    private static bool IsLoopback(IPAddress address) => IPAddress.IsLoopback(Unmap(address));

    private static bool IsPublicAddress(IPAddress address)
    {
        address = Unmap(address);
        var b = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => b[0] is not (0 or 10 or 127 or >= 224)
                && !(b[0] == 100 && b[1] is >= 64 and <= 127)
                && !(b[0] == 169 && b[1] == 254)
                && !(b[0] == 172 && b[1] is >= 16 and <= 31)
                && !(b[0] == 192 && (b[1] is 0 or 168 || b[1] == 88 && b[2] == 99))
                && !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100))
                && !(b[0] == 203 && b[1] == 0 && b[2] == 113)
                && !(b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16), // Azure fabric endpoint
            AddressFamily.InterNetworkV6 => (b[0] & 0xE0) == 0x20 && address.ScopeId == 0
                && !(b[0] == 0x20 && (b[1] == 2 || b[1] == 1 && (b[2] < 2 || b[2] == 0x0D && b[3] == 0xB8)))
                && !(b[0] == 0x3F && b[1] == 0xFF),
            _ => false
        };
    }
}
