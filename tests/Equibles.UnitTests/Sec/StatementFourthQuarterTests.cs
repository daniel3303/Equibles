using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Cal-Maine's fiscal 2026 (June 2025 to May 2026) as an explicit Q4 statement reads it: no fourth
/// quarter is filed, so each additive line is its own concept's year less its three quarters.
/// </summary>
public class StatementFourthQuarterTests
{
    private const int Year = 2026;
    private readonly Guid _issuer = Guid.NewGuid();
    private readonly Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid> _conceptIdByKey;

    public StatementFourthQuarterTests()
    {
        _conceptIdByKey = Enum.GetValues<FinancialStatementType>()
            .SelectMany(FinancialStatementConcepts.For)
            .SelectMany(line => line.Concepts)
            .Select(c => (c.Taxonomy, c.Tag))
            .Distinct()
            .ToDictionary(key => key, _ => Guid.NewGuid());
    }

    private Guid Id(string tag) => _conceptIdByKey[(FactTaxonomy.UsGaap, tag)];

    private Guid ContractRevenue => Id("RevenueFromContractWithCustomerExcludingAssessedTax");

    private List<FinancialFact> CalmIncome() =>
        [
            Fact(
                ContractRevenue,
                "2025-06-01",
                "2025-08-30",
                922_602_000m,
                SecFiscalPeriod.Q1,
                "2025-10-01"
            ),
            Fact(
                ContractRevenue,
                "2025-06-01",
                "2025-11-29",
                1_692_100_000m,
                SecFiscalPeriod.Q2,
                "2026-01-07"
            ),
            Fact(
                ContractRevenue,
                "2025-08-31",
                "2025-11-29",
                769_498_000m,
                SecFiscalPeriod.Q2,
                "2026-01-07"
            ),
            Fact(
                ContractRevenue,
                "2025-06-01",
                "2026-02-28",
                2_359_051_000m,
                SecFiscalPeriod.Q3,
                "2026-04-01"
            ),
            Fact(
                ContractRevenue,
                "2025-11-30",
                "2026-02-28",
                666_951_000m,
                SecFiscalPeriod.Q3,
                "2026-04-01"
            ),
            Fact(
                ContractRevenue,
                "2025-06-01",
                "2026-05-30",
                2_911_632_000m,
                SecFiscalPeriod.FullYear,
                "2026-07-22"
            ),
            Fact(
                Id("Revenues"),
                "2025-06-01",
                "2026-05-30",
                2_911_632_000m,
                SecFiscalPeriod.FullYear,
                "2026-07-22"
            ),
            Fact(
                Id("NetIncomeLoss"),
                "2025-06-01",
                "2025-08-30",
                199_340_000m,
                SecFiscalPeriod.Q1,
                "2025-10-01"
            ),
            Fact(
                Id("NetIncomeLoss"),
                "2025-08-31",
                "2025-11-29",
                102_759_000m,
                SecFiscalPeriod.Q2,
                "2026-01-07"
            ),
            Fact(
                Id("NetIncomeLoss"),
                "2025-11-30",
                "2026-02-28",
                50_459_000m,
                SecFiscalPeriod.Q3,
                "2026-04-01"
            ),
            Fact(
                Id("NetIncomeLoss"),
                "2025-06-01",
                "2026-05-30",
                316_682_000m,
                SecFiscalPeriod.FullYear,
                "2026-07-22"
            ),
            Fact(
                Id("EarningsPerShareDiluted"),
                "2025-06-01",
                "2025-08-30",
                4.12m,
                SecFiscalPeriod.Q1,
                "2025-10-01",
                "USD/shares"
            ),
            Fact(
                Id("EarningsPerShareDiluted"),
                "2025-08-31",
                "2025-11-29",
                2.13m,
                SecFiscalPeriod.Q2,
                "2026-01-07",
                "USD/shares"
            ),
            Fact(
                Id("EarningsPerShareDiluted"),
                "2025-11-30",
                "2026-02-28",
                1.05m,
                SecFiscalPeriod.Q3,
                "2026-04-01",
                "USD/shares"
            ),
            Fact(
                Id("EarningsPerShareDiluted"),
                "2025-06-01",
                "2026-05-30",
                6.55m,
                SecFiscalPeriod.FullYear,
                "2026-07-22",
                "USD/shares"
            ),
        ];

