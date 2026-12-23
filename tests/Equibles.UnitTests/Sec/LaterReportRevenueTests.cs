using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using ConceptRef = Equibles.Sec.FinancialFacts.Data.Statements.FinancialConceptAliases.ConceptRef;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Fiscal 2023 was filed under <c>Revenues</c>, the alias's first tag, at 100M; the 2024 and 2025
/// annual reports present the year under the contract tag, at 80M and 75M.
/// </summary>
public class LaterReportRevenueTests
{
    private const string First = "0000000001-24-000001";
    private const string Second = "0000000001-25-000001";
    private const string Third = "0000000001-26-000001";

    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Revenues = Guid.NewGuid();
    private static readonly Guid Contract = Guid.NewGuid();
    private static readonly Guid WithTax = Guid.NewGuid();
    private static readonly Dictionary<Guid, ConceptRef> Concepts = new()
    {
        [Revenues] = new(FactTaxonomy.UsGaap, "Revenues"),
        [Contract] = new(
            FactTaxonomy.UsGaap,
            "RevenueFromContractWithCustomerExcludingAssessedTax"
        ),
        [WithTax] = new(FactTaxonomy.UsGaap, "RevenueFromContractWithCustomerIncludingAssessedTax"),
    };

    private readonly FinancialFact _shown = Year(2023, 100m, Revenues, First, "2024-02-20");
    private readonly FinancialFact _second = Comparative(80m, Contract, Second, "2025-02-20");
    private readonly FinancialFact _third = Comparative(75m, Contract, Third, "2026-02-20");

    [Fact]
    public void Replace_TheNewestReportThatPresentsTheYear_StatesIt()
    {
        var year = Read([_second, _third], Statement(Second, 80m), Statement(Third, 75m));

        year.Value.Should().Be(75_000_000m);
        year.AccessionNumber.Should().Be(Third);
        year.FinancialConceptId.Should().Be(Contract);
        // Under the year it measures, not the later report's own fiscal stamp.
        year.FiscalYear.Should().Be(2023);
        year.PeriodEnd.Should().Be(new DateOnly(2023, 12, 31));
    }

    [Fact]
    public void Replace_TheNewestReportHasNoProof_FallsToTheNextNewestThatHas() =>
        Read([_second, _third], Statement(Second, 80m)).AccessionNumber.Should().Be(Second);

    // A shell's zero over the revenue of the company that merged into it.
    [Fact]
    public void Replace_AYearShownAsZero_NeedsTheSameProof()
    {
        _shown.Value = 0m;

        Read([_second], Statement(Second, 80m)).Value.Should().Be(80_000_000m);
        Read([_second]).Should().BeSameAs(_shown);
    }

    [Fact]
    public void Replace_TheReportsRowIsNotTheHeadline_KeepsTheYear()
    {
        var statement = Statement(Second, 80m);
        statement.Payload.Rows.Insert(1, Row("OperatingLeaseLeaseIncome", 30m, 20m));

        Read([_second], statement).Should().BeSameAs(_shown);
    }

    [Theory]
    [InlineData("other-tag")]
    [InlineData("other-figure")]
    [InlineData("other-unit")]
    [InlineData("other-start")]
    [InlineData("other-end")]
    [InlineData("part-year-column")]
    [InlineData("no-scale")]
    [InlineData("own-year")]
    [InlineData("other-weeks")]
    [InlineData("printed-to-the-thousand")]
    public void Replace_TheFigureIsNotTheHeadlinesOwnCellForThePeriod_KeepsTheYear(string shape)
    {
        var statement = Statement(Second, 80m);
        var column = statement.Payload.Columns[1];
        switch (shape)
        {
            case "other-tag":
                _second.FinancialConceptId = WithTax;
                break;
            case "other-figure":
                _second.Value = 81_000_000m;
                break;
            case "other-unit":
                _second.Unit = "EUR";
                break;
            case "other-start":
                _second.PeriodStart = new DateOnly(2023, 1, 2);
                break;
            case "other-end":
                _second.PeriodEnd = new DateOnly(2023, 12, 30);
                break;
            case "part-year-column":
                column.Duration = "8 Months Ended";
                break;
            case "no-scale":
                column.Scale = null;
                break;
            // 53 weeks are 371 days, and the year has 365.
            case "other-weeks":
                column.Duration = "53 Weeks Ended";
                break;
            case "printed-to-the-thousand":
                statement.Payload.Rows[0].Values[1] = 80.123m;
                _second.Value = 80_490_000m;
                break;
            // An amendment of the year itself is no later report's comparative.
            case "own-year":
                statement.Payload.Columns.RemoveAt(0);
                statement.Payload.Rows.ForEach(row => row.Values.RemoveAt(0));
                break;
        }

        Read([_second], statement).Should().BeSameAs(_shown);
    }

