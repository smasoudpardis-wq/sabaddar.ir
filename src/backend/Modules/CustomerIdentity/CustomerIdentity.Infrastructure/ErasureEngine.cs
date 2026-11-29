using Npgsql;
using NpgsqlTypes;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.CustomerIdentity.Application;

namespace RetailCloud.CustomerIdentity.Infrastructure;

/// <summary>US-147 on cid.erasure_request and the customer rows. Global tables, no tenant context.</summary>
public sealed class PostgresCustomerErasures : ICustomerErasures
{
    private static NpgsqlParameter At(DateTimeOffset v) => new() { Value = v.UtcDateTime, NpgsqlDbType = NpgsqlDbType.TimestampTz };

    public async Task<ErasureView> RequestAsync(IUnitOfWorkScope scope, Guid customerId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await OpenAsync(scope, customerId, cancellationToken) is { } open) return open;
        var s = (PostgresUnitOfWorkScope)scope;
        Guid id = Guid.CreateVersion7();
        DateTimeOffset due = now + ICustomerErasures.Wait;
        await using NpgsqlCommand cmd = s.Command("INSERT INTO cid.erasure_request (id, global_customer_id, requested_at, due_at) VALUES ($1, $2, $3, $4)");
        cmd.Parameters.Add(new NpgsqlParameter { Value = id });
        cmd.Parameters.Add(new NpgsqlParameter { Value = customerId });
        cmd.Parameters.Add(At(now));
        cmd.Parameters.Add(At(due));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return new ErasureView(id, now, due, "Pending");
    }

    public async Task<ErasureView?> OpenAsync(IUnitOfWorkScope scope, Guid customerId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT id, requested_at, due_at, status FROM cid.erasure_request WHERE global_customer_id = $1 AND status = 'Pending'");
        cmd.Parameters.Add(new NpgsqlParameter { Value = customerId });
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken)
            ? new ErasureView(r.GetGuid(0), new DateTimeOffset(r.GetDateTime(1).ToUniversalTime()), new DateTimeOffset(r.GetDateTime(2).ToUniversalTime()), r.GetString(3))
            : null;
    }

    public async Task<bool> CancelAsync(IUnitOfWorkScope scope, Guid customerId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "UPDATE cid.erasure_request SET status = 'Cancelled', finished_at = $2 WHERE global_customer_id = $1 AND status = 'Pending'");
        cmd.Parameters.Add(new NpgsqlParameter { Value = customerId });
        cmd.Parameters.Add(At(now));
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<(Guid RequestId, Guid CustomerId)>> DueAsync(IUnitOfWorkScope scope, DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT id, global_customer_id FROM cid.erasure_request WHERE status = 'Pending' AND due_at <= $1 ORDER BY due_at, id LIMIT $2");
        cmd.Parameters.Add(At(now));
        cmd.Parameters.Add(new NpgsqlParameter { Value = limit });
        var list = new List<(Guid, Guid)>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) list.Add((r.GetGuid(0), r.GetGuid(1)));
        return list;
    }

    public async Task<IReadOnlyList<(Guid TenantId, Guid MembershipId)>> MembershipsOfAsync(IUnitOfWorkScope scope, Guid customerId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command("SELECT tenant_id, membership_id FROM cid.my_memberships($1)");
        cmd.Parameters.Add(new NpgsqlParameter { Value = customerId });
        var list = new List<(Guid, Guid)>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) list.Add((r.GetGuid(0), r.GetGuid(1)));
        return list;
    }

    public async Task FinishAsync(IUnitOfWorkScope scope, Guid requestId, Guid customerId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        // the blind index is replaced by noise, so the number can be used by a new customer later and nothing links back
        foreach (string sql in new[]
                 {
                     "UPDATE cid.verified_contact SET value_enc = decode('', 'hex'), lookup_hash = gen_random_bytes(32), status = 'Removed' WHERE global_customer_id = $1",
                     "UPDATE cid.public_code_registry SET retired_at = coalesce(retired_at, now()) WHERE global_customer_id = $1",
                     "DELETE FROM cid.qr_token WHERE global_customer_id = $1",
                     "UPDATE cid.global_customer SET status = 'Anonymized' WHERE id = $1 AND status = 'Active'",
                 })
        {
            await using NpgsqlCommand cmd = s.Command(sql);
            cmd.Parameters.Add(new NpgsqlParameter { Value = customerId });
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using NpgsqlCommand done = s.Command("UPDATE cid.erasure_request SET status = 'Done', finished_at = $2 WHERE id = $1 AND status = 'Pending'");
        done.Parameters.Add(new NpgsqlParameter { Value = requestId });
        done.Parameters.Add(At(now));
        await done.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task BlockAsync(IUnitOfWorkScope scope, Guid requestId, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "UPDATE cid.erasure_request SET status = 'Blocked', finished_at = $2, note = $3 WHERE id = $1 AND status = 'Pending'");
        cmd.Parameters.Add(new NpgsqlParameter { Value = requestId });
        cmd.Parameters.Add(At(now));
        cmd.Parameters.Add(new NpgsqlParameter { Value = reason });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
