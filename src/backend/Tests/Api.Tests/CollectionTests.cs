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

/// <summary>US-123 / CRD-004 / BR-084 / AT-302 / AT-311 / AT-312: money from a customer goes to the oldest invoices first (or those chosen), the rest is an advance.</summary>
public sealed class CollectionTests : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private readonly ApiFactory _factory;
    private readonly Guid _tenant = Guid.CreateVersion7(), _b1 = Guid.CreateVersion7(), _r1 = Guid.CreateVersion7(), _r2 = Guid.CreateVersion7(),
        _w1 = Guid.CreateVersion7();
    private readonly string _device = "dev-col-" + Guid.NewGuid();
    private readonly Dictionary<string, (Guid Id, string Sub)> _u = [];
    private static readonly string Cs = Environment.GetEnvironmentVariable("RC_TEST_PG") ?? "Host=unused";
    private static readonly NpgsqlDataSource Ds = NpgsqlDataSource.Create(Cs);   // one pool for the whole class: a new source per call leaks connections

    public CollectionTests(ApiFactory factory) => _factory = factory;

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("RC_TEST_PG") is null)
        {
            return;
        }

        var uow = new PostgresUnitOfWork(Ds);
        foreach (string n in new[] { "owner", "cashier", "cashier2", "cashier3" })
        {
            _u[n] = (Guid.CreateVersion7(), $"col-{n}-{Guid.NewGuid()}");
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
                     { ("owner", "TenantOwner", "Tenant"), ("cashier", "Cashier", "Branch"), ("cashier2", "Cashier", "Branch"), ("cashier3", "Cashier", "Branch") })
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
    private async Task<(Guid Customer, Guid Account)> CreditCustomer(string limit, string? term = null)
    {
        Guid member = await MemberAsync(await NewPersonAsync());
        HttpResponseMessage r = await Idem(As("owner", false), "/api/v1/credit-accounts", new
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

    /// <summary>An invoice that is already owed (a credit sale of an earlier day), due on <paramref name="due"/>.</summary>
    private async Task<Guid> Owed(Guid account, long amount, string due)
    {
        Guid id = Guid.CreateVersion7();
        await Run("INSERT INTO ar.receivable_entry (tenant_id, id, account_id, entry_type, amount, sign, due_date, open_amount, source_type, source_id) " +
                  "VALUES (core.current_tenant(), $1, $2, 'Charge', $3, 1, $4, $3, 'Sale', $5)", id, account, amount, DateOnly.Parse(due, CultureInfo.InvariantCulture), Guid.NewGuid());
        await Run("UPDATE ar.credit_account SET outstanding = outstanding + $2 WHERE id = $1", account, amount);
        return id;
    }

    private Task<HttpResponseMessage> Collect(string user, object body, string? key = null) => Idem(As(user), "/api/v1/receivables/collections", body, key);

    private async Task<Guid> Drawer(string user, Guid register)
    {
        HttpResponseMessage r = await Idem(As(user), "/api/v1/shifts", new { registerId = register, openingCash = "0" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await Body(r)).GetProperty("id").GetGuid();
    }

    private async Task<long> Open(Guid charge) => await Scalar<long>("SELECT open_amount FROM ar.receivable_entry WHERE id = $1", charge);

    private async Task<Dictionary<string, (long Debit, long Credit)>> EntryOf(Guid collection)
    {
        JsonElement j = (await Body(await As("owner", false).GetAsync("/api/v1/accounting/journals?sourceType=Collection&limit=100"))).GetProperty("items").EnumerateArray()
            .Single(e => e.GetProperty("source").GetProperty("id").GetGuid() == collection);
        Assert.Equal("Posted", j.GetProperty("status").GetString());
        return j.GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("accountCode").GetString()!,
            l => (long.Parse(l.GetProperty("debit").GetString()!, CultureInfo.InvariantCulture), long.Parse(l.GetProperty("credit").GetString()!, CultureInfo.InvariantCulture)));
    }

    /// <summary>O-13 and O-15 for this account: the projection and every invoice agree with the ledger and the allocations.</summary>
    private async Task AssertBooksAgree(Guid account)
    {
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM ar.credit_account a WHERE a.id = $1 AND a.outstanding <> coalesce((SELECT sum(sign * amount) FROM ar.receivable_entry r WHERE r.account_id = a.id), 0)", account));
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM ar.receivable_entry c WHERE c.account_id = $1 AND c.entry_type = 'Charge' " +
            "AND c.open_amount <> c.amount - coalesce((SELECT sum(al.amount) FROM ar.collection_allocation al WHERE al.charge_id = c.id), 0)", account));
    }

    [DbFact]
    public async Task AT311_a_receipt_pays_the_oldest_invoice_first_and_then_the_next_for_what_is_left()
    {
        var (_, account) = await CreditCustomer("9000000");
        Guid older = await Owed(account, 2_000_000, "2026-11-01"), newer = await Owed(account, 2_000_000, "2026-12-01");
        Guid shift = await Drawer("cashier", _r1);

        HttpResponseMessage r = await Collect("cashier", new { creditAccountId = account, amount = "3000000", method = "Cash", shiftId = shift });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        JsonElement c = await Body(r);
        Assert.Equal("0", c.GetProperty("advanceCreated").GetString());
        Assert.Equal(["2000000", "1000000"], c.GetProperty("allocations").EnumerateArray().Select(a => a.GetProperty("amount").GetString()!).ToArray());
        Assert.Equal([older, newer], c.GetProperty("allocations").EnumerateArray().Select(a => a.GetProperty("chargeId").GetGuid()).ToArray());
        Assert.Equal((0L, 1_000_000L), (await Open(older), await Open(newer)));
        Assert.Equal(1_000_000L, await Outstanding(account));

        // the cash is in the cashier's drawer, the entry debits it and credits this customer's receivable, and the books agree (AT-312)
        Assert.Equal(3_000_000L, await Scalar<long>("SELECT coalesce(sum(amount), 0)::bigint FROM sales.cash_movement WHERE shift_id = $1 AND direction = 'In'", shift));
        Dictionary<string, (long Debit, long Credit)> entry = await EntryOf(c.GetProperty("id").GetGuid());
        Assert.Equal((3_000_000L, 0L), entry["1101"]);
        Assert.Equal((0L, 3_000_000L), entry["1105"]);
        await AssertBooksAgree(account);
    }

    [DbFact]
    public async Task BR084_what_no_invoice_takes_is_the_customers_advance()
    {
        var (customer, account) = await CreditCustomer("9000000");
        Guid only = await Owed(account, 1_500_000, "2026-11-10");
        Guid shift = await Drawer("cashier", _r1);

        JsonElement c = await Body(await Collect("cashier", new { creditAccountId = account, amount = "2000000", method = "Cash", shiftId = shift }));
        Assert.Equal("500000", c.GetProperty("advanceCreated").GetString());
        Assert.Equal(0L, await Open(only));
        Assert.Equal(0L, await Outstanding(account));
        Assert.Equal(500_000L, await Scalar<long>("SELECT advance FROM ar.credit_account WHERE id = $1", account));
        Dictionary<string, (long Debit, long Credit)> entry = await EntryOf(c.GetProperty("id").GetGuid());
        Assert.Equal((2_000_000L, 0L), entry["1101"]);
        Assert.Equal((0L, 1_500_000L), entry["1105"]);
        Assert.Equal((0L, 500_000L), entry["2102"]);   // the customer's advance, with the customer as its detail
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM acc.journal_line l JOIN acc.journal_entry e ON e.id = l.entry_id WHERE e.source_id = $1 AND l.detail_id = $2 AND l.credit = 500000", c.GetProperty("id").GetGuid(), customer));

        // a receipt with nothing owed at all is all advance, and no ledger entry is needed for it
        JsonElement second = await Body(await Collect("cashier", new { creditAccountId = account, amount = "100000", method = "Cash", shiftId = shift }));
        Assert.Equal("100000", second.GetProperty("advanceCreated").GetString());
        Assert.Empty(second.GetProperty("allocations").EnumerateArray());
        Assert.Equal(600_000L, await Scalar<long>("SELECT advance FROM ar.credit_account WHERE id = $1", account));
        await AssertBooksAgree(account);
    }

    [DbFact]
    public async Task BR084_the_user_may_choose_the_invoices_and_a_wrong_choice_is_refused_whole()
    {
        var (_, account) = await CreditCustomer("9000000");
        Guid older = await Owed(account, 1_000_000, "2026-11-01"), newer = await Owed(account, 1_000_000, "2026-12-01");
        Guid shift = await Drawer("cashier", _r1);

        // more than an invoice has open, the same invoice twice, an unknown one, and more than was paid
        foreach (object[] bad in new[]
                 {
                     new object[] { new { chargeId = newer, amount = "1000001" } },
                     new object[] { new { chargeId = newer, amount = "100" }, new { chargeId = newer, amount = "100" } },
                     new object[] { new { chargeId = Guid.NewGuid(), amount = "100" } },
                     new object[] { new { chargeId = newer, amount = "600000" }, new { chargeId = older, amount = "600000" } },
                 })
        {
            HttpResponseMessage r = await Collect("cashier", new { creditAccountId = account, amount = "1000000", method = "Cash", shiftId = shift, allocations = bad });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }

        Assert.Equal((1_000_000L, 1_000_000L), (await Open(older), await Open(newer)));   // nothing was taken
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM ar.collection WHERE account_id = $1", account));
        Assert.Equal(0L, await Scalar<long>("SELECT coalesce(sum(amount), 0)::bigint FROM sales.cash_movement WHERE shift_id = $1", shift));

        // the newer invoice first, as chosen; what the choice leaves is the advance
        JsonElement c = await Body(await Collect("cashier", new { creditAccountId = account, amount = "1200000", method = "Cash", shiftId = shift,
            allocations = new[] { new { chargeId = newer, amount = "1000000" } } }));
        Assert.Equal("200000", c.GetProperty("advanceCreated").GetString());
        Assert.Equal((1_000_000L, 0L), (await Open(older), await Open(newer)));
        await AssertBooksAgree(account);
    }

    [DbFact]
    public async Task A_card_slip_is_used_once_and_a_cash_receipt_goes_only_into_the_cashiers_own_open_shift()
    {
        var (_, account) = await CreditCustomer("9000000");
        await Owed(account, 3_000_000, "2026-11-05");
        Guid mine = await Drawer("cashier", _r1);
        Guid theirs = await Drawer("cashier2", _r2);

        Assert.Equal("no-open-shift", await Code(await Collect("cashier3", new { creditAccountId = account, amount = "1000", method = "Cash" })));   // no drawer of their own
        Assert.Equal(HttpStatusCode.NotFound, (await Collect("cashier", new { creditAccountId = account, amount = "1000", method = "Cash", shiftId = theirs })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Collect("cashier", new { creditAccountId = account, amount = "1000", method = "ExternalCardTerminal" })).StatusCode);   // no slip
        Assert.Equal(HttpStatusCode.BadRequest, (await Collect("cashier", new { creditAccountId = account, amount = "0", method = "Cash", shiftId = mine })).StatusCode);

        HttpResponseMessage card = await Collect("cashier", new { creditAccountId = account, amount = "1000000", method = "ExternalCardTerminal", referenceNo = "SLIP12345" });
        Assert.Equal(HttpStatusCode.Created, card.StatusCode);
        Dictionary<string, (long Debit, long Credit)> entry = await EntryOf((await Body(card)).GetProperty("id").GetGuid());
        Assert.Equal((1_000_000L, 0L), entry["1104"]);   // the card in transit until the bank settles it
        Assert.Equal(0L, await Scalar<long>("SELECT coalesce(sum(amount), 0)::bigint FROM sales.cash_movement WHERE shift_id = $1", mine));   // nothing in the drawer

        HttpResponseMessage again = await Collect("cashier", new { creditAccountId = account, amount = "1000000", method = "ExternalCardTerminal", referenceNo = "SLIP12345" });
        Assert.Equal((HttpStatusCode.Conflict, "duplicate-reference"), (again.StatusCode, await Code(again)));
        Assert.Equal(2_000_000L, await Outstanding(account));
        await AssertBooksAgree(account);
    }

    [DbFact]
    public async Task Two_receipts_at_once_never_take_the_same_rial_off_one_invoice()
    {
        var (_, account) = await CreditCustomer("9000000");
        Guid only = await Owed(account, 2_000_000, "2026-11-05");
        Guid a = await Drawer("cashier", _r1), b = await Drawer("cashier2", _r2);

        HttpResponseMessage[] both = await Task.WhenAll(
            Collect("cashier", new { creditAccountId = account, amount = "2000000", method = "Cash", shiftId = a }),
            Collect("cashier2", new { creditAccountId = account, amount = "2000000", method = "Cash", shiftId = b }));
        Assert.All(both, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(0L, await Open(only));
        Assert.Equal(2_000_000L, await Scalar<long>("SELECT coalesce(sum(allocated), 0)::bigint FROM ar.collection WHERE account_id = $1", account));
        Assert.Equal(2_000_000L, await Scalar<long>("SELECT advance FROM ar.credit_account WHERE id = $1", account));   // the second receipt found nothing left to pay
        await AssertBooksAgree(account);
    }

    [DbFact]
    public async Task A_replay_returns_the_same_receipt_and_a_closed_or_unknown_account_takes_none()
    {
        var (_, account) = await CreditCustomer("9000000");
        await Owed(account, 500_000, "2026-11-05");
        Guid shift = await Drawer("cashier", _r1);
        string key = Guid.NewGuid().ToString("N");
        JsonElement first = await Body(await Collect("cashier", new { creditAccountId = account, amount = "500000", method = "Cash", shiftId = shift }, key));
        JsonElement replay = await Body(await Collect("cashier", new { creditAccountId = account, amount = "500000", method = "Cash", shiftId = shift }, key));
        Assert.Equal(first.GetProperty("id").GetGuid(), replay.GetProperty("id").GetGuid());
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM ar.collection WHERE account_id = $1", account));

        Assert.Equal(HttpStatusCode.NotFound, (await Collect("cashier", new { creditAccountId = Guid.NewGuid(), amount = "1000", method = "Cash", shiftId = shift })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As("owner", false).PatchAsJsonAsync($"/api/v1/credit-accounts/{account}", new { expectedVersion = 1, status = "Closed" })).StatusCode);
        Assert.Equal("credit-account-closed", await Code(await Collect("cashier", new { creditAccountId = account, amount = "1000", method = "Cash", shiftId = shift })));
    }
}
