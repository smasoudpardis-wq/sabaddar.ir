using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RetailCloud.BuildingBlocks.Application;

namespace RetailCloud.Receivables.Application;

/// <summary>BR-080: who the store lends to. A person gives full name and national id; a company its legal id and economic code.</summary>
public sealed record CreditIdentity(string Type, string FullName, string? NationalId, string? EconomicCode);

/// <summary>D07 <c>CreditAccount</c>. Never carries the identity itself, only the masked name (D05 §9).</summary>
public sealed record CreditAccountView(Guid Id, Guid TenantCustomerId, string MaskedName, long CreditLimit, long Outstanding, int PaymentTermDays,
    bool BlockOnOverdue, string Status, DateOnly? OldestOverdueDueDate, long Version)
{
    /// <summary>What the account can still lend (never below zero).</summary>
    public long Available => Math.Max(0, CreditLimit - Outstanding);
}

public enum CreditOutcome
{
    Done,
    NotFound,
    NotMember,
    AccountExists,
    IdentityUsed,
    VersionConflict,
    HasBalance,
    Closed,
}

public sealed record CreditResult(CreditOutcome Outcome, CreditAccountView? Account = null);

/// <summary>A change to an account; absent fields stay. Limit and term changes are kept in the history with their reason and approval (CRD-001).</summary>
public sealed record CreditChange(long ExpectedVersion, long? CreditLimit, int? PaymentTermDays, string? Status, bool? BlockOnOverdue, string? Reason, Guid? ApprovalId);

/// <summary>Encrypts the identity and makes the blind index that keeps one account per person (AB-07). Keys come from configuration for now (US-009 moves them to OpenBao).</summary>
public interface IIdentityProtector
{
    byte[] Seal(CreditIdentity identity);

    byte[] IdentityHash(string nationalId);
}

public interface ICreditAccounts
{
    Task<CreditResult> CreateAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, CreditIdentity identity, long creditLimit, int paymentTermDays, bool blockOnOverdue,
        Guid? approvalId, Guid by, CancellationToken cancellationToken);

    Task<CreditAccountView?> GetAsync(IUnitOfWorkScope scope, Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<CreditAccountView>> ListAsync(IUnitOfWorkScope scope, string? status, Guid? after, int limit, CancellationToken cancellationToken);

    /// <summary>One transaction: lock the row, check the version, apply, and write the history.</summary>
    Task<CreditResult> ChangeAsync(IUnitOfWorkScope scope, Guid id, CreditChange change, Guid by, CancellationToken cancellationToken);
}

/// <summary>CRD-007 / CRD-008: what the store chose; null is off.</summary>
public sealed record CreditPolicy(int? AutoBlockDays, int? RemindBeforeDays, int? RemindAfterDays)
{
    public static readonly CreditPolicy Off = new(null, null, null);
}

public interface ICreditPolicies
{
    Task<CreditPolicy> GetAsync(IUnitOfWorkScope scope, CancellationToken cancellationToken);

    Task SetAsync(IUnitOfWorkScope scope, CreditPolicy policy, Guid by, CancellationToken cancellationToken);
}

/// <summary>An open invoice that is due soon (Before) or is late (After), for the reminder.</summary>
public sealed record DueCharge(Guid ChargeId, Guid AccountId, Guid TenantCustomerId, long OpenAmount, DateOnly DueDate, string Kind);

/// <summary>The nightly upkeep of credit accounts (US-125), in one store's transaction.</summary>
public interface ICreditUpkeep
{
    /// <summary>Invoices to remind about under <paramref name="policy"/>: due within the reminder days, or late by the reminder days (up to a week more).</summary>
    Task<IReadOnlyList<DueCharge>> DueForReminderAsync(IUnitOfWorkScope scope, DateOnly today, CreditPolicy policy, CancellationToken cancellationToken);

    /// <summary>CRD-008: suspends the active accounts with an open invoice that is <paramref name="days"/> days past its due date, unless a manager lifted the block after that day.</summary>
    Task<IReadOnlyList<Guid>> AutoBlockAsync(IUnitOfWorkScope scope, DateOnly today, int days, CancellationToken cancellationToken);

    /// <summary>The date in the store's time zone.</summary>
    Task<DateOnly> TodayAsync(IUnitOfWorkScope scope, CancellationToken cancellationToken);
}

public enum ChargeOutcome
{
    Done,
    NoAccount,
    Suspended,
    Overdue,
    LimitExceeded,
}

