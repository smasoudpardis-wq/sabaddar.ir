using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using RetailCloud.BuildingBlocks.Api;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Domain;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.CustomerIdentity.Application;

namespace RetailCloud.DemoSeeder;

/// <summary>
/// Fills a «فروشگاه نمونه» tenant with realistic data so every screen can be seen with content. It runs the real API in this
/// process (same code, same database, same rules as production): it does not write business tables directly. The only things
/// that bypass the API are making the existing real sign-in users owners of the demo store and ageing two credit charges.
/// Not part of the product: used for demos and staging only. Re-running is safe: it stops if the demo store already exists.
/// </summary>
internal static class SeederMain
{
    private const string Issuer = "https://seeder.local/realms/merchant";
    private const string DemoName = "فروشگاه نمونه";
    private static readonly RSA Rsa = RSA.Create(2048);
    private static readonly RsaSecurityKey Key = new(Rsa) { KeyId = "seeder" };

    private sealed class CapturedOtps : IOtpSender
    {
        public Dictionary<string, string> Latest { get; } = [];

        public Task<bool> SendAsync(string e164, string code, string idempotencyKey, CancellationToken cancellationToken)
        {
            Latest[e164] = code;
            return Task.FromResult(true);
        }
    }

    private sealed class SeedFactory(CapturedOtps otps) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseContentRoot(AppContext.BaseDirectory);
            builder.UseSetting("Auth:Merchant:Authority", Issuer);
            builder.UseSetting("Auth:Merchant:Audience", "merchant-api");
            builder.UseSetting("RateLimit:IpPerMinute", "1000000");
            builder.UseSetting("RateLimit:UserPerMinute", "1000000");
            builder.UseSetting("RateLimit:TenantPerMinute", "1000000");
            builder.UseSetting("Network:TrustedProxies", "*");
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
                {
                    o.Authority = null;
                    var config = new OpenIdConnectConfiguration { Issuer = Issuer };
                    config.SigningKeys.Add(Key);
                    o.Configuration = config;
                    o.TokenValidationParameters.IssuerSigningKey = Key;
                });
                services.AddSingleton<IOtpSender>(otps);
            });
        }
    }

    private static string Token(string sub) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = Issuer,
        Audience = "merchant-api",
        Claims = new Dictionary<string, object>
        {
            ["sub"] = sub, ["azp"] = "rc-bff-merchant", ["name"] = "سازنده داده نمونه", ["acr"] = "mfa",
            ["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        },
        NotBefore = DateTime.UtcNow.AddMinutes(-5),
        Expires = DateTime.UtcNow.AddHours(2),
        SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.RsaSha256),
    });

    private static void Say(string s) => Console.WriteLine("[seed] " + s);

    private static async Task<JsonElement> Json(HttpResponseMessage r, params HttpStatusCode[] ok)
    {
        string text = await r.Content.ReadAsStringAsync();
        HttpStatusCode[] expected = ok.Length == 0 ? [HttpStatusCode.OK, HttpStatusCode.Created] : ok;
        if (!expected.Contains(r.StatusCode))
        {
            throw new InvalidOperationException($"{r.RequestMessage?.Method} {r.RequestMessage?.RequestUri?.PathAndQuery} -> {(int)r.StatusCode}: {text}");
        }

        return text.Length == 0 ? default : JsonElement.Parse(text);
    }

    public static async Task<int> Main()
    {
        string? cs = Environment.GetEnvironmentVariable("ConnectionStrings__Main");
        if (cs is null)
        {
            Console.Error.WriteLine("ConnectionStrings__Main is not set");
            return 2;
        }

        var otps = new CapturedOtps();
        await using var factory = new SeedFactory(otps);
        await using NpgsqlDataSource ds = NpgsqlDataSource.Create(cs);
        string sub = "demo-seeder";
        HttpClient Client(Guid? tenant = null, string? device = null)
        {
            HttpClient c = factory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(sub));
            if (tenant is not null)
            {
                c.DefaultRequestHeaders.Add(RequestContextMiddleware.TenantHeader, tenant.Value.ToString());
            }

            if (device is not null)
            {
                c.DefaultRequestHeaders.Add(RequestContextMiddleware.DeviceHeader, device);
            }

            return c;
        }

        static async Task<HttpResponseMessage> Idem(HttpClient c, HttpMethod m, string path, object body)
        {
            var req = new HttpRequestMessage(m, path) { Content = JsonContent.Create(body) };
            req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            return await c.SendAsync(req);
        }

        // 1. the tenant (skipped when the demo store is already there)
        HttpClient anon = Client();
        long seeded = await new PostgresUnitOfWork(ds).ExecuteWithoutTenantAsync(null, async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command("SELECT count(*) FROM iam.merchant_user WHERE idp_issuer = $1 AND idp_subject = $2");
            cmd.Parameters.Add(new NpgsqlParameter { Value = Issuer });
            cmd.Parameters.Add(new NpgsqlParameter { Value = sub });
            return (long)(await cmd.ExecuteScalarAsync(ct))!;
        });
        if (seeded > 0)
        {
            Say("the demo store already exists, nothing to do");
            return 0;
        }

        JsonElement tenantJson = await Json(await Idem(anon, HttpMethod.Post, "/api/v1/tenants",
            new { legalName = DemoName, industryCode = "supermarket", firstBranchName = "شعبه مرکزی" }));
        Guid tenant = tenantJson.GetProperty("id").GetGuid();
        Say($"store {tenant} created, waiting for the workers to provision it");

        HttpClient owner = Client(tenant);
        for (int i = 0; ; i++)
        {
            JsonElement setup = await Json(await owner.GetAsync("/api/v1/tenants/me/setup"), HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
            if (setup.ValueKind == JsonValueKind.Object && setup.TryGetProperty("complete", out JsonElement done) && done.GetBoolean())
            {
                break;
            }

            if (i > 90)
            {
                Console.Error.WriteLine("the workers did not provision the store in 3 minutes: is the workers container running?");
                return 3;
            }

            await Task.Delay(2000);
        }

        // 2. real sign-in users become owners (the seeder's own identity stays an owner too)
        await GrantRealUsersAsync(ds, tenant);

        // 3. branches, registers, warehouses
        JsonElement branches = await Json(await owner.GetAsync("/api/v1/branches"));
        Guid b1 = branches.EnumerateArray().First().GetProperty("id").GetGuid();
        JsonElement b2j = await Json(await owner.PostAsJsonAsync("/api/v1/branches", new { code = "B2", name = "شعبه ونک" }));
        Guid b2 = b2j.GetProperty("id").GetGuid();
        Guid r1 = await new PostgresUnitOfWork(ds).ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command("SELECT id FROM platform.register WHERE branch_id = $1 ORDER BY code LIMIT 1");
            cmd.Parameters.Add(new NpgsqlParameter { Value = b1 });
            return (Guid)(await cmd.ExecuteScalarAsync(ct))!;
        });
        Guid w1 = (await Json(await owner.GetAsync("/api/v1/warehouses"))).GetProperty("items").EnumerateArray()
            .First(w => w.GetProperty("branchId").GetGuid() == b1).GetProperty("id").GetGuid();
        Say("branches ready");

        // 4. products with opening stock
        string[] taxed = ["1000", "0"];
        (string Sku, string Name, string Brand, string Price, string Cost, string Stock)[] products =
        [
            ("1001", "شیر کم‌چرب ۱ لیتری", "پگاه", "480000", "390000", "120"),
            ("1002", "ماست پرچرب ۹۰۰ گرم", "کالبر", "560000", "450000", "90"),
            ("1003", "پنیر لیقوان ۴۰۰ گرم", "دامداران", "1850000", "1500000", "40"),
            ("1004", "تخم‌مرغ شانه ۳۰ عددی", "سحر", "3400000", "2900000", "35"),
            ("1005", "نان لواش بسته‌ای", "نان‌آور", "150000", "110000", "60"),
            ("1006", "برنج ایرانی ۵ کیلویی", "طارم", "9800000", "8400000", "25"),
            ("1007", "روغن مایع ۱ لیتری", "لادن", "1650000", "1400000", "50"),
            ("1008", "شکر ۱ کیلویی", "نیشکر", "720000", "610000", "70"),
            ("1009", "چای ممتاز ۴۵۰ گرمی", "گلستان", "4200000", "3600000", "45"),
            ("1010", "ماکارونی فرمی ۵۰۰ گرم", "زر", "420000", "340000", "100"),
            ("1011", "رب گوجه ۸۰۰ گرم", "ارگانیک", "1250000", "1000000", "55"),
            ("1012", "نوشابه کولا ۱.۵ لیتری", "کوکا", "680000", "540000", "80"),
            ("1013", "دوغ گازدار ۱.۵ لیتری", "عالیس", "520000", "420000", "48"),
            ("1014", "بیسکوییت ساقه‌طلایی", "شیرین", "310000", "240000", "150"),
            ("1015", "شامپو ۴۰۰ میلی‌لیتر", "پنبه", "2650000", "2200000", "30"),
            ("1016", "مایع ظرفشویی ۷۵۰ میلی‌لیتر", "پریل", "1380000", "1100000", "38"),
            ("1017", "دستمال کاغذی ۴ رول", "نرم", "1450000", "1180000", "65"),
            ("1018", "صابون ۱۲۵ گرمی", "داو", "390000", "300000", "85"),
            ("1019", "آب معدنی ۱.۵ لیتری", "دماوند", "180000", "130000", "200"),
            ("1020", "خیار ممتاز (کیلو)", "محلی", "950000", "700000", "8"),
            ("1021", "سیب‌زمینی (کیلو)", "محلی", "720000", "520000", "3"),   // low stock on purpose
            ("1022", "کره پاستوریزه ۱۰۰ گرم", "پگاه", "850000", "700000", "0"), // out of stock on purpose
        ];
        for (int i = 0; i < products.Length; i++)
        {
            var p = products[i];
            object body = new
            {
                name = p.Name, brand = p.Brand, baseUnit = p.Sku is "1020" or "1021" ? "KG" : "EA", taxRate = int.Parse(taxed[i % 5 == 4 ? 1 : 0], CultureInfo.InvariantCulture),
                confirmation = new { confirmed = true },
                openingStock = p.Stock == "0" ? null : new { warehouseId = w1, qty = p.Stock, unitCost = p.Cost },
                variants = new[] { new { sku = p.Sku, unitPrice = p.Price, barcodes = new[] { new { code = p.Sku, isInternal = true } } } },
            };
            await Json(await Idem(owner, HttpMethod.Post, "/api/v1/products", body));
        }

        Say($"{products.Length} products");

        // 5. a paired till and an open shift
        string code = (await Json(await owner.PostAsync($"/api/v1/branches/{b1}/pairing-codes", null))).GetProperty("code").GetString()!;
        string device = (await Json(await owner.PostAsJsonAsync("/api/v1/terminals/pair", new { pairingCode = code, deviceName = "صندوق جلوی فروشگاه" }))).GetProperty("deviceSecret").GetString()!;
        HttpClient till = Client(tenant, device);
        Guid shift = (await Json(await Idem(till, HttpMethod.Post, "/api/v1/shifts", new { registerId = r1, openingCash = "5000000" }))).GetProperty("id").GetGuid();

        async Task<JsonElement> Cart(Guid? customer, params (string Sku, string Qty)[] lines)
        {
            Guid id = (await Json(await till.PostAsJsonAsync("/api/v1/pos/sales", new { registerId = r1, clientDraftId = "d-" + Guid.NewGuid().ToString("N") }))).GetProperty("id").GetGuid();
            JsonElement cart = default;
            foreach ((string sku, string qty) in lines)
            {
                cart = await Json(await till.PostAsJsonAsync($"/api/v1/pos/sales/{id}/lines", new { barcode = sku, qty }));
            }

            if (customer is { } c)
            {
                cart = await Json(await till.PostAsJsonAsync($"/api/v1/pos/sales/{id}/customer", new { expectedVersion = cart.GetProperty("version").GetInt32(), tenantCustomerId = c }));
            }

            return cart;
        }

        async Task Pay(JsonElement cart, string method)
        {
            Guid id = cart.GetProperty("id").GetGuid();
            string total = cart.GetProperty("totals").GetProperty("total").GetString()!;
            object tender = method switch
            {
                "Cash" => new { method, amount = total, tendered = (string?)((long.Parse(total, CultureInfo.InvariantCulture) + 49_999) / 50_000 * 50_000).ToString(CultureInfo.InvariantCulture) },
                "ExternalCardTerminal" => new { method, amount = total, referenceNo = "RRN" + Random.Shared.NextInt64(10_000_000, 99_999_999), terminalNo = "T1001", cardLast4 = Random.Shared.Next(1000, 9999).ToString(CultureInfo.InvariantCulture) },
                _ => new { method, amount = total },
            };
            await Json(await Idem(till, HttpMethod.Post, $"/api/v1/pos/sales/{id}/tenders", tender));
            JsonElement fresh = await Json(await till.GetAsync($"/api/v1/pos/sales/{id}"));
            await Json(await Idem(till, HttpMethod.Post, $"/api/v1/sales/{id}/finalize",
                new { expectedVersion = fresh.GetProperty("version").GetInt32(), expectedTotal = fresh.GetProperty("totals").GetProperty("total").GetString() }));
        }

        var rnd = new Random(1404);
        string[] skus = [.. products.Where(p => int.Parse(p.Stock, CultureInfo.InvariantCulture) >= 30).Select(p => p.Sku)];
        for (int n = 0; n < 18; n++)
        {
            (string, string)[] lines = [.. Enumerable.Range(0, rnd.Next(1, 5)).Select(_ => (skus[rnd.Next(skus.Length)], rnd.Next(1, 4).ToString(CultureInfo.InvariantCulture)))
                .GroupBy(x => x.Item1).Select(g => (g.Key, g.Sum(x => int.Parse(x.Item2, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture)))];
            await Pay(await Cart(null, lines), n % 3 == 0 ? "ExternalCardTerminal" : "Cash");
        }

        Say("18 cash/card sales");

        // 6. portal customers: OTP, join the store through an invite, identified at the till
        var people = new List<(string Phone, string Name, string Limit, string Credit)>
        {
            ("09120000001", "علی رضایی", "20000000", "6800000"),
            ("09120000002", "مریم احمدی", "10000000", "9400000"),
            ("09120000003", "حسین کریمی", "15000000", "0"),
            ("09120000004", "زهرا موسوی", "5000000", "2100000"),
            ("09120000005", "رضا صادقی", "0", "0"),
            ("09120000006", "نرگس حیدری", "0", "0"),
        };
        var members = new List<(Guid Customer, string Limit, string Credit, string Name)>();
        int idCounter = 310_000_000;
        foreach ((string phone, string name, string limit, string credit) in people)
        {
            HttpClient person = factory.CreateClient();
            person.DefaultRequestHeaders.Add("X-Forwarded-For", $"10.{rnd.Next(1, 250)}.{rnd.Next(1, 250)}.{rnd.Next(1, 250)}");
            JsonElement start = await Json(await person.PostAsJsonAsync("/api/v1/c/auth/otp", new { phone }));
            JsonElement session = await Json(await person.PostAsJsonAsync("/api/v1/c/auth/otp/verify",
                new { challengeId = start.GetProperty("challengeId").GetGuid(), code = otps.Latest["+98" + phone[1..]] }));
            var cust = factory.CreateClient();
            cust.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("accessToken").GetString());
            string url = (await Json(await owner.PostAsJsonAsync("/api/v1/store-invites", new { branchId = b1 }))).GetProperty("url").GetString()!;
            await Json(await cust.PostAsJsonAsync($"/api/v1/c/join/{url[(url.LastIndexOf("/join/", StringComparison.Ordinal) + 6)..]}",
                new { consents = Array.Empty<object>(), policyVersion = "1" }));
            Guid member = (await Json(await till.PostAsJsonAsync("/api/v1/customers/identify", new { publicCode = session.GetProperty("publicCode").GetString() })))
                .GetProperty("tenantCustomerId").GetGuid();
            members.Add((member, limit, credit, name));
        }

        Say($"{members.Count} portal customers (phone 0912000000N, OTP code per the server setting)");

        // 7. credit accounts, credit sales, collections, one overdue
        Guid? overdueAccount = null;
        foreach ((Guid member, string limit, string credit, string name) in members.Where(m => m.Limit != "0"))
        {
            idCounter++;
            JsonElement acct = await Json(await Idem(owner, HttpMethod.Post, "/api/v1/credit-accounts", new
            {
                tenantCustomerId = member, creditLimit = limit, paymentTermDays = 30,
                creditIdentity = new { type = "Individual", fullName = name, nationalId = NationalCode(idCounter) },
            }));
            Guid account = acct.GetProperty("id").GetGuid();
            long left = long.Parse(credit, CultureInfo.InvariantCulture);
            while (left > 0)
            {
                JsonElement cart = await Cart(member, (skus[rnd.Next(skus.Length)], "2"), (skus[rnd.Next(skus.Length)], "1"));
                long total = long.Parse(cart.GetProperty("totals").GetProperty("total").GetString()!, CultureInfo.InvariantCulture);
                if (total > long.Parse(limit, CultureInfo.InvariantCulture))
                {
                    break;
                }

                await Pay(cart, "CustomerCredit");
                left -= total;
            }

            if (name == "علی رضایی")
            {
                JsonElement bal = await Json(await owner.GetAsync($"/api/v1/credit-accounts/{account}"));
                string outstanding = bal.GetProperty("outstanding").GetString()!;
                long part = long.Parse(outstanding, CultureInfo.InvariantCulture) / 3;
                if (part > 0)
                {
                    await Json(await Idem(till, HttpMethod.Post, "/api/v1/receivables/collections",
                        new { creditAccountId = account, amount = part.ToString(CultureInfo.InvariantCulture), method = "Cash", shiftId = shift }));
                }
            }

            if (name == "مریم احمدی")
            {
                overdueAccount = account;
            }
        }

        if (overdueAccount is { } od)
        {
            try
            {
                await AgeChargesAsync(ds, tenant, od, 45);
                Say("one account's charges aged 45 days (overdue)");
            }
            catch (PostgresException e)
            {
                Say("could not age charges (" + e.SqlState + "): skipped");
            }
        }

        await Json(await owner.PutAsJsonAsync("/api/v1/settings/credit-policy", new { autoBlockDays = 60, remindBeforeDays = 3, remindAfterDays = 7 }));
        Say("done");
        return 0;
    }

    private static string NationalCode(int seed)
    {
        string nine = seed.ToString("D9", CultureInfo.InvariantCulture);
        int sum = 0;
        for (int i = 0; i < 9; i++)
        {
            sum += (nine[i] - '0') * (10 - i);
        }

        int r = sum % 11;
        return nine + (r < 2 ? r : 11 - r).ToString(CultureInfo.InvariantCulture);
    }

    private static async Task GrantRealUsersAsync(NpgsqlDataSource ds, Guid tenant)
    {
        var uow = new PostgresUnitOfWork(ds);
        var users = new List<Guid>();
        await uow.ExecuteWithoutTenantAsync(null, async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command("SELECT id FROM iam.merchant_user WHERE idp_issuer <> $1");
            cmd.Parameters.Add(new NpgsqlParameter { Value = Issuer });
            await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                users.Add(r.GetGuid(0));
            }

            return 0;
        });
        await uow.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            foreach (Guid u in users)
            {
                await using NpgsqlCommand m = ((PostgresUnitOfWorkScope)s).Command("INSERT INTO iam.tenant_membership (tenant_id, user_id) VALUES ($1, $2) ON CONFLICT DO NOTHING");
                m.Parameters.Add(new NpgsqlParameter { Value = tenant });
                m.Parameters.Add(new NpgsqlParameter { Value = u });
                await m.ExecuteNonQueryAsync(ct);
                await using NpgsqlCommand ra = ((PostgresUnitOfWorkScope)s).Command(
                    "INSERT INTO iam.role_assignment (tenant_id, id, user_id, role, scope_type, scope_id) VALUES ($1, $2, $3, 'TenantOwner', 'Tenant', NULL)");
                ra.Parameters.Add(new NpgsqlParameter { Value = tenant });
                ra.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
                ra.Parameters.Add(new NpgsqlParameter { Value = u });
                await ra.ExecuteNonQueryAsync(ct);
            }

            return 0;
        });
        Console.WriteLine($"[seed] {users.Count} existing sign-in user(s) made owners of the demo store");
    }

    private static async Task AgeChargesAsync(NpgsqlDataSource ds, Guid tenant, Guid account, int days) =>
        await new PostgresUnitOfWork(ds).ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command("UPDATE ar.receivable_entry SET due_date = due_date - $2::int WHERE account_id = $1 AND entry_type = 'Charge'");
            cmd.Parameters.Add(new NpgsqlParameter { Value = account });
            cmd.Parameters.Add(new NpgsqlParameter { Value = days });
            return await cmd.ExecuteNonQueryAsync(ct);
        });
}
