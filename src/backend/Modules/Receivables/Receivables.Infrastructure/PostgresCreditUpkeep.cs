using Npgsql;
using NpgsqlTypes;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.Receivables.Application;

namespace RetailCloud.Receivables.Infrastructure;

/// <summary>US-125 on ar.credit_policy.</summary>
public sealed class PostgresCreditPolicies : ICreditPolicies
{
    public async Task<CreditPolicy> GetAsync(IUnitOfWorkScope scope, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command("SELECT auto_block_days, remind_before_days, remind_after_days FROM ar.credit_policy");
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken)
            ? new CreditPolicy(r.IsDBNull(0) ? null : r.GetInt32(0), r.IsDBNull(1) ? null : r.GetInt32(1), r.IsDBNull(2) ? null : r.GetInt32(2))
            : CreditPolicy.Off;
    }

    public async Task SetAsync(IUnitOfWorkScope scope, CreditPolicy policy, Guid by, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "INSERT INTO ar.credit_policy (tenant_id, auto_block_days, remind_before_days, remind_after_days, updated_by) VALUES (core.current_tenant(), $1, $2, $3, $4) " +
            "ON CONFLICT (tenant_id) DO UPDATE SET auto_block_days = EXCLUDED.auto_block_days, remind_before_days = EXCLUDED.remind_before_days, " +
            "remind_after_days = EXCLUDED.remind_after_days, updated_by = EXCLUDED.updated_by, updated_at = now()");
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)policy.AutoBlockDays ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)policy.RemindBeforeDays ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)policy.RemindAfterDays ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.Add(new NpgsqlParameter { Value = by });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>US-125 on ar.credit_account and ar.receivable_entry.</summary>
public sealed class PostgresCreditUpkeep : ICreditUpkeep
{
    /// <summary>Who the history names for what the machine did: nobody.</summary>
    public static readonly Guid System = Guid.Empty;

    public async Task<DateOnly> TodayAsync(IUnitOfWorkScope scope, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT (now() AT TIME ZONE coalesce((SELECT time_zone FROM platform.tenant WHERE id = core.current_tenant()), 'Asia/Tehran'))::date");
        return await cmd.ExecuteScalarAsync(cancellationToken) switch
        {
            DateOnly only => only,
            DateTime stamp => DateOnly.FromDateTime(stamp),
            _ => throw new InvalidOperationException("the store's date could not be read"),
        };
    }

    public async Task<IReadOnlyList<DueCharge>> DueForReminderAsync(IUnitOfWorkScope scope, DateOnly today, CreditPolicy policy, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT c.id, c.account_id, a.tenant_customer_id, c.open_amount, c.due_date, CASE WHEN c.due_date >= $1 THEN 'Before' ELSE 'After' END " +
            "FROM ar.receivable_entry c JOIN ar.credit_account a ON a.id = c.account_id " +
            "WHERE c.entry_type = 'Charge' AND c.open_amount > 0 AND a.status <> 'Closed' AND (" +
            "($2::int IS NOT NULL AND c.due_date BETWEEN $1 AND $1 + $2) OR ($3::int IS NOT NULL AND c.due_date BETWEEN $1 - $3 - 7 AND $1 - $3)) " +
            "ORDER BY c.due_date, c.id");
        cmd.Parameters.Add(new NpgsqlParameter { Value = today, NpgsqlDbType = NpgsqlDbType.Date });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)policy.RemindBeforeDays ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)policy.RemindAfterDays ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        var list = new List<DueCharge>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new DueCharge(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetInt64(3), DateOnly.FromDateTime(r.GetDateTime(4)), r.GetString(5)));
        }

        return list;
    }

    public async Task<IReadOnlyList<Guid>> AutoBlockAsync(IUnitOfWorkScope scope, DateOnly today, int days, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        var blocked = new List<Guid>();
        await using (NpgsqlCommand upd = s.Command(
                         "UPDATE ar.credit_account a SET status = 'Suspended', version = version + 1 WHERE a.status = 'Active' AND EXISTS (" +
                         "SELECT 1 FROM ar.receivable_entry c WHERE c.account_id = a.id AND c.entry_type = 'Charge' AND c.open_amount > 0 " +
                         "AND c.due_date + $2 <= $1 AND (a.reactivated_on IS NULL OR c.due_date + $2 > a.reactivated_on)) RETURNING a.id"))
        {
            upd.Parameters.Add(new NpgsqlParameter { Value = today, NpgsqlDbType = NpgsqlDbType.Date });
            upd.Parameters.Add(new NpgsqlParameter { Value = days });
            await using NpgsqlDataReader r = await upd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken)) blocked.Add(r.GetGuid(0));
        }

        foreach (Guid account in blocked)
        {
            await using NpgsqlCommand h = s.Command(
                "INSERT INTO ar.credit_account_change (tenant_id, id, account_id, kind, old_value, new_value, reason, changed_by) " +
                "VALUES (core.current_tenant(), $1, $2, 'Status', 'Active', 'Suspended', $3, $4)");
            h.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            h.Parameters.Add(new NpgsqlParameter { Value = account });
            h.Parameters.Add(new NpgsqlParameter { Value = $"مسدودی خودکار: فاکتور بیش از {days} روز از سررسید گذشته (CRD-008)" });
            h.Parameters.Add(new NpgsqlParameter { Value = System });
            await h.ExecuteNonQueryAsync(cancellationToken);
        }

        return blocked;
    }
}
