using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class DerivedFourthQuarterTests
{
    private readonly Guid _stockId = Guid.NewGuid();
    private readonly Guid _conceptId = Guid.NewGuid();

    // A year of 120 with first three quarters of 30, 25 and 30 shows a fourth of 35, dated from the
    // day after the third quarter to the year end and filed with the latest of its inputs.
    [Fact]
    public void Append_YearAndItsFirstThreeQuarters_AddsTheFourthAsTheRemainder()
    {
        var rows = Calendar(120m);

        var fourth = DerivedFourthQuarter.Append(rows, rejectNegative: false).Except(rows).Single();

        fourth.Value.Should().Be(35m);
        fourth.FiscalPeriod.Should().Be(SecFiscalPeriod.Q4);
        fourth.FiscalYear.Should().Be(2025);
        fourth.PeriodStart.Should().Be(new DateOnly(2025, 10, 1));
        fourth.PeriodEnd.Should().Be(new DateOnly(2025, 12, 31));
        fourth.FiledDate.Should().Be(new DateOnly(2026, 2, 20));
        fourth.Form.Should().BeNull();
    }

    // After a tag switch the year shows under the new tag and its quarters only under the old one,
    // which states the same year; another tag's quarters that state no year add nothing.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void Append_QuartersUnderAnotherTag_AddTheFourthOnlyWhenTheirTagStatesTheYear(
        bool oldTagStatesTheYear,
        int added
    )
    {
        var rows = Calendar(120m);
        var oldTag = Guid.NewGuid();
        foreach (var quarter in rows.Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear))
            quarter.FinancialConceptId = oldTag;
        var stated = rows.ToList();
        if (oldTagStatesTheYear)
        {
            var oldYear = Fact("2025-01-01", "2025-12-31", 120m, SecFiscalPeriod.FullYear, "USD");
            oldYear.FinancialConceptId = oldTag;
            stated.Add(oldYear);
        }

        DerivedFourthQuarter
            .Append(rows, rejectNegative: false, stated)
            .Should()
            .HaveCount(rows.Count + added);
    }

    [Theory]
    [InlineData("reported-fourth")]
    [InlineData("statement-table-quarters")]
    [InlineData("reported-fourth-other-tag")]
    [InlineData("missing-second")]
    [InlineData("other-unit")]
    [InlineData("other-concept")]
    [InlineData("negative")]
    public void Append_WithoutExactlyTheThreeQuartersOrBesideAReportedFourth_AddsNothing(
        string shape
    )
    {
        var rows = Calendar(shape == "negative" ? 50m : 120m);
        switch (shape)
        {
            case "reported-fourth":
                rows.Add(Fact("2025-10-01", "2025-12-31", 35m, SecFiscalPeriod.Q4, "USD"));
                break;
            case "reported-fourth-other-tag":
                var fourth = Fact("2025-10-01", "2025-12-31", 35m, SecFiscalPeriod.Q4, "USD");
                fourth.FinancialConceptId = Guid.NewGuid();
                rows.Add(fourth);
                break;
            case "missing-second":
                rows.RemoveAll(f => f.FiscalPeriod == SecFiscalPeriod.Q2);
                break;
            case "statement-table-quarters":
                foreach (var quarter in rows.Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear))
                {
                    quarter.Source = FinancialFactSource.ReportedStatement;
                    quarter.Form = StatementTableForms.SixK;
                }
                break;
            case "other-unit":
                rows.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q3).Unit = "EUR";
                break;
            case "other-concept":
                rows.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q2).FinancialConceptId =
                    Guid.NewGuid();
                break;
        }

        DerivedFourthQuarter
            .Append(rows, rejectNegative: shape == "negative")
            .Should()
            .HaveCount(rows.Count);
    }

    // Cal-Maine's fiscal 2026 (June 2025 to May 2026): the series shows Q1 and the year under
    // Revenues (the Q1 row from the next year's 10-Q comparative) and Q2 and Q3 under the contract
    // tag, which states all four exactly as shown.
    private readonly Guid _revenues = Guid.NewGuid();
    private readonly Guid _contractRevenue = Guid.NewGuid();

    private List<FinancialFact> CalmStated() =>
        [
            Calm(
                _contractRevenue,
                "2025-06-01",
                "2025-08-30",
                922_602_000m,
                SecFiscalPeriod.Q1,
                "2025-10-01"
            ),
            Calm(
                _contractRevenue,
                "2025-06-01",
                "2025-08-30",
                922_602_000m,
                SecFiscalPeriod.Q1,
                "2026-09-30"
            ),
            Calm(
                _contractRevenue,
                "2025-06-01",
                "2025-11-29",
                1_692_100_000m,
                SecFiscalPeriod.Q2,
                "2026-01-07"
            ),
            Calm(
                _contractRevenue,
                "2025-08-31",
                "2025-11-29",
                769_498_000m,
                SecFiscalPeriod.Q2,
                "2026-01-07"
            ),
            Calm(
                _contractRevenue,
                "2025-06-01",
                "2026-02-28",
                2_359_051_000m,
                SecFiscalPeriod.Q3,
                "2026-04-01"
            ),
            Calm(
                _contractRevenue,
                "2025-11-30",
                "2026-02-28",
                666_951_000m,
                SecFiscalPeriod.Q3,
                "2026-04-01"
            ),
            Calm(
                _contractRevenue,
                "2025-06-01",
                "2026-05-30",
                2_911_632_000m,
                SecFiscalPeriod.FullYear,
                "2026-07-22"
            ),
            Calm(
                _revenues,
                "2025-06-01",
                "2025-08-30",
                922_602_000m,
                SecFiscalPeriod.Q1,
                "2026-09-30"
            ),
            Calm(
                _revenues,
                "2025-06-01",
                "2026-05-30",
                2_911_632_000m,
                SecFiscalPeriod.FullYear,
                "2026-07-22"
            ),
        ];

    // The rows the series shows: the primary tag where it states the period, else the contract tag.
    private List<FinancialFact> CalmShown(List<FinancialFact> stated) =>
        [
            stated.Single(f =>
                f.FinancialConceptId == _revenues && f.FiscalPeriod == SecFiscalPeriod.Q1
            ),
            stated.Single(f => f.PeriodStart == new DateOnly(2025, 8, 31)),
            stated.Single(f => f.PeriodStart == new DateOnly(2025, 11, 30)),
            stated.Single(f =>
                f.FinancialConceptId == _revenues && f.FiscalPeriod == SecFiscalPeriod.FullYear
            ),
        ];

    [Fact]
    public void MixedTags_OneConceptSupportsAllShownPeriods()
    {
        var stated = CalmStated();
        var shown = CalmShown(stated);

        var fourth = DerivedFourthQuarter
            .Append(shown, rejectNegative: true, stated)
            .Except(shown)
            .Should()
            .ContainSingle()
            .Subject;

        fourth.Value.Should().Be(552_581_000m);
        fourth.PeriodStart.Should().Be(new DateOnly(2026, 3, 1));
        fourth.PeriodEnd.Should().Be(new DateOnly(2026, 5, 30));
        fourth.FiscalPeriod.Should().Be(SecFiscalPeriod.Q4);
        fourth.FiledDate.Should().Be(new DateOnly(2026, 9, 30));
        StatementQuarterDerivation.IsDerived(fourth).Should().BeTrue();
    }

    // A slice tag's quarters beside a total tag's year: neither tag states all four as shown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedTags_TotalAndSliceDoNotMix(bool sliceStatesItsOwnYear)
    {
        var slice = Guid.NewGuid();
        var stated = Calendar(120m);
        var shown = new List<FinancialFact>
        {
            Tagged(slice, "2025-01-01", "2025-03-31", 20m, SecFiscalPeriod.Q1),
            Tagged(slice, "2025-04-01", "2025-06-30", 15m, SecFiscalPeriod.Q2),
            Tagged(slice, "2025-07-01", "2025-09-30", 20m, SecFiscalPeriod.Q3),
            stated.Single(f => f.FiscalPeriod == SecFiscalPeriod.FullYear),
        };
        stated.AddRange(shown.Take(3));
        if (sliceStatesItsOwnYear)
            stated.Add(Tagged(slice, "2025-01-01", "2025-12-31", 70m, SecFiscalPeriod.FullYear));

        DerivedFourthQuarter.Append(shown, rejectNegative: false, stated).Should().HaveCount(4);
    }

    // The contract tag restated its second quarter before the 10-K: the version standing when the
    // year was filed no longer matches the shown row, though an older version does.
    [Fact]
    public void MixedTags_SupersededMatchingVersionCannotProveQuarter()
    {
        var stated = CalmStated();
        var shown = CalmShown(stated);
        stated.Add(
            Calm(
                _contractRevenue,
                "2025-08-31",
                "2025-11-29",
                770_000_000m,
                SecFiscalPeriod.Q2,
                "2026-06-01"
            )
        );

        DerivedFourthQuarter.Append(shown, rejectNegative: true, stated).Should().HaveCount(4);
    }

    [Theory]
    [InlineData("span")]
    [InlineData("currency")]
    [InlineData("dimension")]
    [InlineData("basis")]
    public void MixedTags_RejectsDifferentSpanCurrencyDimensionOrBasis(string difference)
    {
        var stated = CalmStated();
        var shown = CalmShown(stated);
        var contractYear = stated.Single(f =>
            f.FinancialConceptId == _contractRevenue && f.FiscalPeriod == SecFiscalPeriod.FullYear
        );
        switch (difference)
        {
            case "span":
                contractYear.PeriodStart = new DateOnly(2025, 6, 2);
                break;
            case "currency":
                contractYear.Unit = "EUR";
                break;
            case "dimension":
                contractYear.DimensionsKey = "segment";
                break;
            case "basis":
                contractYear.Source = FinancialFactSource.ReportedStatement;
                break;
        }

        DerivedFourthQuarter.Append(shown, rejectNegative: true, stated).Should().HaveCount(4);
    }

    [Fact]
    public void MixedTags_PreservesReportedFourthAndOriginalReads()
    {
        var stated = CalmStated();
        var shown = CalmShown(stated);
        var reported = Calm(
            _revenues,
            "2026-03-01",
            "2026-05-30",
            552_000_000m,
            SecFiscalPeriod.Q4,
            "2026-07-22"
        );
        shown.Add(reported);

        var rows = DerivedFourthQuarter.Append(shown, rejectNegative: true, stated);

        rows.Should().HaveCount(5);
        rows.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4).Should().BeSameAs(reported);
    }

    // PROG Holdings' fiscal 2025 10-K restates 2024 revenue (2,463.496M to 2,399.081M); its quarters
    // as filed (684.088M, 604.663M, 595.108M) stand beside the year only where a later filing states
    // them alike. Values in millions.
    [Theory]
    [InlineData(668.428, 588.503, 577.706, false)]
    [InlineData(684.088, 604.663, 595.108, true)]
    public void RecastYear_RequiresCompatibleInnerPeriods(
        double q1Later,
        double q2Later,
        double q3Later,
        bool derives
    )
    {
        List<FinancialFact> shown =
        [
            Filed("2025-01-01", "2025-03-31", 684.088m, SecFiscalPeriod.Q1, "2025-04-23"),
            Filed("2025-04-01", "2025-06-30", 604.663m, SecFiscalPeriod.Q2, "2025-07-23"),
            Filed("2025-07-01", "2025-09-30", 595.108m, SecFiscalPeriod.Q3, "2025-10-22"),
            Filed("2025-01-01", "2025-12-31", 2_409.223m, SecFiscalPeriod.FullYear, "2026-02-18"),
        ];
        List<FinancialFact> stated =
        [
            .. shown,
            Filed("2024-01-01", "2024-12-31", 2_463.496m, SecFiscalPeriod.FullYear, "2025-02-19"),
            Filed("2024-01-01", "2024-12-31", 2_399.081m, SecFiscalPeriod.FullYear, "2026-02-18"),
            Filed("2025-01-01", "2025-03-31", (decimal)q1Later, SecFiscalPeriod.Q1, "2026-04-29"),
            Filed("2025-04-01", "2025-06-30", (decimal)q2Later, SecFiscalPeriod.Q2, "2026-07-30"),
            Filed("2025-07-01", "2025-09-30", (decimal)q3Later, SecFiscalPeriod.Q3, "2026-10-28"),
        ];

        var added = DerivedFourthQuarter.Append(shown, rejectNegative: true, stated).Except(shown);

        decimal[] expected = derives ? [525.364m] : [];
        added.Select(f => f.Value).Should().Equal(expected);
    }

    // The 2024 10-K (filed 2025-03) states the year at 1,000; its quarters (200, 250, 250) stand
    // unchanged in their own 10-Qs and as comparatives in the next year's 10-Qs; the 2025 10-K (filed
    // 2026-03, two years presented, so no restated 2023) first presents a discontinued business and
    // states 2024 at 900. Against the recast year the quarters as filed are on the old basis: the
    // true fourth quarter is 300 as filed, or unknown on the recast basis, never 900 - 700.
    // Restated within rounding the year is the same figure; shown as first filed, it is decomposed
    // against its quarters as filed whatever a later report says.
    [Theory]
    [InlineData(900, true, new double[0])]
    [InlineData(1_001, true, new[] { 301d })]
    [InlineData(900, false, new[] { 300d })]
    public void RecastYear_LaterAnnualReportRestatesTheYearItself_RequiresQuartersThatStandAfterIt(
        double laterYear,
        bool showsLaterYear,
        double[] expected
    )
    {
        List<FinancialFact> stated =
        [
            Filed("2024-01-01", "2024-03-31", 200m, SecFiscalPeriod.Q1, "2024-05-08"),
            Filed("2024-04-01", "2024-06-30", 250m, SecFiscalPeriod.Q2, "2024-08-07"),
            Filed("2024-07-01", "2024-09-30", 250m, SecFiscalPeriod.Q3, "2024-11-06"),
            Filed("2024-01-01", "2024-12-31", 1_000m, SecFiscalPeriod.FullYear, "2025-03-05"),
            Filed("2024-01-01", "2024-03-31", 200m, SecFiscalPeriod.Q1, "2025-05-07"),
            Filed("2024-04-01", "2024-06-30", 250m, SecFiscalPeriod.Q2, "2025-08-06"),
            Filed("2024-07-01", "2024-09-30", 250m, SecFiscalPeriod.Q3, "2025-11-05"),
            Filed(
                "2024-01-01",
                "2024-12-31",
                (decimal)laterYear,
                SecFiscalPeriod.FullYear,
                "2026-03-04"
            ),
        ];
        stated.ForEach(f => f.FiscalYear = 2024);
        var years = stated.Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear).ToList();
        List<FinancialFact> shown =
        [
            .. stated.Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear).TakeLast(3),
            showsLaterYear ? years[1] : years[0],
        ];

        var added = DerivedFourthQuarter.Append(shown, rejectNegative: true, stated).Except(shown);

        added.Select(f => (double)f.Value).Should().Equal(expected);
    }

    private FinancialFact Filed(
        string start,
        string end,
        decimal value,
        SecFiscalPeriod period,
        string filed
    )
    {
        var fact = Fact(start, end, value, period, "USD");
        fact.FiledDate = DateOnly.Parse(filed);
        fact.AccessionNumber = filed;
        return fact;
    }

    private FinancialFact Tagged(
        Guid concept,
        string start,
        string end,
        decimal value,
        SecFiscalPeriod period
    )
    {
        var fact = Fact(start, end, value, period, "USD");
        fact.FinancialConceptId = concept;
        return fact;
    }

    private FinancialFact Calm(
        Guid concept,
        string start,
        string end,
        decimal value,
        SecFiscalPeriod period,
        string filed
    )
    {
        var fact = Fact(start, end, value, period, "USD");
        fact.FinancialConceptId = concept;
        fact.FiscalYear = 2026;
        fact.FiledDate = DateOnly.Parse(filed);
        fact.Form = period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ;
        fact.AccessionNumber = $"{filed}-{concept}";
        return fact;
    }

    private List<FinancialFact> Calendar(decimal year) =>
        [
            Fact("2025-01-01", "2025-03-31", 30m, SecFiscalPeriod.Q1, "USD"),
            Fact("2025-04-01", "2025-06-30", 25m, SecFiscalPeriod.Q2, "USD"),
            Fact("2025-07-01", "2025-09-30", 30m, SecFiscalPeriod.Q3, "USD"),
            Fact("2025-01-01", "2025-12-31", year, SecFiscalPeriod.FullYear, "USD"),
        ];

    private FinancialFact Fact(
        string start,
        string end,
        decimal value,
        SecFiscalPeriod period,
        string unit
    ) =>
        new()
        {
            EquityIssuerId = _stockId,
            FinancialConceptId = _conceptId,
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            Value = value,
            FiscalYear = 2025,
            FiscalPeriod = period,
            FiledDate =
                period == SecFiscalPeriod.FullYear
                    ? new DateOnly(2026, 2, 20)
                    : DateOnly.Parse(end).AddDays(30),
            Form = period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
            AccessionNumber = $"{period}-{unit}",
        };
}
