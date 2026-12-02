using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.Receivables.Application;

namespace RetailCloud.Receivables.Infrastructure;

/// <summary>D05 §9: the credit identity is AES-256-GCM (nonce || tag || cipher); the national id's blind index is a keyed HMAC. Keys come from configuration until OpenBao Transit (US-009).</summary>
public sealed class AesIdentityProtector(byte[] encryptionKey, byte[] indexKey) : IIdentityProtector
{
    public static AesIdentityProtector FromBase64(string encryptionKey, string indexKey) => new(Convert.FromBase64String(encryptionKey), Convert.FromBase64String(indexKey));

    public byte[] Seal(CreditIdentity identity)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12), plain = JsonSerializer.SerializeToUtf8Bytes(identity), cipher = new byte[plain.Length], tag = new byte[16];
        using var aes = new AesGcm(encryptionKey, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return [.. nonce, .. tag, .. cipher];
    }

    public byte[] IdentityHash(string nationalId) => HMACSHA256.HashData(indexKey, Encoding.UTF8.GetBytes("credit-identity\0" + nationalId));
}

/// <summary>US-121 on ar.credit_account and ar.credit_account_change (CRD-001).</summary>
public sealed class PostgresCreditAccounts(IIdentityProtector protector) : ICreditAccounts
{
    private const string Columns =
        "a.id, a.tenant_customer_id, a.masked_name, a.credit_limit, a.outstanding, a.payment_term_days, a.block_on_overdue, a.status, a.version, " +
        "(SELECT min(r.due_date) FROM ar.receivable_entry r WHERE r.tenant_id = a.tenant_id AND r.account_id = a.id AND r.entry_type = 'Charge' " +
        "AND r.open_amount > 0 AND r.due_date < (now() AT TIME ZONE 'Asia/Tehran')::date)";

    public async Task<CreditResult> CreateAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, CreditIdentity identity, long creditLimit, int paymentTermDays,
        bool blockOnOverdue, Guid? approvalId, Guid by, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        await using (NpgsqlCommand member = s.Command("SELECT 1 FROM cid.tenant_customer_membership WHERE id = $1 AND status = 'Active'"))
        {
            member.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
            if (await member.ExecuteScalarAsync(cancellationToken) is null) return new CreditResult(CreditOutcome.NotMember);
        }

        // a customer whose memberships were merged keeps the account of the old one (US-146): that is their account too
        await using (NpgsqlCommand merged = s.Command("SELECT 1 FROM ar.credit_account WHERE tenant_customer_id IN (SELECT old_membership_id FROM cid.membership_alias WHERE new_membership_id = $1)"))
        {
            merged.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
            if (await merged.ExecuteScalarAsync(cancellationToken) is not null) return new CreditResult(CreditOutcome.AccountExists);
        }

        Guid id = Guid.CreateVersion7();
        byte[] hash = protector.IdentityHash(identity.NationalId!);
        await using (NpgsqlCommand ins = s.Command(
                         "INSERT INTO ar.credit_account (tenant_id, id, tenant_customer_id, credit_identity_enc, identity_type, identity_hash, masked_name, created_by, " +
                         "credit_limit, payment_term_days, block_on_overdue) VALUES (core.current_tenant(), $1, $2, $3, $4, $5, $6, $7, $8, $9, $10) " +
                         "ON CONFLICT DO NOTHING RETURNING 1"))
        {
            ins.Parameters.Add(new NpgsqlParameter { Value = id });
            ins.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
            ins.Parameters.Add(new NpgsqlParameter { Value = protector.Seal(identity) });
            ins.Parameters.Add(new NpgsqlParameter { Value = identity.Type });
            ins.Parameters.Add(new NpgsqlParameter { Value = hash });
            ins.Parameters.Add(new NpgsqlParameter { Value = CreditRules.MaskName(identity.FullName.Trim()) });
            ins.Parameters.Add(new NpgsqlParameter { Value = by });
            ins.Parameters.Add(new NpgsqlParameter { Value = creditLimit });
            ins.Parameters.Add(new NpgsqlParameter { Value = paymentTermDays });
            ins.Parameters.Add(new NpgsqlParameter { Value = blockOnOverdue });
            if (await ins.ExecuteScalarAsync(cancellationToken) is null)
            {
                await using NpgsqlCommand why = s.Command("SELECT EXISTS (SELECT 1 FROM ar.credit_account WHERE tenant_customer_id = $1)");
                why.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
                return new CreditResult((bool)(await why.ExecuteScalarAsync(cancellationToken))! ? CreditOutcome.AccountExists : CreditOutcome.IdentityUsed);
            }
        }

