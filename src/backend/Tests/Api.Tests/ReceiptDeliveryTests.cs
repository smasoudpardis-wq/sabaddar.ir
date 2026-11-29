using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using RetailCloud.BuildingBlocks.Api;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Domain;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.Inventory.Application;
using RetailCloud.CustomerIdentity.Application;

namespace RetailCloud.Api.Tests;

/// <summary>US-144 / CUS-011 / NOT-002 / AT-131: the digital invoice reaches a consenting member or a guest who proves their number now.</summary>
public sealed class ReceiptDeliveryTests : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private readonly ApiFactory _factory;
    private readonly Guid _tenant = Guid.CreateVersion7(), _b1 = Guid.CreateVersion7(), _r1 = Guid.CreateVersion7(), _r2 = Guid.CreateVersion7(),
        _w1 = Guid.CreateVersion7();
    private readonly string _device = "dev-rcd-" + Guid.NewGuid();
    private readonly Dictionary<string, (Guid Id, string Sub)> _u = [];
    private static readonly string Cs = Environment.GetEnvironmentVariable("RC_TEST_PG") ?? "Host=unused";

    public ReceiptDeliveryTests(ApiFactory factory) => _factory = factory;

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("RC_TEST_PG") is null)
        {
            return;
        }

        await using var ds = NpgsqlDataSource.Create(Cs);
        var uow = new PostgresUnitOfWork(ds);
        foreach (string n in new[] { "owner", "cashier", "cashier2" })
        {
            _u[n] = (Guid.CreateVersion7(), $"rcd-{n}-{Guid.NewGuid()}");
            await uow.ExecuteWithoutTenantAsync(null, (s, ct) =>
                Exec(s, ct, "INSERT INTO iam.merchant_user (id, idp_issuer, idp_subject, display_name) VALUES ($1, $2, $3, $4)", _u[n].Id, ApiFactory.Issuer, _u[n].Sub, n));
        }

        await uow.ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), async (s, ct) =>
        {
            await Exec(s, ct, "INSERT INTO platform.tenant (id, legal_name, industry_code) VALUES ($1, 'نهایی', 'supermarket')", _tenant);
            await Exec(s, ct, "INSERT INTO platform.branch (tenant_id, id, code, name) VALUES ($1, $2, 'B1', 'یک')", _tenant, _b1);
            await Exec(s, ct, "INSERT INTO platform.register (tenant_id, id, branch_id, code) VALUES ($1, $2, $3, 'R1'), ($1, $4, $3, 'R2')", _tenant, _r1, _b1, _r2);
            await Exec(s, ct, "INSERT INTO inv.warehouse (tenant_id, id, branch_id, code, kind) VALUES ($1, $2, $3, 'W1', 'Sellable')", _tenant, _w1, _b1);
            await Exec(s, ct, "INSERT INTO platform.terminal (tenant_id, id, branch_id, device_name, secret_hash, paired_by) VALUES ($1, $2, $3, 'صندوق', $4, $5)",
                _tenant, Guid.CreateVersion7(), _b1, SHA256.HashData(Encoding.UTF8.GetBytes(_device)), _u["owner"].Id);
            foreach ((string n, string role, string scopeType) in new[]
                     { ("owner", "TenantOwner", "Tenant"), ("cashier", "Cashier", "Branch"), ("cashier2", "Cashier", "Branch") })
            {
                await Exec(s, ct, "INSERT INTO iam.tenant_membership (tenant_id, user_id) VALUES ($1, $2)", _tenant, _u[n].Id);
                await Exec(s, ct, "INSERT INTO iam.role_assignment (tenant_id, id, user_id, role, scope_type, scope_id) VALUES ($1, $2, $3, $4, $5, $6)",
                    _tenant, Guid.CreateVersion7(), _u[n].Id, role, scopeType, scopeType == "Tenant" ? DBNull.Value : _b1);
            }

            return 0;
        });
        await TestAccounting.SetUpAsync(Cs, _tenant);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<int> Exec(IUnitOfWorkScope s, CancellationToken ct, string sql, params object[] args)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(sql);
        foreach (object a in args)
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = a });
        }

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<T> Scalar<T>(string sql, params object[] args) =>
        await new PostgresUnitOfWork(NpgsqlDataSource.Create(Cs)).ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(sql);
            foreach (object a in args)
            {
                cmd.Parameters.Add(new NpgsqlParameter { Value = a });
            }

            return (T)(await cmd.ExecuteScalarAsync(ct))!;
        });

    private HttpClient As(string user, bool onDevice = true)
    {
        HttpClient c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(_u[user].Sub, acr: "mfa", authTime: DateTimeOffset.UtcNow));
        c.DefaultRequestHeaders.Add(RequestContextMiddleware.TenantHeader, _tenant.ToString());
        if (onDevice)
        {
            c.DefaultRequestHeaders.Add(RequestContextMiddleware.DeviceHeader, _device);
        }

        return c;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage r) => JsonElement.Parse(await r.Content.ReadAsStringAsync());

    private static async Task<string?> Code(HttpResponseMessage r) => (await Body(r)).TryGetProperty("code", out JsonElement c) ? c.GetString() : null;

    private static async Task<HttpResponseMessage> Idem(HttpClient c, string path, object body, string? key = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        req.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        return await c.SendAsync(req);
    }

    /// <summary>A product at <paramref name="price"/> (10% tax) with <paramref name="stock"/> units at <paramref name="cost"/> in W1.</summary>
    private async Task<Guid> Product(string sku, string price, string stock, string cost)
    {
        HttpResponseMessage r = await Idem(As("owner", false), "/api/v1/products", new
        {
            name = "کالا " + sku, baseUnit = "EA", taxRate = 1000, confirmation = new { confirmed = true },
            openingStock = new { warehouseId = _w1, qty = stock, unitCost = cost },
            variants = new[] { new { sku, unitPrice = price, barcodes = new[] { new { code = sku, isInternal = true } } } },
        });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await Body(r)).GetProperty("variants")[0].GetProperty("id").GetGuid();
    }

    private async Task OpenShift(string user, Guid register) =>
        Assert.Equal(HttpStatusCode.Created, (await Idem(As(user), "/api/v1/shifts", new { registerId = register, openingCash = "0" })).StatusCode);

    /// <summary>A cart of <paramref name="qty"/> × <paramref name="sku"/>, paid in cash (handed over: the total rounded up to 50,000).</summary>
    private async Task<JsonElement> PaidCart(string user, Guid register, string sku, string qty)
    {
        HttpResponseMessage created = await As(user).PostAsJsonAsync("/api/v1/pos/sales", new { registerId = register, clientDraftId = "d-" + Guid.NewGuid().ToString("N") });
        Guid sale = (await Body(created)).GetProperty("id").GetGuid();
        JsonElement cart = await Body(await As(user).PostAsJsonAsync($"/api/v1/pos/sales/{sale}/lines", new { barcode = sku, qty }));
        string total = cart.GetProperty("totals").GetProperty("total").GetString()!;
        long handed = (long.Parse(total, CultureInfo.InvariantCulture) + 49_999) / 50_000 * 50_000;
        HttpResponseMessage paid = await Idem(As(user), $"/api/v1/pos/sales/{sale}/tenders", new { method = "Cash", amount = total, tendered = handed.ToString(CultureInfo.InvariantCulture) });
        Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        return await Body(paid);
    }

    private Task<HttpResponseMessage> Finalize(string user, JsonElement sale, string? key = null, string? total = null) =>
        Idem(As(user), $"/api/v1/sales/{sale.GetProperty("id").GetGuid()}/finalize",
            new { expectedVersion = sale.GetProperty("version").GetInt32(), expectedTotal = total ?? sale.GetProperty("totals").GetProperty("total").GetString() }, key);

    private async Task<Dictionary<string, (long Debit, long Credit)>> Entry(Guid saleId, string purpose)
    {
        JsonElement j = (await Body(await As("owner", false).GetAsync("/api/v1/accounting/journals?sourceType=Sale&limit=100"))).GetProperty("items").EnumerateArray()
            .Single(e => e.GetProperty("source").GetProperty("id").GetGuid() == saleId && e.GetProperty("source").GetProperty("purpose").GetString() == purpose);
        Assert.Equal("Posted", j.GetProperty("status").GetString());
        return j.GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("accountCode").GetString()!,
            l => (long.Parse(l.GetProperty("debit").GetString()!, CultureInfo.InvariantCulture), long.Parse(l.GetProperty("credit").GetString()!, CultureInfo.InvariantCulture)));
    }


    private async Task<(HttpClient Client, string Phone, string Code)> NewPersonAsync()
    {
        HttpClient anon = _factory.CreateClient();
        anon.DefaultRequestHeaders.Add("X-Forwarded-For", $"10.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}");
        string phone = "09" + Random.Shared.Next(100_000_000, 999_999_999);
        JsonElement start = await Body(await anon.PostAsJsonAsync("/api/v1/c/auth/otp", new { phone }));
        JsonElement session = await Body(await anon.PostAsJsonAsync("/api/v1/c/auth/otp/verify",
            new { challengeId = start.GetProperty("challengeId").GetGuid(), code = _factory.Otps.Latest["+98" + phone[1..]] }));
        HttpClient c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("accessToken").GetString());
        return (c, phone, session.GetProperty("publicCode").GetString()!);
    }

    private async Task<Guid> MemberAsync((HttpClient Client, string Phone, string Code) p, bool withSms = false)
    {
        HttpResponseMessage inv = await As("owner", false).PostAsJsonAsync("/api/v1/store-invites", new { branchId = _b1 });
        string url = (await Body(inv)).GetProperty("url").GetString()!;
        JsonElement joined = await Body(await p.Client.PostAsJsonAsync($"/api/v1/c/join/{url[(url.LastIndexOf("/join/", StringComparison.Ordinal) + 6)..]}",
            new { consents = withSms ? new[] { new { purpose = "Operational", channel = "Sms", granted = true } } : [], policyVersion = "1" }));
        JsonElement found = await Body(await As("cashier").PostAsJsonAsync("/api/v1/customers/identify", new { publicCode = p.Code }));
        return found.GetProperty("tenantCustomerId").GetGuid();
    }

    private async Task<JsonElement> CartAsync(string sku, string qty = "1")
    {
        HttpResponseMessage created = await As("cashier").PostAsJsonAsync("/api/v1/pos/sales", new { registerId = _r1, clientDraftId = "d-" + Guid.NewGuid().ToString("N") });
        Guid id = (await Body(created)).GetProperty("id").GetGuid();
        return await Body(await As("cashier").PostAsJsonAsync($"/api/v1/pos/sales/{id}/lines", new { barcode = sku, qty }));
    }


    private async Task<(Guid Id, string Total)> FinalizedSaleAsync(string sku, Guid? member = null)
    {
        JsonElement paid = await PaidCart("cashier", _r1, sku, "1");
        Guid id = paid.GetProperty("id").GetGuid();
        if (member is { } m) Assert.Equal(HttpStatusCode.OK, (await As("cashier").PostAsJsonAsync($"/api/v1/pos/sales/{id}/customer", new { tenantCustomerId = m })).StatusCode);
        // the version moved when the customer was linked: read the sale again
        JsonElement fresh = await Body(await As("cashier").GetAsync($"/api/v1/pos/sales/{id}"));
        Assert.Equal(HttpStatusCode.OK, (await Finalize("cashier", fresh)).StatusCode);
        return (id, fresh.GetProperty("totals").GetProperty("total").GetString()!);
    }

    private string GuestCode(string phone) => _factory.Otps.Latest["+98" + phone[1..]];

    [DbFact]
    public async Task AT131_a_guest_gets_the_invoice_only_at_a_number_they_prove_now_and_becomes_a_customer_without_a_membership()
    {
        await Product("RD-TEA", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        (Guid sale, _) = await FinalizedSaleAsync("RD-TEA");
        string phone = "09" + Random.Shared.Next(100_000_000, 999_999_999);
        string url = $"/api/v1/sales/{sale}/receipt-deliveries";

        // neither a member nor a guest: nothing to send to
        Assert.Equal("recipient-required", await Code(await As("cashier").PostAsJsonAsync(url, new { channel = "Sms" })));
        // the guest's code goes to the number typed, and a half-filled proof is refused
        HttpResponseMessage started = await As("cashier").PostAsJsonAsync("/api/v1/customers/otp-challenges", new { purpose = "GuestReceipt", phone });
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Guid challenge = (await Body(started)).GetProperty("challengeId").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await As("cashier").PostAsJsonAsync(url, new { guestPhone = phone })).StatusCode);
        string right = GuestCode(phone), wrong = right == "000000" ? "111111" : "000000";
        HttpResponseMessage bad = await As("cashier").PostAsJsonAsync(url, new { guestPhone = phone, otpChallengeId = challenge, otpCode = wrong });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, 4), (bad.StatusCode, (await Body(bad)).GetProperty("context").GetProperty("attemptsRemaining").GetInt32()));
        // the right code for ANOTHER number is no proof of this one
        string other = "09" + Random.Shared.Next(100_000_000, 999_999_999);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await As("cashier").PostAsJsonAsync(url, new { guestPhone = other, otpChallengeId = challenge, otpCode = right })).StatusCode);   // and it does not spend the challenge
        Assert.Empty((await Body(await As("cashier").GetAsync($"/api/v1/sales/{sale}/notifications"))).GetProperty("items").EnumerateArray());   // nothing was queued so far

        HttpResponseMessage sent = await As("cashier").PostAsJsonAsync(url, new { channel = "Auto", guestPhone = phone, otpChallengeId = challenge, otpCode = right });
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        JsonElement n = await Body(sent);
        Assert.Equal(("Sms", "Queued"), (n.GetProperty("channel").GetString(), n.GetProperty("status").GetString()));
        // asking again is the same message, and the status list never shows an address
        Assert.Equal(n.GetProperty("id").GetGuid(), (await Body(await As("cashier").PostAsJsonAsync(url, new { guestPhone = phone, otpChallengeId = challenge, otpCode = right }))).GetProperty("id").GetGuid());
        string list = await (await As("cashier").GetAsync($"/api/v1/sales/{sale}/notifications")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(phone[4..], list, StringComparison.Ordinal);
        Assert.Single(JsonElement.Parse(list).GetProperty("items").EnumerateArray());

        // the guest is a customer with no membership in any store
        var protector = RetailCloud.CustomerIdentity.Infrastructure.AesContactProtector.FromBase64(ApiFactory.CustomerKey, ApiFactory.CustomerIndexKey);
        await using var ds = NpgsqlDataSource.Create(Cs);
        (long customers, long memberships) = await new PostgresUnitOfWork(ds).ExecuteWithoutTenantAsync(null, async (s, ct) =>
        {
            await using NpgsqlCommand a = ((PostgresUnitOfWorkScope)s).Command("SELECT count(*) FROM cid.verified_contact WHERE lookup_hash = $1 AND status = 'Active'");
            a.Parameters.Add(new NpgsqlParameter { Value = protector.Hash("phone", "+98" + phone[1..]) });
            long c = (long)(await a.ExecuteScalarAsync(ct))!;
            await using NpgsqlCommand b = ((PostgresUnitOfWorkScope)s).Command(
                "SELECT count(*) FROM cid.tenant_customer_membership m JOIN cid.verified_contact v ON v.global_customer_id = m.global_customer_id WHERE v.lookup_hash = $1");
            b.Parameters.Add(new NpgsqlParameter { Value = protector.Hash("phone", "+98" + phone[1..]) });
            return (c, (long)(await b.ExecuteScalarAsync(ct))!);
        });
        Assert.Equal((1L, 0L), (customers, memberships));
    }

    [DbFact]
    public async Task NOT008_a_member_gets_the_invoice_only_if_they_allow_operational_SMS_and_an_unissued_sale_is_never_sent()
    {
        await Product("RD-SOAP", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        var yes = await NewPersonAsync();
        var no = await NewPersonAsync();
        Guid memberYes = await MemberAsync(yes, withSms: true), memberNo = await MemberAsync(no, withSms: false);

        (Guid saleNo, _) = await FinalizedSaleAsync("RD-SOAP", memberNo);
        Assert.Equal("consent-missing", await Code(await As("cashier").PostAsJsonAsync($"/api/v1/sales/{saleNo}/receipt-deliveries", new { channel = "Sms" })));
        (Guid saleYes, string total) = await FinalizedSaleAsync("RD-SOAP", memberYes);
        HttpResponseMessage ok = await As("cashier").PostAsJsonAsync($"/api/v1/sales/{saleYes}/receipt-deliveries", new { channel = "Sms" });
        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);

        // a cart that was never issued, a channel not built yet, and a stranger's sale
        JsonElement cart = await CartAsync("RD-SOAP");
        Assert.Equal("sale-not-finalized", await Code(await As("cashier").PostAsJsonAsync($"/api/v1/sales/{cart.GetProperty("id").GetGuid()}/receipt-deliveries", new { channel = "Sms" })));
        Assert.Equal("not-yet-supported", await Code(await As("cashier").PostAsJsonAsync($"/api/v1/sales/{saleYes}/receipt-deliveries", new { channel = "Bale" })));
        Assert.Equal(HttpStatusCode.NotFound, (await As("cashier").PostAsJsonAsync($"/api/v1/sales/{Guid.NewGuid()}/receipt-deliveries", new { channel = "Sms" })).StatusCode);
        Assert.False(string.IsNullOrEmpty(total));
    }
}
