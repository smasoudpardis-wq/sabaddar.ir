using Npgsql;
using NpgsqlTypes;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.Receivables.Application;

namespace RetailCloud.Receivables.Infrastructure;

/// <summary>US-122 on ar.credit_account and ar.receivable_entry. The account row is locked first, so two sales for one customer queue up (AT-310).</summary>
public sealed class PostgresCreditLedger : ICreditLedger
{
    public async Task<CreditAccountView?> ForCustomerAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT id, tenant_customer_id, masked_name, credit_limit, outstanding, payment_term_days, block_on_overdue, status, version FROM ar.credit_account WHERE tenant_customer_id = $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken)
            ? new CreditAccountView(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt32(5), r.GetBoolean(6), r.GetString(7), null, r.GetInt64(8))
            : null;
    }

    public async Task<ChargeResult> ChargeAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, Guid saleId, long amount, DateOnly today, bool overridden,
        CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        Guid account;
        long limit, outstanding;
        int term;
        bool blocks;
        string status;
        await using (NpgsqlCommand lck = s.Command(
                         "SELECT id, credit_limit, outstanding, payment_term_days, block_on_overdue, status FROM ar.credit_account WHERE tenant_customer_id = $1 FOR UPDATE"))
        {
            lck.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
            await using NpgsqlDataReader r = await lck.ExecuteReaderAsync(cancellationToken);
            if (!await r.ReadAsync(cancellationToken)) return new ChargeResult(ChargeOutcome.NoAccount);
            (account, limit, outstanding, term, blocks, status) = (r.GetGuid(0), r.GetInt64(1), r.GetInt64(2), r.GetInt32(3), r.GetBoolean(4), r.GetString(5));
        }

        long available = Math.Max(0, limit - outstanding);
        if (status != "Active") return new ChargeResult(ChargeOutcome.Suspended, available);

        DateOnly? oldest = null;
        await using (NpgsqlCommand od = s.Command(
                         "SELECT min(due_date) FROM ar.receivable_entry WHERE account_id = $1 AND entry_type = 'Charge' AND open_amount > 0 AND due_date < $2"))
        {
            od.Parameters.Add(new NpgsqlParameter { Value = account });
            od.Parameters.Add(new NpgsqlParameter { Value = today, NpgsqlDbType = NpgsqlDbType.Date });
            oldest = await od.ExecuteScalarAsync(cancellationToken) switch
            {
                DateOnly only => only,
                DateTime stamp => DateOnly.FromDateTime(stamp),
                _ => null,
            };
        }

        if (!overridden && blocks && oldest is not null) return new ChargeResult(ChargeOutcome.Overdue, available, null, oldest);
        if (!overridden && !CreditRules.WithinLimit(limit, outstanding, amount)) return new ChargeResult(ChargeOutcome.LimitExceeded, available);

        DateOnly due = today.AddDays(term);
        await using (NpgsqlCommand ins = s.Command(
                         "INSERT INTO ar.receivable_entry (tenant_id, id, account_id, entry_type, amount, sign, due_date, open_amount, source_type, source_id) " +
                         "VALUES (core.current_tenant(), $1, $2, 'Charge', $3, 1, $4, $3, 'Sale', $5)"))
        {
            ins.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            ins.Parameters.Add(new NpgsqlParameter { Value = account });
            ins.Parameters.Add(new NpgsqlParameter { Value = amount });
            ins.Parameters.Add(new NpgsqlParameter { Value = due, NpgsqlDbType = NpgsqlDbType.Date });
            ins.Parameters.Add(new NpgsqlParameter { Value = saleId });
            await ins.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand upd = s.Command("UPDATE ar.credit_account SET outstanding = outstanding + $2, version = version + 1 WHERE id = $1"))
        {
            upd.Parameters.Add(new NpgsqlParameter { Value = account });
            upd.Parameters.Add(new NpgsqlParameter { Value = amount });
            await upd.ExecuteNonQueryAsync(cancellationToken);
        }

        return new ChargeResult(ChargeOutcome.Done, available, due, oldest);
    }

    public async Task<SaleCredit?> ForSaleAsync(IUnitOfWorkScope scope, Guid saleId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT amount, due_date FROM ar.receivable_entry WHERE entry_type = 'Charge' AND source_type = 'Sale' AND source_id = $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = saleId });
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new SaleCredit(r.GetInt64(0), DateOnly.FromDateTime(r.GetDateTime(1))) : null;
    }

    public async Task<CollectResult> CollectAsync(IUnitOfWorkScope scope, Guid accountId, long amount, string method, string? referenceNo, Guid? shiftId, Guid? paymentId,
        IReadOnlyList<ManualAllocation>? manual, Guid by, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        Guid customer;
        string status;
        await using (NpgsqlCommand lck = s.Command("SELECT tenant_customer_id, status FROM ar.credit_account WHERE id = $1 FOR UPDATE"))
        {
            lck.Parameters.Add(new NpgsqlParameter { Value = accountId });
            await using NpgsqlDataReader r = await lck.ExecuteReaderAsync(cancellationToken);
            if (!await r.ReadAsync(cancellationToken)) return new CollectResult(CollectOutcome.NoAccount);
            (customer, status) = (r.GetGuid(0), r.GetString(1));
        }

        if (status == "Closed") return new CollectResult(CollectOutcome.Closed, null, customer);

        // the open invoices are locked too: two receipts at once never take the same rial off one invoice
        var open = new List<OpenCharge>();
        await using (NpgsqlCommand cmd = s.Command(
                         "SELECT id, CASE WHEN source_type = 'Sale' THEN source_id END, due_date, recorded_at, open_amount FROM ar.receivable_entry " +
                         "WHERE account_id = $1 AND entry_type = 'Charge' AND open_amount > 0 ORDER BY due_date, recorded_at, id FOR UPDATE"))
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = accountId });
            await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                open.Add(new OpenCharge(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), DateOnly.FromDateTime(r.GetDateTime(2)), new DateTimeOffset(r.GetDateTime(3).ToUniversalTime()), r.GetInt64(4)));
            }
        }

        IReadOnlyList<Allocation> allocations;
        long advance;
        if (manual is { Count: > 0 })
        {
            if (CreditRules.Manual(open, manual, amount, out allocations, out advance) is not null) return new CollectResult(CollectOutcome.BadAllocation, null, customer);
        }
        else
        {
            (allocations, advance) = CreditRules.Fifo(open, amount);
        }

        long allocated = amount - advance;
        Guid id = Guid.CreateVersion7();
        DateTimeOffset at;
        await using (NpgsqlCommand ins = s.Command(
                         "INSERT INTO ar.collection (tenant_id, id, account_id, amount, allocated, advance, method, reference_no, shift_id, payment_id, recorded_by) " +
                         "VALUES (core.current_tenant(), $1, $2, $3, $4, $5, $6, $7, $8, $9, $10) RETURNING recorded_at"))
        {
            ins.Parameters.Add(new NpgsqlParameter { Value = id });
            ins.Parameters.Add(new NpgsqlParameter { Value = accountId });
            ins.Parameters.Add(new NpgsqlParameter { Value = amount });
            ins.Parameters.Add(new NpgsqlParameter { Value = allocated });
            ins.Parameters.Add(new NpgsqlParameter { Value = advance });
            ins.Parameters.Add(new NpgsqlParameter { Value = method });
            ins.Parameters.Add(new NpgsqlParameter { Value = (object?)referenceNo ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            ins.Parameters.Add(new NpgsqlParameter { Value = (object?)shiftId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            ins.Parameters.Add(new NpgsqlParameter { Value = (object?)paymentId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            ins.Parameters.Add(new NpgsqlParameter { Value = by });
            at = new DateTimeOffset(((DateTime)(await ins.ExecuteScalarAsync(cancellationToken))!).ToUniversalTime());
        }

        foreach (Allocation a in allocations)
        {
            await using NpgsqlCommand al = s.Command("INSERT INTO ar.collection_allocation (tenant_id, collection_id, charge_id, amount) VALUES (core.current_tenant(), $1, $2, $3)");
            al.Parameters.Add(new NpgsqlParameter { Value = id });
            al.Parameters.Add(new NpgsqlParameter { Value = a.ChargeId });
            al.Parameters.Add(new NpgsqlParameter { Value = a.Amount });
            await al.ExecuteNonQueryAsync(cancellationToken);
        }

        if (allocated > 0)
        {
            await using NpgsqlCommand entry = s.Command(
                "INSERT INTO ar.receivable_entry (tenant_id, id, account_id, entry_type, amount, sign, source_type, source_id) " +
                "VALUES (core.current_tenant(), $1, $2, 'Collection', $3, -1, 'Collection', $4)");
            entry.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            entry.Parameters.Add(new NpgsqlParameter { Value = accountId });
            entry.Parameters.Add(new NpgsqlParameter { Value = allocated });
            entry.Parameters.Add(new NpgsqlParameter { Value = id });
            await entry.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand upd = s.Command("UPDATE ar.credit_account SET outstanding = outstanding - $2, advance = advance + $3, version = version + 1 WHERE id = $1"))
        {
            upd.Parameters.Add(new NpgsqlParameter { Value = accountId });
            upd.Parameters.Add(new NpgsqlParameter { Value = allocated });
            upd.Parameters.Add(new NpgsqlParameter { Value = advance });
            await upd.ExecuteNonQueryAsync(cancellationToken);
        }

        return new CollectResult(CollectOutcome.Done, new CollectionView(id, amount, allocations, advance, at), customer);
    }

    public async Task AttachJournalAsync(IUnitOfWorkScope scope, Guid collectionId, Guid journalEntryId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command("UPDATE ar.collection SET journal_entry_id = $2 WHERE id = $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = collectionId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = journalEntryId });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
