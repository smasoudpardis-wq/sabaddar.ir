using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;

namespace RetailCloud.BuildingBlocks.Infrastructure;

/// <summary>A call to a host that is not on the egress allowlist, or to a private address (TM-040, SEC-T-040).</summary>
public sealed class EgressBlockedException : HttpRequestException
{
    public EgressBlockedException(string message) : base(message)
    {
    }
}

/// <summary>Which addresses an outbound call may never reach: this machine, the private networks and the cloud metadata address (SSRF, TM-040).</summary>
public static class EgressAddress
{
    public static bool IsPrivate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254)                 // link-local, includes the metadata address 169.254.169.254
                   || (b[0] == 100 && b[1] is >= 64 and <= 127)    // carrier-grade NAT
                   || b[0] == 0 || b[0] >= 224;                    // "this network", multicast and reserved
        }

        return (b[0] & 0xFE) == 0xFC                                // fc00::/7 unique local
               || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80)           // fe80::/10 link-local
               || b[0] == 0xFF;                                     // multicast
    }
}

/// <summary>
/// US-181 (D06 TM-040, SEC-T-040): every outbound call of the platform goes through this handler. Only the hosts that configuration names may be called, only
/// over https, never a redirect (the handler follows none) and, unless <c>Egress:AllowPrivateNetwork</c> is on (development), never an address on a private
/// network: the address is checked when the connection is made, so a name that later points inside is refused too.
/// </summary>
public sealed class EgressAllowlistHandler : DelegatingHandler
{
    private readonly string[] _allowed;
    private readonly bool _allowPrivate;

    public EgressAllowlistHandler(IEnumerable<string> allowedHosts, bool allowPrivateNetwork, HttpMessageHandler inner)
        : base(inner)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        _allowed = [.. allowedHosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim().ToUpperInvariant())];
        _allowPrivate = allowPrivateNetwork;
    }

    private bool Listed(string host)
    {
        string h = host.ToUpperInvariant();
        return _allowed.Any(a => a == h || (a.StartsWith("*.", StringComparison.Ordinal) && h.EndsWith(a[1..], StringComparison.Ordinal) && h.Length > a.Length - 1));
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Uri? uri = request.RequestUri;
        if (uri is null || !uri.IsAbsoluteUri) throw new EgressBlockedException("an outbound call needs an absolute address");
        if (!Listed(uri.Host)) throw new EgressBlockedException($"the host {uri.Host} is not on the egress allowlist");
        if (!_allowPrivate)
        {
            if (uri.Scheme != Uri.UriSchemeHttps) throw new EgressBlockedException("outbound calls use https");
            if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out IPAddress? literal) && EgressAddress.IsPrivate(literal)) throw new EgressBlockedException("a private address is not reachable");
        }

        return base.SendAsync(request, cancellationToken);
    }

    /// <summary>The connection itself: resolves the name and refuses a private address at the moment of connecting (closes DNS rebinding).</summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        IPAddress[] allowed = [.. addresses.Where(a => !EgressAddress.IsPrivate(a))];
        if (allowed.Length == 0) throw new EgressBlockedException("a private address is not reachable");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

public static class EgressHttp
{
    /// <summary>
    /// An HttpClient for one configured provider. Allowed: <c>Egress:AllowedHosts</c> (comma list, <c>*.example.ir</c> allowed) and the hosts of the endpoints the caller passes
    /// (the provider addresses configuration already names). <c>Egress:AllowPrivateNetwork=true</c> lifts the address check for development and tests.
    /// </summary>
    public static HttpClient Create(IConfiguration configuration, TimeSpan timeout, params string?[] endpoints)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        bool allowPrivate = string.Equals(configuration["Egress:AllowPrivateNetwork"], "true", StringComparison.OrdinalIgnoreCase);
        IEnumerable<string> hosts = (configuration["Egress:AllowedHosts"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(endpoints.Where(e => !string.IsNullOrWhiteSpace(e) && Uri.TryCreate(e, UriKind.Absolute, out _)).Select(e => new Uri(e!).Host));
        var inner = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
        if (!allowPrivate) inner.ConnectCallback = EgressAllowlistHandler.ConnectAsync;
        return new HttpClient(new EgressAllowlistHandler(hosts, allowPrivate, inner)) { Timeout = timeout };
    }
}
