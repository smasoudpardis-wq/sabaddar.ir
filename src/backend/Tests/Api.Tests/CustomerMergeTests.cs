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

/// <summary>US-146 / CUS-008 / AT-128: two identities of one person become one only after the person proved both numbers.</summary>
public sealed class CustomerMergeTests : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private readonly ApiFactory _factory;
    private readonly Guid _tenant = Guid.CreateVersion7(), _b1 = Guid.CreateVersion7(), _r1 = Guid.CreateVersion7(), _r2 = Guid.CreateVersion7(),
        _w1 = Guid.CreateVersion7();
    private readonly string _device = "dev-mrg-" + Guid.NewGuid();
    private readonly Dictionary<string, (Guid Id, string Sub)> _u = [];
    private static readonly string Cs = Environment.GetEnvironmentVariable("RC_TEST_PG") ?? "Host=unused";

    public CustomerMergeTests(ApiFactory factory) => _factory = factory;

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
            _u[n] = (Guid.CreateVersion7(), $"mrg-{n}-{Guid.NewGuid()}");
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

    private async Task<Guid> MemberAsync((HttpClient Client, string Phone, string Code) p)
    {
        HttpResponseMessage inv = await As("owner", false).PostAsJsonAsync("/api/v1/store-invites", new { branchId = _b1 });
        string url = (await Body(inv)).GetProperty("url").GetString()!;
        JsonElement joined = await Body(await p.Client.PostAsJsonAsync($"/api/v1/c/join/{url[(url.LastIndexOf("/join/", StringComparison.Ordinal) + 6)..]}",
            new { consents = Array.Empty<object>(), policyVersion = "1" }));
        JsonElement found = await Body(await As("cashier").PostAsJsonAsync("/api/v1/customers/identify", new { publicCode = p.Code }));
        return found.GetProperty("tenantCustomerId").GetGuid();
    }

    private async Task<JsonElement> CartAsync(string sku, string qty = "1")
    {
        HttpResponseMessage created = await As("cashier").PostAsJsonAsync("/api/v1/pos/sales", new { registerId = _r1, clientDraftId = "d-" + Guid.NewGuid().ToString("N") });
        Guid id = (await Body(created)).GetProperty("id").GetGuid();
        return await Body(await As("cashier").PostAsJsonAsync($"/api/v1/pos/sales/{id}/lines", new { barcode = sku, qty }));
    }

    private static readonly NpgsqlDataSource Ds = NpgsqlDataSource.Create(Cs);

    private static async Task<T> Query<T>(Guid? tenant, string sql, params object[] args)
    {
        if (tenant is null)
        {
            return await new PostgresUnitOfWork(Ds).ExecuteWithoutTenantAsync(null, (s, ct) => Run<T>(s, ct, sql, args));
        }

        return await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(tenant.Value)), (s, ct) => Run<T>(s, ct, sql, args));
    }

    private static async Task<T> Run<T>(IUnitOfWorkScope s, CancellationToken ct, string sql, object[] args)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(sql);
        foreach (object a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
        return (T)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static Task<Guid> GlobalId(string publicCode) => Query<Guid>(null, "SELECT id FROM cid.global_customer WHERE public_code = $1", publicCode);

    /// <summary>Codes of one number are at least a minute apart (CUS-001): the earlier ones are made old so the test does not wait.</summary>
    private static async Task AgeOtps()
    {
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Cs) { Username = "postgres", Password = "postgres" }.ToString());
        await admin.OpenAsync();
        await using var age = new NpgsqlCommand("SET session_replication_role = replica; UPDATE cid.otp_challenge SET created_at = created_at - interval '2 hours', expires_at = expires_at - interval '2 hours'", admin);
        await age.ExecuteNonQueryAsync();
    }

    /// <summary>The code of a number's OTP, asked for by the signed-in customer.</summary>
    private async Task<(HttpResponseMessage Start, Guid Challenge, string Code)> AskMergeCode(HttpClient mine, string phone)
    {
        await AgeOtps();
        HttpResponseMessage start = await mine.PostAsJsonAsync("/api/v1/c/me/merge/otp", new { phone });
        if (start.StatusCode != HttpStatusCode.Created) return (start, Guid.Empty, "");
        return (start, (await Body(start)).GetProperty("challengeId").GetGuid(), _factory.Otps.Latest["+98" + phone[1..]]);
    }

    [DbFact]
    public async Task AT128_two_identities_become_one_only_after_the_person_proves_both_numbers_and_every_store_follows()
    {
        var a = await NewPersonAsync();   // the identity they keep
        var b = await NewPersonAsync();   // the second number
        Guid aId = await GlobalId(a.Code), bId = await GlobalId(b.Code);

        // store 1 knows both of them; store 2 knows only the second
        Guid aMember = await MemberAsync(a), bMember = await MemberAsync(b);
        Guid store2 = Guid.CreateVersion7(), bMember2 = Guid.CreateVersion7();
        await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(store2)), async (s, ct) =>
        {
            await Run<object>(s, ct, "INSERT INTO platform.tenant (id, legal_name, industry_code) VALUES ($1, 'دومی', 'supermarket') RETURNING 1", [store2]);
            await Run<object>(s, ct, "INSERT INTO cid.tenant_customer_membership (tenant_id, id, global_customer_id, join_source) VALUES ($1, $2, $3, 'Pos') RETURNING 1", [store2, bMember2, bId]);
            return 0;
        });

        // the second number has a credit account in store 1, with money owed on it
        HttpResponseMessage created = await Idem(As("owner", false), "/api/v1/credit-accounts", new
        {
            tenantCustomerId = bMember, creditLimit = "5000000",
            creditIdentity = new { type = "Individual", fullName = "رضا احمدی", nationalId = "0499370899" },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Guid account = (await Body(created)).GetProperty("id").GetGuid();

        // a wrong code merges nothing and counts a try
        var wrong = await AskMergeCode(a.Client, b.Phone);
        HttpResponseMessage bad = await a.Client.PostAsJsonAsync("/api/v1/c/me/merge", new { challengeId = wrong.Challenge, code = wrong.Code == "000000" ? "111111" : "000000" });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "otp-invalid"), (bad.StatusCode, await Code(bad)));
        Assert.Equal("Active", await Query<string>(null, "SELECT status FROM cid.global_customer WHERE id = $1", bId));

        // the number of nobody, and one's own number, are not merges
        string stranger = "09" + Random.Shared.Next(100_000_000, 999_999_999);
        var none = await AskMergeCode(a.Client, stranger);
        Assert.Equal("nothing-to-merge", await Code(await a.Client.PostAsJsonAsync("/api/v1/c/me/merge", new { challengeId = none.Challenge, code = none.Code })));
        var own = await AskMergeCode(a.Client, a.Phone);
        Assert.Equal("same-customer", await Code(await a.Client.PostAsJsonAsync("/api/v1/c/me/merge", new { challengeId = own.Challenge, code = own.Code })));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().PostAsJsonAsync("/api/v1/c/me/merge/otp", new { phone = b.Phone })).StatusCode);

        // the right code of the second number
        var ok = await AskMergeCode(a.Client, b.Phone);
        HttpResponseMessage merged = await a.Client.PostAsJsonAsync("/api/v1/c/me/merge", new { challengeId = ok.Challenge, code = ok.Code });
        Assert.Equal(HttpStatusCode.OK, merged.StatusCode);
        JsonElement result = await Body(merged);
        Assert.Equal((2, 1), (result.GetProperty("mergedStores").GetInt32(), result.GetProperty("sharedStores").GetInt32()));

        // the second identity is merged away and both numbers are the first one's
        Assert.Equal(("Merged", aId), (await Query<string>(null, "SELECT status FROM cid.global_customer WHERE id = $1", bId), await Query<Guid>(null, "SELECT merged_into FROM cid.global_customer WHERE id = $1", bId)));
        Assert.Equal(2L, await Query<long>(null, "SELECT count(*) FROM cid.verified_contact WHERE global_customer_id = $1 AND status = 'Active'", aId));
        Assert.Equal(1L, await Query<long>(null, "SELECT count(*) FROM cid.customer_merge WHERE from_customer = $1 AND into_customer = $2 AND memberships = 2", bId, aId));

        // store 1: the old membership is an alias of the surviving one; store 2: the membership simply changed hands
        Assert.Equal(aMember, await Query<Guid>(_tenant, "SELECT new_membership_id FROM cid.membership_alias WHERE old_membership_id = $1", bMember));
        Assert.Equal(("Left", "Active"), (await Query<string>(_tenant, "SELECT status FROM cid.tenant_customer_membership WHERE id = $1", bMember), await Query<string>(_tenant, "SELECT status FROM cid.tenant_customer_membership WHERE id = $1", aMember)));
        Assert.Equal(aId, await Query<Guid>(store2, "SELECT global_customer_id FROM cid.tenant_customer_membership WHERE id = $1", bMember2));
        Assert.Equal(1L, await Query<long>(_tenant, "SELECT count(*) FROM audit.audit_record WHERE action = 'customer.merged' AND resource_id = $1 AND actor_kind = 'Customer'", aMember.ToString()));
        Assert.Equal(1L, await Query<long>(store2, "SELECT count(*) FROM audit.audit_record WHERE action = 'customer.merged'"));

        // the old public code no longer identifies anyone; the second number now signs in as the first identity
        HttpResponseMessage oldCode = await As("cashier").PostAsJsonAsync("/api/v1/customers/identify", new { publicCode = b.Code });
        Assert.Equal("not_member", (await Body(oldCode)).GetProperty("result").GetString());
        var again = _factory.CreateClient();
        again.DefaultRequestHeaders.Add("X-Forwarded-For", $"10.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}");
        await AgeOtps();
        JsonElement start = await Body(await again.PostAsJsonAsync("/api/v1/c/auth/otp", new { phone = b.Phone }));
        JsonElement session = await Body(await again.PostAsJsonAsync("/api/v1/c/auth/otp/verify", new { challengeId = start.GetProperty("challengeId").GetGuid(), code = _factory.Otps.Latest["+98" + b.Phone[1..]] }));
        Assert.Equal(a.Code, session.GetProperty("publicCode").GetString());

        // in store 1 the cashier finds the person under the surviving membership and still sees the credit that was given to the old one
        JsonElement found = await Body(await As("cashier").PostAsJsonAsync("/api/v1/customers/identify", new { publicCode = a.Code }));
        Assert.Equal((aMember, true), (found.GetProperty("tenantCustomerId").GetGuid(), found.GetProperty("hasCreditAccount").GetBoolean()));
        Assert.Equal("5000000", found.GetProperty("availableCredit").GetString());
        HttpResponseMessage second = await Idem(As("owner", false), "/api/v1/credit-accounts", new
        {
            tenantCustomerId = aMember, creditLimit = "1000",
            creditIdentity = new { type = "Individual", fullName = "رضا احمدی", nationalId = "0013542419" },
        });
        Assert.Equal("credit-account-exists", await Code(second));
        Assert.Equal(account, (await Body(await As("owner", false).GetAsync("/api/v1/credit-accounts?limit=200"))).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == account).GetProperty("id").GetGuid());

        // a second try with the same proof is spent; merging the merged-away identity again has nobody to merge
        Assert.Equal("otp-invalid", await Code(await a.Client.PostAsJsonAsync("/api/v1/c/me/merge", new { challengeId = ok.Challenge, code = ok.Code })));
    }
}
