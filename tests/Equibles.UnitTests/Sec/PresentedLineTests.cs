using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Whether a filing's own statement presents a newer us-gaap tag as an alias's line. The statements are the filings'
/// own as-reported payloads, recorded from production (TestAssets/ReportedStatements/Presented).
/// </summary>
public class PresentedLineTests
{
    private const string InterestExpenseDebt = "InterestExpenseDebt";
    private const string InterestAndDebtExpense = "InterestAndDebtExpense";

    private const string PropertyWithFinanceLeases =
        "PropertyPlantAndEquipmentAndFinanceLeaseRightOfUseAssetAfterAccumulatedDepreciationAndAmortization";

    private const string DebtAndLeases = "LongTermDebtAndCapitalLeaseObligations";

    private const string DebtAndLeasesWithCurrent =
        "LongTermDebtAndCapitalLeaseObligationsIncludingCurrentMaturities";

    private static readonly PresentedLine Interest = AnchoredStandIns.InterestExpense.Presented;

    private static readonly PresentedLine Property = AnchoredStandIns
        .PropertyPlantAndEquipment
        .Presented;

    private static readonly PresentedLine Debt = AnchoredStandIns.LongTermDebtWithLeases.Presented;

    private static ReportedStatementPayload Statement(string name) =>
        JsonSerializer.Deserialize<ReportedStatementPayload>(
            File.ReadAllText(
                Path.Combine("TestAssets", "ReportedStatements", "Presented", name + ".json")
            )
        );

