using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

namespace Equibles.UnitTests.Sec;

using static RevenueResolutionReason;

public class RevenueBreakdownSignedMeasureTests
{
    private const string Segment = "us-gaap:StatementBusinessSegmentsAxis";
    private const string QualifierAxis = "srt:ConsolidationItemsAxis";
    private const string QualifierMember = "us-gaap:OperatingSegmentsMember";
    private static readonly DateOnly Start = new(2025, 1, 1);
    private static readonly DateOnly End = new(2025, 12, 31);
    private static readonly DateOnly LaterEnd = new(2026, 3, 31);
    private static readonly DateOnly Filed = new(2026, 2, 1);

    [Fact]
    public void ResolveSigned_PretaxIncomeWithNegativeMember_ResolvesAndReportsDifference()
    {
        var a = Row(RevenueBreakdownMeasure.PretaxIncome, "A", 260m);
        var b = Row(RevenueBreakdownMeasure.PretaxIncome, "B", -60m);
        var subtotal = Subtotal(RevenueBreakdownMeasure.PretaxIncome, 200m);
        var total = Consolidated(RevenueBreakdownMeasure.PretaxIncome, 150m);

        var result = RevenueBreakdownResolver.ResolveSigned(
            [b, a],
            [total, subtotal],
            RevenueBreakdownMeasure.PretaxIncome
        );

        var group = Assert.Single(result.Groups);
        Assert.Equal(Segment, group.Axis);
        Assert.Collection(
            Assert.Single(group.Schemes),
            row => Assert.Same(a, row),
            row => Assert.Same(b, row)
        );
        Assert.Same(subtotal, Assert.Single(group.SubtotalEvidence));
        Assert.Same(total, Assert.Single(group.ConsolidatedEvidence));
        Assert.Equal(-50m, group.UnallocatedAmount);
        Assert.Null(group.ComparisonDiagnostic);
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
    }

    [Fact]
    public void ResolveSigned_FactsOfTwoMeasures_LeavesTheOtherMeasureUnsupported()
    {
        var a = Row(RevenueBreakdownMeasure.PretaxIncome, "A", 260m);
        var b = Row(RevenueBreakdownMeasure.PretaxIncome, "B", -60m);
        var subtotal = Subtotal(RevenueBreakdownMeasure.PretaxIncome, 200m);
        var otherRow = Row(RevenueBreakdownMeasure.OperatingIncome, "A", 200m);
        var otherSubtotal = Subtotal(RevenueBreakdownMeasure.OperatingIncome, 200m);

        var result = RevenueBreakdownResolver.ResolveSigned(
            [otherRow, a, b],
            [otherSubtotal, subtotal],
            RevenueBreakdownMeasure.PretaxIncome
        );

        var group = Assert.Single(result.Groups);
        Assert.Equal(new[] { a, b }, Assert.Single(group.Schemes));
        Assert.Same(subtotal, Assert.Single(group.SubtotalEvidence));
        Assert.Equal(new(otherRow, UnsupportedMeasure), Assert.Single(result.DirectDiagnostics));
        Assert.Equal(
            new(otherSubtotal, UnsupportedMeasure),
            Assert.Single(result.ParentDiagnostics)
        );
    }

    [Fact]
    public void ResolveSigned_TotalAssetsWithoutStart_ResolvesAgainstItsSubtotal()
    {
        var a = Instant(Row(RevenueBreakdownMeasure.TotalAssets, "A", 700m));
        var b = Instant(Row(RevenueBreakdownMeasure.TotalAssets, "B", 300m));
        var subtotal = Instant(Subtotal(RevenueBreakdownMeasure.TotalAssets, 1_000m));
        var total = Instant(Consolidated(RevenueBreakdownMeasure.TotalAssets, 1_100m));

        var result = RevenueBreakdownResolver.ResolveSigned(
            [a, b],
            [subtotal, total],
            RevenueBreakdownMeasure.TotalAssets
        );

        var group = Assert.Single(result.Groups);
        Assert.Equal(new[] { a, b }, Assert.Single(group.Schemes));
        Assert.Same(subtotal, Assert.Single(group.SubtotalEvidence));
        Assert.Same(total, Assert.Single(group.ConsolidatedEvidence));
        Assert.Equal(100m, group.UnallocatedAmount);
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
    }

