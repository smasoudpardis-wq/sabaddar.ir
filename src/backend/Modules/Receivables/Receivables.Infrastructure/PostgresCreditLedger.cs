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
            "SELECT id, tenant_customer_id, masked_name, credit_limit, outstanding, payment_term_days, block_on_overdue, status, version FROM ar.credit_account WHERE tenant_customer_id IN (SELECT $1::uuid UNION SELECT old_membership_id FROM cid.membership_alias WHERE new_membership_id = $1) ORDER BY created_at LIMIT 1");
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
                         "SELECT id, credit_limit, outstanding, payment_term_days, block_on_overdue, status FROM ar.credit_account WHERE tenant_customer_id IN (SELECT $1::uuid UNION SELECT old_membership_id FROM cid.membership_alias WHERE new_membership_id = $1) ORDER BY created_at LIMIT 1 FOR UPDATE"))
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

    public async Task<long> OwedAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT coalesce(sum(outstanding), 0)::bigint FROM ar.credit_account WHERE tenant_customer_id IN (SELECT $1::uuid UNION SELECT old_membership_id FROM cid.membership_alias WHERE new_membership_id = $1)");
        cmd.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
        return (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<CreditSummary?> SummaryAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, DateOnly today, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        Guid account;
        long outstanding, advance;
        await using (NpgsqlCommand look = s.Command(
                         "SELECT id, outstanding, advance FROM ar.credit_account WHERE tenant_customer_id IN (SELECT $1::uuid UNION SELECT old_membership_id FROM cid.membership_alias WHERE new_membership_id = $1) " +
                         "ORDER BY created_at LIMIT 1"))
        {
            look.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
            await using NpgsqlDataReader r = await look.ExecuteReaderAsync(cancellationToken);
            if (!await r.ReadAsync(cancellationToken)) return null;
            (account, outstanding, advance) = (r.GetGuid(0), r.GetInt64(1), r.GetInt64(2));
        }

        var charges = new List<OpenChargeView>();
        await using (NpgsqlCommand cmd = s.Command(
                         "SELECT e.id, coalesce(sl.invoice_no, ''), e.amount, e.open_amount, e.due_date FROM ar.receivable_entry e " +
                         "LEFT JOIN sales.sale sl ON e.source_type = 'Sale' AND sl.id = e.source_id " +
                         "WHERE e.account_id = $1 AND e.entry_type = 'Charge' AND e.open_amount > 0 ORDER BY e.due_date, e.id"))
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = account });
            await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                charges.Add(new OpenChargeView(r.GetGuid(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), DateOnly.FromDateTime(r.GetDateTime(4))));
            }
        }

        long overdue = charges.Where(c => c.DueDate < today).Sum(c => c.Open);
        DateOnly? next = charges.Where(c => c.DueDate >= today).Select(c => (DateOnly?)c.DueDate).Min();
        return new CreditSummary(outstanding, overdue, next, advance, charges);
    }

    public async Task AttachJournalAsync(IUnitOfWorkScope scope, Guid collectionId, Guid journalEntryId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command("UPDATE ar.collection SET journal_entry_id = $2 WHERE id = $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = collectionId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = journalEntryId });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgingRow>> AgingAsync(IUnitOfWorkScope scope, DateOnly today, Guid? after, int limit, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT a.id, a.masked_name, " +
            "coalesce(sum(c.open_amount) FILTER (WHERE greatest(0, $1 - c.due_date) <= 30), 0)::bigint, " +
            "coalesce(sum(c.open_amount) FILTER (WHERE greatest(0, $1 - c.due_date) BETWEEN 31 AND 60), 0)::bigint, " +
            "coalesce(sum(c.open_amount) FILTER (WHERE greatest(0, $1 - c.due_date) BETWEEN 61 AND 90), 0)::bigint, " +
            "coalesce(sum(c.open_amount) FILTER (WHERE greatest(0, $1 - c.due_date) > 90), 0)::bigint " +
            "FROM ar.credit_account a JOIN ar.receivable_entry c ON c.account_id = a.id AND c.entry_type = 'Charge' AND c.open_amount > 0 " +
            "WHERE ($2::uuid IS NULL OR a.id > $2) GROUP BY a.id, a.masked_name ORDER BY a.id LIMIT $3");
        cmd.Parameters.Add(new NpgsqlParameter { Value = today, NpgsqlDbType = NpgsqlDbType.Date });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)after ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        cmd.Parameters.Add(new NpgsqlParameter { Value = limit });
        var rows = new List<AgingRow>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) rows.Add(new AgingRow(r.GetGuid(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)));
        return rows;
    }

    public async Task<IReadOnlyList<StatementLine>?> StatementAsync(IUnitOfWorkScope scope, Guid accountId, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        await using (NpgsqlCommand exists = s.Command("SELECT 1 FROM ar.credit_account WHERE id = $1"))
        {
            exists.Parameters.Add(new NpgsqlParameter { Value = accountId });
            if (await exists.ExecuteScalarAsync(cancellationToken) is null) return null;
        }

        long balance;
        await using (NpgsqlCommand open = s.Command("SELECT coalesce(sum(sign * amount), 0)::bigint FROM ar.receivable_entry WHERE account_id = $1 AND recorded_at < $2"))
        {
            open.Parameters.Add(new NpgsqlParameter { Value = accountId });
            open.Parameters.Add(new NpgsqlParameter { Value = since.UtcDateTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            balance = (long)(await open.ExecuteScalarAsync(cancellationToken))!;
        }

        var lines = new List<StatementLine>();
        await using NpgsqlCommand cmd = s.Command(
            "SELECT e.recorded_at, e.entry_type, e.sign, e.amount, e.due_date, e.id, e.open_amount, " +
            "coalesce(CASE e.entry_type WHEN 'Charge' THEN (SELECT sl.invoice_no FROM sales.sale sl WHERE sl.id = e.source_id AND e.source_type = 'Sale') " +
            "WHEN 'Collection' THEN (SELECT coalesce(c.reference_no, c.method) FROM ar.collection c WHERE c.id = e.source_id) " +
            "WHEN 'WriteOff' THEN (SELECT w.reason FROM ar.write_off w WHERE w.id = e.source_id) END, '') " +
            "FROM ar.receivable_entry e WHERE e.account_id = $1 AND e.recorded_at >= $2 AND e.recorded_at <= $3 ORDER BY e.recorded_at, e.id");
        cmd.Parameters.Add(new NpgsqlParameter { Value = accountId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = since.UtcDateTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter { Value = until.UtcDateTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            long amount = r.GetInt64(3);
            bool debit = r.GetInt16(2) > 0;
            balance += debit ? amount : -amount;
            lines.Add(new StatementLine(new DateTimeOffset(r.GetDateTime(0).ToUniversalTime()), r.GetString(1), r.GetString(7), debit ? amount : 0, debit ? 0 : amount, balance,
                r.IsDBNull(4) ? null : DateOnly.FromDateTime(r.GetDateTime(4)),
                r.GetString(1) == "Charge" ? r.GetGuid(5) : null, r.IsDBNull(6) ? null : r.GetInt64(6)));
        }

        return lines;
    }

    public async Task<WriteOffTarget> WriteOffTargetAsync(IUnitOfWorkScope scope, IReadOnlyList<Guid> chargeIds, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT e.id, e.account_id, e.open_amount, a.tenant_customer_id FROM ar.receivable_entry e JOIN ar.credit_account a ON a.id = e.account_id " +
            "WHERE e.entry_type = 'Charge' AND e.id = ANY($1)");
        cmd.Parameters.Add(new NpgsqlParameter { Value = chargeIds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        var found = new List<(Guid Id, Guid Account, long Open, Guid Customer)>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) found.Add((r.GetGuid(0), r.GetGuid(1), r.GetInt64(2), r.GetGuid(3)));
        if (found.Count != chargeIds.Count) return new WriteOffTarget(WriteOffOutcome.NoCharges);
        if (found.Select(f => f.Account).Distinct().Count() != 1) return new WriteOffTarget(WriteOffOutcome.MixedAccounts);
        long total = found.Sum(f => f.Open);
        return total == 0
            ? new WriteOffTarget(WriteOffOutcome.NothingOwed)
            : new WriteOffTarget(WriteOffOutcome.Done, found[0].Account, found[0].Customer, [.. found.Where(f => f.Open > 0).Select(f => f.Id)], total);
    }

    public async Task<IReadOnlyList<Guid>> SetupActorsAsync(IUnitOfWorkScope scope, Guid accountId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            "SELECT created_by FROM ar.credit_account WHERE id = $1 UNION SELECT changed_by FROM ar.credit_account_change WHERE account_id = $1 AND kind IN ('Created','Limit')");
        cmd.Parameters.Add(new NpgsqlParameter { Value = accountId });
        var ids = new List<Guid>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) ids.Add(r.GetGuid(0));
        return ids;
    }

    public async Task<WriteOffResult> WriteOffAsync(IUnitOfWorkScope scope, WriteOffTarget target, string reason, Guid approvalId, Guid by, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        await using (NpgsqlCommand lck = s.Command("SELECT 1 FROM ar.credit_account WHERE id = $1 FOR UPDATE"))
        {
            lck.Parameters.Add(new NpgsqlParameter { Value = target.AccountId });
            await lck.ExecuteScalarAsync(cancellationToken);
        }

        // the invoices are locked and read again: what was approved is what is open now, or nothing is written
        var open = new List<(Guid Id, long Open)>();
        await using (NpgsqlCommand cmd = s.Command("SELECT id, open_amount FROM ar.receivable_entry WHERE entry_type = 'Charge' AND id = ANY($1) AND open_amount > 0 ORDER BY id FOR UPDATE"))
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = target.ChargeIds!.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
            await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken)) open.Add((r.GetGuid(0), r.GetInt64(1)));
        }

        if (open.Count != target.ChargeIds!.Count || open.Sum(x => x.Open) != target.Total) return new WriteOffResult(WriteOffOutcome.Changed);

        Guid id = Guid.CreateVersion7();
        await using (NpgsqlCommand ins = s.Command(
                         "INSERT INTO ar.write_off (tenant_id, id, account_id, amount, reason, approval_id, recorded_by) VALUES (core.current_tenant(), $1, $2, $3, $4, $5, $6)"))
        {
            ins.Parameters.Add(new NpgsqlParameter { Value = id });
            ins.Parameters.Add(new NpgsqlParameter { Value = target.AccountId });
            ins.Parameters.Add(new NpgsqlParameter { Value = target.Total });
            ins.Parameters.Add(new NpgsqlParameter { Value = reason });
            ins.Parameters.Add(new NpgsqlParameter { Value = approvalId });
            ins.Parameters.Add(new NpgsqlParameter { Value = by });
            await ins.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach ((Guid chargeId, long amount) in open)
        {
            await using NpgsqlCommand wc = s.Command("INSERT INTO ar.write_off_charge (tenant_id, write_off_id, charge_id, amount) VALUES (core.current_tenant(), $1, $2, $3)");
            wc.Parameters.Add(new NpgsqlParameter { Value = id });
            wc.Parameters.Add(new NpgsqlParameter { Value = chargeId });
            wc.Parameters.Add(new NpgsqlParameter { Value = amount });
            await wc.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand entry = s.Command(
                         "INSERT INTO ar.receivable_entry (tenant_id, id, account_id, entry_type, amount, sign, source_type, source_id) " +
                         "VALUES (core.current_tenant(), $1, $2, 'WriteOff', $3, -1, 'WriteOff', $4)"))
        {
            entry.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            entry.Parameters.Add(new NpgsqlParameter { Value = target.AccountId });
            entry.Parameters.Add(new NpgsqlParameter { Value = target.Total });
            entry.Parameters.Add(new NpgsqlParameter { Value = id });
            await entry.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand upd = s.Command("UPDATE ar.credit_account SET outstanding = outstanding - $2, version = version + 1 WHERE id = $1"))
        {
            upd.Parameters.Add(new NpgsqlParameter { Value = target.AccountId });
            upd.Parameters.Add(new NpgsqlParameter { Value = target.Total });
            await upd.ExecuteNonQueryAsync(cancellationToken);
        }

        return new WriteOffResult(WriteOffOutcome.Done, id, target.Total);
    }

    public async Task AttachWriteOffJournalAsync(IUnitOfWorkScope scope, Guid writeOffId, Guid journalEntryId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command("UPDATE ar.write_off SET journal_entry_id = $2 WHERE id = $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = writeOffId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = journalEntryId });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
