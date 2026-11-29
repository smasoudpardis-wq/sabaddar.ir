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

/// <summary>US-122 / CRD-002 / CRD-003 / BR-082 / AT-301 / AT-310: a credit sale is checked against the account's lock inside Finalize and charged to the receivable ledger.</summary>
public sealed class CreditSaleTests : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private readonly ApiFactory _factory;
    private readonly Guid _tenant = Guid.CreateVersion7(), _b1 = Guid.CreateVersion7(), _r1 = Guid.CreateVersion7(), _r2 = Guid.CreateVersion7(),
        _w1 = Guid.CreateVersion7();
    private readonly string _device = "dev-crs-" + Guid.NewGuid();
    private readonly Dictionary<string, (Guid Id, string Sub)> _u = [];
    private static readonly string Cs = Environment.GetEnvironmentVariable("RC_TEST_PG") ?? "Host=unused";
    private static readonly NpgsqlDataSource Ds = NpgsqlDataSource.Create(Cs);   // one pool for the whole class: a new source per call leaks connections

    public CreditSaleTests(ApiFactory factory) => _factory = factory;

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("RC_TEST_PG") is null)
        {
            return;
        }

        var uow = new PostgresUnitOfWork(Ds);
        foreach (string n in new[] { "owner", "cashier", "cashier2" })
        {
            _u[n] = (Guid.CreateVersion7(), $"crs-{n}-{Guid.NewGuid()}");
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

    [DbFact]
    public async Task A_credit_tender_needs_a_member_with_an_account_that_is_active()
    {
        await Product("CR-A", "100000", "100", "50000");
        await OpenShift("cashier", _r1);

        JsonElement anonymous = await CartFor("cashier", _r1, null, "CR-A");
        HttpResponseMessage noCustomer = await Tender("cashier", anonymous, "CustomerCredit", Total(anonymous));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "customer-required"), (noCustomer.StatusCode, await Code(noCustomer)));

        Guid member = await MemberAsync(await NewPersonAsync());   // a member without an account
        JsonElement noAccount = await CartFor("cashier", _r1, member, "CR-A");
        Assert.Equal("no-credit-account", await Code(await Tender("cashier", noAccount, "CustomerCredit", Total(noAccount))));

        var (customer, account) = await CreditCustomer("5000000");
        JsonElement cart = await CartFor("cashier", _r1, customer, "CR-A");
        await As("owner", false).PatchAsJsonAsync($"/api/v1/credit-accounts/{account}", new { expectedVersion = 0, status = "Suspended", reason = "تأخیر" });
        Assert.Equal("credit-account-suspended", await Code(await Tender("cashier", cart, "CustomerCredit", Total(cart))));
    }

    [DbFact]
    public async Task AT301_a_credit_sale_charges_the_account_posts_the_receivable_with_the_customer_and_shows_the_due_date()
    {
        await Product("CR-B", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        var (customer, account) = await CreditCustomer("5000000", "10");

        JsonElement cart = await CartFor("cashier", _r1, customer, "CR-B", "3");   // 330,000 with 10% tax
        string total = Total(cart);
        long due = long.Parse(total, CultureInfo.InvariantCulture);
        long cash = 100_000, credit = due - cash;
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", cart, "Cash", cash.ToString(CultureInfo.InvariantCulture))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", cart, "CustomerCredit", credit.ToString(CultureInfo.InvariantCulture))).StatusCode);

        HttpResponseMessage done = await FinalizeCurrent("cashier", cart);
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        JsonElement sale = await Body(done);
        Assert.Equal(credit.ToString(CultureInfo.InvariantCulture), sale.GetProperty("credit").GetProperty("amount").GetString());
        DateOnly dueDate = DateOnly.Parse(sale.GetProperty("credit").GetProperty("dueDate").GetString()!, CultureInfo.InvariantCulture);
        Assert.InRange(dueDate.DayNumber - DateOnly.FromDateTime(DateTime.UtcNow).DayNumber, 9, 11);

        Assert.Equal(credit, await Outstanding(account));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM ar.receivable_entry WHERE account_id = $1 AND entry_type = 'Charge' AND amount = $2 AND open_amount = $2", account, credit));

        // the entry debits the trade receivables of THIS customer (DI-043) beside the cash, and balances
        Guid saleId = sale.GetProperty("id").GetGuid();
        Dictionary<string, (long Debit, long Credit)> entry = await Entry(saleId, "sale");
        Assert.Equal(credit, entry["1105"].Debit);
        Assert.Equal(cash, entry["1101"].Debit);
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM acc.journal_line l JOIN acc.journal_entry e ON e.id = l.entry_id WHERE e.source_id = $1 AND l.detail_type = 'Customer' AND l.detail_id = $2", saleId, customer));

        // the receipt shows the credit and when it is due; the balance matches the ledger (O-13)
        JsonElement receipt = (await Body(await As("cashier").PostAsJsonAsync($"/api/v1/sales/{saleId}/print", new { format = "80mm" }))).GetProperty("receipt");
        Assert.Equal(credit.ToString(CultureInfo.InvariantCulture), receipt.GetProperty("credit").GetProperty("amount").GetString());
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM ar.credit_account a WHERE a.id = $1 AND a.outstanding <> coalesce((SELECT sum(sign * amount) FROM ar.receivable_entry r WHERE r.account_id = a.id), 0)", account));
    }

    [DbFact]
    public async Task BR082_a_sale_over_the_limit_waits_for_a_manager_and_nothing_is_kept_meanwhile()
    {
        await Product("CR-C", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        var (customer, account) = await CreditCustomer("100000");   // less than the 110,000 bill

        JsonElement cart = await CartFor("cashier", _r1, customer, "CR-C");
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", cart, "CustomerCredit", Total(cart))).StatusCode);
        HttpResponseMessage refused = await FinalizeCurrent("cashier", cart);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        JsonElement problem = await Body(refused);
        Assert.Equal("credit-limit-exceeded", problem.GetProperty("code").GetString());
        Assert.Equal("100000", problem.GetProperty("context").GetProperty("available").GetString());
        Guid approval = problem.GetProperty("context").GetProperty("approvalRequestId").GetGuid();
        Assert.Equal(0L, await Outstanding(account));
        Assert.Equal("Draft", (await Body(await As("cashier").GetAsync($"/api/v1/pos/sales/{cart.GetProperty("id").GetGuid()}"))).GetProperty("status").GetString());

        // a retry before the decision points at the same request; a manager (never the cashier) decides
        Assert.Equal(approval, (await Body(await FinalizeCurrent("cashier", cart, approval))).GetProperty("context").GetProperty("approvalRequestId").GetGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await As("cashier").PostAsJsonAsync($"/api/v1/approvals/{approval}/decision", new { decision = "Approve" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As("owner").PostAsJsonAsync($"/api/v1/approvals/{approval}/decision", new { decision = "Approve" })).StatusCode);
        HttpResponseMessage allowed = await FinalizeCurrent("cashier", cart, approval);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(110_000L, await Outstanding(account));
        // the approval was used once
        Assert.Equal(HttpStatusCode.Conflict, (await FinalizeCurrent("cashier", await CartFor("cashier", _r1, customer, "CR-C"), approval)).StatusCode);
    }

    [DbFact]
    public async Task BR082_an_overdue_invoice_blocks_new_credit_unless_the_account_does_not_block()
    {
        await Product("CR-D", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        var (customer, account) = await CreditCustomer("9000000");
        await Exec("INSERT INTO ar.receivable_entry (tenant_id, id, account_id, entry_type, amount, sign, due_date, open_amount, source_type, source_id) " +
                   "VALUES (core.current_tenant(), $1, $2, 'Charge', 500000, 1, '2026-01-01', 500000, 'Sale', $3)", Guid.NewGuid(), account, Guid.NewGuid());
        await Exec("UPDATE ar.credit_account SET outstanding = 500000 WHERE id = $1", account);

        JsonElement cart = await CartFor("cashier", _r1, customer, "CR-D");
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", cart, "CustomerCredit", Total(cart))).StatusCode);
        HttpResponseMessage overdue = await FinalizeCurrent("cashier", cart);
        string overdueText = await overdue.Content.ReadAsStringAsync();
        JsonElement problem = JsonElement.Parse(overdueText);
        Assert.True(problem.TryGetProperty("code", out JsonElement overdueCode) && overdueCode.GetString() == "credit-overdue", overdueText);
        Assert.Equal("2026-01-01", problem.GetProperty("context").GetProperty("oldestOverdueDueDate").GetString());

        // the accountant turns the block off for this account: the sale goes through
        Assert.Equal(HttpStatusCode.OK, (await As("owner", false).PatchAsJsonAsync($"/api/v1/credit-accounts/{account}", new { expectedVersion = 0, blockOnOverdue = false })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await FinalizeCurrent("cashier", cart)).StatusCode);
        Assert.Equal(610_000L, await Outstanding(account));
    }

    [DbFact]
    public async Task A_suspended_account_refuses_the_sale_at_finalize_and_the_sale_stays_open()
    {
        Guid variant = await Product("CR-E", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        var (customer, account) = await CreditCustomer("5000000");
        JsonElement cart = await CartFor("cashier", _r1, customer, "CR-E");
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", cart, "CustomerCredit", Total(cart))).StatusCode);
        await As("owner", false).PatchAsJsonAsync($"/api/v1/credit-accounts/{account}", new { expectedVersion = 0, status = "Suspended" });

        Assert.Equal("credit-account-suspended", await Code(await FinalizeCurrent("cashier", cart)));
        Assert.Equal(0L, await Outstanding(account));
        Assert.Equal("100", await OnHand(variant));   // nothing was issued

        // the tender can be voided and the bill paid in cash instead
        Assert.Equal(HttpStatusCode.OK, (await Idem(As("cashier"), $"/api/v1/pos/sales/{cart.GetProperty("id").GetGuid()}/tenders/1/void",
            new { expectedVersion = (await Body(await As("cashier").GetAsync($"/api/v1/pos/sales/{cart.GetProperty("id").GetGuid()}"))).GetProperty("version").GetInt32(), reason = "حساب مسدود" })).StatusCode);
    }

    [DbFact]
    public async Task AT310_two_sales_at_once_for_one_customer_only_what_the_limit_allows_succeeds()
    {
        await Product("CR-F", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        await OpenShift("cashier2", _r2);
        var (customer, account) = await CreditCustomer("200000");   // room for one 110,000 sale, not two

        JsonElement a = await CartFor("cashier", _r1, customer, "CR-F");
        JsonElement b = await CartFor("cashier2", _r2, customer, "CR-F");
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", a, "CustomerCredit", Total(a))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier2", b, "CustomerCredit", Total(b))).StatusCode);

        HttpResponseMessage[] both = await Task.WhenAll(FinalizeCurrent("cashier", a), FinalizeCurrent("cashier2", b));
        Assert.Single(both, r => r.StatusCode == HttpStatusCode.OK);
        HttpResponseMessage loser = both.Single(r => r.StatusCode != HttpStatusCode.OK);
        Assert.Equal("credit-limit-exceeded", await Code(loser));
        Assert.Equal(110_000L, await Outstanding(account));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM ar.receivable_entry WHERE account_id = $1 AND entry_type = 'Charge'", account));
    }

    private async Task Exec(string sql, params object[] args) =>
        await new PostgresUnitOfWork(Ds).ExecuteAsync(new FixedTenantContext(new TenantId(_tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(sql);
            foreach (object a in args)
            {
                cmd.Parameters.Add(new NpgsqlParameter { Value = a });
            }

            return await cmd.ExecuteNonQueryAsync(ct);
        });

    private async Task<string> OnHand(Guid variant) =>
        (await Body(await As("owner", false).GetAsync($"/api/v1/inventory/balances?variantId={variant}&warehouseId={_w1}"))).GetProperty("items")[0].GetProperty("onHand").GetString()!;

    [DbFact]
    public async Task AT313_a_customer_sees_their_own_invoices_and_credit_and_nobody_elses()
    {
        await Product("CR-P", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        var me = await NewPersonAsync();
        var other = await NewPersonAsync();
        Guid mine = await MemberAsync(me), theirs = await MemberAsync(other);
        foreach ((Guid m, string name) in new[] { (mine, "من"), (theirs, "دیگری") })
        {
            Assert.Equal(HttpStatusCode.Created, (await Idem(As("owner", false), "/api/v1/credit-accounts", new
            {
                tenantCustomerId = m, creditLimit = "5000000", creditIdentity = new { type = "Individual", fullName = name, nationalId = NationalCode() },
            })).StatusCode);
        }

        JsonElement cart = await CartFor("cashier", _r1, mine, "CR-P");
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", cart, "CustomerCredit", Total(cart))).StatusCode);
        JsonElement done = await Body(await FinalizeCurrent("cashier", cart));
        Guid saleId = done.GetProperty("id").GetGuid();
        JsonElement theirCart = await CartFor("cashier", _r1, theirs, "CR-P");
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", theirCart, "CustomerCredit", Total(theirCart))).StatusCode);
        Guid theirSale = (await Body(await FinalizeCurrent("cashier", theirCart))).GetProperty("id").GetGuid();

        Guid membership = (await Body(await me.Client.GetAsync("/api/v1/c/memberships"))).GetProperty("items")[0].GetProperty("membershipId").GetGuid();
        JsonElement credit = await Body(await me.Client.GetAsync($"/api/v1/c/memberships/{membership}/credit"));
        Assert.Equal("110000", credit.GetProperty("outstanding").GetString());
        Assert.Equal("0", credit.GetProperty("overdue").GetString());
        Assert.Equal(1, credit.GetProperty("openCharges").GetArrayLength());
        Assert.Equal("110000", credit.GetProperty("openCharges")[0].GetProperty("open").GetString());
        Assert.NotEqual(JsonValueKind.Null, credit.GetProperty("nextDueDate").ValueKind);

        JsonElement receipts = (await Body(await me.Client.GetAsync("/api/v1/c/receipts"))).GetProperty("items");
        Assert.Equal(saleId, Assert.Single(receipts.EnumerateArray()).GetProperty("saleId").GetGuid());
        HttpResponseMessage detail = await me.Client.GetAsync($"/api/v1/c/memberships/{membership}/receipts/{saleId}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal("110000", (await Body(detail)).GetProperty("totals").GetProperty("total").GetString());

        // someone else's invoice, someone else's membership, and no token at all
        Assert.Equal(HttpStatusCode.NotFound, (await me.Client.GetAsync($"/api/v1/c/memberships/{membership}/receipts/{theirSale}")).StatusCode);
        Guid otherMembership = (await Body(await other.Client.GetAsync("/api/v1/c/memberships"))).GetProperty("items")[0].GetProperty("membershipId").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await me.Client.GetAsync($"/api/v1/c/memberships/{otherMembership}/credit")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await me.Client.GetAsync($"/api/v1/c/memberships/{otherMembership}/receipts/{theirSale}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/v1/c/receipts")).StatusCode);
    }

    [DbFact]
    public async Task NFRPRIV003_a_customer_exports_their_data_and_asks_to_be_erased_unless_a_store_is_owed()
    {
        await Product("CR-E", "100000", "100", "50000");
        await OpenShift("cashier", _r1);
        var me = await NewPersonAsync();
        Guid mine = await MemberAsync(me);
        Assert.Equal(HttpStatusCode.Created, (await Idem(As("owner", false), "/api/v1/credit-accounts", new
        {
            tenantCustomerId = mine, creditLimit = "5000000", creditIdentity = new { type = "Individual", fullName = "من", nationalId = NationalCode() },
        })).StatusCode);
        JsonElement cart = await CartFor("cashier", _r1, mine, "CR-E");
        Assert.Equal(HttpStatusCode.OK, (await Tender("cashier", cart, "CustomerCredit", Total(cart))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await FinalizeCurrent("cashier", cart)).StatusCode);

        // the export holds the person's own stores, what they owe and their invoices; no token, no export
        HttpResponseMessage export = await me.Client.PostAsync("/api/v1/c/data-export", null);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        JsonElement doc = await Body(export);
        Assert.Equal(me.Code, doc.GetProperty("publicCode").GetString());
        JsonElement store = Assert.Single(doc.GetProperty("stores").EnumerateArray());
        Assert.Equal("110000", store.GetProperty("creditOwed").GetString());
        Assert.Equal(1, store.GetProperty("invoices").GetArrayLength());
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().PostAsync("/api/v1/c/data-export", null)).StatusCode);

        // owing: not erased
        HttpResponseMessage refused = await me.Client.PostAsync("/api/v1/c/account/deletion", null);
        Assert.Equal((HttpStatusCode.Conflict, "outstanding-credit"), (refused.StatusCode, await Code(refused)));

        // nothing owed: accepted for 30 days, once, visible, and cancellable
        var free = await NewPersonAsync();
        await MemberAsync(free);
        HttpResponseMessage ask = await free.Client.PostAsync("/api/v1/c/account/deletion", null);
        Assert.Equal(HttpStatusCode.Accepted, ask.StatusCode);
        JsonElement req = await Body(ask);
        DateTimeOffset after = req.GetProperty("executeAfter").GetDateTimeOffset();
        Assert.InRange((after - DateTimeOffset.UtcNow).TotalDays, 29.9, 30.1);
        Assert.Equal(req.GetProperty("requestId").GetGuid(), (await Body(await free.Client.PostAsync("/api/v1/c/account/deletion", null))).GetProperty("requestId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await free.Client.GetAsync("/api/v1/c/account/deletion")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await free.Client.DeleteAsync("/api/v1/c/account/deletion")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await free.Client.GetAsync("/api/v1/c/account/deletion")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await free.Client.DeleteAsync("/api/v1/c/account/deletion")).StatusCode);
    }
}