/// <summary><see cref="Available"/> is what the account could still lend before this charge; <see cref="DueDate"/> is set when it was made.</summary>
public sealed record ChargeResult(ChargeOutcome Outcome, long Available = 0, DateOnly? DueDate = null, DateOnly? OldestOverdue = null);

/// <summary>What a finalized sale put on the customer's account.</summary>
public sealed record SaleCredit(long Amount, DateOnly DueDate);

/// <summary>CRD-002/003, BR-082/083: the credit part of a sale, checked and written in the sale's own transaction.</summary>
public interface ICreditLedger
{
    /// <summary>The customer's account, if any (no lock): the cashier is told early that a credit tender cannot work.</summary>
    Task<CreditAccountView?> ForCustomerAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, CancellationToken cancellationToken);

    /// <summary>
    /// BR-082: locks the account, checks it is Active, has no overdue charge (when it blocks) and that outstanding + amount stays within the limit,
    /// then writes the <c>Charge</c> (due = <paramref name="today"/> + term) and moves <c>outstanding</c>. <paramref name="overridden"/> is a manager's
    /// approval of the overdue / limit refusal (never of a suspended account).
    /// </summary>
    Task<ChargeResult> ChargeAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, Guid saleId, long amount, DateOnly today, bool overridden, CancellationToken cancellationToken);

    Task<SaleCredit?> ForSaleAsync(IUnitOfWorkScope scope, Guid saleId, CancellationToken cancellationToken);

    /// <summary>
    /// CRD-004 / BR-084: locks the account and its open invoices, splits <paramref name="amount"/> over them (oldest due date first, or as the user chose),
    /// writes the collection, its allocations (the database takes each off its invoice), the ledger entry and the projections, in the caller's transaction.
    /// Whatever no invoice takes becomes the customer's advance.
    /// </summary>
    Task<CollectResult> CollectAsync(IUnitOfWorkScope scope, Guid accountId, long amount, string method, string? referenceNo, Guid? shiftId, Guid? paymentId,
        IReadOnlyList<ManualAllocation>? manual, Guid by, CancellationToken cancellationToken);

    /// <summary>CRD-009: what the customer sees of their own account in this store: what is owed, what is late, the next due date and the open invoices; null without an account.</summary>
    Task<CreditSummary?> SummaryAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, DateOnly today, CancellationToken cancellationToken);

    /// <summary>What the member owes this store on credit (alias-aware); 0 without an account. Used before an account is erased (US-147).</summary>
    Task<long> OwedAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, CancellationToken cancellationToken);

    /// <summary>The entry that posted the collection, attached once.</summary>
    Task AttachJournalAsync(IUnitOfWorkScope scope, Guid collectionId, Guid journalEntryId, CancellationToken cancellationToken);

    /// <summary>CRD-006: what each customer owes by how late it is (days past the due date; not yet due counts in the first band), accounts in id order.</summary>
    Task<IReadOnlyList<AgingRow>> AgingAsync(IUnitOfWorkScope scope, DateOnly today, Guid? after, int limit, CancellationToken cancellationToken);

    /// <summary>CRD-006: the account's movements in the range with the running balance from what was owed before it; null when there is no such account.</summary>
    Task<IReadOnlyList<StatementLine>?> StatementAsync(IUnitOfWorkScope scope, Guid accountId, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken);

    /// <summary>CRD-010: the invoices to be given up, all of one account and still open (no lock); what the manager approves is this total.</summary>
    Task<WriteOffTarget> WriteOffTargetAsync(IUnitOfWorkScope scope, IReadOnlyList<Guid> chargeIds, CancellationToken cancellationToken);

    /// <summary>SoD-02: who created the account or set its limit.</summary>
    Task<IReadOnlyList<Guid>> SetupActorsAsync(IUnitOfWorkScope scope, Guid accountId, CancellationToken cancellationToken);

    /// <summary>Locks the account and the invoices, checks the open total is still what was approved, and writes the write-off, its ledger entry and the projection.</summary>
    Task<WriteOffResult> WriteOffAsync(IUnitOfWorkScope scope, WriteOffTarget target, string reason, Guid approvalId, Guid by, CancellationToken cancellationToken);

    Task AttachWriteOffJournalAsync(IUnitOfWorkScope scope, Guid writeOffId, Guid journalEntryId, CancellationToken cancellationToken);
}

public sealed record OpenChargeView(Guid ChargeId, string InvoiceNo, long Amount, long Open, DateOnly DueDate);

public sealed record CreditSummary(long Outstanding, long Overdue, DateOnly? NextDueDate, long Advance, IReadOnlyList<OpenChargeView> OpenCharges);

