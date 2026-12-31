using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Whether a filing's balance sheet presents a receivables tag as its accounts receivable line. The sheets are the
/// filings' own rows around the line, shrunk to one column; a case that says so is made up.
/// </summary>
public class PresentedReceivablesTests
{
    private const string Net = "AccountsReceivableNet";
    private const string WithNotesAndLoans = "AccountsNotesAndLoansReceivableNetCurrent";
    private const string WithOther = "AccountsAndOtherReceivablesNetCurrent";
    private const string WithNotes = "AccountsAndNotesReceivableNet";

    private static readonly DateOnly Date = new(2026, 9, 30);

    private static ReportedStatementRow Row(
        string concept,
        string label,
        decimal? value,
        bool total = false,
        string taxonomy = "us-gaap",
        string context = null
    ) =>
        new()
        {
            Taxonomy = taxonomy,
            Concept = concept,
            Label = label,
            IsAbstract = value == null,
            IsTotal = total,
            PresentationContext = context,
            Values = [value],
        };

    private static ReportedStatementRow CurrentAssets(decimal value) =>
        Row("AssetsCurrent", "Total current assets", value, total: true);

    private static ReportedStatementRow Assets(decimal value) =>
        Row("Assets", "Total assets", value, total: true);

    private static ReportedStatementPayload Sheet(params ReportedStatementRow[] rows) =>
        new()
        {
            Columns =
            [
                new ReportedStatementColumn
                {
                    PeriodEnd = Date,
                    Currency = "USD",
                    Scale = 1_000_000,
                    IsInstant = true,
                },
            ],
            Rows = [.. rows],
        };

    private static PresentedLine.Presence PresenceOf(
        string tag,
        params ReportedStatementRow[] rows
    ) =>
        AnchoredStandIns
            .All.Single(s => s.Alias == "accounts-receivable" && s.Presented.Tags.Contains(tag))
            .Presented.PresenceOf(Sheet(rows), tag);

