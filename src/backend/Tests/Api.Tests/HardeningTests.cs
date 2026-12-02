using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RetailCloud.BuildingBlocks.Api;

namespace RetailCloud.Api.Tests;

/// <summary>US-181 / NFR-SEC-004, 007, 008 / SEC-T-001, SEC-T-015: headers on every answer, CORS only for listed origins, a ceiling per caller, a cap on the body.</summary>
public sealed class HardeningTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public HardeningTests(ApiFactory factory) => _factory = factory;

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "t";

        public string ContentRootPath { get; set; } = ".";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class SizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;

        public long? MaxRequestBodySize { get; set; } = 30_000_000;
    }

    /// <summary>A response that runs its OnStarting callbacks when asked (the default feature never starts).</summary>
    private sealed class Resp : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _callbacks = [];

        public override void OnStarting(Func<object, Task> callback, object state) => _callbacks.Add((callback, state));

        public async Task StartAsync()
        {
            foreach ((Func<object, Task> cb, object state) in _callbacks) await cb(state);
        }
    }

    private static async Task<DefaultHttpContext> Run(string environment, string path = "/")
    {
        var ctx = new DefaultHttpContext();
        var resp = new Resp();
        ctx.Features.Set<IHttpResponseFeature>(resp);
        ctx.Features.Set<IHttpMaxRequestBodySizeFeature>(new SizeFeature());
        ctx.Request.Path = path;
        await new SecurityHeadersMiddleware(_ => Task.CompletedTask, new Env(environment)).InvokeAsync(ctx);
        await resp.StartAsync();
        return ctx;
    }

    [DbFact]
    public async Task Every_answer_says_it_is_data_not_a_page_and_is_never_cached()
    {
        foreach (string path in new[] { "/health", "/api/v1/pos/sales/" + Guid.NewGuid(), "/no/such/route" })
        {
            HttpResponseMessage r = await _factory.CreateClient().GetAsync(path);
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
            Assert.Equal("no-referrer", r.Headers.GetValues("Referrer-Policy").Single());
            Assert.Contains("frame-ancestors 'none'", r.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
            Assert.Equal("no-store", r.Headers.GetValues("Cache-Control").Single());
        }
    }

    [Fact]
    public async Task Outside_development_the_answer_also_demands_https_and_the_body_is_capped()
    {
        DefaultHttpContext prod = await Run("Production");
        Assert.Contains("max-age=31536000", prod.Response.Headers.StrictTransportSecurity.ToString(), StringComparison.Ordinal);
        Assert.Equal(Hardening.MaxBodyBytes, prod.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize);
        Assert.Equal(Hardening.MaxImportBodyBytes, (await Run("Production", "/api/v1/settlements/imports")).Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize);
        Assert.False((await Run("Development")).Response.Headers.ContainsKey("Strict-Transport-Security"));
    }

    private HttpClient WithLimits(params (string Key, string Value)[] settings) =>
        _factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)))).CreateClient();

    private static async Task<HttpResponseMessage> Preflight(HttpClient c, string origin)
    {
        var req = new HttpRequestMessage(HttpMethod.Options, "/api/v1/pos/sales");
        req.Headers.Add("Origin", origin);
        req.Headers.Add("Access-Control-Request-Method", "POST");
        return await c.SendAsync(req);
    }

    [DbFact]
    public async Task No_browser_origin_is_allowed_unless_it_is_configured_and_then_only_that_one()
    {
        HttpResponseMessage closed = await Preflight(_factory.CreateClient(), "https://evil.example");
        Assert.False(closed.Headers.Contains("Access-Control-Allow-Origin"));

        HttpClient c = WithLimits(("Cors:AllowedOrigins", "https://admin.example"));
        Assert.Equal("https://admin.example", (await Preflight(c, "https://admin.example")).Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.False((await Preflight(c, "https://evil.example")).Headers.Contains("Access-Control-Allow-Origin"));
    }

    [DbFact]
    public async Task One_address_cannot_ask_without_end_but_health_checks_always_answer()
    {
        HttpClient c = WithLimits(("RateLimit:IpPerMinute", "3"));
        var codes = new List<HttpStatusCode>();
        for (int i = 0; i < 5; i++) { HttpResponseMessage x = await c.GetAsync("/api/v1/r/" + new string('a', 24)); codes.Add(x.StatusCode); }
        Assert.Equal([false, false, false, true, true], codes.Select(x => x == HttpStatusCode.TooManyRequests));
        HttpResponseMessage limited = await c.GetAsync("/api/v1/r/" + new string('a', 24));
        Assert.True(limited.Headers.RetryAfter is not null);
        Assert.Equal("rate-limited", System.Text.Json.JsonElement.Parse(await limited.Content.ReadAsStringAsync()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/health")).StatusCode);
    }

    private static DefaultHttpContext Caller(string? sub, string? tenant)
    {
        var ctx = new DefaultHttpContext { RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceCollection()) };
        if (sub is not null) ctx.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", sub), new System.Security.Claims.Claim("iss", "i")], "t"));
        if (tenant is not null) ctx.Request.Headers[RequestContextMiddleware.TenantHeader] = tenant;
        ctx.Request.Path = "/api/v1/x";
        return ctx;
    }

    private static int Permitted(System.Threading.RateLimiting.PartitionedRateLimiter<HttpContext> limiter, Func<DefaultHttpContext> caller, int attempts) =>
        Enumerable.Range(0, attempts).Count(_ => { using var lease = limiter.AttemptAcquire(caller()); return lease.IsAcquired; });

    [Fact]
    public void A_signed_in_user_a_store_and_an_address_each_have_a_ceiling_of_their_own()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimit:UserPerMinute"] = "2", ["RateLimit:TenantPerMinute"] = "4", ["RateLimit:IpPerMinute"] = "100",
        }).Build();
        var limiter = Hardening.GlobalLimiter(config);
        Assert.Equal(2, Permitted(limiter, () => Caller("u1", null), 5));                      // the user's own
        Assert.Equal(2, Permitted(limiter, () => Caller("u2", null), 5));                      // another user is not slowed by u1
        Assert.Equal(4, Permitted(limiter, () => Caller(null, "store-1"), 9));                  // the store's, whoever asks
        var health = Caller(null, null);
        health.Request.Path = "/health";
        Assert.Equal(50, Enumerable.Range(0, 50).Count(_ => { using var l = limiter.AttemptAcquire(health); return l.IsAcquired; }));
    }

    private HttpClient WithSettings(params (string Key, string Value)[] settings) => WithLimits(settings);

    [DbFact]
    public async Task US008_the_metrics_endpoint_is_closed_without_its_token_and_names_the_operation_and_status_class()
    {
        HttpClient c = WithSettings(("Observability:MetricsToken", "scrape-secret"));
        await c.GetAsync("/api/v1/r/" + new string('a', 24));   // getPublicReceipt, any answer
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/metrics")).StatusCode);
        var wrong = new HttpRequestMessage(HttpMethod.Get, "/metrics");
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nope");
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(wrong)).StatusCode);

        var ok = new HttpRequestMessage(HttpMethod.Get, "/metrics");
        ok.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "scrape-secret");
        HttpResponseMessage r = await c.SendAsync(ok);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.StartsWith("text/plain", r.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
        string text = await r.Content.ReadAsStringAsync();
        Assert.Contains("# TYPE rc_http_server_duration_seconds histogram", text, StringComparison.Ordinal);
        Assert.Matches("rc_http_server_duration_seconds_count\\{operation=\"getPublicReceipt\",status_class=\"[45]xx\"\\} [1-9]", text);
        Assert.DoesNotContain("tenant", text, StringComparison.OrdinalIgnoreCase);   // no tenant id in a high-volume metric (D11 §4.1)
    }

    [Fact]
    public void An_operation_is_found_from_the_route_whatever_the_parameter_names_and_constraints_are()
    {
        Assert.Equal("finalizeSale", OperationCatalog.Resolve("POST", "/api/v1/sales/{saleId:guid}/finalize"));
        Assert.Equal("getPublicReceipt", OperationCatalog.Resolve("GET", "/api/v1/r/{token}"));
        Assert.Equal("other", OperationCatalog.Resolve("GET", "/api/v1/nothing/here"));
        Assert.Equal("other", OperationCatalog.Resolve("GET", null));
    }

    [DbFact]
    public async Task Demo_mode_gives_every_customer_the_same_sign_in_code_and_normal_mode_does_not()
    {
        async Task<string> CodeSent(HttpClient c)
        {
            c.DefaultRequestHeaders.Add("X-Forwarded-For", $"10.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}");
            string phone = "09" + Random.Shared.Next(100_000_000, 999_999_999);
            Assert.Equal(HttpStatusCode.Created, (await c.PostAsJsonAsync("/api/v1/c/auth/otp", new { phone })).StatusCode);
            return _factory.Otps.Latest["+98" + phone[1..]];
        }

        Assert.Equal("123456", await CodeSent(WithLimits(("Notifications:Otp:DemoFixedCode", "123456"))));
        Assert.NotEqual("123456", await CodeSent(_factory.CreateClient()) + await CodeSent(_factory.CreateClient()));   // two random codes are never both 123456
    }
}