    // The cell is the fact's own to what the statement prints: thousands here, millions above.
    [Theory]
    [InlineData(80.123, 80_123_400, 80_123_400)]
    [InlineData(80.123, 80_124_000, 100_000_000)]
    [InlineData(80, 80_400_000, 80_400_000)]
    [InlineData(80, 80_600_000, 100_000_000)]
    public void Replace_AFigureTheCellRounds_IsItsOwnWithinWhatTheStatementPrints(
        decimal printed,
        int stated,
        int expected
    )
    {
        _second.Value = stated;

        Read([_second], Statement(Second, printed)).Value.Should().Be(expected);
    }

    [Theory]
    [InlineData("52 Weeks Ended", 364, true)]
    [InlineData("53 Weeks Ended", 371, true)]
    [InlineData("52 Weeks Ended", 371, false)]
    public void Replace_AColumnStatedInWeeks_IsTheYearOfThatManyWeeks(
        string duration,
        int days,
        bool replaced
    )
    {
        _shown.PeriodStart = _second.PeriodStart = _shown.PeriodEnd.AddDays(1 - days);
        var statement = Statement(Second, 80m);
        statement.Payload.Columns[1].Duration = duration;

        Read([_second], statement).Value.Should().Be(replaced ? 80_000_000m : 100_000_000m);
    }

    // A business reclassified as discontinued can leave a nil line; the year keeps the revenue it had.
    [Fact]
    public void Replace_TheReportPresentsAZero_KeepsTheYear()
    {
        _second.Value = 0m;

        Read([_second], Statement(Second, 0m)).Should().BeSameAs(_shown);
    }

    // A brewer presents sales before and after excise tax: the report states today's figure too.
    [Fact]
    public void Replace_TheReportAlsoStatesTheShownFigure_KeepsTheYear()
    {
        var gross = Comparative(100m, WithTax, Second, "2025-02-20");

        Read([gross, _second], Statement(Second, 80m)).Should().BeSameAs(_shown);

        _shown.Value = gross.Value = 0m;
        Read([gross, _second], Statement(Second, 80m)).Value.Should().Be(80_000_000m);
    }

    [Fact]
    public void Replace_AFigureFiledBeforeTheShownOneOrOnAQuarterlyForm_KeepsTheYear()
    {
        _second.Form = DocumentType.TenQ;
        Read([_second], Statement(Second, 80m)).Should().BeSameAs(_shown);

        _second.Form = DocumentType.TenK;
        _shown.FiledDate = new DateOnly(2025, 3, 1);
        Read([_second], Statement(Second, 80m)).Should().BeSameAs(_shown);
    }

    // One tag's own restatements stay in the order the series reads them.
    [Fact]
    public void Replace_TheNewestReportStatesTheShownTag_KeepsTheYear()
    {
        _third.FinancialConceptId = Revenues;
        var statement = Statement(Third, 75m);
        statement.Payload.Rows[0].Concept = "Revenues";

        Read([_second, _third], Statement(Second, 80m), statement).Should().BeSameAs(_shown);
    }

    // What a reader of a past day passes: nothing filed later can state the year.
    [Theory]
    [InlineData("2024-12-31", 100)]
    [InlineData("2025-12-31", 80)]
    [InlineData("2026-12-31", 75)]
    public void Replace_OnlyWhatWasFiledByADay_StatesTheYearAsItStoodThen(string day, int millions)
    {
        var filed = new[] { _second, _third }
            .Where(f => f.FiledDate <= DateOnly.Parse(day))
            .ToList();

        Read(filed, Statement(Second, 80m), Statement(Third, 75m))
            .Value.Should()
            .Be(millions * 1_000_000m);
    }

    // The fourth quarter comes off the year as its own report filed it: 100 less 20, 25 and 30.
    [Fact]
    public void Replace_AfterTheQuartersAreWorkedOut_MovesNoQuarter()
    {
        FinancialFact[] filed =
        [
            _shown,
            Quarter(20m, SecFiscalPeriod.Q1, "2023-01-01", "2023-03-31"),
            Quarter(25m, SecFiscalPeriod.Q2, "2023-04-01", "2023-06-30"),
            Quarter(30m, SecFiscalPeriod.Q3, "2023-07-01", "2023-09-30"),
        ];
        var series = DerivedFourthQuarter.Append(filed, rejectNegative: true);
        series.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4).Value.Should().Be(25_000_000m);