    // Stanley Black & Decker (3 October 2026: 1,370.5M).
    [Fact]
    public void PresenceOf_TheReceivablesRowAboveCurrentAssets_IsPresented()
    {
        PresenceOf(
                WithNotesAndLoans,
                Row(WithNotesAndLoans, "Accounts and notes receivable, net", 1_370.5m),
                Row("InventoryNet", "Inventories, net", 3_841.5m),
                CurrentAssets(6_420.0m)
            )
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // A figure its filing states only in a note has no row: Geospace's AccountsReceivableNet (30 September 2026: 5.75M)
    // is a part of the 14.031M its balance sheet files under the combined tag.
    [Fact]
    public void PresenceOf_ATagOnlyANoteStates_IsAbsent()
    {
        PresenceOf(
                Net,
                Row(WithNotesAndLoans, "Trade accounts and financing receivables, net", 14.031m),
                CurrentAssets(63.821m)
            )
            .Should()
            .Be(PresentedLine.Presence.Absent);
    }

    // Twin Vee's note receivable, Coca-Cola Consolidated's other receivables and Elite Health's related parties.
    [Theory]
    [InlineData(WithNotesAndLoans, "Note receivable, current portion, net of discount")]
    [InlineData(WithOther, "Accounts receivable, other")]
    [InlineData(WithNotesAndLoans, "Accounts receivable from related parties")]
    public void PresenceOf_ALabelOfOtherReceivables_IsRefused(string tag, string label)
    {
        PresenceOf(tag, Row(tag, label, 5m), CurrentAssets(50m))
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // Made up: receivables due after a year stand below the current assets total.
    [Fact]
    public void PresenceOf_ARowBelowCurrentAssets_IsRefused()
    {
        PresenceOf(
                WithNotes,
                CurrentAssets(50m),
                Row(WithNotes, "Accounts and notes receivable, net", 5m),
                Assets(80m)
            )
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // WEX's securitized pool (30 September 2026: 192.8M beside 5,342.7M) and Metech's related party (0.358M beside
    // 2.562M) are accounts receivable the line leaves out.
    [Theory]
    [InlineData(WithOther, "Securitized accounts receivable, restricted", 5_342.7, 192.8)]
    [InlineData(Net, "Accounts receivable, related party, First America Metal Corp.", 2.562, 0.358)]
    public void PresenceOf_BesideOtherAccountsReceivable_IsRefused(
        string tag,
        string other,
        double line,
        double beside
    )
    {
        PresenceOf(
                tag,
                Row(tag, "Accounts receivable, net", (decimal)line),
                Row("AccountsReceivableOther", other, (decimal)beside, taxonomy: "company"),
                CurrentAssets(11_541.9m)
            )
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // The rows Evercore, Paychex and Culp state beside their accounts receivable are lines of their own, a row of zero
    // states nothing, and one below current assets is not part of them.
    [Fact]
    public void PresenceOf_BesideReceivablesOfAnotherKind_IsPresented()
    {
        PresenceOf(
                Net,
                Row(Net, "Accounts Receivable (net of allowances of $5,310)", 584.453m),
                Row(
                    "OtherReceivablesNetCurrent",
                    "Receivable from Employees and Related Parties",
                    69.62m
                ),
                Row("InterestReceivableCurrent", "Interest receivable", 1m),
                Row("UnbilledReceivablesCurrent", "PEO unbilled receivables", 1m),
                Row("NotesReceivable", "Short-term notes receivable", 1m, taxonomy: "company"),
                Row("IncomeTaxesReceivable", "Current income taxes receivable", 1m),
                Row("Pool", "Securitized accounts receivable", 0m, taxonomy: "company"),
                CurrentAssets(3_655.468m),
                Row("LongTerm", "Accounts receivable, long-term", 1m, taxonomy: "company")
            )
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // Entergy Arkansas (30 September 2026: 2,113.911M) totals its customers' receivables and the others above it, and
    // Laureate's "Receivables, net" (117.689M) its accounts and notes receivable less an allowance.
    [Theory]
    [InlineData(WithOther, "Customer accounts receivable", "Total accounts receivable")]
    [InlineData(WithNotesAndLoans, "Accounts and notes receivable", "Receivables, net")]
    public void PresenceOf_ATotalUnderItsParts_IsPresented(string tag, string part, string total)
    {
        PresenceOf(
                tag,
                Row("ReceivablesNetCurrentAbstract", "Receivables:", null),
                Row("AccountsReceivableGrossCurrent", part, 242.947m),
                Row("OtherReceivables", "Other receivables", 2.523m),
                Row(
                    "AllowanceForDoubtfulAccountsReceivableCurrent",
                    "Allowance for doubtful accounts",
                    -127.781m
                ),
                Row(tag, total, 117.689m, total: true),
                CurrentAssets(347.477m)
            )
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // Made up: the line is a part, and its total comes after it.
    [Fact]
    public void PresenceOf_APartAboveItsTotal_IsPresented()
    {
        PresenceOf(
                Net,
                Row(Net, "Accounts receivable, net", 90m),
                Row("OtherReceivables", "Other receivables", 10m),
                Row("Total", "Total accounts receivable", 100m, total: true, taxonomy: "company"),
                CurrentAssets(347m)
            )
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // Made up: a later total smaller than the line, or in another section, totals something else.
    [Theory]
    [InlineData(20, false)]
    [InlineData(120, true)]
    public void PresenceOf_BesideATotalOfOtherReceivables_IsRefused(int total, bool newSection)
    {
        var pool = Row(
            "Total",
            "Total securitized accounts receivable",
            total,
            total: true,
            taxonomy: "company"
        );
        ReportedStatementRow[] others = newSection
            ? [Row("PoolAbstract", "Securitized receivables:", null, taxonomy: "company"), pool]
            : [pool];

        PresenceOf(Net, [Row(Net, "Accounts receivable, net", 90m), .. others, CurrentAssets(347m)])
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // Made up: the total covers the line on the newest date and not on the comparative one.
    [Fact]
    public void PresenceOf_ATotalBelowTheLineInOneColumn_IsRefused()
    {
        var line = Row(Net, "Accounts receivable, net", 90m);
        line.Values.Add(80m);
        var total = Row("Total", "Total accounts receivable", 100m, total: true, taxonomy: "x");
        total.Values.Add(70m);

        PresenceOf(Net, line, total, CurrentAssets(347m))
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    [Fact]
    public void PresenceOf_TwoRowsOfTheTag_IsRefused()
    {
        PresenceOf(
                Net,
                Row(Net, "Accounts receivable, net", 90m),
                Row(Net, "Accounts receivable, net", 10m),
                CurrentAssets(347m)
            )
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // Greenbrier (31 August 2026: 485.0M) and Houlihan Lokey (30 September 2026: 285M) state no current assets total;
    // a tax refund, unbilled work or a loan they owe leaves the line alone.
    [Fact]
    public void PresenceOf_TheOnlyReceivablesOfAnUnclassifiedSheet_IsPresented()
    {
        PresenceOf(
                Net,
                Row(Net, "Accounts receivable, net", 485.0m),
                Row("IncomeTaxesReceivable", "Income tax receivable", 30.1m),
                Row(
                    "ContractWithCustomerReceivableAfterAllowanceForCreditLoss",
                    "Unbilled work in progress, net of allowance for credit losses of $5 and $8",
                    267m
                ),
                Assets(4_433.7m),
                Row("LoansPayable", "Loans and notes payable", 1_000m)
            )
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // Healthpeak (30 September 2026: 75.944M beside 284.203M of loans); the others are made up from Ryman's notes and
    // Highwoods' rents.
    [Theory]
    [InlineData("Loans receivable, net of reserves of $8,036 and $11,345")]
    [InlineData("Notes receivable, net")]
    [InlineData("Accrued straight-line rents receivable")]
    public void PresenceOf_BesideLendingOnAnUnclassifiedSheet_IsRefused(string other)
    {
        PresenceOf(
                Net,
                Row("Lending", other, 284.203m, taxonomy: "company"),
                Row(Net, "Accounts receivable, net of allowance of $3,994", 75.944m),
                Assets(22_411.975m)
            )
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // Made up: with no current assets total, a later total of loans is no total of the line.
    [Fact]
    public void PresenceOf_AboveATotalOfLoansOnAnUnclassifiedSheet_IsRefused()
    {
        PresenceOf(
                Net,
                Row(Net, "Accounts receivable", 75m),
                Row("Loans", "Total loans receivable", 284m, total: true, taxonomy: "company"),
                Assets(1_000m)
            )
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // Lazard (30 September 2026: 843.007M) totals its fees and its customers' receivables above the line; its "Fees" row
    // is relabelled here, so that a part names a receivable.
    [Fact]
    public void PresenceOf_ATotalUnderItsPartsOnAnUnclassifiedSheet_IsPresented()
    {
        PresenceOf(
                Net,
                Row("AccountsReceivableNetAbstract", "Receivables:", null),
                Row("AccruedFeesAndOtherRevenueReceivable", "Fees receivable", 606.427m),
                Row("Customers", "Customers and other", 236.58m, taxonomy: "laz"),
                Row(Net, "Receivables", 843.007m, total: true),
                Assets(4_547.91m)
            )
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // Trinity's "Receivables, net of allowance" (30 September 2026: 358.4M) is filed as accounts receivable; NNN REIT's
    // "Receivables" (2.573M) under a combined tag may be rents or loans.
    [Theory]
    [InlineData(Net, PresentedLine.Presence.Presented)]
    [InlineData(WithNotes, PresentedLine.Presence.Refused)]
    public void PresenceOf_ABareLabelOnAnUnclassifiedSheet_FollowsItsTag(
        string tag,
        PresentedLine.Presence expected
    )
    {
        PresenceOf(tag, Row(tag, "Receivables, net of allowance", 358.4m), Assets(9_000m))
            .Should()
            .Be(expected);
    }

    // Made up: with neither total nothing says where the assets end.
    [Fact]
    public void PresenceOf_ASheetWithNoAssetsTotal_IsRefused()
    {
        PresenceOf(Net, Row(Net, "Accounts receivable, net", 485.0m))
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // Pentair's line (30 September 2026: 500.6M) proves its own date alone.
    [Theory]
    [InlineData("2026-09-30", 500_600_000, true)]
    [InlineData("2025-09-30", 500_600_000, false)]
    [InlineData("2026-09-30", 480_000_000, false)]
    public void Shows_AReceivablesFigure_NeedsItsDateAndAmount(
        string date,
        long value,
        bool expected
    )
    {
        var sheet = Sheet(
            Row(WithNotes, "Accounts receivable, net of allowances of $5.2 and $6.8", 500.6m),
            CurrentAssets(1_371.5m)
        );
        var fact = new FinancialFact { PeriodEnd = DateOnly.Parse(date), Value = value };

        PresentedLine.Shows(sheet, WithNotes, fact, 1_000_000).Should().Be(expected);
    }
}