    private List<FinancialFact> Read(
        List<FinancialFact> facts,
        FinancialStatementType statement = FinancialStatementType.IncomeStatement,
        List<FinancialFact> vintages = null,
        IReadOnlySet<Guid> asFirstFiled = null,
        List<FinancialFact> laterReports = null
    )
    {
        var lines = FinancialStatementConcepts.For(statement);
        var nonNegative = StatementQuarterDerivation.GetNonNegativeConceptIds(
            lines,
            _conceptIdByKey
        );
        var withQuarters = StatementQuarterDerivation.AppendDerived(facts, nonNegative).ToList();
        return StatementFourthQuarter
            .Append(
                withQuarters,
                facts,
                vintages ?? [],
                lines,
                _conceptIdByKey,
                nonNegative,
                Year,
                asFirstFiled,
                FirstFiledReleaseChecks.ToLookUp,
                laterReports
            )
            .Where(f => f.FiscalPeriod == SecFiscalPeriod.Q4)
            .ToList();
    }

    [Fact]
    public void ExplicitQ4_CalmIncome()
    {
        var fourth = Read(CalmIncome());

        var revenue = fourth
            .Should()
            .ContainSingle(f => f.FinancialConceptId == ContractRevenue)
            .Subject;
        revenue.Value.Should().Be(552_581_000m);
        revenue.PeriodStart.Should().Be(new DateOnly(2026, 3, 1));
        revenue.PeriodEnd.Should().Be(new DateOnly(2026, 5, 30));
        revenue.FiledDate.Should().Be(new DateOnly(2026, 7, 22));
        StatementQuarterDerivation.IsDerived(revenue).Should().BeTrue();
        fourth
            .Should()
            .ContainSingle(f => f.FinancialConceptId == Id("NetIncomeLoss"))
            .Which.Value.Should()
            .Be(-35_876_000m);
        fourth.Should().NotContain(f => f.FinancialConceptId == Id("EarningsPerShareDiluted"));
        fourth.Should().NotContain(f => f.FinancialConceptId == Id("Revenues"));
    }

    [Fact]
    public void ExplicitQ4_CalmCumulativeCashFlow()
    {
        var operating = Id("NetCashProvidedByUsedInOperatingActivities");
        List<FinancialFact> facts =
        [
            Fact(
                operating,
                "2025-06-01",
                "2025-08-30",
                278_604_000m,
                SecFiscalPeriod.Q1,
                "2025-10-01"
            ),
            Fact(
                operating,
                "2025-06-01",
                "2025-11-29",
                373_357_000m,
                SecFiscalPeriod.Q2,
                "2026-01-07"
            ),
            Fact(
                operating,
                "2025-06-01",
                "2026-02-28",
                476_922_000m,
                SecFiscalPeriod.Q3,
                "2026-04-01"
            ),
            Fact(
                operating,
                "2025-06-01",
                "2026-05-30",
                479_753_000m,
                SecFiscalPeriod.FullYear,
                "2026-07-22"
            ),
        ];

        var fourth = Read(facts, FinancialStatementType.CashFlow);

        fourth.Should().ContainSingle().Which.Value.Should().Be(2_831_000m);
    }

    // A discrete quarter tagged under the year's own stamp is the reported fourth quarter, and it
    // wins over a worked-out one of a tag the line prefers.
    [Fact]
    public void ExplicitQ4_ReportedUnderFYWins()
    {
        var facts = CalmIncome();
        facts.Add(
            Fact(
                ContractRevenue,
                "2026-03-01",
                "2026-05-30",
                552_000_000m,
                SecFiscalPeriod.FullYear,
                "2026-07-22"
            )
        );
        foreach (
            var revenues in facts
                .Where(f =>
                    f.FinancialConceptId == ContractRevenue
                    && f.FiscalPeriod != SecFiscalPeriod.FullYear
                )
                .ToList()
        )
        {
            var copy = revenues.Restamped(revenues.FiscalYear, revenues.FiscalPeriod);
            copy.FinancialConceptId = Id("Revenues");
            copy.AccessionNumber = "revenues";
            facts.Add(copy);
        }

        var revenue = Read(facts)
            .Where(f =>
                f.FinancialConceptId == ContractRevenue || f.FinancialConceptId == Id("Revenues")
            )
            .Should()
            .ContainSingle()
            .Subject;

        revenue.Value.Should().Be(552_000_000m);
        StatementQuarterDerivation.IsDerived(revenue).Should().BeFalse();
    }