        var read = Replace(series, [_second], Statement(Second, 80m));

        read.Should().HaveCount(5);
        read[0].Value.Should().Be(80_000_000m);
        read.Skip(1).Should().Equal(series.Skip(1));
    }

    [Fact]
    public void Replace_ABanksSummedTopLine_KeepsItsMeasure()
    {
        _shown.FinancialConceptId = BankTopLine.ConceptId;

        Read([_second], Statement(Second, 80m)).Should().BeSameAs(_shown);
    }

    // A filer without a separate income statement presents revenue on the comprehensive one; where it
    // has both, the first income statement decides.
    [Fact]
    public void Replace_ReadsTheFirstIncomeStatementThenTheComprehensiveOne()
    {
        var comprehensive = Statement(Second, 80m) with
        {
            Kind = ReportedStatementKind.ComprehensiveIncome,
        };
        var other = Statement(Second, 80m) with { Position = 9 };
        var face = Statement(Second, 80m);
        face.Payload.Rows.RemoveAt(0);

        Read([_second], comprehensive).Value.Should().Be(80_000_000m);
        Read([_second], comprehensive, other, face).Should().BeSameAs(_shown);
    }

    [Fact]
    public void Candidates_NoLaterReportStatesAnotherFigureUnderAnotherTag_AsksForNoStatement()
    {
        _second.Value = _shown.Value;
        _third.FinancialConceptId = Revenues;

        LaterReportRevenue.Candidates([_shown], [_shown, _second, _third]).Should().BeEmpty();
    }

    private FinancialFact Read(
        IReadOnlyList<FinancialFact> later,
        params PresentedIncomeStatement[] statements
    ) => Replace([_shown], later, statements).Single();

    private static List<FinancialFact> Replace(
        IReadOnlyList<FinancialFact> shown,
        IReadOnlyList<FinancialFact> later,
        params PresentedIncomeStatement[] statements
    ) =>
        LaterReportRevenue.Replace(
            shown,
            LaterReportRevenue.Candidates(shown, [.. shown, .. later]),
            Concepts,
            statements
        );

    private static PresentedIncomeStatement Statement(string accession, decimal prior) =>
        new(
            Issuer,
            accession,
            ReportedStatementKind.Income,
            Position: 3,
            new ReportedStatementPayload
            {
                Columns = [Column(2024), Column(2023)],
                Rows =
                [
                    Row("RevenueFromContractWithCustomerExcludingAssessedTax", 90m, prior),
                    Row("CostOfRevenue", 50m, 45m),
                ],
            }
        );

    private static ReportedStatementColumn Column(int year) =>
        new()
        {
            PeriodEnd = new DateOnly(year, 12, 31),
            Duration = "12 Months Ended",
            Currency = "USD",
            Scale = 1_000_000,
        };

    private static ReportedStatementRow Row(string concept, params decimal?[] values) =>
        new()
        {
            Taxonomy = "us-gaap",
            Concept = concept,
            Values = [.. values],
        };

    // A later report stamps its comparative into its own fiscal year.
    private static FinancialFact Comparative(
        decimal millions,
        Guid concept,
        string accession,
        string filed
    )
    {
        var fact = Year(2023, millions, concept, accession, filed);
        fact.FiscalYear = DateOnly.Parse(filed).Year - 1;
        return fact;
    }

    private static FinancialFact Year(
        int year,
        decimal millions,
        Guid concept,
        string accession,
        string filed
    ) =>
        Fact(
            millions,
            SecFiscalPeriod.FullYear,
            $"{year}-01-01",
            $"{year}-12-31",
            concept,
            accession,
            filed,
            DocumentType.TenK
        );

    private static FinancialFact Quarter(
        decimal millions,
        SecFiscalPeriod period,
        string start,
        string end
    ) =>
        Fact(millions, period, start, end, Revenues, $"q{period}", "2023-11-10", DocumentType.TenQ);

    private static FinancialFact Fact(
        decimal millions,
        SecFiscalPeriod period,
        string start,
        string end,
        Guid concept,
        string accession,
        string filed,
        DocumentType form
    ) =>
        new()
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            Value = millions * 1_000_000m,
            FiscalYear = 2023,
            FiscalPeriod = period,
            Form = form,
            FiledDate = DateOnly.Parse(filed),
            AccessionNumber = accession,
            DimensionsKey = "",
        };
}