public sealed record AgingRow(Guid AccountId, string MaskedName, long Bucket0To30, long Bucket31To60, long Bucket61To90, long BucketOver90)
{
    public long Total => Bucket0To30 + Bucket31To60 + Bucket61To90 + BucketOver90;
}

/// <summary>One movement of the customer's ledger; <see cref="Balance"/> is what is owed after it.</summary>
public sealed record StatementLine(DateTimeOffset At, string Type, string Reference, long Debit, long Credit, long Balance, DateOnly? DueDate, Guid? ChargeId = null, long? OpenAmount = null);

public enum WriteOffOutcome
{
    Done,
    NoCharges,
    MixedAccounts,
    NothingOwed,
    Changed,
}

/// <summary>The invoices chosen for a write-off and what is open of them now.</summary>
public sealed record WriteOffTarget(WriteOffOutcome Outcome, Guid AccountId = default, Guid TenantCustomerId = default, IReadOnlyList<Guid>? ChargeIds = null, long Total = 0);

public sealed record WriteOffResult(WriteOffOutcome Outcome, Guid Id = default, long Amount = 0);

/// <summary>An invoice with something still owed, as the allocation sees it.</summary>
public sealed record OpenCharge(Guid Id, Guid? SaleId, DateOnly DueDate, DateTimeOffset RecordedAt, long OpenAmount);

public sealed record ManualAllocation(Guid ChargeId, long Amount);

public sealed record Allocation(Guid ChargeId, Guid? SaleId, long Amount);

public enum CollectOutcome
{
    Done,
    NoAccount,
    Closed,
    BadAllocation,
}

public sealed record CollectionView(Guid Id, long Amount, IReadOnlyList<Allocation> Allocations, long Advance, DateTimeOffset RecordedAt);

public sealed record CollectResult(CollectOutcome Outcome, CollectionView? Collection = null, Guid TenantCustomerId = default);

/// <summary>BR-080 / BR-081 rules, free of storage.</summary>
public static partial class CreditRules
{
    public const long DefaultApprovalThreshold = 50_000_000;
    public const int DefaultTermDays = 30;
    public const long MaxLimit = 1_000_000_000_000;

    public static readonly IReadOnlyList<string> Statuses = ["Active", "Suspended", "Closed"];

    /// <summary>BR-080: the identity is complete for its type and its numbers are well formed.</summary>
    public static IReadOnlyDictionary<string, string> Validate(CreditIdentity? identity)
    {
        var errors = new Dictionary<string, string>();
        if (identity is null) return new Dictionary<string, string> { ["creditIdentity"] = "required" };
        if (identity.Type is not ("Individual" or "Legal")) errors["creditIdentity.type"] = "Individual|Legal";
        string name = identity.FullName?.Trim() ?? "";
        if (name.Length is < 2 or > 120) errors["creditIdentity.fullName"] = "2-120 characters";
        if (identity.Type == "Individual")
        {
            if (!ValidNationalCode(identity.NationalId)) errors["creditIdentity.nationalId"] = "invalid-national-code";
            if (identity.EconomicCode is not null) errors["creditIdentity.economicCode"] = "not-for-individuals";
        }
        else if (identity.Type == "Legal")
        {
            if (!ValidLegalId(identity.NationalId)) errors["creditIdentity.nationalId"] = "invalid-legal-id";
            if (!ValidEconomicCode(identity.EconomicCode)) errors["creditIdentity.economicCode"] = "invalid-economic-code";
        }

        return errors;
    }

    /// <summary>Ten digits, not all the same, and the control digit of the national code algorithm.</summary>
    public static bool ValidNationalCode(string? code)
    {
        if (code is null || !Digits().IsMatch(code) || code.Length != 10 || code.Distinct().Count() == 1) return false;
        int sum = 0;
        for (int i = 0; i < 9; i++) sum += (code[i] - '0') * (10 - i);
        int r = sum % 11, control = code[9] - '0';
        return r < 2 ? control == r : control == 11 - r;
    }

    /// <summary>Eleven digits and the control digit of the legal person's national id.</summary>
    public static bool ValidLegalId(string? id)
    {
        if (id is null || !Digits().IsMatch(id) || id.Length != 11) return false;
        int[] coef = [29, 27, 23, 19, 17, 29, 27, 23, 19, 17];
        int dec = id[9] - '0' + 2, sum = 0;
        for (int i = 0; i < 10; i++) sum += (id[i] - '0' + dec) * coef[i];
        int r = sum % 11;
        if (r == 10) r = 0;
        return r == id[10] - '0';
    }

