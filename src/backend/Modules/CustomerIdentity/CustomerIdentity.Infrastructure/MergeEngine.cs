using Npgsql;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.CustomerIdentity.Application;

namespace RetailCloud.CustomerIdentity.Infrastructure;

/// <summary>US-146 on cid.customer_merge, cid.membership_alias and the membership, contact and customer rows.</summary>
public sealed class PostgresCustomerMerges : ICustomerMerges
{
    public async Task<Guid?> BeginAsync(IUnitOfWorkScope scope, Guid from, Guid into, int memberships, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        await using NpgsqlCommand cmd = s.Command(
            "WITH ins AS (INSERT INTO cid.customer_merge (id, from_customer, into_customer, memberships) VALUES ($1, $2, $3, $4) ON CONFLICT (from_customer) DO NOTHING RETURNING id) " +
            "SELECT id FROM ins UNION ALL SELECT id FROM cid.customer_merge WHERE from_customer = $2 AND into_customer = $3 LIMIT 1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = from });
        cmd.Parameters.Add(new NpgsqlParameter { Value = into });
        cmd.Parameters.Add(new NpgsqlParameter { Value = memberships });
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public async Task<IReadOnlyList<(Guid TenantId, Guid MembershipId)>> MembershipsOfAsync(IUnitOfWorkScope scope, Guid customer, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command("SELECT tenant_id, membership_id FROM cid.my_memberships($1)");
        cmd.Parameters.Add(new NpgsqlParameter { Value = customer });
        var list = new List<(Guid, Guid)>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) list.Add((r.GetGuid(0), r.GetGuid(1)));
        return list;
    }

    public async Task<(MembershipMove Move, Guid MembershipId)> MoveMembershipAsync(IUnitOfWorkScope tenantScope, Guid membershipId, Guid into, Guid mergeId, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)tenantScope;
        Guid? existing = null;
        await using (NpgsqlCommand look = s.Command("SELECT id FROM cid.tenant_customer_membership WHERE global_customer_id = $1"))
        {
            look.Parameters.Add(new NpgsqlParameter { Value = into });
            existing = await look.ExecuteScalarAsync(cancellationToken) as Guid?;
        }

        if (existing is not { } survivor)
        {
            await using NpgsqlCommand move = s.Command("UPDATE cid.tenant_customer_membership SET global_customer_id = $2 WHERE id = $1");
            move.Parameters.Add(new NpgsqlParameter { Value = membershipId });
            move.Parameters.Add(new NpgsqlParameter { Value = into });
            await move.ExecuteNonQueryAsync(cancellationToken);
            return (MembershipMove.Moved, membershipId);
        }

        // the surviving identity was a member here already (maybe it had left): it is the member now, and the old membership is only its alias
        await using (NpgsqlCommand again = s.Command("UPDATE cid.tenant_customer_membership SET status = 'Active' WHERE id = $1"))
        {
            again.Parameters.Add(new NpgsqlParameter { Value = survivor });
            await again.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand alias = s.Command(
                         "INSERT INTO cid.membership_alias (tenant_id, old_membership_id, new_membership_id, merge_id) VALUES (core.current_tenant(), $1, $2, $3) ON CONFLICT DO NOTHING"))
        {
            alias.Parameters.Add(new NpgsqlParameter { Value = membershipId });
            alias.Parameters.Add(new NpgsqlParameter { Value = survivor });
            alias.Parameters.Add(new NpgsqlParameter { Value = mergeId });
            await alias.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand end = s.Command("UPDATE cid.tenant_customer_membership SET status = 'Left' WHERE id = $1"))
        {
            end.Parameters.Add(new NpgsqlParameter { Value = membershipId });
            await end.ExecuteNonQueryAsync(cancellationToken);
        }

        return (MembershipMove.Aliased, survivor);
    }

    public async Task FinishAsync(IUnitOfWorkScope scope, Guid from, Guid into, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        foreach (string sql in new[]
                 {
                     "UPDATE cid.verified_contact SET global_customer_id = $2 WHERE global_customer_id = $1 AND status = 'Active'",
                     "UPDATE cid.public_code_registry SET retired_at = now() WHERE global_customer_id = $1 AND retired_at IS NULL",
                     "UPDATE cid.qr_token SET used_at = now() WHERE global_customer_id = $1 AND used_at IS NULL",
                     "UPDATE cid.global_customer SET status = 'Merged', merged_into = $2 WHERE id = $1 AND status = 'Active'",
                 })
        {
            await using NpgsqlCommand cmd = s.Command(sql);
            cmd.Parameters.Add(new NpgsqlParameter { Value = from });
            if (sql.Contains("$2", StringComparison.Ordinal)) cmd.Parameters.Add(new NpgsqlParameter { Value = into });
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