    [Fact]
    public void ResolveSigned_TotalAssetsAtTwoEndDates_NeverMix()
    {
        var a = Instant(Row(RevenueBreakdownMeasure.TotalAssets, "A", 700m));
        var b = Instant(Row(RevenueBreakdownMeasure.TotalAssets, "B", 300m), LaterEnd);
        var subtotal = Instant(Subtotal(RevenueBreakdownMeasure.TotalAssets, 1_000m));

        var result = RevenueBreakdownResolver.ResolveSigned(
            [a, b],
            [subtotal],
            RevenueBreakdownMeasure.TotalAssets
        );

        Assert.Empty(result.Groups);
        Assert.Equal(
            new RevenueEvidenceDiagnostic<DimensionalRevenueEvidence>[]
            {
                new(a, NoCompleteCover),
                new(b, MissingMatchingParent),
            },
            result.DirectDiagnostics
        );
        Assert.Equal(new(subtotal, UnusedParent), Assert.Single(result.ParentDiagnostics));
    }

    [Fact]
    public void ResolveSigned_DurationMeasureWithoutStart_StaysInvalid()
    {
        var a = Change(
            Row(RevenueBreakdownMeasure.GrossProfit, "A", 100m),
            f => f with { PeriodStart = null }
        );
        var subtotal = Subtotal(RevenueBreakdownMeasure.GrossProfit, 100m);

        var result = RevenueBreakdownResolver.ResolveSigned(
            [a],
            [subtotal],
            RevenueBreakdownMeasure.GrossProfit
        );

        Assert.Empty(result.Groups);
        Assert.Equal(new(a, InvalidEvidence), Assert.Single(result.DirectDiagnostics));
    }

    [Fact]
    public void ResolveSigned_Revenue_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RevenueBreakdownResolver.ResolveSigned([], [], RevenueBreakdownMeasure.Revenue)
        );
    }

    private static DimensionalRevenueEvidence Instant(
        DimensionalRevenueEvidence row,
        DateOnly? end = null
    ) => Change(row, fact => fact with { PeriodStart = null, PeriodEnd = end ?? End });

    private static RevenueParentEvidence Instant(RevenueParentEvidence parent) =>
        parent with
        {
            Fact = parent.Fact with { PeriodStart = null },
        };

    private static DimensionalRevenueEvidence Change(
        DimensionalRevenueEvidence row,
        Func<RevenueFactEvidence, RevenueFactEvidence> change
    ) => row with { Fact = change(row.Fact) };

    private static DimensionalRevenueEvidence Row(
        RevenueBreakdownMeasure measure,
        string member,
        decimal value
    ) =>
        new(
            Fact(
                measure,
                $"{measure}-{member}",
                value,
                [Qualifier(), Dimension(Segment, $"example:{member}")]
            ),
            1
        );

    private static RevenueParentEvidence Subtotal(RevenueBreakdownMeasure measure, decimal value) =>
        new(
            Fact(measure, $"{measure}-subtotal", value, [Qualifier()]),
            RevenueParentScope.ScopedSubtotal
        );

    private static RevenueParentEvidence Consolidated(
        RevenueBreakdownMeasure measure,
        decimal value
    ) => new(Fact(measure, $"{measure}-consolidated", value, []), RevenueParentScope.Consolidated);

    private static ParsedXbrlDimension Qualifier() => Dimension(QualifierAxis, QualifierMember);

    private static ParsedXbrlDimension Dimension(string axis, string member) =>
        new() { Axis = axis, Member = member };

    private static RevenueFactEvidence Fact(
        RevenueBreakdownMeasure measure,
        string id,
        decimal value,
        IReadOnlyList<ParsedXbrlDimension> dimensions
    ) =>
        new(
            id,
            "example-issuer",
            "example:SegmentFigure",
            measure,
            dimensions,
            "USD",
            value,
            End,
            Filed,
            AccessionNumber: "filing-1",
            PeriodStart: Start,
            Decimals: int.MaxValue
        );
}
