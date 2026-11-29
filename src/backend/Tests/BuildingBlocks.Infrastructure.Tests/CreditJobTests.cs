using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Domain;
using RetailCloud.CustomerIdentity.Application;
using RetailCloud.CustomerIdentity.Infrastructure;
using RetailCloud.Notifications.Infrastructure;
using RetailCloud.Receivables.Application;
using RetailCloud.Receivables.Infrastructure;
using RetailCloud.Workers;

namespace RetailCloud.BuildingBlocks.Infrastructure.Tests;

/// <summary>US-125 / CRD-007 / CRD-008 / AT-305 / AT-306: the nightly job reminds before and after the due date, once, to a customer whose consent allows it, and suspends an account that is too late.</summary>
public sealed class CreditJobTests
{
    private static string App => Environment.GetEnvironmentVariable("RC_TEST_PG")!;

    private static string Worker => new NpgsqlConnectionStringBuilder(App) { Username = "rc_worker_test", Password = "rc_worker_test" }.ToString();

    private static readonly AesContactProtector Protector = AesContactProtector.FromBase64(
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));

    private static string Day(int fromToday) => DateOnly.FromDateTime(DateTime.UtcNow).AddDays(fromToday).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<int> Run(NpgsqlConnection c, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (object a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
        return await cmd.ExecuteNonQueryAsync();
    }

    private sealed record Customer(Guid Membership, Guid Account);

    /// <summary>A store with a policy, and members (each with an account): <paramref name="consents"/> says whether the member allows operational SMS.</summary>
    private static async Task<(Guid Tenant, Customer[] Members)> Setup(CreditPolicy policy, bool[] consents)
    {
        Guid tenant = Guid.CreateVersion7();
        await using var ds = NpgsqlDataSource.Create(App);
        var uow = new PostgresUnitOfWork(ds);
        var members = new List<Customer>();
        foreach (bool consent in consents)
        {
            string phone = "+9891" + Random.Shared.Next(10_000_000, 99_999_999);
            CustomerView customer = await uow.ExecuteWithoutTenantAsync(null, (s, ct) => new PostgresCustomers(Protector).FindOrCreateAsync(s, phone, DateTimeOffset.UtcNow, ct));
            members.Add(await uow.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
            {
                var scope = (PostgresUnitOfWorkScope)s;
                if (members.Count == 0)
                {
                    await using NpgsqlCommand t = scope.Command("INSERT INTO platform.tenant (id, legal_name, industry_code) VALUES ($1, 'نسیه‌فروش', 'general')");
                    t.Parameters.Add(new NpgsqlParameter { Value = tenant });
                    await t.ExecuteNonQueryAsync(ct);
                }

                Guid membership = Guid.CreateVersion7(), account = Guid.CreateVersion7();
                foreach ((string sql, object[] args) in new (string, object[])[]
                         {
                             ("INSERT INTO cid.tenant_customer_membership (tenant_id, id, global_customer_id, join_source) VALUES (core.current_tenant(), $1, $2, 'Pos')", [membership, customer.Id]),
                             ("INSERT INTO cid.consent_record (tenant_id, id, membership_id, purpose, channel, granted, policy_version, source) VALUES (core.current_tenant(), $1, $2, 'Operational', 'Sms', $3, '1', 'test')", [Guid.NewGuid(), membership, consent]),
                             ("INSERT INTO ar.credit_account (tenant_id, id, tenant_customer_id, credit_identity_enc, identity_type, identity_hash, masked_name, created_by, credit_limit) " +
                              "VALUES (core.current_tenant(), $1, $2, '\\x01', 'Individual', $3, 'م***', $4, 9000000)", [account, membership, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), Guid.NewGuid()]),
                         })
                {
                    await using NpgsqlCommand cmd = scope.Command(sql);
                    foreach (object a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                return new Customer(membership, account);
            }));
        }

        await uow.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            await new PostgresCreditPolicies().SetAsync(s, policy, Guid.NewGuid(), ct);
            return 0;
        });
        return (tenant, [.. members]);
    }

    private static async Task<Guid> Owed(Guid tenant, Customer who, int daysFromToday, long amount = 500_000)
    {
        Guid id = Guid.CreateVersion7();
        await using var ds = NpgsqlDataSource.Create(App);
        await new PostgresUnitOfWork(ds).ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(
                "INSERT INTO ar.receivable_entry (tenant_id, id, account_id, entry_type, amount, sign, due_date, open_amount, source_type, source_id) " +
                "VALUES (core.current_tenant(), $1, $2, 'Charge', $3, 1, $4, $3, 'Sale', $5)");
            cmd.Parameters.Add(new NpgsqlParameter { Value = id });
            cmd.Parameters.Add(new NpgsqlParameter { Value = who.Account });
            cmd.Parameters.Add(new NpgsqlParameter { Value = amount });
            cmd.Parameters.Add(new NpgsqlParameter { Value = DateOnly.Parse(Day(daysFromToday), CultureInfo.InvariantCulture), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Date });
            cmd.Parameters.Add(new NpgsqlParameter { Value = Guid.NewGuid() });
            await cmd.ExecuteNonQueryAsync(ct);
            await using NpgsqlCommand upd = ((PostgresUnitOfWorkScope)s).Command("UPDATE ar.credit_account SET outstanding = outstanding + $2 WHERE id = $1");
            upd.Parameters.Add(new NpgsqlParameter { Value = who.Account });
            upd.Parameters.Add(new NpgsqlParameter { Value = amount });
            return await upd.ExecuteNonQueryAsync(ct);
        });
        return id;
    }

    private static async Task<T> Scalar<T>(Guid tenant, string sql, params object[] args)
    {
        await using var ds = NpgsqlDataSource.Create(App);
        return await new PostgresUnitOfWork(ds).ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(sql);
            foreach (object a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
            return (T)(await cmd.ExecuteScalarAsync(ct))!;
        });
    }

    private static CreditJob Job(NpgsqlDataSource worker)
    {
        var uow = new PostgresUnitOfWork(worker);
        return new CreditJob(uow, new PostgresCreditPolicies(), new PostgresCreditUpkeep(), new PostgresNotifications(), new PostgresAuditLog(), new PostgresConsentCheck());
    }

    [DbFact]
    public async Task AT306_an_account_with_an_invoice_too_late_is_suspended_once_and_a_manager_who_lifts_the_block_is_not_overruled()
    {
        (Guid tenant, Customer[] m) = await Setup(new CreditPolicy(30, null, null), [true, true, true]);
        await Owed(tenant, m[0], -45);   // late by more than the limit
        await Owed(tenant, m[1], -10);   // late, but not enough
        await Owed(tenant, m[2], -50);
        // a manager lifted the block of the third account today: its old invoice does not block it again
        await using var ds = NpgsqlDataSource.Create(App);
        await new PostgresUnitOfWork(ds).ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command("UPDATE ar.credit_account SET reactivated_on = (now() AT TIME ZONE 'Asia/Tehran')::date WHERE id = $1");
            cmd.Parameters.Add(new NpgsqlParameter { Value = m[2].Account });
            return await cmd.ExecuteNonQueryAsync(ct);
        });

        await using var worker = NpgsqlDataSource.Create(Worker);
        CreditJob.Result first = await Job(worker).RunAsync(CancellationToken.None);
        Assert.True(first.Blocked >= 1);
        Assert.Equal("Suspended", await Scalar<string>(tenant, "SELECT status FROM ar.credit_account WHERE id = $1", m[0].Account));
        Assert.Equal("Active", await Scalar<string>(tenant, "SELECT status FROM ar.credit_account WHERE id = $1", m[1].Account));
        Assert.Equal("Active", await Scalar<string>(tenant, "SELECT status FROM ar.credit_account WHERE id = $1", m[2].Account));
        Assert.Equal(1L, await Scalar<long>(tenant, "SELECT count(*) FROM ar.credit_account_change WHERE account_id = $1 AND kind = 'Status' AND new_value = 'Suspended' AND changed_by = $2", m[0].Account, Guid.Empty));
        Assert.Equal(1L, await Scalar<long>(tenant, "SELECT count(*) FROM audit.audit_record WHERE action = 'credit.account.auto-suspended' AND resource_id = $1", m[0].Account.ToString()));

        // a second night does nothing more to it
        await Job(worker).RunAsync(CancellationToken.None);
        Assert.Equal(1L, await Scalar<long>(tenant, "SELECT count(*) FROM ar.credit_account_change WHERE account_id = $1 AND kind = 'Status'", m[0].Account));
        Assert.Equal(1L, await Scalar<long>(tenant, "SELECT version FROM ar.credit_account WHERE id = $1", m[0].Account));
    }

    [DbFact]
    public async Task AT305_a_reminder_goes_once_per_invoice_and_kind_only_to_a_customer_whose_consent_allows_it()
    {
        (Guid tenant, Customer[] m) = await Setup(new CreditPolicy(null, 3, 7), [true, false]);
        Guid soon = await Owed(tenant, m[0], 2);       // within 3 days of its due date
        await Owed(tenant, m[0], 10);                  // far from due: nothing yet
        Guid late = await Owed(tenant, m[0], -7);      // 7 days late
        await Owed(tenant, m[0], -30);                 // too old for a first reminder (a policy switched on late does not flood)
        await Owed(tenant, m[1], 2);                   // the customer does not consent

        await using var worker = NpgsqlDataSource.Create(Worker);
        CreditJob.Result first = await Job(worker).RunAsync(CancellationToken.None);
        Assert.True(first.Reminders >= 2);
        Assert.Equal(1L, await Scalar<long>(tenant, "SELECT count(*) FROM notif.notification WHERE source_type = 'DueReminder:Before' AND source_id = $1 AND purpose = 'DueReminder' AND channel = 'Sms'", soon));
        Assert.Equal(1L, await Scalar<long>(tenant, "SELECT count(*) FROM notif.notification WHERE source_type = 'DueReminder:After' AND source_id = $1", late));
        Assert.Equal(2L, await Scalar<long>(tenant, "SELECT count(*) FROM notif.notification"));   // nothing for the far, the old and the customer who said no

        // the recipient is a reference, the payload carries the store, the amount and the Jalali due date
        string payload = await Scalar<string>(tenant, "SELECT payload::text || '|' || recipient_ref FROM notif.notification WHERE source_id = $1", soon);
        Assert.Contains("500000", payload, StringComparison.Ordinal);
        Assert.Contains("نسیه‌فروش", payload, StringComparison.Ordinal);
        Assert.Contains("|gc:", payload, StringComparison.Ordinal);
        Assert.Matches(@"1[34]\d\d/\d\d/\d\d", payload);

        // the same night again: no second message for any invoice
        await Job(worker).RunAsync(CancellationToken.None);
        Assert.Equal(2L, await Scalar<long>(tenant, "SELECT count(*) FROM notif.notification"));
    }

    [DbFact]
    public async Task A_store_that_chose_nothing_gets_nothing()
    {
        (Guid tenant, Customer[] m) = await Setup(CreditPolicy.Off, [true]);
        await Owed(tenant, m[0], -90);
        await using var worker = NpgsqlDataSource.Create(Worker);
        await Job(worker).RunAsync(CancellationToken.None);
        Assert.Equal("Active", await Scalar<string>(tenant, "SELECT status FROM ar.credit_account WHERE id = $1", m[0].Account));
        Assert.Equal(0L, await Scalar<long>(tenant, "SELECT count(*) FROM notif.notification"));
    }
}