    [Theory]
    [InlineData("eur-chain", true)]
    [InlineData("mixed-currency", false)]
    [InlineData("statement-table-quarters", false)]
    [InlineData("missing-quarter", false)]
    [InlineData("transition-stub", false)]
    [InlineData("conflicting-recast", false)]
    public void ExplicitQ4_OneBasisAndCurrency(string shape, bool derives)
    {
        var facts = CalmIncome().Where(f => f.FinancialConceptId == ContractRevenue).ToList();
        var vintages = new List<FinancialFact>();
        switch (shape)
        {
            case "eur-chain":
                facts.ForEach(f => f.Unit = "EUR");
                break;
            case "mixed-currency":
                facts
                    .Where(f => f.FiscalPeriod == SecFiscalPeriod.Q2)
                    .ToList()
                    .ForEach(f => f.Unit = "EUR");
                break;
            case "statement-table-quarters":
                foreach (
                    var quarter in facts.Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear)
                )
                {
                    quarter.Source = FinancialFactSource.ReportedStatement;
                    quarter.Form = StatementTableForms.SixK;
                }
                break;
            case "missing-quarter":
                facts.RemoveAll(f => f.FiscalPeriod == SecFiscalPeriod.Q2);
                break;
            case "transition-stub":
                // A short transition "year" has no annual span, so nothing is subtracted from it.
                facts.RemoveAll(f => f.FiscalPeriod == SecFiscalPeriod.FullYear);
                facts.Add(
                    Fact(
                        ContractRevenue,
                        "2026-03-01",
                        "2026-05-30",
                        552_581_000m,
                        SecFiscalPeriod.FullYear,
                        "2026-07-22"
                    )
                );
                facts.RemoveAll(f => f.FiscalPeriod == SecFiscalPeriod.Q3);
                break;
            case "conflicting-recast":
                // The 10-K restates fiscal 2025 and the next year's 10-Qs restate the quarters.
                vintages.Add(
                    Fact(
                        ContractRevenue,
                        "2024-06-02",
                        "2025-05-31",
                        4_260_000_000m,
                        SecFiscalPeriod.FullYear,
                        "2025-07-22",
                        fiscalYear: Year - 1
                    )
                );
                facts.Add(
                    Fact(
                        ContractRevenue,
                        "2024-06-02",
                        "2025-05-31",
                        3_900_000_000m,
                        SecFiscalPeriod.FullYear,
                        "2026-07-22"
                    )
                );
                // The next year's comparative keeps the quarter's own fiscal stamp.
                facts.Add(
                    Fact(
                        ContractRevenue,
                        "2025-06-01",
                        "2025-08-30",
                        900_000_000m,
                        SecFiscalPeriod.Q1,
                        "2026-09-30"
                    )
                );
                break;
        }

        var revenue = Read(facts, vintages: vintages)
            .Where(f => StatementQuarterDerivation.IsDerived(f));

