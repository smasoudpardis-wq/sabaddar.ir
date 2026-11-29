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
using RetailCloud.Receivables.Application;

namespace RetailCloud.Api.Tests;

/// <summary>US-124 / CRD-006 / CRD-010 / AT-304 / AT-308 / SoD-02: aging, statement and giving a debt up with a manager's approval.</summary>
public sealed class ArrearsTests : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private readonly ApiFactory _factory;
    private readonly Guid _tenant = Guid.CreateVersion7(), _b1 = Guid.CreateVersion7(), _r1 = Guid.CreateVersion7(), _r2 = Guid.CreateVersion7(),
        _w1 = Guid.CreateVersion7();
    private readonly string _device = "dev-arr-" + Guid.NewGuid();
    private readonly Dictionary<string, (Guid Id, string Sub)> _u = [];
    private static readonly string Cs = Environment.GetEnvironmentVariable("RC_TEST_PG") ?? "Host=unused";
    private static readonly NpgsqlDataSource Ds = NpgsqlDataSource.Create(Cs);   // one pool for the whole class: a new source per call leaks connections

    public ArrearsTests(ApiFactory factory) => _factory = factory;

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("RC_TEST_PG") is null)
        {
            return;
        }

        var uow = new PostgresUnitOfWork(Ds);
        foreach (string n in new[] { "owner", "cashier", "cashier2", "accountant" })
        {
            _u[n] = (Guid.CreateVersion7(), $"arr-{n}-{Guid.NewGuid()}");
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
                     { ("owner", "TenantOwner", "Tenant"), ("cashier", "Cashier", "Branch"), ("cashier2", "Cashier", "Branch"), ("accountant", "Accountant", "Tenant") })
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
        await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), async (s, ct) =>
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

    private static int _seed = 200_000_000;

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

    /// <summary>A member of this store with a credit account of <paramref name="limit"/>.</summary>
    private async Task<(Guid Customer, Guid Account)> CreditCustomer(string limit, string? term = null, string creator = "owner")
    {
        Guid member = await MemberAsync(await NewPersonAsync());
        HttpResponseMessage r = await Idem(As(creator, false), "/api/v1/credit-accounts", new
        {
            tenantCustomerId = member, creditLimit = limit, paymentTermDays = term is null ? (int?)null : int.Parse(term, CultureInfo.InvariantCulture),
            creditIdentity = new { type = "Individual", fullName = "مشتری آزمون", nationalId = NationalCode() },
        });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (member, (await Body(r)).GetProperty("id").GetGuid());
    }

    private async Task<JsonElement> CartFor(string user, Guid register, Guid? customer, string sku, string qty = "1")
    {
        HttpResponseMessage created = await As(user).PostAsJsonAsync("/api/v1/pos/sales", new { registerId = register, clientDraftId = "d-" + Guid.NewGuid().ToString("N") });
        Guid id = (await Body(created)).GetProperty("id").GetGuid();
        JsonElement cart = await Body(await As(user).PostAsJsonAsync($"/api/v1/pos/sales/{id}/lines", new { barcode = sku, qty }));
        if (customer is { } c)
        {
            cart = await Body(await As(user).PostAsJsonAsync($"/api/v1/pos/sales/{id}/customer", new { expectedVersion = cart.GetProperty("version").GetInt32(), tenantCustomerId = c }));
        }

        return cart;
    }

    private Task<HttpResponseMessage> Tender(string user, JsonElement sale, string method, string amount) =>
        Idem(As(user), $"/api/v1/pos/sales/{sale.GetProperty("id").GetGuid()}/tenders", method == "Cash" ? new { method, amount, tendered = (string?)amount } : new { method, amount, tendered = (string?)null });

    private async Task<HttpResponseMessage> FinalizeCurrent(string user, JsonElement sale, Guid? approval = null)
    {
        Guid id = sale.GetProperty("id").GetGuid();
        JsonElement fresh = await Body(await As(user).GetAsync($"/api/v1/pos/sales/{id}"));
        return await Idem(As(user), $"/api/v1/sales/{id}/finalize",
            new { expectedVersion = fresh.GetProperty("version").GetInt32(), expectedTotal = fresh.GetProperty("totals").GetProperty("total").GetString(), approvalId = approval });
    }

    private static string Total(JsonElement cart) => cart.GetProperty("totals").GetProperty("total").GetString()!;

    private async Task<long> Outstanding(Guid account) => await Scalar<long>("SELECT outstanding FROM ar.credit_account WHERE id = $1", account);

    private async Task Run(string sql, params object[] args) =>
        await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(sql);
            foreach (object a in args)
            {
                cmd.Parameters.Add(new NpgsqlParameter { Value = a });
            }

            return await cmd.ExecuteNonQueryAsync(ct);
        });

    private static string Day(int fromToday) => DateOnly.FromDateTime(DateTime.UtcNow).AddDays(fromToday).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>An invoice already owed, due <paramref name="daysFromToday"/> days from now (negative: that many days late).</summary>
    private async Task<Guid> Owed(Guid account, long amount, int daysFromToday)
    {
        Guid id = Guid.CreateVersion7();
        await Run("INSERT INTO ar.receivable_entry (tenant_id, id, account_id, entry_type, amount, sign, due_date, open_amount, source_type, source_id) " +
                  "VALUES (core.current_tenant(), $1, $2, 'Charge', $3, 1, $4, $3, 'Sale', $5)", id, account, amount, DateOnly.Parse(Day(daysFromToday), CultureInfo.InvariantCulture), Guid.NewGuid());
        await Run("UPDATE ar.credit_account SET outstanding = outstanding + $2 WHERE id = $1", account, amount);
        return id;
    }

    private async Task<long> Open(Guid charge) => await Scalar<long>("SELECT open_amount FROM ar.receivable_entry WHERE id = $1", charge);

    private Task<HttpResponseMessage> WriteOff(string user, object body, string? key = null) => Idem(As(user, false), "/api/v1/receivables/write-offs", body, key);

    private async Task Approve(Guid approval, string by) =>
        Assert.Equal(HttpStatusCode.OK, (await As(by, false).PostAsJsonAsync($"/api/v1/approvals/{approval}/decision", new { decision = "Approve" })).StatusCode);

    [DbFact]
    public async Task AT304_what_is_owed_is_aged_in_bands_from_the_due_date_and_not_yet_due_counts_as_current()
    {
        var (_, account) = await CreditCustomer("9000000");
        await Owed(account, 1_000, -10);   // 0-30
        await Owed(account, 2_000, 10);    // not yet due: also the first band
        await Owed(account, 4_000, -45);   // 31-60
        await Owed(account, 8_000, -75);   // 61-90
        await Owed(account, 16_000, -120); // over 90
        var (_, nothingOwed) = await CreditCustomer("9000000");   // not in the report

        JsonElement row = default;
        bool seen = false;
        string? cursor = null;
        do
        {
            JsonElement page = await Body(await As("accountant", false).GetAsync($"/api/v1/receivables/aging?limit=2{(cursor is null ? "" : "&cursor=" + cursor)}"));
            foreach (JsonElement r in page.GetProperty("items").EnumerateArray())
            {
                Assert.NotEqual(nothingOwed, r.GetProperty("creditAccountId").GetGuid());
                if (r.GetProperty("creditAccountId").GetGuid() == account) { row = r; seen = true; }
            }

            cursor = page.GetProperty("page").GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.True(seen);
        Assert.Equal(["3000", "4000", "8000", "16000", "31000"], new[] { "bucket0to30", "bucket31to60", "bucket61to90", "bucketOver90", "total" }.Select(k => row.GetProperty(k).GetString()!).ToArray());
        Assert.EndsWith("***", row.GetProperty("maskedName").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await As("cashier", false).GetAsync("/api/v1/receivables/aging")).StatusCode);   // accounting.read, not for a cashier
        Assert.Equal(HttpStatusCode.BadRequest, (await As("accountant", false).GetAsync("/api/v1/receivables/aging?limit=0")).StatusCode);
    }

    [DbFact]
    public async Task CRD006_the_statement_follows_the_ledger_with_a_running_balance_and_the_references()
    {
        var (_, account) = await CreditCustomer("9000000");
        await Owed(account, 1_000_000, -3);
        HttpResponseMessage paid = await Idem(As("accountant", false), "/api/v1/receivables/collections", new { creditAccountId = account, amount = "400000", method = "ExternalCardTerminal", referenceNo = "STMT00001" });
        Assert.Equal(HttpStatusCode.Created, paid.StatusCode);

        JsonElement lines = (await Body(await As("accountant", false).GetAsync($"/api/v1/credit-accounts/{account}/statement"))).GetProperty("items");
        Assert.Equal(["Charge", "Collection"], lines.EnumerateArray().Select(l => l.GetProperty("type").GetString()!).ToArray());
        Assert.Equal(["1000000", "600000"], lines.EnumerateArray().Select(l => l.GetProperty("balance").GetString()!).ToArray());
        Assert.Equal(("1000000", "0"), (lines[0].GetProperty("debit").GetString()!, lines[0].GetProperty("credit").GetString()!));
        Assert.Equal(("0", "400000", "STMT00001"), (lines[1].GetProperty("debit").GetString()!, lines[1].GetProperty("credit").GetString()!, lines[1].GetProperty("reference").GetString()!));
        Assert.Equal(Day(-3), lines[0].GetProperty("dueDate").GetString());
        // a Charge line names its invoice and what is still open of it (to pick it for a write-off); a collection line does not
        Assert.Equal("600000", lines[0].GetProperty("openAmount").GetString());
        Assert.NotEqual(Guid.Empty, lines[0].GetProperty("chargeId").GetGuid());
        Assert.Equal(JsonValueKind.Null, lines[1].GetProperty("chargeId").ValueKind);

        // a range after the movements has none, and a year is the longest range
        string later = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(10).ToString("o", CultureInfo.InvariantCulture));
        Assert.Empty((await Body(await As("accountant", false).GetAsync($"/api/v1/credit-accounts/{account}/statement?from={later}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(1).ToString("o", CultureInfo.InvariantCulture))}"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await As("accountant", false).GetAsync($"/api/v1/credit-accounts/{account}/statement?from=2020-01-01T00:00:00Z")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await As("accountant", false).GetAsync($"/api/v1/credit-accounts/{Guid.NewGuid()}/statement")).StatusCode);
    }

    [DbFact]
    public async Task AT308_a_debt_is_given_up_only_with_a_managers_approval_for_exactly_these_invoices()
    {
        var (customer, account) = await CreditCustomer("9000000", creator: "accountant");
        Guid a = await Owed(account, 700_000, -100), b = await Owed(account, 300_000, -90);

        // without a decided approval a request is made and nothing is written
        HttpResponseMessage first = await WriteOff("accountant", new { chargeIds = new[] { a, b }, reason = "مشتری ناپدید شد" });
        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
        JsonElement problem = await Body(first);
        Assert.Equal("approval-required", problem.GetProperty("code").GetString());
        Guid approval = problem.GetProperty("approvalRequestId").GetGuid();
        Assert.Equal((700_000L, 300_000L), (await Open(a), await Open(b)));

        // the approval is for these two invoices and their total, nothing else
        await Approve(approval, "owner");
        Assert.Equal("approval-required", await Code(await WriteOff("accountant", new { chargeIds = new[] { a }, reason = "مشتری ناپدید شد", approvalId = approval })));

        HttpResponseMessage done = await WriteOff("accountant", new { chargeIds = new[] { b, a }, reason = "مشتری ناپدید شد", approvalId = approval });
        Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        JsonElement w = await Body(done);
        Assert.Equal(("1000000", 2), (w.GetProperty("amount").GetString()!, w.GetProperty("invoices").GetInt32()));
        Assert.Equal((0L, 0L), (await Open(a), await Open(b)));
        Assert.Equal(0L, await Scalar<long>("SELECT outstanding FROM ar.credit_account WHERE id = $1", account));

        // bad-debt expense against this customer's receivable, and the books agree (O-13, O-15)
        JsonElement j = (await Body(await As("owner", false).GetAsync("/api/v1/accounting/journals?sourceType=WriteOff&limit=100"))).GetProperty("items").EnumerateArray()
            .Single(e => e.GetProperty("source").GetProperty("id").GetGuid() == w.GetProperty("id").GetGuid());
        var lines = j.GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("accountCode").GetString()!, l => (l.GetProperty("debit").GetString(), l.GetProperty("credit").GetString()));
        Assert.Equal(("1000000", "0"), lines["5104"]);
        Assert.Equal(("0", "1000000"), lines["1105"]);
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM acc.journal_line l JOIN acc.journal_entry e ON e.id = l.entry_id WHERE e.source_id = $1 AND l.detail_id = $2", w.GetProperty("id").GetGuid(), customer));
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM ar.receivable_entry c WHERE c.account_id = $1 AND c.entry_type = 'Charge' AND c.open_amount <> c.amount " +
            "- coalesce((SELECT sum(al.amount) FROM ar.collection_allocation al WHERE al.charge_id = c.id), 0) - coalesce((SELECT sum(x.amount) FROM ar.write_off_charge x WHERE x.charge_id = c.id), 0)", account));

        // once: the same invoices are settled now, and the approval is spent
        Assert.Equal("nothing-owed", await Code(await WriteOff("accountant", new { chargeIds = new[] { a, b }, reason = "دوباره", approvalId = approval })));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM ar.write_off WHERE account_id = $1", account));
    }

    [DbFact]
    public async Task SoD02_the_manager_who_set_the_account_up_cannot_approve_giving_its_debt_up()
    {
        var (_, account) = await CreditCustomer("9000000");   // set up by the owner
        Guid a = await Owed(account, 500_000, -100);

        Guid approval = (await Body(await WriteOff("accountant", new { chargeIds = new[] { a }, reason = "ناپدید شد" }))).GetProperty("approvalRequestId").GetGuid();
        await Approve(approval, "owner");   // the owner may decide, but not for this account
        HttpResponseMessage refused = await WriteOff("accountant", new { chargeIds = new[] { a }, reason = "ناپدید شد", approvalId = approval });
        Assert.Equal((HttpStatusCode.Forbidden, "sod-violation"), (refused.StatusCode, await Code(refused)));
        Assert.Equal(500_000L, await Open(a));
    }

    [DbFact]
    public async Task A_write_off_needs_one_customers_open_invoices_a_reason_and_the_permission()
    {
        var (_, one) = await CreditCustomer("9000000", creator: "accountant");
        var (_, two) = await CreditCustomer("9000000", creator: "accountant");
        Guid a = await Owed(one, 100, -50), b = await Owed(two, 100, -50);

        Assert.Equal("mixed-accounts", await Code(await WriteOff("accountant", new { chargeIds = new[] { a, b }, reason = "دلیل" })));
        Assert.Equal(HttpStatusCode.NotFound, (await WriteOff("accountant", new { chargeIds = new[] { Guid.NewGuid() }, reason = "دلیل" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await WriteOff("accountant", new { chargeIds = new[] { a }, reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await WriteOff("accountant", new { chargeIds = new[] { a, a }, reason = "دلیل" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await WriteOff("accountant", new { chargeIds = Array.Empty<Guid>(), reason = "دلیل" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await WriteOff("cashier", new { chargeIds = new[] { a }, reason = "دلیل" })).StatusCode);   // receivables.writeoff: not a cashier
    }
}
