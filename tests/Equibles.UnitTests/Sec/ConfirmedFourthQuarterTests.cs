using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class ConfirmedFourthQuarterTests
{
    private readonly Guid _issuer = Guid.NewGuid();
    private readonly Guid _concept = Guid.NewGuid();

    // NetIncomeLoss. The annual report recast 2023. Only the later 2024 comparatives reconcile
    // to the nine months stated in both third-quarter reports.
    private List<FinancialFact> Filings()
    {
        const string records = """
            2023-01-02 2023-12-31 -117953000 FullYear 2024-03-18 0000950170-24-032418
            2023-01-02 2023-12-31 -130543000 FullYear 2025-03-31 0000950170-25-047906
            2024-01-01 2024-03-31 -46040000 Q1 2024-05-10 0000950170-24-057463
            2024-04-01 2024-06-30 -33869000 Q2 2024-08-09 0000950170-24-094369
            2024-07-01 2024-09-29 175000 Q3 2024-12-20 0000950170-24-139032
            2024-01-01 2024-09-29 -71283000 Q3 2024-12-20 0000950170-24-139032
            2024-01-01 2024-12-29 -162968000 FullYear 2025-03-31 0000950170-25-047906
            2024-01-01 2024-03-31 -41559000 Q1 2025-05-09 0000950170-25-067502
            2024-04-01 2024-06-30 -29899000 Q2 2025-08-08 0000950170-25-105473
            2024-07-01 2024-09-29 175000 Q3 2025-11-07 0001193125-25-272387
            2024-01-01 2024-09-29 -71283000 Q3 2025-11-07 0001193125-25-272387
            """;
        return Parse(records);
    }

    private List<FinancialFact> Parse(string records, int? fiscalYear = null) =>
        records
            .Split('\n')
            .Select(line =>
            {
                var fields = line.Split(' ');
                var start = DateOnly.Parse(fields[0], CultureInfo.InvariantCulture);
                var period = Enum.Parse<SecFiscalPeriod>(fields[3]);
                return new FinancialFact
                {
                    EquityIssuerId = _issuer,
                    FinancialConceptId = _concept,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = DateOnly.Parse(fields[1], CultureInfo.InvariantCulture),
                    Value = decimal.Parse(fields[2], CultureInfo.InvariantCulture),
                    FiscalYear = fiscalYear ?? start.Year,
                    FiscalPeriod = period,
                    Form =
                        period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate = DateOnly.Parse(fields[4], CultureInfo.InvariantCulture),
                    AccessionNumber = fields[5],
                };
            })
            .ToList();

    private FinancialFact Fourth(
        List<FinancialFact> facts,
        HashSet<FinancialFact> derived,
        int year = 2024,
        ComparableRevenueTotals totals = null
    ) =>
        FlowFactRows
            .PickWithDerivedQuarters(
                facts,
                new Dictionary<Guid, int> { [_concept] = 0 },
                false,
                totals ?? ComparableRevenueTotals.None,
                facts,
                derived,
                FirstFiledReleaseChecks.NoStore,
                yearsFromReports: false
            )
            .SingleOrDefault(f => f.FiscalYear == year && f.FiscalPeriod == SecFiscalPeriod.Q4);

    [Fact]
    public void History_ComparativesConfirmNineMonths_CalculatesFourthOnlyFromConfirmation()
    {
        var facts = Filings();
        var confirmation = new DateOnly(2025, 11, 7);
        Fourth(facts.FindAll(f => f.FiledDate < confirmation), []).Should().BeNull();

        HashSet<FinancialFact> derived = [];
        var fourth = Fourth(facts, derived);

        fourth.Should().NotBeNull();
        fourth.Value.Should().Be(-91_685_000m);
        fourth.FiledDate.Should().Be(confirmation);
        fourth.WorkedOutFrom.Should().Equal(facts[6], facts[^1]);
        fourth.AsFirstFiled.Should().BeFalse();
        derived.Should().Contain(fourth);
    }

    [Fact]
    public void History_ConfirmationAfterTheLastQuarter_WaitsForTheRepeatedTotal()
    {
        var facts = Filings();
        facts[^1].FiledDate = new DateOnly(2025, 11, 12);
        facts[^1].AccessionNumber = "later-report";
        Fourth(facts[..^1], []).Should().BeNull();

        var fourth = Fourth(facts, []);
        fourth.FiledDate.Should().Be(facts[^1].FiledDate);
        fourth.WorkedOutFrom.Should().Equal(facts[6], facts[^1]);
    }

    [Fact]
    public void History_DiscreteFourthUnderAnnualStamp_KeepsItAsFiled()
    {
        var facts = Filings();
        var reported = facts[6].Restamped(2024, SecFiscalPeriod.FullYear);
        reported.PeriodStart = new DateOnly(2024, 9, 30);
        reported.Value = -90_000_000m;
        facts.Add(reported);

        HashSet<FinancialFact> derived = [];
        var fourth = Fourth(facts, derived);

        fourth.Value.Should().Be(reported.Value);
        fourth.AccessionNumber.Should().Be(reported.AccessionNumber);
        derived.Should().NotContain(fourth);
    }

    // Invented: the quarters first come to 75, and the next year's reports restate them to the filed 70.
    private List<FinancialFact> Revised(string year = "100000000", string thousands = "000") =>
        Parse(
            $"""
            2024-01-01 2024-03-31 25000{thousands} Q1 2024-05-10 first
            2024-04-01 2024-06-30 20000{thousands} Q2 2024-08-09 second
            2024-07-01 2024-09-30 30000{thousands} Q3 2024-11-08 third
            2024-01-01 2024-09-30 70000{thousands} Q3 2024-11-08 third
            2024-01-01 2024-12-31 {year} FullYear 2025-02-14 annual
            2024-01-01 2024-03-31 20000{thousands} Q1 2025-05-09 later-first
            2024-04-01 2024-06-30 20000{thousands} Q2 2025-08-08 later-second
            2024-07-01 2024-09-30 30000{thousands} Q3 2025-11-07 later-third
            2024-01-01 2024-09-30 70000{thousands} Q3 2025-11-07 later-third
            """
        );

    // A year in dollars beside quarters and nine months filed in thousands.
    [Fact]
    public void History_NineMonthsOnAnotherScale_LeavesFourthUnproved()
    {
        Fourth(Revised(), []).Value.Should().Be(30_000_000m);

        Fourth(Revised(thousands: ""), []).Should().BeNull();
    }

    // Every sum carries its component's form and accession, though no filing states the sum.
    [Fact]
    public void History_BankSums_ConfirmNoNineMonthsAndKeepTheOrdinaryFourth()
    {
        List<FinancialFact> Part(decimal share) =>
            Revised()
                .ConvertAll(f =>
                {
                    f.FinancialConceptId = Guid.NewGuid();
                    f.Value *= share;
                    return f;
                });
        var (sums, _) = BankTopLine.Fold([], Part(0.6m), Part(0.4m), new Dictionary<Guid, int>());
        sums.Should().HaveCount(9).And.OnlyContain(f => f.AccessionNumber != null);

        Fourth(sums, []).Should().BeNull();

        sums.RemoveRange(5, 4);
        sums[0].Value = 20_000_000m;
        Fourth(sums, []).Value.Should().Be(30_000_000m);
    }

    // Net interest income and noninterest income, each filed by itself. The next year's reports round the
    // first two quarters to the million and repeat both nine months.
    private (List<FinancialFact> Interest, List<FinancialFact> Other) BankLines()
    {
        string[] records =
        [
            "2025-01-01 2025-03-31 424995000 66377000 Q1 2025-05-06 0000887343-25-000166",
            "2025-01-01 2025-06-30 871441000 130839000 Q2 2025-08-06 0000887343-25-000233",
            "2025-04-01 2025-06-30 446446000 64462000 Q2 2025-08-06 0000887343-25-000233",
            "2025-01-01 2025-09-30 1376000000 208000000 Q3 2025-11-06 0000887343-25-000268",
            "2025-07-01 2025-09-30 505000000 77000000 Q3 2025-11-06 0000887343-25-000268",
            "2025-01-01 2025-12-31 2003000000 298000000 FullYear 2026-02-26 0000887343-26-000088",
            "2025-01-01 2025-03-31 425000000 66000000 Q1 2026-05-05 0000887343-26-000135",
            "2025-01-01 2025-06-30 871000000 131000000 Q2 2026-08-04 0000887343-26-000170",
            "2025-04-01 2025-06-30 446000000 65000000 Q2 2026-08-04 0000887343-26-000170",
            "2025-01-01 2025-09-30 1376000000 208000000 Q3 2026-11-05 0000887343-26-000188",
            "2025-07-01 2025-09-30 505000000 77000000 Q3 2026-11-05 0000887343-26-000188",
        ];
        return (Line(2), Line(3));

        List<FinancialFact> Line(int column)
        {
            var concept = Guid.NewGuid();
            var facts = Parse(
                string.Join(
                    '\n',
                    records
                        .Select(record => record.Split(' '))
                        .Select(f => $"{f[0]} {f[1]} {f[column]} {f[4]} {f[5]} {f[6]}")
                )
            );
            facts.ForEach(f => f.FinancialConceptId = concept);
            return facts;
        }
    }

    // Only the addition is the reader's own while each line is filed and confirmed by itself. Moving an
    // amount between the lines keeps every total and still leaves the lines unconfirmed.
    [Theory]
    [InlineData("nothing", 717_000_000)]
    [InlineData("the year's part is calculated", null)]
    [InlineData("a quarter's part is worked out", null)]
    [InlineData("a quarter's part has another tag", null)]
    [InlineData("a filing restates one part of the year alone", null)]
    [InlineData("the year moves an amount between the parts", null)]
    [InlineData("a quarter moves an amount between the parts", null)]
    [InlineData("the repeated nine months move an amount between the parts", null)]
    public void History_BankSum_ConfirmsNineMonthsOnlyThroughItsFiledParts(
        string change,
        int? expected
    )
    {
        var (interest, other) = BankLines();
        switch (change)
        {
            case "the year's part is calculated":
                other[5] = other[5].RestampedAsComputed(2025, SecFiscalPeriod.FullYear);
                break;
            case "a quarter's part is worked out":
                var stated = other[10];
                other[10] = new FinancialFact
                {
                    EquityIssuerId = stated.EquityIssuerId,
                    FinancialConceptId = stated.FinancialConceptId,
                    Unit = stated.Unit,
                    PeriodType = stated.PeriodType,
                    PeriodStart = stated.PeriodStart,
                    PeriodEnd = stated.PeriodEnd,
                    Value = stated.Value,
                    FiscalYear = stated.FiscalYear,
                    FiscalPeriod = stated.FiscalPeriod,
                    Form = stated.Form,
                    FiledDate = stated.FiledDate,
                    AccessionNumber = stated.AccessionNumber,
                    WorkedOutFrom = [other[9], other[7]],
                };
                break;
            case "a quarter's part has another tag":
                other[8].FinancialConceptId = Guid.NewGuid();
                break;
            case "a filing restates one part of the year alone":
                other.Add(Later(other[5], 299_000_000m));
                break;
            case "the year moves an amount between the parts":
                interest.Add(Later(interest[5], 2_013_000_000m));
                other.Add(Later(other[5], 288_000_000m));
                break;
            case "a quarter moves an amount between the parts":
                interest[6].Value += 1_000_000m;
                other[6].Value -= 1_000_000m;
                break;
            case "the repeated nine months move an amount between the parts":
                interest[9].Value += 1_000_000m;
                other[9].Value -= 1_000_000m;
                break;
        }

        var (sums, _) = BankTopLine.Fold([], interest, other, new Dictionary<Guid, int>());
        var fourth = Fourth(sums, [], 2025);

        (fourth?.Value).Should().Be(expected);
        if (expected != null)
        {
            fourth
                .WorkedOutFrom.Select(f => f.Value)
                .Should()
                .Equal(2_301_000_000m, 1_584_000_000m);
            fourth.FiledDate.Should().Be(new DateOnly(2026, 11, 5));
        }

        FinancialFact Later(FinancialFact fact, decimal value) =>
            new()
            {
                EquityIssuerId = fact.EquityIssuerId,
                FinancialConceptId = fact.FinancialConceptId,
                Unit = fact.Unit,
                PeriodType = fact.PeriodType,
                PeriodStart = fact.PeriodStart,
                PeriodEnd = fact.PeriodEnd,
                Value = value,
                FiscalYear = fact.FiscalYear,
                FiscalPeriod = fact.FiscalPeriod,
                Form = DocumentType.TenKa,
                FiledDate = new DateOnly(2026, 3, 20),
                AccessionNumber = "annual-amendment",
            };
    }

    // The same sums added up one period at a time know nothing of what else was filed of their lines.
    [Fact]
    public void History_BankSumsWithoutTheirLinesHistories_ConfirmNoNineMonths()
    {
        var (interest, other) = BankLines();
        var sums = interest.Zip(other, (net, rest) => BankTopLine.PickForPeriod(null, net, rest));

        Fourth([.. sums], [], 2025).Should().BeNull();
    }

    // The confirmed quarter comes from the year shown and a later filing's nine months. One first filed that happens
    // to be the same amount comes from other figures, so it neither replaces nor labels it.
    [Fact]
    public void TakesOver_AConfirmedQuarterAtTheSameFigure_Stays()
    {
        var confirmed = Fourth(Revised(), []);
        var ordinary = new FinancialFact
        {
            Unit = confirmed.Unit,
            PeriodStart = confirmed.PeriodStart,
            PeriodEnd = confirmed.PeriodEnd,
            FiscalPeriod = SecFiscalPeriod.Q4,
            Value = confirmed.Value,
        };
        var first = ordinary.MarkedAsFirstFiled();
        var checks = new FirstFiledReleaseChecks([], showsUnchecked: true);

        checks.TakesOver(first, ordinary).Should().BeTrue();
        checks.TakesOver(first, confirmed).Should().BeFalse();
        FirstFiledReleaseChecks.ToLookUp.TakesOver(first, confirmed).Should().BeTrue();
    }

    [Fact]
    public void History_DepreciationSums_ConfirmNoNineMonths()
    {
        foreach (
            var id in new[]
            {
                DepreciationTotal.ConceptId,
                DepreciationTotal.ImpairmentInclusiveSumConceptId,
            }
        )
        {
            var sums = Revised();
            sums.ForEach(f => f.FinancialConceptId = id);
            Fourth(sums, []).Should().BeNull();
        }
    }

    // The year is a proven revenue total. Its nine months may be the part another filing tagged alike.
    [Theory]
    [InlineData("no claim", 30_000_000)]
    [InlineData("every figure proven", 30_000_000)]
    [InlineData("nine months unproven", null)]
    [InlineData("claims without comparison evidence", null)]
    public void Statement_YearIsAProvenRevenueTotal_NeedsAComparableNineMonths(
        string evidence,
        int? fourth
    )
    {
        var facts = Revised();
        var figures = facts.ConvertAll(FigureOf);
        var part = Guid.NewGuid();
        var claim = new RevenueTotalClaim(
            figures[4].Filing,
            part,
            new HashSet<Guid> { part },
            _concept,
            60_000_000m,
            100_000_000m,
            RevenueIdentities.CostsAndExpenses,
            false
        );
        RevenueTotals totals = evidence switch
        {
            "no claim" => ComparableRevenueTotals.None,
            "every figure proven" => new ComparableRevenueTotals([claim], figures.ToHashSet()),
            "nine months unproven" => new ComparableRevenueTotals(
                [claim],
                new HashSet<RevenueFigure>()
            ),
            _ => new RevenueTotals([claim]),
        };

        (Statement(facts, "Revenues", [], totals)?.Value).Should().Be(fourth);
        if (totals is ComparableRevenueTotals comparable)
            (Fourth(facts, [], totals: comparable)?.Value).Should().Be(fourth);
    }

    // A later annual report can take the place of the year the quarter came from.
    [Theory]
    [InlineData(100_000_000, 5)]
    [InlineData(90_000_000, 4)]
    [InlineData(null, 3)]
    public void WithoutReplacedYears_ConfirmedQuarter_StaysOnlyBesideItsOwnYear(
        int? shown,
        int rows
    )
    {
        var facts = Revised();
        var fourth = Fourth(facts, []);
        List<FinancialFact> history = [.. facts[5..8], fourth];
        if (shown is { } value)
        {
            var year = facts[4].Restamped(2024, SecFiscalPeriod.FullYear);
            year.Value = value;
            history.Add(year);
        }

        var kept = DerivedFourthQuarter.WithoutReplacedYears(history);

        kept.Should().HaveCount(rows);
        kept.Contains(fourth).Should().Be(rows == 5);
    }

    // Quarters added up from a bank's two lines stand beside a total only as long as the total is their sum.
    [Theory]
    [InlineData(100_000_000, true)]
    [InlineData(90_000_000, false)]
    public void WithoutReplacedYears_AFourthFromABanksSums_StaysOnlyBesideItsOwnYear(
        int shown,
        bool stays
    )
    {
        var total = Revised()[4];
        FinancialFact Row(SecFiscalPeriod period, int firstMonth, int lastMonth, decimal value) =>
            new()
            {
                EquityIssuerId = total.EquityIssuerId,
                FinancialConceptId = BankTopLine.ConceptId,
                Unit = total.Unit,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(total.PeriodEnd.Year, firstMonth, 1),
                PeriodEnd = new DateOnly(total.PeriodEnd.Year, lastMonth, 1)
                    .AddMonths(1)
                    .AddDays(-1),
                Value = value,
                FiscalYear = total.FiscalYear,
                FiscalPeriod = period,
            };
        List<FinancialFact> quarters =
        [
            Row(SecFiscalPeriod.Q1, 1, 3, 25_000_000),
            Row(SecFiscalPeriod.Q2, 4, 6, 25_000_000),
            Row(SecFiscalPeriod.Q3, 7, 9, 25_000_000),
        ];
        var fourth = new FinancialFact
        {
            EquityIssuerId = total.EquityIssuerId,
            FinancialConceptId = total.FinancialConceptId,
            Unit = total.Unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(total.PeriodEnd.Year, 10, 1),
            PeriodEnd = total.PeriodEnd,
            Value = total.Value - 75_000_000,
            FiscalYear = total.FiscalYear,
            FiscalPeriod = SecFiscalPeriod.Q4,
            WorkedOutFrom = [total, .. quarters],
        };
        var year = total.Restamped(total.FiscalYear, SecFiscalPeriod.FullYear);
        year.Value = shown;

        DerivedFourthQuarter
            .WithoutReplacedYears([year, .. quarters, fourth])
            .Contains(fourth)
            .Should()
            .Be(stays);
    }

    [Theory]
    [InlineData("changed year")]
    [InlineData("conflicting total")]
    [InlineData("rounded quarters")]
    [InlineData("no original total")]
    [InlineData("late quarter")]
    [InlineData("early quarter")]
    [InlineData("same filing")]
    [InlineData("nonperiodic confirmation")]
    [InlineData("nonperiodic quarter")]
    [InlineData("different tag")]
    [InlineData("different currency")]
    [InlineData("different basis")]
    [InlineData("different issuer")]
    [InlineData("different dimensions")]
    [InlineData("different start")]
    [InlineData("per share")]
    [InlineData("derived quarter")]
    [InlineData("quarter gap")]
    [InlineData("tied comparatives")]
    [InlineData("another quarter since confirmation")]
    [InlineData("zero total")]
    [InlineData("zero remainder")]
    public void History_IncompleteOrInconsistentEvidence_LeavesFourthUnproved(string change)
    {
        var facts = Filings();
        var year = facts[6];
        var first = facts[7];
        var total = facts[^1];
        switch (change)
        {
            case "changed year":
                var original = year.Restamped(2024, SecFiscalPeriod.FullYear);
                original.FiledDate = year.FiledDate.AddDays(-1);
                original.Value++;
                facts.Add(original);
                break;
            case "conflicting total":
                facts[5].Value++;
                break;
            case "rounded quarters":
                first.Value++;
                break;
            case "no original total":
                facts.RemoveAt(5);
                break;
            case "late quarter":
                first.FiledDate = total.FiledDate.AddDays(1);
                break;
            case "early quarter":
                facts[9].FiledDate = year.FiledDate;
                break;
            case "same filing":
                total.AccessionNumber = facts[5].AccessionNumber;
                break;
            case "nonperiodic confirmation":
                total.Form = DocumentType.EightK;
                break;
            case "nonperiodic quarter":
                first.Form = DocumentType.EightK;
                break;
            case "different tag":
                total.FinancialConceptId = Guid.NewGuid();
                break;
            case "different currency":
                total.Unit = "CAD";
                break;
            case "different basis":
                total.Source = FinancialFactSource.ReportedStatement;
                break;
            case "different issuer":
                total.EquityIssuerId = Guid.NewGuid();
                break;
            case "different dimensions":
                total.DimensionsKey = "segment";
                break;
            case "different start":
                total.PeriodStart = total.PeriodStart.AddDays(1);
                break;
            case "per share":
                facts.ForEach(f => f.Unit = "USD/shares");
                break;
            case "derived quarter":
                facts[9].Form = null;
                facts[9].AccessionNumber = null;
                break;
            case "quarter gap":
                facts[8].PeriodStart = facts[8].PeriodStart.AddDays(1);
                break;
            case "tied comparatives":
            case "another quarter since confirmation":
                var other = first.Restamped(2024, SecFiscalPeriod.Q1);
                other.AccessionNumber = "another-filing";
                if (change == "another quarter since confirmation")
                    other.FiledDate = total.FiledDate.AddDays(1);
                facts.Add(other);
                break;
            case "zero total":
                first.Value -= total.Value;
                facts[5].Value = total.Value = 0m;
                break;
            case "zero remainder":
                year.Value = total.Value;
                break;
        }

        Fourth(facts, []).Should().BeNull();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(10)]
    public void History_ConflictingPeriodicFiguresOnOneDay_RejectsBothOrders(int index)
    {
        var facts = Filings();
        var row = facts[index];
        var conflict = row.Restamped(row.FiscalYear, row.FiscalPeriod);
        conflict.AccessionNumber = "another-filing";
        conflict.Value--;
        facts.Add(conflict);

        Fourth(facts, []).Should().BeNull();
        facts.Reverse();
        Fourth(facts, []).Should().BeNull();
    }

    private FinancialFact Statement(List<FinancialFact> facts, string tag = "SalesRevenueNet") =>
        Statement(facts, tag, []);

    private FinancialFact Statement(
        List<FinancialFact> facts,
        string tag,
        List<FinancialFact> laterVersions,
        RevenueTotals totals = null,
        FirstFiledReleaseChecks firstFiled = null
    )
    {
        var lines = FinancialStatementConcepts.For(FinancialStatementType.IncomeStatement);
        var ids = new Dictionary<(FactTaxonomy, string), Guid>
        {
            [(FactTaxonomy.UsGaap, tag)] = _concept,
        };
        return StatementFourthQuarter
            .Append(
                facts,
                facts,
                [],
                lines,
                ids,
                new HashSet<Guid> { _concept },
                facts[0].FiscalYear,
                asFirstFiledConceptIds: firstFiled == null ? null : new HashSet<Guid> { _concept },
                firstFiled: firstFiled,
                revenueTotals: totals,
                laterVersions: laterVersions
            )
            .SingleOrDefault(f => f.FiscalPeriod == SecFiscalPeriod.Q4);
    }

    // SalesRevenueNet, year ending June 2012. The two reported quarters add to 28,749,000
    // while three filings put the half at 28,661,000.
    private List<FinancialFact> Sales() =>
        Parse(
            """
            2011-07-01 2011-09-30 14727000 Q1 2011-11-14 0001144204-11-063719
            2011-10-01 2011-12-31 14022000 Q2 2012-02-09 0001144204-12-006886
            2011-07-01 2011-12-31 28661000 Q2 2012-02-09 0001144204-12-006886
            2011-07-01 2011-12-31 28661000 Q2 2012-05-10 0001144204-12-027467
            2011-07-01 2012-06-30 56999000 FullYear 2012-09-20 0001144204-12-052239
            2011-07-01 2011-12-31 28661000 Q2 2013-02-13 0001144204-13-008072
            2012-01-01 2012-03-31 13803000 Q3 2013-05-10 0001144204-13-027781
            2011-07-01 2012-03-31 42464000 Q3 2013-05-10 0001144204-13-027781
            2011-07-01 2012-06-30 56999000 FullYear 2013-09-18 0001144204-13-051363
            """,
            2012
        );

    [Fact]
    public void History_ComparativesConfirmNineMonths_OnlyTheStandaloneStatementMayDepartFromShownRows()
    {
        var facts = Sales();
        Statement(facts[..^3]).Should().BeNull();
        Statement(facts[..^1]).Value.Should().Be(14_447_000m);

        var fourth = Statement(facts);
        fourth.Value.Should().Be(14_535_000m);
        fourth.WorkedOutFrom.Should().Equal(facts[^1], facts[^2]);
        fourth.FiledDate.Should().Be(new DateOnly(2013, 9, 18));
        Fourth(facts, [], 2012).Value.Should().Be(14_447_000m);
        // Asking for quarters as first filed changes none of it.
        var checks = new FirstFiledReleaseChecks([], showsUnchecked: true);
        var asked = Statement(facts, "SalesRevenueNet", [], firstFiled: checks);
        (asked.Value, asked.FiledDate, asked.AsFirstFiled)
            .Should()
            .Be((fourth.Value, fourth.FiledDate, false));
        asked.WorkedOutFrom.Should().Equal(fourth.WorkedOutFrom);
    }

    // A later report refiled the first quarter with its costs below zero, so nothing in it proves its
    // revenue beside the year's proven total. The result is made of the year and the nine months alone.
    [Theory]
    [InlineData("nine months proven", 14_535_000)]
    [InlineData("nine months unproven", null)]
    [InlineData("claims without comparison evidence", 14_447_000)]
    public void Statement_AQuarterIsUnproven_StillSubtractsAComparableNineMonths(
        string evidence,
        int? fourth
    )
    {
        var facts = Sales();
        var first = facts[0].Restamped(2012, SecFiscalPeriod.Q1);
        first.FiledDate = new DateOnly(2012, 11, 9);
        first.AccessionNumber = "0001144204-12-060878";
        facts.Insert(5, first);
        var year = FigureOf(facts[^1]);
        var part = Guid.NewGuid();
        var claim = new RevenueTotalClaim(
            year.Filing,
            part,
            new HashSet<Guid> { part },
            _concept,
            56_000_000m,
            56_999_000m,
            RevenueIdentities.CostsAndExpenses,
            false
        );
        RevenueTotals totals = evidence switch
        {
            "nine months proven" => new ComparableRevenueTotals(
                [claim],
                new HashSet<RevenueFigure> { FigureOf(facts[^2]) }
            ),
            "nine months unproven" => new ComparableRevenueTotals(
                [claim],
                new HashSet<RevenueFigure>()
            ),
            _ => new RevenueTotals([claim]),
        };

        var result = Statement(facts, "SalesRevenueNet", [], totals);

        (result?.Value).Should().Be(fourth);
        if (evidence == "nine months proven")
            result.WorkedOutFrom.Should().Equal(facts[^1], facts[^2]);
    }

    private RevenueFigure FigureOf(FinancialFact fact)
    {
        RevenueFiling.TryOf(fact, out var filing).Should().BeTrue();
        return new RevenueFigure(filing, _concept);
    }

    // A corrected total is read twice: its own row and a copy in the place of the tag it corrects.
    [Fact]
    public void HistoryAndStatement_CorrectedTotalIsReadTwice_CountsItOnce()
    {
        var part = Guid.NewGuid();
        var revised = Revised();
        revised.AddRange([
            revised[4].InPlaceOf(part, 2024, SecFiscalPeriod.FullYear),
            revised[8].InPlaceOf(part, 2024, SecFiscalPeriod.Q3),
        ]);
        var sales = Sales();
        sales.AddRange([
            sales[8].InPlaceOf(part, 2012, SecFiscalPeriod.FullYear),
            sales[7].InPlaceOf(part, 2012, SecFiscalPeriod.Q3),
        ]);

        Fourth(revised, []).Value.Should().Be(30_000_000m);
        Statement(sales).Value.Should().Be(14_535_000m);

        // The same filing at another figure still contradicts itself.
        revised[^1].Value++;
        Fourth(revised, []).Should().BeNull();
    }

    // OperatingIncomeLoss, year ending January 2016. The next annual reports put the year at
    // 737,000,000 and 525,000,000, under their own fiscal stamps.
    [Theory]
    [InlineData(736_000_000, 130_000_000)]
    [InlineData(737_000_000, null)]
    [InlineData(525_000_000, null)]
    [InlineData(null, null)]
    public void Statement_LaterReportOfTheYear_MustRepeatItsFigure(int? later, int? fourth)
    {
        var facts = Parse(
            """
            2015-02-02 2015-05-03 167000000 Q1 2015-06-09 0001104659-15-044063
            2015-05-04 2015-08-02 222000000 Q2 2015-09-09 0001104659-15-064137
            2015-08-03 2015-11-01 229000000 Q3 2015-12-08 0001104659-15-083402
            2015-02-02 2015-11-01 606000000 Q3 2015-12-08 0001104659-15-083402
            2015-02-02 2016-01-31 736000000 FullYear 2016-03-18 0001047469-16-011316
            2015-02-02 2015-05-03 156000000 Q1 2016-06-07 0001104659-16-125717
            2015-05-04 2015-08-02 223000000 Q2 2016-09-07 0001104659-16-143288
            2015-08-03 2015-11-01 227000000 Q3 2016-12-06 0001104659-16-160692
            2015-02-02 2015-11-01 606000000 Q3 2016-12-06 0001104659-16-160692
            """,
            2016
        );
        List<FinancialFact> reports = null;
        if (later is { } value)
        {
            var report = facts[4].Restamped(2017, SecFiscalPeriod.FullYear);
            report.Value = value;
            report.FiledDate = new DateOnly(2017, 3, 14);
            report.AccessionNumber = "0001047469-17-001542";
            reports = [report];
        }

        Statement(facts, "OperatingIncomeLoss", reports)?.Value.Should().Be(fourth);
        (Statement(facts, "OperatingIncomeLoss", reports) == null).Should().Be(fourth == null);
    }

    [Fact]
    public void Statement_LaterReportChangesTheNineMonths_KeepsTheDiscreteSum()
    {
        var facts = Sales();
        var report = facts[^2].Restamped(2013, SecFiscalPeriod.Q3);
        report.Value++;

        Statement(facts, "SalesRevenueNet", [report]).Value.Should().Be(14_447_000m);
        Statement(facts, "SalesRevenueNet", null).Value.Should().Be(14_447_000m);
    }

    [Fact]
    public void Statement_RevisedThirdQuarter_UsesTheMatchingNineMonthsFromThatFiling()
    {
        var facts = Parse(
            """
            2016-01-01 2016-03-31 3356972 Q1 2016-05-16 0001354488-16-007443
            2016-01-01 2016-06-30 6319929 Q2 2016-08-15 0001654954-16-001544
            2016-04-01 2016-06-30 3014394 Q2 2016-08-15 0001654954-16-001544
            2016-07-01 2016-09-30 2843142 Q3 2016-11-14 0001654954-16-003863
            2016-01-01 2016-09-30 9166628 Q3 2016-11-14 0001654954-16-003863
            2016-01-01 2016-12-31 11890135 FullYear 2017-03-31 0001654954-17-002854
            2016-01-01 2016-03-31 3322203 Q1 2017-05-15 0001654954-17-004639
            2016-01-01 2016-06-30 6319929 Q2 2017-08-14 0001654954-17-007405
            2016-04-01 2016-06-30 3014394 Q2 2017-08-14 0001654954-17-007405
            2016-07-01 2016-09-30 2846699 Q3 2017-11-14 0001654954-17-010507
            2016-01-01 2016-09-30 9166628 Q3 2017-11-14 0001654954-17-010507
            2016-01-01 2016-12-31 11890135 FullYear 2018-04-02 0001654954-18-003447
            """
        );

        var fourth = Statement(facts, "Revenues");
        fourth.Value.Should().Be(2_723_507m);
        fourth.WorkedOutFrom.Should().Equal(facts[^1], facts[^2]);
    }

    [Fact]
    public void Statement_RepeatOfTheHalfComesAfterTheYear_WaitsForTheLaterReport()
    {
        var facts = Parse(
            """
            2015-01-01 2015-03-31 429813 Q1 2016-08-26 0001019687-16-007366
            2015-01-01 2015-06-30 758504 Q2 2016-09-08 0001683168-16-000039
            2015-04-01 2015-06-30 329536 Q2 2016-09-08 0001683168-16-000039
            2015-07-01 2015-09-30 315171 Q3 2016-09-12 0001683168-16-000067
            2015-01-01 2015-09-30 1073675 Q3 2016-09-12 0001683168-16-000067
            2015-01-01 2015-12-31 1389601 FullYear 2016-10-31 0001683168-16-000415
            2015-01-01 2015-06-30 758504 Q2 2016-12-08 0001683168-16-000879
            2015-07-01 2015-09-30 315171 Q3 2016-12-20 0001683168-16-000994
            2015-01-01 2015-09-30 1073675 Q3 2016-12-20 0001683168-16-000994
            2015-01-01 2015-12-31 1389601 FullYear 2017-04-17 0001683168-17-000954
            """
        );

        Statement(facts[..6], "Revenues").Value.Should().Be(315_081m);
        Statement(facts, "Revenues").Value.Should().Be(315_926m);
    }

    // The first two quarters miss the half by one printed thousand. A third quarter and nine months
    // stated to the dollar say nothing about how far those three were rounded.
    [Fact]
    public void Statement_ThirdQuarterStatedMorePrecisely_KeepsTheRoundingOfTheHalf()
    {
        var facts = Sales();
        foreach (var half in new[] { facts[2], facts[3], facts[5] })
            half.Value = 28_748_000m;
        facts[^3].Value = 13_803_123m;
        facts[^2].Value = 42_551_123m;

        Statement(facts).Value.Should().Be(14_446_877m);
    }

    [Theory]
    [InlineData("one half")]
    [InlineData("conflicting half")]
    [InlineData("another accession")]
    [InlineData("another unit")]
    [InlineData("another basis")]
    [InlineData("another tag")]
    [InlineData("different total")]
    [InlineData("late half")]
    [InlineData("zero third")]
    [InlineData("rounded half")]
    public void Statement_WithoutIndependentConfirmation_KeepsTheDiscreteSum(string change)
    {
        var facts = Sales();
        var total = facts[^2];
        switch (change)
        {
            case "one half":
                facts.RemoveAt(5);
                facts.RemoveAt(3);
                break;
            case "conflicting half":
                facts[2].Value++;
                break;
            case "another accession":
                total.AccessionNumber = "another-filing";
                break;
            case "another unit":
                total.Unit = "CAD";
                break;
            case "another basis":
                total.Source = FinancialFactSource.ReportedStatement;
                break;
            case "another tag":
                total.FinancialConceptId = Guid.NewGuid();
                break;
            case "different total":
                total.Value++;
                break;
            case "late half":
                facts[5].FiledDate = total.FiledDate.AddDays(1);
                break;
            case "zero third":
                facts[^3].Value = 0m;
                total.Value = facts[2].Value;
                break;
            case "rounded half":
                foreach (var half in new[] { facts[2], facts[3], facts[5] })
                    half.Value = 28_748_000m;
                total.Value = 42_551_000m;
                break;
        }
        Statement(facts).Value.Should().Be(change == "zero third" ? 28_250_000m : 14_447_000m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Series_AFirstFiledCandidateCannotEvictTheEligibleOrdinaryQuarter(
        bool comparativeOnly
    )
    {
        // The recorded Xponential amounts from the same-figure release case. One tag holds
        // throughout, while the other moves and moves back. The newer Q3 repeats the same value.
        const string quarters = """
            2023-01-01 2023-03-31 76155000 Q1 2023-05-05 q1
            2023-04-01 2023-06-30 76155000 Q2 2023-08-04 q2
            2023-07-01 2023-09-30 76155000 Q3 2023-11-03 q3
            """;
        const string original = "2023-01-01 2023-12-31 318660000 FullYear 2024-03-04 annual";
        const string current = "2023-01-01 2023-12-31 318660000 FullYear 2026-03-13 current";
        var stable = Guid.NewGuid();
        var facts = Parse(quarters + "\n" + original + "\n" + current);
        foreach (var fact in facts)
            fact.FinancialConceptId = stable;
        facts.AddRange(Parse(quarters + "\n" + original + "\n" + current));
        facts.AddRange(Parse("2023-01-01 2023-12-31 317660000 FullYear 2025-03-14 revised"));
        facts.AddRange(
            Parse("2023-07-01 2023-09-30 76155000 Q3 2024-02-01 repeat", fiscalYear: 2024)
        );

        if (comparativeOnly)
        {
            // The common filing shows a later year in another currency. It establishes that the USD
            // year is a comparative without making that later amount a USD first-filed witness.
            var otherCurrency = Parse(
                """
                2023-02-01 2024-01-31 440000000 FullYear 2024-03-04 annual
                2024-01-01 2024-12-31 440000000 FullYear 2025-03-14 revised
                2025-01-01 2025-12-31 440000000 FullYear 2026-03-13 current
                """
            );
            foreach (var fact in otherCurrency)
            {
                fact.FiscalYear = fact.PeriodEnd.Year;
                fact.Unit = "EUR";
            }
            facts.AddRange(otherCurrency);
        }

        var priority = new Dictionary<Guid, int> { [_concept] = 0, [stable] = 1 };
        var checks = new FirstFiledReleaseChecks([
            new ReleaseStatedRevenue
            {
                EquityIssuerId = _issuer,
                PeriodEnd = new DateOnly(2023, 12, 31),
                Unit = "USD",
                Year = 318_660_000m,
                Quarter = 90_195_000m,
            },
        ]);
        List<FinancialFact> Read(bool fromReports, FirstFiledReleaseChecks firstFiled) =>
            FlowFactRows.PickWithDerivedQuarters(
                facts,
                priority,
                true,
                ComparableRevenueTotals.None,
                facts,
                new(ReferenceEqualityComparer.Instance),
                firstFiled,
                yearsFromReports: fromReports
            );
        static FinancialFact Fourth(List<FinancialFact> rows) =>
            rows
                .Should()
                .ContainSingle(row =>
                    row.FiscalYear == 2023 && row.FiscalPeriod == SecFiscalPeriod.Q4
                )
                .Which;

        var baseline = Fourth(Read(true, null));
        baseline.Value.Should().Be(90_195_000m);
        baseline.WorkedOutFrom[^1].FiscalYear.Should().Be(2023);
        baseline.AsFirstFiled.Should().BeFalse();
        var unflagged = Fourth(Read(false, checks));
        unflagged.Value.Should().Be(baseline.Value);
        unflagged.AsFirstFiled.Should().BeTrue();
        unflagged.WorkedOutFrom[^1].FiscalYear.Should().Be(2024);
        unflagged.WorkedOutFrom[^1].AccessionNumber.Should().Be("repeat");
        var flagged = Fourth(Read(true, checks));
        flagged.Value.Should().Be(baseline.Value);
        flagged.AsFirstFiled.Should().Be(!comparativeOnly);
    }

    [Fact]
    public void Statement_NineMonthsCopiesTheHalf_KeepsTheReportedThirdQuarter()
    {
        var facts = Parse(
            """
            2025-01-01 2025-03-31 1587144 Q1 2025-05-15 0001520138-25-000156
            2025-04-01 2025-06-30 2490036 Q2 2025-08-15 0001520138-25-000260
            2025-01-01 2025-06-30 4077180 Q2 2025-08-15 0001520138-25-000260
            2025-07-01 2025-09-30 491338 Q3 2025-11-14 0001520138-25-000360
            2025-01-01 2025-09-30 4077180 Q3 2025-11-14 0001520138-25-000360
            2025-01-01 2025-12-31 6122633 FullYear 2026-03-31 0001520138-26-000093
            """
        );

        Statement(facts, "RevenueFromContractWithCustomerIncludingAssessedTax")
            .Value.Should()
            .Be(1_554_115m);
    }
}