    /// <summary>Twelve to fourteen digits (the shape the tax authority issues).</summary>
    public static bool ValidEconomicCode(string? code) => code is not null && EconomicShape().IsMatch(code);

    /// <summary>"محمد رضایی" → "م*** ر***": enough for the cashier to recognise, not enough to identify.</summary>
    public static string MaskName(string fullName)
    {
        string[] words = fullName.Split([' ', '‌'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return "***";
        return string.Join(' ', words.Take(4).Select(w => new string(w[0], 1) + "***"));
    }

    /// <summary>BR-081: a limit that rises by more than the tenant threshold needs a manager's approval. A new account counts from zero.</summary>
    public static bool NeedsApproval(long oldLimit, long newLimit, long threshold) => newLimit - oldLimit > threshold;

    /// <summary>The approval fits this account and this limit, and nothing else (D-61).</summary>
    public static string Binding(Guid resource, long newLimit) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"credit-limit|{resource:N}|{newLimit}")))[..32];

    /// <summary>BR-082 on the numbers: the limit is kept, and what is owed is never negative credit.</summary>
    public static bool WithinLimit(long limit, long outstanding, long amount) => outstanding + amount <= limit;

    /// <summary>The approval fits this sale and this credit amount, and nothing else (D-61).</summary>
    public static string SaleBinding(Guid saleId, long amount) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"credit-sale|{saleId:N}|{amount}")))[..32];

    /// <summary>BR-084: the oldest due date is paid first (then the earliest recorded); what is left after every invoice is the advance.</summary>
    public static (IReadOnlyList<Allocation> Allocations, long Advance) Fifo(IReadOnlyList<OpenCharge> open, long amount)
    {
        var result = new List<Allocation>();
        long left = amount;
        foreach (OpenCharge c in open.Where(x => x.OpenAmount > 0).OrderBy(x => x.DueDate).ThenBy(x => x.RecordedAt).ThenBy(x => x.Id))
        {
            if (left == 0) break;
            long take = Math.Min(left, c.OpenAmount);
            result.Add(new Allocation(c.Id, c.SaleId, take));
            left -= take;
        }

        return (result, left);
    }

    /// <summary>
    /// BR-084: the user chose the invoices: each must be open for at least what is given to it, none twice, and together no more than was paid.
    /// What is not given to any invoice is the advance. Null when it fits, otherwise why not.
    /// </summary>
    public static string? Manual(IReadOnlyList<OpenCharge> open, IReadOnlyList<ManualAllocation> chosen, long amount, out IReadOnlyList<Allocation> allocations, out long advance)
    {
        var result = new List<Allocation>();
        allocations = result;
        advance = amount;
        long sum = 0;
        foreach (ManualAllocation m in chosen)
        {
            if (m.Amount <= 0) return "amount";
            if (result.Any(a => a.ChargeId == m.ChargeId)) return "duplicate";
            if (open.FirstOrDefault(c => c.Id == m.ChargeId) is not { } charge) return "unknown-charge";
            if (m.Amount > charge.OpenAmount) return "exceeds-open";
            result.Add(new Allocation(charge.Id, charge.SaleId, m.Amount));
            sum += m.Amount;
        }

        if (sum > amount) return "exceeds-amount";
        advance = amount - sum;
        return null;
    }

    /// <summary>The approval fits exactly these invoices and the total open of them (D-61).</summary>
    public static string WriteOffBinding(IEnumerable<Guid> chargeIds, long total) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"credit-writeoff|{string.Join(',', chargeIds.OrderBy(x => x).Select(x => x.ToString("N")))}|{total}")))[..32];

    /// <summary>CRD-006: which aging band a days-late count falls in (not yet due is in the first).</summary>
    public static int Band(int daysLate) => daysLate <= 30 ? 0 : daysLate <= 60 ? 1 : daysLate <= 90 ? 2 : 3;

    public static bool ValidPolicy(CreditPolicy p) =>
        p.AutoBlockDays is null or >= 1 and <= 365 && p.RemindBeforeDays is null or >= 1 and <= 30 && p.RemindAfterDays is null or >= 1 and <= 90;

    public static bool ValidTerm(int days) => days is >= 0 and <= 365;

    public static bool ValidLimit(long limit) => limit is >= 0 and <= MaxLimit;

    [GeneratedRegex("^[0-9]+$")]
    private static partial Regex Digits();

    [GeneratedRegex("^[0-9]{12,14}$")]
    private static partial Regex EconomicShape();
}
