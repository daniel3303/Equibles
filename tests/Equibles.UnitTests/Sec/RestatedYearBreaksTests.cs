using System.Globalization;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Fiscal 2023 filed at 120M and restated to 70M by the 2024 report, between years that stay as filed.
/// </summary>
public class RestatedYearBreaksTests
{
    private const string Later = "0000000001-25-000001";
    private static readonly Guid Revenues = Guid.NewGuid();
    private static readonly Guid Contract = Guid.NewGuid();

    private readonly FinancialFact _before = Year(2022, 110m, "0000000001-23-000001");
    private readonly FinancialFact _restated = Year(2023, 70m, Later);
    private readonly FinancialFact _after = Year(2024, 80m, Later);
    private readonly FinancialFact _next = Year(2025, 90m, "0000000001-26-000001");

    [Fact]
    public void Find_OneReportStatesBothYears_BreaksOnlyWhereNoneDoes() =>
        Find(120m).Should().Equal(_restated);

    // The report that restates 2023 presents 2022 beside it, as shown.
    [Theory]
    [InlineData("110", false)]
    // Its rounding of the shown figure.
    [InlineData("110.4", false)]
    [InlineData("60", true)]
    public void Find_TheReportStatesTheYearBefore_AsShownOrNot(string stated, bool breaks)
    {
        _before.Value = stated == "110.4" ? 110_412_000m : 110_000_000m;
        var beside = Year(2022, decimal.Parse(stated, CultureInfo.InvariantCulture), Later);

        Find(120m, beside).Should().HaveCount(breaks ? 1 : 0);
    }

    // Two figures under one tag state neither.
    [Fact]
    public void Find_TheReportStatesTheYearBeforeTwiceUnderOneTag_Breaks() =>
        Find(120m, Year(2022, 110m, Later), Year(2022, 60m, Later)).Should().Equal(_restated);

    // 2025 rests on its own report; its predecessor there is what tells whether the basis went on.
    [Fact]
    public void Find_TheYearAfterRestsOnItsOwnReport_BreaksUnlessTheRestatingOneStatesIt()
    {
        var after = Year(2024, 80m, "0000000001-25-000002");

        RestatedYearBreaks
            .Find([_before, _restated, after], Filed(120m), [])
            .Should()
            .Equal(_restated, after);
        RestatedYearBreaks
            .Find([_before, _restated, after], Filed(120m), [Year(2024, 80m, Later)])
            .Should()
            .Equal(_restated);
    }

    // 70.00M for a year filed at 70.01M moves its growth by a hundredth of a point.
    [Fact]
    public void Find_TheRestatementIsTooSmallToSee_BreaksNothing() =>
        Find(70.01m).Should().BeEmpty();

    [Fact]
    public void Find_AnotherUnitOrAQuarter_IsNoNeighbour()
    {
        _before.Unit = "CAD";
        var quarter = Year(2023, 20m, "0000000001-23-000009");
        quarter.PeriodStart = new(2023, 10, 1);
        quarter.FiscalPeriod = SecFiscalPeriod.Q4;

        RestatedYearBreaks
            .Find([_before, quarter, _restated, _after], Filed(120m), [])
            .Should()
            .BeEmpty();
    }

    // Neither end of 2025 against 2022 is restated, yet the business sold in between is in one alone.
    [Theory]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(3, ChangeRefusal.YearRestatedByLaterReport)]
    public void Against_ARestatedYearInBetween_RefusesTheChangeAcrossIt(
        int yearsBack,
        ChangeRefusal? expected
    ) =>
        new ChangeRefusals(
            [_before, _restated, _after, _next],
            ComparableRevenueTotals.None,
            Find(120m)
        )
            .Against(_next, yearsBack)
            .Should()
            .Be(expected);

    [Fact]
    public void Against_NoSuchEarlierYear_IsNull() =>
        new ChangeRefusals([_restated, _after], ComparableRevenueTotals.None, [_restated])
            .Against(_restated, 1)
            .Should()
            .BeNull();

    private List<FinancialFact> Find(decimal filed, params FinancialFact[] reports) =>
        RestatedYearBreaks.Find([_next, _after, _restated, _before], Filed(filed), reports);

    private Dictionary<FinancialFact, decimal> Filed(decimal millions) =>
        new() { [_restated] = millions * 1_000_000m };

    private static FinancialFact Year(int year, decimal millions, string accession) =>
        new()
        {
            FinancialConceptId = year < 2023 ? Revenues : Contract,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new(year, 1, 1),
            PeriodEnd = new(year, 12, 31),
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Value = millions * 1_000_000m,
            AccessionNumber = accession,
        };
}
