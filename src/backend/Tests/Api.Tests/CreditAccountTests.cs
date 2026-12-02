using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;
using RetailCloud.BuildingBlocks.Api;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Domain;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.Receivables.Application;

namespace RetailCloud.Api.Tests;

/// <summary>US-121 / CRD-001 / BR-080 / BR-081 / AB-07 / AT-300: credit accounts need a member, a complete identity, and a manager above the threshold.</summary>
public sealed class CreditAccountTests : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private readonly ApiFactory _factory;
    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Dictionary<string, (Guid Id, string Sub)> _u = [];
    private static readonly string Cs = Environment.GetEnvironmentVariable("RC_TEST_PG") ?? "Host=unused";
    private static readonly NpgsqlDataSource Ds = NpgsqlDataSource.Create(Cs);   // one pool for the whole class: a new source per call leaks connections

    public CreditAccountTests(ApiFactory factory) => _factory = factory;

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("RC_TEST_PG") is null)
        {
            return;
        }

        var uow = new PostgresUnitOfWork(Ds);
        foreach (string n in new[] { "owner", "accountant", "cashier" })
        {
            _u[n] = (Guid.CreateVersion7(), $"cr-{n}-{Guid.NewGuid()}");
            await uow.ExecuteWithoutTenantAsync(null, (s, ct) =>
                Exec(s, ct, "INSERT INTO iam.merchant_user (id, idp_issuer, idp_subject, display_name) VALUES ($1, $2, $3, $4)", _u[n].Id, ApiFactory.Issuer, _u[n].Sub, n));
        }

        await uow.ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), async (s, ct) =>
        {
            await Exec(s, ct, "INSERT INTO platform.tenant (id, legal_name, industry_code) VALUES ($1, 'اعتبار', 'supermarket')", _tenant);
            foreach ((string n, string role) in new[] { ("owner", "TenantOwner"), ("accountant", "Accountant"), ("cashier", "Cashier") })
            {
                await Exec(s, ct, "INSERT INTO iam.tenant_membership (tenant_id, user_id) VALUES ($1, $2)", _tenant, _u[n].Id);
                await Exec(s, ct, "INSERT INTO iam.role_assignment (tenant_id, id, user_id, role, scope_type, scope_id) VALUES ($1, $2, $3, $4, 'Tenant', NULL)",
                    _tenant, Guid.CreateVersion7(), _u[n].Id, role);
            }

            return 0;
        });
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
        await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(sql);
            foreach (object a in args)
            {
                cmd.Parameters.Add(new NpgsqlParameter { Value = a });
            }

            return (T)(await cmd.ExecuteScalarAsync(ct))!;
        });

    private HttpClient As(string user)
    {
        HttpClient c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(_u[user].Sub, acr: "mfa", authTime: DateTimeOffset.UtcNow));
        c.DefaultRequestHeaders.Add(RequestContextMiddleware.TenantHeader, _tenant.ToString());
        return c;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage r) => JsonElement.Parse(await r.Content.ReadAsStringAsync());

    private static async Task<string?> Code(HttpResponseMessage r) => (await Body(r)).TryGetProperty("code", out JsonElement c) ? c.GetString() : null;

    /// <summary>A member of the store: a global customer and its membership (the only id credit sees).</summary>
    private async Task<Guid> Member()
    {
        Guid global = Guid.CreateVersion7(), member = Guid.CreateVersion7();
        string code = "CU-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), async (s, ct) =>
        {
            await Exec(s, ct, "INSERT INTO cid.global_customer (id, public_code) VALUES ($1, $2)", global, code);
            await Exec(s, ct, "INSERT INTO cid.tenant_customer_membership (tenant_id, id, global_customer_id, join_source) VALUES ($1, $2, $3, 'Pos')", _tenant, member, global);
            return 0;
        });
        return member;
    }

    private static int _seed = 100_000_000;

    /// <summary>A national code that passes the control-digit rule.</summary>
    private static string NationalCode()
    {
        string nine = Interlocked.Increment(ref _seed).ToString("D9", CultureInfo.InvariantCulture);
        int sum = 0;
        for (int i = 0; i < 9; i++)
        {
            sum += (nine[i] - '0') * (10 - i);
        }

        int r = sum % 11;
        return nine + (r < 2 ? r : 11 - r).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>A legal id that passes its control-digit rule.</summary>
    private static string LegalId()
    {
        string ten = Interlocked.Increment(ref _seed).ToString("D10", CultureInfo.InvariantCulture);
        int[] coef = [29, 27, 23, 19, 17, 29, 27, 23, 19, 17];
        int dec = ten[9] - '0' + 2, sum = 0;
        for (int i = 0; i < 10; i++)
        {
            sum += (ten[i] - '0' + dec) * coef[i];
        }

        int r = sum % 11;
        return ten + (r == 10 ? 0 : r).ToString(CultureInfo.InvariantCulture);
    }

    private static object Person(Guid member, string? nationalId = null, string limit = "5000000") => new
    {
        tenantCustomerId = member, creditLimit = limit,
        creditIdentity = new { type = "Individual", fullName = "محمد رضایی", nationalId = nationalId ?? NationalCode() },
    };

    private async Task<HttpResponseMessage> Create(string user, object body, string? key = null, Guid? approval = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/credit-accounts") { Content = JsonContent.Create(body) };
        req.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        if (approval is { } a)
        {
            req.Headers.Add("X-Approval-Id", a.ToString());
        }

        return await As(user).SendAsync(req);
    }

    private async Task<HttpResponseMessage> Patch(string user, Guid id, object body, Guid? approval = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/credit-accounts/{id}") { Content = JsonContent.Create(body) };
        if (approval is { } a)
        {
            req.Headers.Add("X-Approval-Id", a.ToString());
        }

        return await As(user).SendAsync(req);
    }

    [DbFact]
    public async Task A_cashier_cannot_create_an_account_and_an_accountant_can()
    {
        Guid member = await Member();
        Assert.Equal(HttpStatusCode.Forbidden, (await Create("cashier", Person(member))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As("cashier").GetAsync("/api/v1/credit-accounts")).StatusCode);

        HttpResponseMessage r = await Create("accountant", Person(member));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        JsonElement a = await Body(r);
        Assert.Equal("5000000", a.GetProperty("creditLimit").GetString());
        Assert.Equal("5000000", a.GetProperty("available").GetString());
        Assert.Equal("0", a.GetProperty("outstanding").GetString());
        Assert.Equal(30, a.GetProperty("paymentTermDays").GetInt32());
        Assert.Equal("Active", a.GetProperty("status").GetString());
        Assert.Equal("م*** ر***", a.GetProperty("maskedName").GetString());
        Assert.DoesNotContain("رضایی", await r.Content.ReadAsStringAsync());
    }

    [DbFact]
    public async Task The_identity_is_kept_encrypted_and_every_creation_is_in_the_history()
    {
        Guid member = await Member();
        string national = NationalCode();
        Guid id = (await Body(await Create("accountant", Person(member, national)))).GetProperty("id").GetGuid();

        byte[] enc = await Scalar<byte[]>("SELECT credit_identity_enc FROM ar.credit_account WHERE id = $1", id);
        string raw = Encoding.UTF8.GetString(enc);
        Assert.DoesNotContain(national, raw);
        Assert.DoesNotContain("رضایی", raw);
        Assert.True(enc.Length > 28);
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM ar.credit_account_change WHERE account_id = $1 AND kind = 'Created'", id));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM audit.audit_record WHERE action = 'credit.account.created' AND resource_id = $1", id.ToString()));
    }

    [DbFact]
    public async Task The_identity_must_be_complete_for_its_type()
    {
        Guid member = await Member();
        object bad = new { tenantCustomerId = member, creditLimit = "1000", creditIdentity = new { type = "Individual", fullName = "علی", nationalId = "1234567890" } };
        HttpResponseMessage r = await Create("accountant", bad);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.True((await Body(r)).GetProperty("errors").TryGetProperty("creditIdentity.nationalId", out _));

        object noEconomic = new { tenantCustomerId = member, creditLimit = "1000", creditIdentity = new { type = "Legal", fullName = "شرکت نمونه", nationalId = LegalId() } };
        Assert.True((await Body(await Create("accountant", noEconomic))).GetProperty("errors").TryGetProperty("creditIdentity.economicCode", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await Create("accountant", new { tenantCustomerId = member, creditLimit = "-5", creditIdentity = new { type = "Individual", fullName = "علی", nationalId = NationalCode() } })).StatusCode);

        object legal = new { tenantCustomerId = member, creditLimit = "1000", paymentTermDays = 45,
            creditIdentity = new { type = "Legal", fullName = "شرکت نمونه", nationalId = LegalId(), economicCode = "411123456789" } };
        HttpResponseMessage ok = await Create("accountant", legal);
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.Equal(45, (await Body(ok)).GetProperty("paymentTermDays").GetInt32());
    }

    [DbFact]
    public async Task Only_a_member_gets_an_account_and_each_person_gets_one()
    {
        Assert.Equal("not-a-member", await Code(await Create("accountant", Person(Guid.NewGuid()))));

        Guid member = await Member(), other = await Member();
        string national = NationalCode();
        Assert.Equal(HttpStatusCode.Created, (await Create("accountant", Person(member, national))).StatusCode);
        Assert.Equal("credit-account-exists", await Code(await Create("accountant", Person(member))));
        Assert.Equal("credit-identity-used", await Code(await Create("accountant", Person(other, national))));
    }

    [DbFact]
    public async Task A_limit_above_the_threshold_needs_a_manager_and_the_approval_is_single_use()
    {
        Guid member = await Member();
        object big = Person(member, limit: "80000000");
        string key = Guid.NewGuid().ToString("N");
        HttpResponseMessage first = await Create("accountant", big, key);
        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);   // D07: approval-required is 403
        JsonElement problem = await Body(first);
        Assert.Equal("approval-required", problem.GetProperty("code").GetString());
        Guid approval = problem.GetProperty("approvalRequestId").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await As("accountant").PostAsJsonAsync($"/api/v1/approvals/{approval}/decision", new { decision = "Approve" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As("owner").PostAsJsonAsync($"/api/v1/approvals/{approval}/decision", new { decision = "Approve" })).StatusCode);

        // the approval is for this customer and this limit, nothing else
        Assert.Equal("approval-required", await Code(await Create("accountant", Person(member, limit: "90000000"), approval: approval)));
        HttpResponseMessage created = await Create("accountant", big, approval: approval);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Guid id = (await Body(created)).GetProperty("id").GetGuid();
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM ar.credit_account_change WHERE account_id = $1 AND approval_id = $2", id, approval));
    }

    [DbFact]
    public async Task A_change_is_versioned_kept_in_the_history_and_a_raise_past_the_threshold_asks_for_a_manager()
    {
        Guid member = await Member();
        Guid id = (await Body(await Create("accountant", Person(member)))).GetProperty("id").GetGuid();

        HttpResponseMessage stale = await Patch("accountant", id, new { expectedVersion = 7, paymentTermDays = 10 });
        Assert.Equal("version-conflict", await Code(stale));

        HttpResponseMessage term = await Patch("accountant", id, new { expectedVersion = 0, paymentTermDays = 10, creditLimit = "9000000", reason = "مشتری قدیمی" });
        Assert.Equal(HttpStatusCode.OK, term.StatusCode);
        JsonElement a = await Body(term);
        Assert.Equal(1, a.GetProperty("version").GetInt32());
        Assert.Equal("9000000", a.GetProperty("creditLimit").GetString());
        Assert.Equal(2L, await Scalar<long>("SELECT count(*) FROM ar.credit_account_change WHERE account_id = $1 AND kind IN ('Limit','Term')", id));

        HttpResponseMessage raise = await Patch("accountant", id, new { expectedVersion = 1, creditLimit = "100000000" });
        Assert.Equal("approval-required", await Code(raise));
        Assert.Equal(1, (await Body(await As("accountant").GetAsync($"/api/v1/credit-accounts/{id}"))).GetProperty("version").GetInt32());
        Guid approval = (await Body(raise)).GetProperty("approvalRequestId").GetGuid();
        await As("owner").PostAsJsonAsync($"/api/v1/approvals/{approval}/decision", new { decision = "Approve" });
        Assert.Equal(HttpStatusCode.OK, (await Patch("accountant", id, new { expectedVersion = 1, creditLimit = "100000000" }, approval)).StatusCode);

        // lowering never asks
        Assert.Equal(HttpStatusCode.OK, (await Patch("accountant", id, new { expectedVersion = 2, creditLimit = "1000000" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Patch("accountant", id, new { expectedVersion = 3 })).StatusCode);
    }

    [DbFact]
    public async Task An_account_with_a_balance_is_not_closed_and_a_closed_one_does_not_change()
    {
        Guid member = await Member();
        Guid id = (await Body(await Create("accountant", Person(member)))).GetProperty("id").GetGuid();
        Assert.Equal("Suspended", (await Body(await Patch("accountant", id, new { expectedVersion = 0, status = "Suspended", reason = "تأخیر" }))).GetProperty("status").GetString());
        Assert.Equal("Active", (await Body(await Patch("accountant", id, new { expectedVersion = 1, status = "Active" }))).GetProperty("status").GetString());

        await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), (s, ct) =>
            Exec(s, ct, "UPDATE ar.credit_account SET outstanding = 500 WHERE id = $1", id));
        Assert.Equal("credit-account-has-balance", await Code(await Patch("accountant", id, new { expectedVersion = 2, status = "Closed" })));
        await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), (s, ct) =>
            Exec(s, ct, "UPDATE ar.credit_account SET outstanding = 0 WHERE id = $1", id));
        Assert.Equal("Closed", (await Body(await Patch("accountant", id, new { expectedVersion = 2, status = "Closed" }))).GetProperty("status").GetString());
        Assert.Equal("credit-account-closed", await Code(await Patch("accountant", id, new { expectedVersion = 3, creditLimit = "1" })));
    }

    [DbFact]
    public async Task The_list_pages_and_filters_by_status_and_an_unknown_account_is_404()
    {
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await Create("accountant", Person(await Member()))).StatusCode);
        }

        JsonElement page = await Body(await As("accountant").GetAsync("/api/v1/credit-accounts?limit=2"));
        Assert.Equal(2, page.GetProperty("items").GetArrayLength());
        Assert.True(page.GetProperty("page").GetProperty("hasMore").GetBoolean());
        string cursor = page.GetProperty("page").GetProperty("nextCursor").GetString()!;
        JsonElement next = await Body(await As("accountant").GetAsync($"/api/v1/credit-accounts?limit=2&cursor={cursor}"));
        Assert.True(next.GetProperty("items").GetArrayLength() >= 1);
        Assert.Equal(0, (await Body(await As("accountant").GetAsync("/api/v1/credit-accounts?status=Closed"))).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await As("accountant").GetAsync("/api/v1/credit-accounts?status=Nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await As("accountant").GetAsync($"/api/v1/credit-accounts/{Guid.NewGuid()}")).StatusCode);
    }

    [DbFact]
    public async Task CRD007_CRD008_the_reminder_and_block_days_are_off_until_the_store_sets_them_and_lifting_a_block_is_remembered()
    {
        JsonElement off = await Body(await As("accountant").GetAsync("/api/v1/settings/credit-policy"));
        Assert.Equal(JsonValueKind.Null, off.GetProperty("autoBlockDays").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await As("cashier").GetAsync("/api/v1/settings/credit-policy")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await As("accountant").PutAsJsonAsync("/api/v1/settings/credit-policy", new { autoBlockDays = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await As("accountant").PutAsJsonAsync("/api/v1/settings/credit-policy", new { remindBeforeDays = 31 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await As("accountant").PutAsJsonAsync("/api/v1/settings/credit-policy", new { remindAfterDays = 91 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As("cashier").PutAsJsonAsync("/api/v1/settings/credit-policy", new { autoBlockDays = 30 })).StatusCode);

        HttpResponseMessage set = await As("accountant").PutAsJsonAsync("/api/v1/settings/credit-policy", new { autoBlockDays = 30, remindBeforeDays = 3 });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        JsonElement now = await Body(await As("accountant").GetAsync("/api/v1/settings/credit-policy"));
        Assert.Equal((30, 3, JsonValueKind.Null), (now.GetProperty("autoBlockDays").GetInt32(), now.GetProperty("remindBeforeDays").GetInt32(), now.GetProperty("remindAfterDays").ValueKind));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM audit.audit_record WHERE action = 'credit.policy.changed'"));

        // a manager who lifts a block is remembered, so the nightly job does not overrule them over the same old invoice
        Guid id = (await Body(await Create("accountant", Person(await Member())))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Patch("accountant", id, new { expectedVersion = 0, status = "Suspended", reason = "تأخیر" })).StatusCode);
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM ar.credit_account WHERE id = $1 AND reactivated_on IS NOT NULL", id));   // suspended is not lifted
        Assert.Equal(HttpStatusCode.OK, (await Patch("accountant", id, new { expectedVersion = 1, status = "Active" })).StatusCode);
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM ar.credit_account WHERE id = $1 AND reactivated_on IS NOT NULL", id));
    }
}
