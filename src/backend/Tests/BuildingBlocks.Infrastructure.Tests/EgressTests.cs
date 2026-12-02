using System.Net;
using Microsoft.Extensions.Configuration;

namespace RetailCloud.BuildingBlocks.Infrastructure.Tests;

/// <summary>US-181 / SEC-T-040 / TM-040: outbound calls reach only the hosts that are named, over https, never a private address, and a redirect is not followed.</summary>
public sealed class EgressTests
{
    private sealed class Fake(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var r = new HttpResponseMessage(status);
            if (status == HttpStatusCode.Found) r.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
            return Task.FromResult(r);
        }
    }

    private static HttpClient Client(Fake inner, bool allowPrivate = false, params string[] hosts) => new(new EgressAllowlistHandler(hosts, allowPrivate, inner));

    [Fact]
    public async Task Only_a_named_host_over_https_is_called()
    {
        var inner = new Fake();
        HttpClient c = Client(inner, false, "sms.provider.ir", "*.cdn.example");
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync(new Uri("https://sms.provider.ir/messages"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync(new Uri("https://img.cdn.example/a.png"))).StatusCode);
        await Assert.ThrowsAsync<EgressBlockedException>(() => c.GetAsync(new Uri("https://evil.example/")));
        await Assert.ThrowsAsync<EgressBlockedException>(() => c.GetAsync(new Uri("https://cdn.example/")));   // the wildcard is for subdomains only
        await Assert.ThrowsAsync<EgressBlockedException>(() => c.GetAsync(new Uri("https://notcdn.example/")));
        await Assert.ThrowsAsync<EgressBlockedException>(() => c.GetAsync(new Uri("http://sms.provider.ir/messages")));
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_listed_name_or_a_literal_that_is_private_is_not_reached()
    {
        var inner = new Fake();
        HttpClient c = Client(inner, false, "169.254.169.254", "10.0.0.5", "localhost");
        await Assert.ThrowsAsync<EgressBlockedException>(() => c.GetAsync(new Uri("https://169.254.169.254/latest/meta-data/")));
        await Assert.ThrowsAsync<EgressBlockedException>(() => c.GetAsync(new Uri("https://10.0.0.5/")));
        Assert.Equal(0, inner.Calls);
        Assert.Equal(HttpStatusCode.OK, (await Client(inner, true, "localhost").GetAsync(new Uri("http://localhost/x"))).StatusCode);   // development only
    }

    [Fact]
    public async Task A_redirect_is_returned_not_followed()
    {
        var inner = new Fake(HttpStatusCode.Found);
        HttpResponseMessage r = await Client(inner, false, "sms.provider.ir").GetAsync(new Uri("https://sms.provider.ir/x"));
        Assert.Equal(HttpStatusCode.Found, r.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void Private_networks_and_the_metadata_address_are_recognised(string address, bool isPrivate) =>
        Assert.Equal(isPrivate, EgressAddress.IsPrivate(IPAddress.Parse(address)));

    [Fact]
    public async Task The_factory_names_the_configured_provider_and_nothing_else()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Egress:AllowPrivateNetwork"] = "true", ["Egress:AllowedHosts"] = "extra.example" }).Build();
        HttpClient c = EgressHttp.Create(config, TimeSpan.FromSeconds(1), "https://sms.provider.ir/v1");
        await Assert.ThrowsAsync<EgressBlockedException>(() => c.GetAsync(new Uri("https://evil.example/")));
    }
}