        if (derives)
            revenue.Should().ContainSingle().Which.Value.Should().Be(552_581_000m);
        else
            revenue.Should().BeEmpty();
    }

    // The year's own 10-K states it at 1,000; its quarters (200, 250, 250) stand unchanged in their
    // 10-Qs and as comparatives in the next year's 10-Qs, all under the year's own fiscal stamp; the
    // next 10-K, presenting two years, first presents a discontinued business and states the year at
    // 900. The quarters never re-presented are on the old basis, so no fourth quarter is worked out;
    // restated within rounding, the year is the same figure and the quarter derives.
    [Theory]
    [InlineData(900, new double[0])]
    [InlineData(1_001, new[] { 301d })]
    public void ExplicitQ4_LaterAnnualReportRestatesTheYear_DerivesOnlyFromQuartersThatStandAfterIt(
        double laterYear,
        double[] expected
    )
    {
        List<FinancialFact> facts =
        [
            Fact(
                ContractRevenue,
                "2025-06-01",
                "2025-08-30",
                200m,
                SecFiscalPeriod.Q1,
                "2025-10-01"
            ),
            Fact(
                ContractRevenue,
                "2025-08-31",
                "2025-11-29",
                250m,
                SecFiscalPeriod.Q2,
                "2026-01-07"
            ),
            Fact(
                ContractRevenue,
                "2025-11-30",
                "2026-02-28",
                250m,
                SecFiscalPeriod.Q3,
                "2026-04-01"
            ),
            Fact(
                ContractRevenue,
                "2025-06-01",
                "2026-05-30",
                1_000m,
                SecFiscalPeriod.FullYear,
                "2026-07-22"
            ),
            Fact(
                ContractRevenue,
                "2025-06-01",
                "2025-08-30",
                200m,
                SecFiscalPeriod.Q1,
                "2026-09-30"
            ),
            Fact(
                ContractRevenue,
                "2025-08-31",
                "2025-11-29",
                250m,
                SecFiscalPeriod.Q2,
                "2027-01-06"
            ),
            Fact(
                ContractRevenue,
                "2025-11-30",
                "2026-02-28",
                250m,
                SecFiscalPeriod.Q3,
                "2027-03-31"
            ),
            Fact(
                ContractRevenue,
                "2025-06-01",
                "2026-05-30",
                (decimal)laterYear,
                SecFiscalPeriod.FullYear,
                "2027-07-21"
            ),
        ];

        var revenue = Read(facts).Where(StatementQuarterDerivation.IsDerived);

        revenue.Select(f => (double)f.Value).Should().Equal(expected);
    }

    // Revenue and cost of revenue are both restated by the next report without their quarters. Only the
    // line asked for is read as first filed; where the earliest report on record states the next year too,
    // it is a later one, and the line stays withheld.
    [Theory]
    [InlineData(true, false, new[] { 300d })]
    [InlineData(true, true, new double[0])]
    [InlineData(false, false, new double[0])]
    public void ExplicitQ4_ARestatedYearReadAsFirstFiled_AddsOnlyTheLineAskedFor(
        bool asked,
        bool earliestIsALaterReport,
        double[] expected
    )
    {
        const string original = "2026-07-22";
        var cost = Id("CostOfRevenue");
        var facts = new[] { ContractRevenue, cost }
            .SelectMany(concept =>
                new[]
                {
                    Fact(
                        concept,
                        "2025-06-01",
                        "2025-08-30",
                        200m,
                        SecFiscalPeriod.Q1,
                        "2025-10-01"
                    ),
                    Fact(
                        concept,
                        "2025-08-31",
                        "2025-11-29",
                        250m,
                        SecFiscalPeriod.Q2,
                        "2026-01-07"
                    ),
                    Fact(
                        concept,
                        "2025-11-30",
                        "2026-02-28",
                        250m,
                        SecFiscalPeriod.Q3,
                        "2026-04-01"
                    ),
                    Fact(
                        concept,
                        "2025-06-01",
                        "2026-05-30",
                        1_000m,
                        SecFiscalPeriod.FullYear,
                        original
                    ),
                    Fact(
                        concept,
                        "2025-06-01",
                        "2026-05-30",
                        900m,
                        SecFiscalPeriod.FullYear,
                        "2027-07-21"
                    ),
                }
            )
            .ToList();
        var next = Fact(
            ContractRevenue,
            "2026-05-31",
            "2027-05-29",
            1_100m,
            SecFiscalPeriod.FullYear,
            earliestIsALaterReport ? original : "2027-07-21",
            fiscalYear: Year + 1
        );

        var derived = Read(
                facts,
                asFirstFiled: asked ? new HashSet<Guid> { ContractRevenue } : null,
                laterReports: [next]
            )
            .Where(StatementQuarterDerivation.IsDerived)
            .ToList();

        derived.Select(f => (double)f.Value).Should().Equal(expected);
        derived
            .Should()
            .OnlyContain(f => f.AsFirstFiled && f.FinancialConceptId == ContractRevenue);
    }

    private FinancialFact Fact(
        Guid concept,
        string start,
        string end,
        decimal value,
        SecFiscalPeriod period,
        string filed,
        string unit = "USD",
        int fiscalYear = Year
    ) =>
        new()
        {
            EquityIssuerId = _issuer,
            FinancialConceptId = concept,
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            Value = value,
            FiscalYear = fiscalYear,
            FiscalPeriod = period,
            Form = period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
            FiledDate = DateOnly.Parse(filed),
            AccessionNumber = $"{filed}-{concept}",
        };
}
