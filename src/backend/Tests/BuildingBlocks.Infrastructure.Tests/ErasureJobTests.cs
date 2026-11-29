using Npgsql;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Domain;
using RetailCloud.CustomerIdentity.Application;
using RetailCloud.CustomerIdentity.Infrastructure;
using RetailCloud.Receivables.Infrastructure;
using RetailCloud.Workers;

namespace RetailCloud.BuildingBlocks.Infrastructure.Tests;

/// <summary>US-147 / NFR-PRIV-003: after 30 days the nightly job anonymises the customer and ends their memberships; money owed to a store stops it.</summary>
public sealed class ErasureJobTests
{
    private static string App => Environment.GetEnvironmentVariable("RC_TEST_PG")!;

    private static readonly NpgsqlDataSource AppDs = NpgsqlDataSource.Create(App);

    private static readonly NpgsqlDataSource WorkerDs = NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(App) { Username = "rc_worker_test", Password = "rc_worker_test" }.ToString());

    private static readonly AesContactProtector Protector = AesContactProtector.FromBase64(
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));

    private static async Task<T> Scalar<T>(Guid? tenant, string sql, params object[] args)
    {
        var uow = new PostgresUnitOfWork(AppDs);
        Func<IUnitOfWorkScope, CancellationToken, Task<T>> work = async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command(sql);
            foreach (object a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
            return (T)(await cmd.ExecuteScalarAsync(ct))!;
        };
        return tenant is null ? await uow.ExecuteWithoutTenantAsync(null, work) : await uow.ExecuteAsync(new FixedTenantContext(new TenantId(tenant.Value)), work);
    }

    /// <summary>A customer who is a member of a fresh store with a marketing consent; <paramref name="owes"/> puts a credit balance on them.</summary>
    private static async Task<(Guid Tenant, Guid Customer, Guid Membership, Guid Request)> Customer(bool owes)
    {
        Guid tenant = Guid.CreateVersion7(), membership = Guid.CreateVersion7();
        string phone = "+9891" + Random.Shared.Next(10_000_000, 99_999_999);
        var uow = new PostgresUnitOfWork(AppDs);
        CustomerView customer = await uow.ExecuteWithoutTenantAsync(null, (s, ct) => new PostgresCustomers(Protector).FindOrCreateAsync(s, phone, DateTimeOffset.UtcNow, ct));
        await uow.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
        {
            var scope = (PostgresUnitOfWorkScope)s;
            foreach ((string sql, object[] args) in new (string, object[])[]
                     {
                         ("INSERT INTO platform.tenant (id, legal_name, industry_code) VALUES (core.current_tenant(), 'فروشگاه', 'general')", []),
                         ("INSERT INTO cid.tenant_customer_membership (tenant_id, id, global_customer_id, join_source) VALUES (core.current_tenant(), $1, $2, 'Pos')", [membership, customer.Id]),
                         ("INSERT INTO cid.consent_record (tenant_id, id, membership_id, purpose, channel, granted, policy_version, source) VALUES (core.current_tenant(), $1, $2, 'Marketing', 'Sms', true, '1', 'test')", [Guid.NewGuid(), membership]),
                     })
            {
                await using NpgsqlCommand cmd = scope.Command(sql);
                foreach (object a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
                await cmd.ExecuteNonQueryAsync(ct);
            }

            if (owes)
            {
                await using NpgsqlCommand acc = scope.Command(
                    "INSERT INTO ar.credit_account (tenant_id, id, tenant_customer_id, credit_identity_enc, identity_type, identity_hash, masked_name, created_by, credit_limit, outstanding) " +
                    "VALUES (core.current_tenant(), $1, $2, '\\x01', 'Individual', $3, 'م***', $4, 9000000, 5000)");
                acc.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
                acc.Parameters.Add(new NpgsqlParameter { Value = membership });
                acc.Parameters.Add(new NpgsqlParameter { Value = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) });
                acc.Parameters.Add(new NpgsqlParameter { Value = Guid.NewGuid() });
                await acc.ExecuteNonQueryAsync(ct);
            }

            return 0;
        });

        ErasureView request = await uow.ExecuteWithoutTenantAsync(null, (s, ct) => new PostgresCustomerErasures().RequestAsync(s, customer.Id, DateTimeOffset.UtcNow, ct));
        return (tenant, customer.Id, membership, request.Id);
    }

    /// <summary>The 30 days are made to pass (as the database owner; a request cannot be created already due).</summary>
    private static async Task Age(Guid request)
    {
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(App) { Username = "postgres", Password = "postgres" }.ToString());
        await admin.OpenAsync();
        await using (var off = new NpgsqlCommand("SET session_replication_role = replica", admin)) await off.ExecuteNonQueryAsync();
        await using var cmd = new NpgsqlCommand("UPDATE cid.erasure_request SET requested_at = requested_at - interval '31 days', due_at = due_at - interval '31 days' WHERE id = $1", admin);
        cmd.Parameters.Add(new NpgsqlParameter { Value = request });
        await cmd.ExecuteNonQueryAsync();
    }

    private static ErasureJob Job() =>
        new(new PostgresUnitOfWork(WorkerDs), new PostgresCustomerErasures(), new PostgresMemberships(), new PostgresCreditLedger(), new PostgresAuditLog(), TimeProvider.System);

    [DbFact]
    public async Task A_request_still_inside_its_30_days_is_left_alone()
    {
        var c = await Customer(owes: false);
        await Job().RunAsync(CancellationToken.None);
        Assert.Equal("Active", await Scalar<string>(null, "SELECT status FROM cid.global_customer WHERE id = $1", c.Customer));
        Assert.Equal("Pending", await Scalar<string>(null, "SELECT status FROM cid.erasure_request WHERE id = $1", c.Request));
    }

    [DbFact]
    public async Task After_30_days_the_identity_is_anonymised_the_membership_ends_and_the_number_is_free()
    {
        var c = await Customer(owes: false);
        await Age(c.Request);
        ErasureJob.Result r = await Job().RunAsync(CancellationToken.None);
        Assert.True(r.Erased >= 1);
        Assert.Equal("Anonymized", await Scalar<string>(null, "SELECT status FROM cid.global_customer WHERE id = $1", c.Customer));
        Assert.Equal("Done", await Scalar<string>(null, "SELECT status FROM cid.erasure_request WHERE id = $1", c.Request));
        Assert.Equal((0L, 1L), (await Scalar<long>(null, "SELECT count(*) FROM cid.verified_contact WHERE global_customer_id = $1 AND status = 'Active'", c.Customer),
            await Scalar<long>(null, "SELECT count(*) FROM cid.verified_contact WHERE global_customer_id = $1 AND status = 'Removed' AND octet_length(value_enc) = 0", c.Customer)));
        Assert.Equal("Left", await Scalar<string>(c.Tenant, "SELECT status FROM cid.tenant_customer_membership WHERE id = $1", c.Membership));
        Assert.False(await Scalar<bool>(c.Tenant, "SELECT granted FROM cid.consent_record WHERE membership_id = $1 ORDER BY recorded_at DESC, id DESC LIMIT 1", c.Membership));
        Assert.Equal(1L, await Scalar<long>(c.Tenant, "SELECT count(*) FROM audit.audit_record WHERE action = 'customer.erased' AND resource_id = $1", c.Membership.ToString()));

        // a second night changes nothing
        Assert.Equal(0, (await Job().RunAsync(CancellationToken.None)).Erased);
    }

    [DbFact]
    public async Task Money_owed_to_a_store_stops_the_erasure_and_the_customer_keeps_their_identity()
    {
        var c = await Customer(owes: true);
        await Age(c.Request);
        ErasureJob.Result r = await Job().RunAsync(CancellationToken.None);
        Assert.True(r.Blocked >= 1);
        Assert.Equal("Active", await Scalar<string>(null, "SELECT status FROM cid.global_customer WHERE id = $1", c.Customer));
        Assert.Equal(("Blocked", "outstanding-credit"), (await Scalar<string>(null, "SELECT status FROM cid.erasure_request WHERE id = $1", c.Request),
            await Scalar<string>(null, "SELECT note FROM cid.erasure_request WHERE id = $1", c.Request)));
        Assert.Equal("Active", await Scalar<string>(c.Tenant, "SELECT status FROM cid.tenant_customer_membership WHERE id = $1", c.Membership));
    }
}