        await WriteHistory(s, id, "Created", null, creditLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), null, approvalId, by, cancellationToken);
        return new CreditResult(CreditOutcome.Done, await GetAsync(scope, id, cancellationToken));
    }

    public async Task<CreditAccountView?> GetAsync(IUnitOfWorkScope scope, Guid id, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command($"SELECT {Columns} FROM ar.credit_account a WHERE a.id = $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = id });
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Read(r) : null;
    }

    public async Task<IReadOnlyList<CreditAccountView>> ListAsync(IUnitOfWorkScope scope, string? status, Guid? after, int limit, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command(
            $"SELECT {Columns} FROM ar.credit_account a WHERE ($1::text IS NULL OR a.status = $1) AND ($2::uuid IS NULL OR a.id > $2) ORDER BY a.id LIMIT $3");
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)status ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)after ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        cmd.Parameters.Add(new NpgsqlParameter { Value = limit });
        var list = new List<CreditAccountView>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) list.Add(Read(r));
        return list;
    }

    public async Task<CreditResult> ChangeAsync(IUnitOfWorkScope scope, Guid id, CreditChange change, Guid by, CancellationToken cancellationToken)
    {
        var s = (PostgresUnitOfWorkScope)scope;
        CreditAccountView? now;
        await using (NpgsqlCommand lck = s.Command($"SELECT {Columns} FROM ar.credit_account a WHERE a.id = $1 FOR UPDATE"))
        {
            lck.Parameters.Add(new NpgsqlParameter { Value = id });
            await using NpgsqlDataReader r = await lck.ExecuteReaderAsync(cancellationToken);
            now = await r.ReadAsync(cancellationToken) ? Read(r) : null;
        }

        if (now is null) return new CreditResult(CreditOutcome.NotFound);
        if (now.Version != change.ExpectedVersion) return new CreditResult(CreditOutcome.VersionConflict, now);
        if (now.Status == "Closed") return new CreditResult(CreditOutcome.Closed, now);
        if (change.Status == "Closed" && now.Outstanding != 0) return new CreditResult(CreditOutcome.HasBalance, now);

        long limit = change.CreditLimit ?? now.CreditLimit;
        int term = change.PaymentTermDays ?? now.PaymentTermDays;
        string status = change.Status ?? now.Status;
        bool block = change.BlockOnOverdue ?? now.BlockOnOverdue;
        await using (NpgsqlCommand upd = s.Command(
                         "UPDATE ar.credit_account SET credit_limit = $2, payment_term_days = $3, block_on_overdue = $5, " +
                         "reactivated_on = CASE WHEN $4 = 'Active' AND status = 'Suspended' THEN (now() AT TIME ZONE coalesce((SELECT time_zone FROM platform.tenant WHERE id = core.current_tenant()), 'Asia/Tehran'))::date ELSE reactivated_on END, " +
                         "status = $4, version = version + 1 WHERE id = $1"))
        {
            upd.Parameters.Add(new NpgsqlParameter { Value = id });
            upd.Parameters.Add(new NpgsqlParameter { Value = limit });
            upd.Parameters.Add(new NpgsqlParameter { Value = term });
            upd.Parameters.Add(new NpgsqlParameter { Value = status });
            upd.Parameters.Add(new NpgsqlParameter { Value = block });
            await upd.ExecuteNonQueryAsync(cancellationToken);
        }

        static string Text(object v) => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!;
        if (limit != now.CreditLimit) await WriteHistory(s, id, "Limit", Text(now.CreditLimit), Text(limit), change.Reason, change.ApprovalId, by, cancellationToken);
        if (term != now.PaymentTermDays) await WriteHistory(s, id, "Term", Text(now.PaymentTermDays), Text(term), change.Reason, null, by, cancellationToken);
        if (status != now.Status) await WriteHistory(s, id, "Status", now.Status, status, change.Reason, null, by, cancellationToken);
        if (block != now.BlockOnOverdue) await WriteHistory(s, id, "BlockOnOverdue", Text(now.BlockOnOverdue), Text(block), change.Reason, null, by, cancellationToken);
        return new CreditResult(CreditOutcome.Done, await GetAsync(scope, id, cancellationToken));
    }

    private static async Task WriteHistory(PostgresUnitOfWorkScope s, Guid account, string kind, string? oldValue, string newValue, string? reason, Guid? approval, Guid by,
        CancellationToken ct)
    {
        await using NpgsqlCommand cmd = s.Command(
            "INSERT INTO ar.credit_account_change (tenant_id, id, account_id, kind, old_value, new_value, reason, approval_id, changed_by) " +
            "VALUES (core.current_tenant(), $1, $2, $3, $4, $5, $6, $7, $8)");
        cmd.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = account });
        cmd.Parameters.Add(new NpgsqlParameter { Value = kind });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)oldValue ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = newValue });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)reason ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)approval ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        cmd.Parameters.Add(new NpgsqlParameter { Value = by });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static CreditAccountView Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt32(5), r.GetBoolean(6),
        r.GetString(7), r.IsDBNull(9) ? null : DateOnly.FromDateTime(r.GetDateTime(9)), r.GetInt64(8));
}
