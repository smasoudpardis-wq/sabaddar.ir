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

    public static bool ValidTerm(int days) => days is >= 0 and <= 365;

    public static bool ValidLimit(long limit) => limit is >= 0 and <= MaxLimit;

    [GeneratedRegex("^[0-9]+$")]
    private static partial Regex Digits();

    [GeneratedRegex("^[0-9]{12,14}$")]
    private static partial Regex EconomicShape();
}
