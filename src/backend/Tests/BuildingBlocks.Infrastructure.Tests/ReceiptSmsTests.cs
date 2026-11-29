using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Domain;
using RetailCloud.CustomerIdentity.Application;
using RetailCloud.CustomerIdentity.Infrastructure;
using RetailCloud.Notifications.Application;
using RetailCloud.Notifications.Infrastructure;
using RetailCloud.Workers;

namespace RetailCloud.BuildingBlocks.Infrastructure.Tests;

/// <summary>US-144 / DI-064 / NOT-002: a receipt message names its recipient by reference and the Workers read the number only when sending.</summary>
public sealed class ReceiptSmsTests
{
    private static string App => Environment.GetEnvironmentVariable("RC_TEST_PG")!;

    private static string Worker => new NpgsqlConnectionStringBuilder(App) { Username = "rc_worker_test", Password = "rc_worker_test" }.ToString();

    private static readonly AesContactProtector Protector = AesContactProtector.FromBase64(
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));

    private sealed class Provider : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"messageId\":\"prov-1\"}", Encoding.UTF8, "application/json") };
        }
    }

    [DbFact]
    public async Task The_Workers_send_the_invoice_to_the_number_behind_the_recipient_reference_and_to_nowhere_for_any_other_reference()
    {
        string phone = "+9891" + Random.Shared.Next(10_000_000, 99_999_999);
        await using var app = NpgsqlDataSource.Create(App);
        var appUow = new PostgresUnitOfWork(app);
        CustomerView customer = await appUow.ExecuteWithoutTenantAsync(null, (s, ct) => new PostgresCustomers(Protector).FindOrCreateAsync(s, phone, DateTimeOffset.UtcNow, ct));

        Guid tenant = Guid.CreateVersion7(), good, bad;
        (good, bad) = await appUow.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            await using (NpgsqlCommand c = ((PostgresUnitOfWorkScope)s).Command("INSERT INTO platform.tenant (id, legal_name, industry_code) VALUES ($1, 'فاکتور', 'general')"))
            {
                c.Parameters.Add(new NpgsqlParameter { Value = tenant });
                await c.ExecuteNonQueryAsync(ct);
            }

            var n = new PostgresNotifications();
            var payload = new Dictionary<string, string> { ["storeName"] = "فروشگاه", ["amount"] = "1,000", ["link"] = "https://r.example/r/abc" };
            Guid a = await n.EnqueueAsync(s, new NotificationRequest("Receipt", "Sms", "gc:" + customer.Id.ToString("N"), "receipt", 1, payload, "sale", Guid.NewGuid()), ct);
            Guid b = await n.EnqueueAsync(s, new NotificationRequest("Receipt", "Sms", "customer:42", "receipt", 1, payload, "sale", Guid.NewGuid()), ct);
            return (a, b);
        });

        await using var worker = NpgsqlDataSource.Create(Worker);
        var workerUow = new PostgresUnitOfWork(worker);
        var provider = new Provider();
        var resolver = new GlobalCustomerResolver(workerUow, new PostgresCustomerLinks(Protector));
        var channel = new HttpSmsChannel(new HttpClient(provider), new SmsProviderOptions("https://sms.example/api", "k", "3000"), resolver);
        await new NotificationDispatcher(workerUow, [channel], NullLogger<NotificationDispatcher>.Instance).RunOnceAsync(CancellationToken.None, new HashSet<Guid> { tenant });

        string sent = Assert.Single(provider.Bodies);   // only the reference that names a customer reached the provider
        Assert.Contains(phone[1..], sent, StringComparison.Ordinal);   // JSON writes the + as \u002B
        Assert.Contains("1,000", sent, StringComparison.Ordinal);
        Assert.Contains("https://r.example/r/abc", sent, StringComparison.Ordinal);
        Assert.Null(await resolver.ResolveAsync(tenant, "customer:42", CancellationToken.None));
        Assert.Null(await resolver.ResolveAsync(tenant, "gc:" + Guid.NewGuid().ToString("N"), CancellationToken.None));
        Assert.Null(await resolver.ResolveAsync(tenant, "gc:not-a-guid", CancellationToken.None));

        (string a, string b) = await workerUow.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            async Task<string> Status(Guid id)
            {
                await using NpgsqlCommand c = ((PostgresUnitOfWorkScope)s).Command("SELECT status FROM notif.notification WHERE id = $1");
                c.Parameters.Add(new NpgsqlParameter { Value = id });
                return (string)(await c.ExecuteScalarAsync(ct))!;
            }

            return (await Status(good), await Status(bad));
        });
        Assert.Equal(("Sent", "Undeliverable"), (a, b));   // a reference with no number is ended honestly, not retried for hours
    }

    [DbFact]
    public async Task AT223_DI065_consent_is_checked_when_the_message_is_about_to_go_out_not_only_when_it_was_queued()
    {
        await using var app = NpgsqlDataSource.Create(App);
        var appUow = new PostgresUnitOfWork(app);
        var customers = new PostgresCustomers(Protector);
        async Task<Guid> Customer() => (await appUow.ExecuteWithoutTenantAsync(null, (s, ct) => customers.FindOrCreateAsync(s, "+9891" + Random.Shared.Next(10_000_000, 99_999_999), DateTimeOffset.UtcNow, ct))).Id;
        Guid granted = await Customer(), withdrawn = await Customer(), left = await Customer(), guest = await Customer();
        Guid tenant = Guid.CreateVersion7();
        var ctx = new FixedTenantContext(new TenantId(tenant));
        var memberships = new PostgresMemberships();
        var yes = new[] { new ConsentChoice("Operational", "Sms", true) };
        var ids = await appUow.ExecuteAsync(ctx, async (s, ct) =>
        {
            await using (NpgsqlCommand c = ((PostgresUnitOfWorkScope)s).Command("INSERT INTO platform.tenant (id, legal_name, industry_code) VALUES ($1, 'رضایت', 'general')"))
            {
                c.Parameters.Add(new NpgsqlParameter { Value = tenant });
                await c.ExecuteNonQueryAsync(ct);
            }

            var a = await memberships.JoinAsync(s, granted, "StoreQr", yes, "1", DateTimeOffset.UtcNow, ct);
            var b = await memberships.JoinAsync(s, withdrawn, "StoreQr", yes, "1", DateTimeOffset.UtcNow, ct);
            var d = await memberships.JoinAsync(s, left, "StoreQr", yes, "1", DateTimeOffset.UtcNow, ct);
            var n = new PostgresNotifications();
            var payload = new Dictionary<string, string> { ["storeName"] = "فروشگاه", ["amount"] = "1,000", ["link"] = "https://r.example/r/abc" };
            async Task<Guid> Queue(Guid customer) => await n.EnqueueAsync(s, new NotificationRequest("Receipt", "Sms", "gc:" + customer.ToString("N"), "receipt", 1, payload, "sale", Guid.NewGuid()), ct);
            Guid qGranted = await Queue(granted), qWithdrawn = await Queue(withdrawn), qLeft = await Queue(left), qGuest = await Queue(guest);
            // after queueing: one customer takes the consent back, another leaves the store
            await memberships.UpdateConsentsAsync(s, b.Membership.MembershipId, withdrawn, [new ConsentChoice("Operational", "Sms", false)], "2", "Portal", DateTimeOffset.UtcNow.AddSeconds(1), ct);
            await memberships.LeaveAsync(s, d.Membership.MembershipId, left, DateTimeOffset.UtcNow.AddSeconds(1), ct);
            return (qGranted, qWithdrawn, qLeft, qGuest);
        });

        await using var worker = NpgsqlDataSource.Create(Worker);
        var workerUow = new PostgresUnitOfWork(worker);
        var provider = new Provider();
        var channel = new HttpSmsChannel(new HttpClient(provider), new SmsProviderOptions("https://sms.example/api", "k", "3000"), new GlobalCustomerResolver(workerUow, new PostgresCustomerLinks(Protector)));
        var gate = new ConsentGate(new PostgresConsentCheck());
        await new NotificationDispatcher(workerUow, [channel], NullLogger<NotificationDispatcher>.Instance, gate).RunOnceAsync(CancellationToken.None, new HashSet<Guid> { tenant });

        Assert.Equal(2, provider.Bodies.Count);   // the member who still consents and the guest; nobody else reached the provider
        string[] status = await workerUow.ExecuteAsync<string[]>(ctx, async (s, ct) =>
        {
            var list = new List<string>();
            foreach (Guid id in new[] { ids.qGranted, ids.qWithdrawn, ids.qLeft, ids.qGuest })
            {
                await using NpgsqlCommand c = ((PostgresUnitOfWorkScope)s).Command("SELECT status || ':' || coalesce(last_error, '') FROM notif.notification WHERE id = $1");
                c.Parameters.Add(new NpgsqlParameter { Value = id });
                list.Add((string)(await c.ExecuteScalarAsync(ct))!);
            }

            return [.. list];
        });
        Assert.Equal(["Sent:", "Undeliverable:consent-withdrawn", "Undeliverable:consent-withdrawn", "Sent:"], status);
    }
}