    // Chevron's "Interest and debt expense" (FY2025: 1,217M) and ConocoPhillips' (Q3 2026: 142M) are their income
    // statements' interest lines; ConocoPhillips' total costs and expenses after it holds it.
    [Theory]
    [InlineData("cvx-10k-2025-income", InterestExpenseDebt)]
    [InlineData("cop-10q-2026q3-income", InterestAndDebtExpense)]
    public void PresenceOf_TheIncomeStatementsInterestLine_IsPresented(string statement, string tag)
    {
        Interest
            .PresenceOf(Statement(statement), tag)
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // Walmart states its finance-lease interest on the next row, and Vroom's interest on corporate debt sits under a
    // total interest expense stated above it: neither tag is the whole interest line.
    [Theory]
    [InlineData("wmt-10q-2026q3-income")]
    [InlineData("vrm-10q-2026q3-income")]
    public void PresenceOf_InterestBesideOtherInterest_IsRefused(string statement)
    {
        Interest
            .PresenceOf(Statement(statement), InterestExpenseDebt)
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // ConocoPhillips tags InterestExpenseDebt only in a note: its income statement never shows it.
    [Fact]
    public void PresenceOf_ATagOnlyANoteStates_IsAbsent()
    {
        Interest
            .PresenceOf(Statement("cop-10q-2026q3-income"), InterestExpenseDebt)
            .Should()
            .Be(PresentedLine.Presence.Absent);
    }

    // Chevron's total (219,729M) under its cost and depreciation rows, Alphabet's single row (372,827M), American
    // Airlines' total over flight equipment in the same block, and Alamo's total beside its own rental equipment row.
    [Theory]
    [InlineData("cvx-10k-2025-balance")]
    [InlineData("googl-10q-2026q3-balance")]
    [InlineData("aal-10q-2026q3-balance")]
    [InlineData("alg-10q-2026q3-balance")]
    public void PresenceOf_TheBalanceSheetsPropertyLine_IsPresented(string statement)
    {
        Property
            .PresenceOf(Statement(statement), PropertyWithFinanceLeases)
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // SandRidge's 75.649M is "Other property, plant and equipment, net", below its oil and gas properties total.
    [Fact]
    public void PresenceOf_OtherPropertyBesideOilAndGasProperties_IsRefused()
    {
        Property
            .PresenceOf(Statement("sd-10q-2026q3-balance"), PropertyWithFinanceLeases)
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // APA's 146M is a note figure: its balance sheet states property under its own element.
    [Fact]
    public void PresenceOf_PropertyOnlyANoteStates_IsAbsent()
    {
        Property
            .PresenceOf(Statement("apa-10k-2025-balance"), PropertyWithFinanceLeases)
            .Should()
            .Be(PresentedLine.Presence.Absent);
    }

    // Chevron's long-term debt (39,781M), GE Vernova's long-term borrowings (2,795M) and APA's long-term debt
    // (4,280M) are each the one debt row among their non-current liabilities.
    [Theory]
    [InlineData("cvx-10k-2025-balance", DebtAndLeasesWithCurrent)]
    [InlineData("gev-10q-2026q3-balance", DebtAndLeases)]
    [InlineData("apa-10k-2025-balance", DebtAndLeases)]
    public void PresenceOf_TheOneNoncurrentDebtRow_IsPresented(string statement, string tag)
    {
        Debt.PresenceOf(Statement(statement), tag).Should().Be(PresentedLine.Presence.Presented);
    }

    // CareCloud's 1.169M is a note total of the notes payable its balance sheet states on two other rows.
    [Fact]
    public void PresenceOf_DebtOnlyANoteStates_IsAbsent()
    {
        Debt.PresenceOf(Statement("ccld-10k-2025-balance"), DebtAndLeases)
            .Should()
            .Be(PresentedLine.Presence.Absent);
    }

    [Fact]
    public void PresenceOf_DebtRowBesideAnotherNoncurrentDebtRow_IsRefused()
    {
        var statement = Statement("gev-10q-2026q3-balance");
        var borrowings = statement.Rows.FindIndex(row => row.Concept == DebtAndLeases);
        statement.Rows.Insert(
            borrowings + 1,
            new ReportedStatementRow
            {
                Taxonomy = "us-gaap",
                Concept = "LongTermDebtNoncurrent",
                Label = "Senior notes",
                Values = [500m, 0m],
            }
        );

        Debt.PresenceOf(statement, DebtAndLeases).Should().Be(PresentedLine.Presence.Refused);
    }

    [Fact]
    public void PresenceOf_DebtRowAmongCurrentLiabilities_IsRefused()
    {
        var statement = Statement("cvx-10k-2025-balance");
        var debt = statement.Rows.Single(row => row.Concept == DebtAndLeasesWithCurrent);
        statement.Rows.Remove(debt);
        statement.Rows.Insert(
            statement.Rows.FindIndex(row => row.Concept == "LiabilitiesCurrent"),
            debt
        );

        Debt.PresenceOf(statement, DebtAndLeasesWithCurrent)
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }

    // Xeriant presents its operating lease liability (30 June 2025: 3,105) under the debt-and-leases tag, the figure
    // it also tags as its non-current operating lease liability.
    [Fact]
    public void WithoutEqualFigures_LeaseLiabilityPresentedAsDebt_LeavesIt()
    {
        var xeriant = Guid.NewGuid();
        var june = new DateOnly(2025, 6, 30);
        var lines = new[]
        {
            new FinancialFact
            {
                EquityIssuerId = xeriant,
                PeriodEnd = june,
                Value = 3_105m,
            },
        };
        var leases = new[]
        {
            new FinancialFact
            {
                EquityIssuerId = xeriant,
                PeriodEnd = june,
                Value = 3_105m,
            },
        };

        Debt.PresenceOf(Statement("xeri-10q-2026q1-balance"), DebtAndLeases)
            .Should()
            .Be(PresentedLine.Presence.Presented);
        PresentedLine.WithoutEqualFigures(lines, leases).Should().BeEmpty();
        PresentedLine
            .WithoutEqualFigures(
                lines,
                [new FinancialFact { EquityIssuerId = xeriant, Value = 3_105m }]
            )
            .Should()
            .ContainSingle();
    }

    // Utah Medical's balance sheet prints a lease line of 225 thousand beside an operating lease liability tagged at
    // 226 thousand (31 December 2025): one figure, rounded on the statement only.
    [Fact]
    public void WithoutEqualFigures_AFigureWithinTheStatementsRounding_LeavesIt()
    {
        var utahMedical = Guid.NewGuid();
        var december = new DateOnly(2025, 12, 31);
        FinancialFact[] lines =
        [
            new()
            {
                EquityIssuerId = utahMedical,
                PeriodEnd = december,
                Value = 225_000m,
            },
        ];
        FinancialFact[] leases =
        [
            new()
            {
                EquityIssuerId = utahMedical,
                PeriodEnd = december,
                Value = 226_000m,
            },
        ];

        PresentedLine.WithoutEqualFigures(lines, leases, _ => 1_000m).Should().BeEmpty();
        PresentedLine.WithoutEqualFigures(lines, leases).Should().ContainSingle();
    }

    // A statement recorded for the debt fold's filers (TestAssets/ReportedStatements/DebtDrops): one filing's balance
    // sheet, as Postgres stored it.
    private static (ReportedStatementPayload Payload, long Scale) DebtStatement(
        string fixture,
        string accession
    )
    {
        using var recorded = JsonDocument.Parse(
            File.ReadAllText(
                Path.Combine("TestAssets", "ReportedStatements", "DebtDrops", fixture + ".json")
            )
        );
        var sheet = recorded
            .RootElement.GetProperty("balanceSheets")
            .EnumerateArray()
            .Single(s => s.GetProperty("accession").GetString() == accession);
        return (
            JsonSerializer.Deserialize<ReportedStatementPayload>(
                sheet.GetProperty("payload").GetRawText()
            ),
            sheet.GetProperty("scale").GetInt64()
        );
    }

    // Carriage Services states long-term debt (31 March 2026) above a finance lease row, which is no borrowing;
    // Marriott states its debt only in the line combined with finance lease obligations (31 December 2025).
    [Theory]
    [InlineData("csv-2025-12-31", "0001016281-26-000037", "LongTermDebt")]
    [InlineData("mar-2025-12-31", "0001048286-26-000007", DebtAndLeases)]
    public void NoncurrentDebtConcept_TheOneBorrowingRow_IsItsConcept(
        string fixture,
        string accession,
        string concept
    )
    {
        PresentedLine
            .NoncurrentDebtConcept(DebtStatement(fixture, accession).Payload)
            .Should()
            .Be(concept);
    }

    // Utah Medical prints whole thousands; Unisys prints millions to one decimal (30 June 2020).
    [Theory]
    [InlineData("utmd-2025-12-31", "0001096906-26-000395", 1_000)]
    [InlineData("uis-2020-06-30", "0000746838-20-000122", 100_000)]
    public void PrintedUnit_TheStatementsSmallestPrintedAmount(
        string fixture,
        string accession,
        long unit
    )
    {
        var (payload, scale) = DebtStatement(fixture, accession);

        PresentedLine.PrintedUnit(payload, scale).Should().Be(unit);
    }

    private static FinancialFact Figure(DateOnly date, decimal millions) =>
        new() { PeriodEnd = date, Value = millions * 1_000_000m };

    // Chevron's balance sheet shows short-term debt as ShortTermBorrowings (31 December 2025: 977M), and its 2025
    // 10-K tags property at 31 December 2023 (153,619M) only outside a balance sheet of 2025 and 2024.
    [Fact]
    public void Shows_OnlyAFigureTheStatementPrintsForItsDate()
    {
        var balanceSheet = Statement("cvx-10k-2025-balance");
        var december = new DateOnly(2025, 12, 31);

        PresentedLine
            .Shows(balanceSheet, "ShortTermBorrowings", Figure(december, 977m), 1_000_000)
            .Should()
            .BeTrue();
        PresentedLine
            .Shows(balanceSheet, "DebtCurrent", Figure(december, 10_918m), 1_000_000)
            .Should()
            .BeFalse();
        PresentedLine
            .Shows(balanceSheet, PropertyWithFinanceLeases, Figure(december, 219_729m), 1_000_000)
            .Should()
            .BeTrue();
        PresentedLine
            .Shows(
                balanceSheet,
                PropertyWithFinanceLeases,
                Figure(new DateOnly(2023, 12, 31), 153_619m),
                1_000_000
            )
            .Should()
            .BeFalse();
        PresentedLine
            .Shows(balanceSheet, "ShortTermBorrowings", Figure(december, 0.977m), 1_000_000)
            .Should()
            .BeFalse();
    }

    // A statement may print an expense in parentheses: the figure still shows.
    [Fact]
    public void Shows_AnExpensePrintedNegative_StillShowsTheFigure()
    {
        var income = Statement("cvx-10k-2025-income");
        var interest = income.Rows.Single(row => row.Concept == InterestExpenseDebt);
        interest.Values = interest.Values.Select(v => -v).ToList();

        PresentedLine
            .Shows(
                income,
                InterestExpenseDebt,
                Figure(new DateOnly(2025, 12, 31), 1_217m),
                1_000_000
            )
            .Should()
            .BeTrue();
    }
}
