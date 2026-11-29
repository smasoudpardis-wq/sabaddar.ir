using RetailCloud.Receivables.Application;

namespace RetailCloud.Modules.Tests;

/// <summary>US-121 / BR-080 / BR-081: the credit identity rules and the approval threshold.</summary>
public sealed class CreditRulesTests
{
    [Theory]
    [InlineData("0499370899", true)]
    [InlineData("0013542419", true)]
    [InlineData("1234567890", false)]
    [InlineData("1111111111", false)]
    [InlineData("049937089", false)]
    [InlineData("04993708990", false)]
    [InlineData("04993708a9", false)]
    [InlineData(null, false)]
    public void National_code_control_digit(string? code, bool valid) => Assert.Equal(valid, CreditRules.ValidNationalCode(code));

    [Theory]
    [InlineData("10100000000", false)]
    [InlineData("1010000000", false)]
    [InlineData("abcdefghijk", false)]
    [InlineData(null, false)]
    public void Legal_id_shape(string? id, bool valid) => Assert.Equal(valid, CreditRules.ValidLegalId(id));

    [Fact]
    public void A_legal_id_with_the_right_control_digit_passes()
    {
        // 14003778990 is the published example of the legal-person id algorithm
        Assert.True(CreditRules.ValidLegalId("14003778990"));
        Assert.False(CreditRules.ValidLegalId("14003778991"));
    }

    [Theory]
    [InlineData("411123456789", true)]
    [InlineData("41112345678901", true)]
    [InlineData("41112345678", false)]
    [InlineData("411123456789012", false)]
    [InlineData("4111234567x9", false)]
    [InlineData(null, false)]
    public void Economic_code_shape(string? code, bool valid) => Assert.Equal(valid, CreditRules.ValidEconomicCode(code));

    [Fact]
    public void An_individual_needs_a_name_and_a_national_code_and_no_economic_code()
    {
        Assert.Empty(CreditRules.Validate(new CreditIdentity("Individual", "محمد رضایی", "0499370899", null)));
        Assert.Contains("creditIdentity.fullName", CreditRules.Validate(new CreditIdentity("Individual", " ", "0499370899", null)).Keys);
        Assert.Contains("creditIdentity.economicCode", CreditRules.Validate(new CreditIdentity("Individual", "محمد", "0499370899", "411123456789")).Keys);
        Assert.Contains("creditIdentity.type", CreditRules.Validate(new CreditIdentity("Alien", "محمد", "0499370899", null)).Keys);
        Assert.Contains("creditIdentity", CreditRules.Validate(null).Keys);
    }

    [Fact]
    public void A_company_needs_its_legal_id_and_economic_code()
    {
        Assert.Empty(CreditRules.Validate(new CreditIdentity("Legal", "شرکت نمونه", "14003778990", "411123456789")));
        IReadOnlyDictionary<string, string> e = CreditRules.Validate(new CreditIdentity("Legal", "شرکت نمونه", "0499370899", null));
        Assert.Contains("creditIdentity.nationalId", e.Keys);
        Assert.Contains("creditIdentity.economicCode", e.Keys);
    }

    [Theory]
    [InlineData("محمد رضایی", "م*** ر***")]
    [InlineData("علی", "ع***")]
    [InlineData("  ", "***")]
    [InlineData("شرکت بازرگانی پارس نمونه پنجم", "ش*** ب*** پ*** ن***")]
    public void The_name_is_masked_to_initials(string name, string masked) => Assert.Equal(masked, CreditRules.MaskName(name));

    [Theory]
    [InlineData(0, 50_000_000, false)]
    [InlineData(0, 50_000_001, true)]
    [InlineData(10_000_000, 60_000_000, false)]
    [InlineData(10_000_000, 60_000_001, true)]
    [InlineData(90_000_000, 1, false)]
    public void A_raise_past_the_threshold_needs_approval(long old, long next, bool needed) =>
        Assert.Equal(needed, CreditRules.NeedsApproval(old, next, CreditRules.DefaultApprovalThreshold));

    [Fact]
    public void An_approval_binds_one_account_and_one_limit()
    {
        Guid a = Guid.NewGuid();
        Assert.Equal(CreditRules.Binding(a, 100), CreditRules.Binding(a, 100));
        Assert.NotEqual(CreditRules.Binding(a, 100), CreditRules.Binding(a, 101));
        Assert.NotEqual(CreditRules.Binding(a, 100), CreditRules.Binding(Guid.NewGuid(), 100));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(365, true)]
    [InlineData(366, false)]
    [InlineData(-1, false)]
    public void The_term_is_up_to_a_year(int days, bool ok) => Assert.Equal(ok, CreditRules.ValidTerm(days));

    [Theory]
    [InlineData(10_000_000, 8_000_000, 2_000_000, true)]
    [InlineData(10_000_000, 8_000_000, 2_000_001, false)]
    [InlineData(0, 0, 1, false)]
    [InlineData(5, 0, 0, true)]
    public void BR082_outstanding_plus_the_credit_part_stays_within_the_limit(long limit, long outstanding, long amount, bool ok) =>
        Assert.Equal(ok, CreditRules.WithinLimit(limit, outstanding, amount));

    [Fact]
    public void A_sale_approval_binds_one_sale_and_one_amount()
    {
        Guid sale = Guid.NewGuid();
        Assert.Equal(CreditRules.SaleBinding(sale, 100), CreditRules.SaleBinding(sale, 100));
        Assert.NotEqual(CreditRules.SaleBinding(sale, 100), CreditRules.SaleBinding(sale, 101));
        Assert.NotEqual(CreditRules.SaleBinding(sale, 100), CreditRules.SaleBinding(Guid.NewGuid(), 100));
    }
}
