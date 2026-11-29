using RetailCloud.Accounting.Application;
using RetailCloud.Receivables.Application;

namespace RetailCloud.Modules.Tests;

/// <summary>US-123 / CRD-004 / BR-084: the allocation of a receipt over the open invoices and its entry.</summary>
public sealed class CollectionRulesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);

    private static OpenCharge Charge(string due, long open, int minute = 0) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture), T0.AddMinutes(minute), open);

    [Fact]
    public void AT311_the_oldest_due_date_is_paid_first_whatever_the_order_given()
    {
        OpenCharge newer = Charge("2026-12-01", 2_000_000), older = Charge("2026-11-01", 2_000_000);
        var (allocations, advance) = CreditRules.Fifo([newer, older], 3_000_000);
        Assert.Equal([(older.Id, 2_000_000L), (newer.Id, 1_000_000L)], allocations.Select(a => (a.ChargeId, a.Amount)).ToArray());
        Assert.Equal(0, advance);
    }

    [Fact]
    public void The_same_due_date_goes_by_when_it_was_recorded()
    {
        OpenCharge first = Charge("2026-11-01", 100, 0), second = Charge("2026-11-01", 100, 5);
        Assert.Equal(first.Id, CreditRules.Fifo([second, first], 100).Allocations.Single().ChargeId);
    }

    [Fact]
    public void More_than_is_owed_leaves_an_advance_and_nothing_owed_is_all_advance()
    {
        var (allocations, advance) = CreditRules.Fifo([Charge("2026-11-01", 1_500_000)], 2_000_000);
        Assert.Equal(1_500_000, allocations.Single().Amount);
        Assert.Equal(500_000, advance);
        Assert.Equal((0, 700L), (CreditRules.Fifo([], 700).Allocations.Count, CreditRules.Fifo([], 700).Advance));
        Assert.Empty(CreditRules.Fifo([Charge("2026-11-01", 0)], 10).Allocations);   // a settled invoice is skipped
    }

    [Fact]
    public void Less_than_is_owed_pays_part_of_the_oldest_and_never_over_allocates()
    {
        OpenCharge a = Charge("2026-11-01", 800), b = Charge("2026-11-02", 800);
        var (allocations, advance) = CreditRules.Fifo([a, b], 500);
        Assert.Equal([(a.Id, 500L)], allocations.Select(x => (x.ChargeId, x.Amount)).ToArray());
        Assert.Equal(0, advance);
    }

    [Theory]
    [InlineData(1_000_001, null, "exceeds-open")]
    [InlineData(0, null, "amount")]
    [InlineData(600_000, 600_000L, "exceeds-amount")]
    public void A_wrong_choice_of_invoices_says_why(long first, long? second, string why)
    {
        OpenCharge a = Charge("2026-11-01", 1_000_000), b = Charge("2026-12-01", 1_000_000);
        var chosen = new List<ManualAllocation> { new(a.Id, first) };
        if (second is { } s) chosen.Add(new ManualAllocation(b.Id, s));
        Assert.Equal(why, CreditRules.Manual([a, b], chosen, 1_000_000, out _, out _));
    }

    [Fact]
    public void A_choice_may_not_repeat_or_invent_an_invoice_and_what_it_leaves_is_the_advance()
    {
        OpenCharge a = Charge("2026-11-01", 500);
        Assert.Equal("duplicate", CreditRules.Manual([a], [new(a.Id, 100), new(a.Id, 100)], 1_000, out _, out _));
        Assert.Equal("unknown-charge", CreditRules.Manual([a], [new(Guid.NewGuid(), 100)], 1_000, out _, out _));
        Assert.Null(CreditRules.Manual([a], [new(a.Id, 300)], 1_000, out IReadOnlyList<Allocation> allocations, out long advance));
        Assert.Equal((300L, 700L), (allocations.Single().Amount, advance));
    }

    [Fact]
    public void The_collection_entry_debits_the_cash_or_the_card_and_credits_the_receivable_and_the_advance_of_the_customer()
    {
        Guid customer = Guid.CreateVersion7(), id = Guid.CreateVersion7();
        PostingDraft cash = CollectionRule.For(id, "Cash", 2_000_000, 500_000, customer, T0);
        Assert.Equal([new RoleLine("CashOnHand", 2_500_000, 0), new RoleLine("TradeReceivables", 0, 2_000_000, "Customer", customer),
            new RoleLine("CustomerAdvances", 0, 500_000, "Customer", customer)], cash.Lines);
        Assert.Equal(("Collection", "collection"), (cash.SourceType, cash.Purpose));
        Assert.Equal(2, CollectionRule.For(id, "ExternalCardTerminal", 100, 0, customer, T0).Lines.Count);
        Assert.Equal("CardInTransit", CollectionRule.For(id, "ExternalCardTerminal", 100, 0, customer, T0).Lines[0].Role);
        Assert.Throws<ArgumentException>(() => CollectionRule.For(id, "Cash", 0, 0, customer, T0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CollectionRule.For(id, "OnlineGateway", 1, 0, customer, T0));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(30, 0)]
    [InlineData(31, 1)]
    [InlineData(60, 1)]
    [InlineData(61, 2)]
    [InlineData(90, 2)]
    [InlineData(91, 3)]
    [InlineData(400, 3)]
    public void CRD006_aging_bands_run_0_30_31_60_61_90_and_over_90_and_not_yet_due_is_current(int daysLate, int band) => Assert.Equal(band, CreditRules.Band(daysLate));

    [Fact]
    public void An_aging_row_totals_its_bands() => Assert.Equal(15, new AgingRow(Guid.NewGuid(), "م***", 1, 2, 4, 8).Total);

    [Fact]
    public void A_write_off_approval_binds_the_invoices_and_the_total_whatever_the_order()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        Assert.Equal(CreditRules.WriteOffBinding([a, b], 100), CreditRules.WriteOffBinding([b, a], 100));
        Assert.NotEqual(CreditRules.WriteOffBinding([a, b], 100), CreditRules.WriteOffBinding([a, b], 101));
        Assert.NotEqual(CreditRules.WriteOffBinding([a, b], 100), CreditRules.WriteOffBinding([a], 100));
    }

    [Fact]
    public void The_write_off_entry_debits_bad_debt_and_credits_the_receivable_of_the_customer()
    {
        Guid customer = Guid.NewGuid(), id = Guid.NewGuid();
        PostingDraft d = WriteOffRule.For(id, 900_000, customer, T0);
        Assert.Equal([new RoleLine("BadDebtExpense", 900_000, 0), new RoleLine("TradeReceivables", 0, 900_000, "Customer", customer)], d.Lines);
        Assert.Equal(("WriteOff", "write-off"), (d.SourceType, d.Purpose));
        Assert.Throws<ArgumentOutOfRangeException>(() => WriteOffRule.For(id, 0, customer, T0));
    }
}
