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

    private const string CurrentDebtAndLeases = "LongTermDebtAndCapitalLeaseObligationsCurrent";

    private static readonly PresentedLine CurrentDebt = AnchoredStandIns
        .ShortTermDebtWithLeases
        .Presented;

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

    // Marriott's "Current portion of long-term debt" (31 December 2025: 1,209M) is the one debt row among its current
    // liabilities.
    [Fact]
    public void PresenceOf_TheOneCurrentDebtRow_IsPresented()
    {
        CurrentDebt
            .PresenceOf(
                DebtStatement("mar-2025-12-31", "0001048286-26-000007").Payload,
                CurrentDebtAndLeases
            )
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // Generac states 44.8M of short-term borrowings beside its 3.4M line, Group 1 tags its floor plan notes (1,356.6M
    // and 767.3M) as its own, and Watsco's line (124.4M) is its lease liabilities.
    [Theory]
    [InlineData("gnrc-10q-2020q3-balance")]
    [InlineData("gpi-10q-2026q3-balance")]
    [InlineData("wso-10q-2026q3-balance")]
    public void PresenceOf_ACurrentLineThatIsNotTheWholeDebt_IsRefused(string statement)
    {
        CurrentDebt
            .PresenceOf(Statement(statement), CurrentDebtAndLeases)
            .Should()
            .Be(PresentedLine.Presence.Refused);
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

    // Made up: a lease liability in another currency is another figure, whatever its amount.
    [Fact]
    public void WithoutEqualFigures_AnEqualFigureInAnotherUnit_KeepsTheLine()
    {
        var december = new DateOnly(2025, 12, 31);
        FinancialFact InUnit(string unit) =>
            new()
            {
                PeriodEnd = december,
                Unit = unit,
                Value = 225_000m,
            };

        PresentedLine
            .WithoutEqualFigures([InUnit("USD")], [InUnit("CAD")])
            .Should()
            .ContainSingle();
        PresentedLine.WithoutEqualFigures([InUnit("USD")], [InUnit("USD")]).Should().BeEmpty();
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

    // Each line is within its statement's rounding of the date's operating plus finance leases due within a year, and only
    // AtriCure's "current maturities of debt and leases" is labelled as holding both: BorgWarner's is its notes payable,
    // Bruker's its debt and finance lease obligations.
    [Theory]
    [InlineData("atrc-2023-12-31", "0001323885-24-000016", 2_533_000, 1_447_000, 1_086_000, true)]
    [InlineData("bwa-2020-12-31", "0000908255-21-000008", 49_000_000, 47_000_000, 2_000_000, false)]
    [InlineData(
        "brkr-2022-12-31",
        "0000950170-23-005251",
        18_700_000,
        16_400_000,
        2_400_000,
        false
    )]
    public void HoldsLeasesAlone_ALineThatEqualsTheLeases_FollowsItsLabel(
        string fixture,
        string accession,
        long value,
        long operating,
        long finance,
        bool holdsLeasesAlone
    )
    {
        var (payload, scale) = DebtStatement(fixture, accession);

        AnchoredStandIns
            .ShortTermDebtWithLeases.Presented.HoldsLeasesAlone(
                payload,
                CurrentDebtAndLeases,
                value,
                tag => tag == "OperatingLeaseLiabilityCurrent" ? [operating] : [finance],
                PresentedLine.PrintedUnit(payload, scale)
            )
            .Should()
            .Be(holdsLeasesAlone);
    }

    // Carriage Services states long-term debt (31 March 2026) above a finance lease row, which is no borrowing;
    // Marriott states its debt only in the lines combined with finance lease obligations (31 December 2025).
    [Theory]
    [InlineData("csv-2025-12-31", "0001016281-26-000037", false, "LongTermDebt")]
    [InlineData("mar-2025-12-31", "0001048286-26-000007", false, DebtAndLeases)]
    [InlineData("mar-2025-12-31", "0001048286-26-000007", true, CurrentDebtAndLeases)]
    public void DebtConcept_TheOneBorrowingRowOfASection_IsItsConcept(
        string fixture,
        string accession,
        bool current,
        string concept
    )
    {
        PresentedLine
            .DebtConcept(
                DebtStatement(fixture, accession).Payload,
                current ? BalanceSheetDebtSection.Current : BalanceSheetDebtSection.Noncurrent
            )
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

    // DuPont's 2019 10-K prints its prior year beside its own, and Brunswick's 2023 10-K its current debt in one row.
    // A date or a currency the sheet has no column for gives nothing.
    [Theory]
    [InlineData("dd-2018-12-31", "0001666700-20-000006", false, "2018-12-31", 12_624_000_000L)]
    [InlineData("dd-2018-12-31", "0001666700-20-000006", true, "2019-12-31", 3_830_000_000L)]
    [InlineData("bc-2023-12-31", "0000014930-24-000054", true, "2022-12-31", 89_000_000L)]
    [InlineData("bc-2023-12-31", "0000014930-24-000054", true, "2021-12-31", null)]
    public void DebtOn_TheOneBalanceOfASection_IsItsDebtOnThatDate(
        string fixture,
        string accession,
        bool current,
        string date,
        long? expected
    )
    {
        var (payload, scale) = DebtStatement(fixture, accession);
        var section = current
            ? BalanceSheetDebtSection.Current
            : BalanceSheetDebtSection.Noncurrent;

        var debt = PresentedLine.DebtOn(payload, section, DateOnly.Parse(date), "USD", scale);

        (debt?.Value).Should().Be(expected);
        PresentedLine
            .DebtOn(payload, section, DateOnly.Parse(date), "EUR", scale)
            .Should()
            .BeNull();
    }

    // Janel's current liabilities in thousands (31 December 2019), with its line of credit on a company row; the other
    // cases are made up. Each case gives the two rows' balances and the amount they prove.
    [Theory]
    [InlineData("jan", "LineOfCredit", 989, 8_766, null)]
    [InlineData("us-gaap", "ShortTermBorrowings", 989, 8_766, null)]
    [InlineData("jan", "LineOfCredit", 989, 0, 989_000)]
    [InlineData("us-gaap", "ShortTermBorrowings", 0, 0, 0)]
    [InlineData("us-gaap", "ShortTermBorrowings", null, null, null)]
    [InlineData("us-gaap", "AccountsPayableCurrent", -989, 8_766, 989_000)]
    public void DebtOn_AnotherBalanceThatMayBeDebt_ProvesNothing(
        string taxonomy,
        string concept,
        int? maturities,
        int? other,
        int? expected
    )
    {
        var december = new DateOnly(2019, 12, 31);
        static ReportedStatementRow Row(string taxonomy, string concept, decimal? value) =>
            new()
            {
                Taxonomy = taxonomy,
                Concept = concept,
                Label = concept,
                Values = [value],
            };
        var payload = new ReportedStatementPayload
        {
            Columns = [new() { PeriodEnd = december, Currency = "USD" }],
            Rows =
            [
                Row("us-gaap", "Assets", 70_000m),
                Row("us-gaap", "LongTermDebtCurrent", maturities),
                Row(taxonomy, concept, other),
                Row("us-gaap", "LiabilitiesCurrent", 40_000m),
            ],
        };

        var debt = PresentedLine.DebtOn(
            payload,
            BalanceSheetDebtSection.Current,
            december,
            "USD",
            scale: 1_000
        );

        (debt?.Value).Should().Be(expected);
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

    private const string CapitalImprovements = "PaymentsForCapitalImprovements";

    // Gartner's "Additions to property, equipment and leasehold improvements" is its one line of capital expenditures.
    // Ramaco states a preparation plant's own capital expenditures and its mineral purchases beside its "Capital
    // expenditures", so that line is a part.
    [Theory]
    [InlineData("it-10k-2025-cashflow", PresentedLine.Presence.Presented)]
    [InlineData("metc-10k-2025-cashflow", PresentedLine.Presence.Refused)]
    public void PresenceOf_CapitalImprovements_IsPresentedOnlyAsTheOneCapitalExpendituresLine(
        string statement,
        PresentedLine.Presence expected
    )
    {
        AnchoredStandIns
            .CapitalImprovements.Presented.PresenceOf(Statement(statement), CapitalImprovements)
            .Should()
            .Be(expected);
    }

    // A receipt for property is no second payment: FIX states its proceeds from sales of property and equipment beside
    // its purchases.
    [Fact]
    public void PresenceOf_CapitalImprovementsBesideProceedsFromPropertySales_IsPresented()
    {
        var statement = Statement("it-10k-2025-cashflow");
        var capex = statement.Rows.FindIndex(row => row.Concept == CapitalImprovements);
        statement.Rows.Insert(
            capex + 1,
            new ReportedStatementRow
            {
                Taxonomy = "us-gaap",
                Concept = "ProceedsFromSaleOfPropertyPlantAndEquipment",
                Label = "Proceeds from sales of property and equipment",
                Values = [3_695m, 5_538m, 5_951m],
            }
        );

        AnchoredStandIns
            .CapitalImprovements.Presented.PresenceOf(statement, CapitalImprovements)
            .Should()
            .Be(PresentedLine.Presence.Presented);
    }

    // A property company's recurring improvements are never all it spends, even alone on the statement.
    [Fact]
    public void PresenceOf_CapitalImprovementsUnderANarrowerName_IsRefused()
    {
        var statement = Statement("it-10k-2025-cashflow");
        statement.Rows.Single(row => row.Concept == CapitalImprovements).Label =
            "Capital improvements to real estate";

        AnchoredStandIns
            .CapitalImprovements.Presented.PresenceOf(statement, CapitalImprovements)
            .Should()
            .Be(PresentedLine.Presence.Refused);
    }
}
