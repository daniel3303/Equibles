using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

public class RevenueBreakdownEvidenceTests
{
    private const string Segment = "us-gaap:StatementBusinessSegmentsAxis";
    private const string Geography = "srt:StatementGeographicalAxis";
    private const string Member = "example:CloudMember";
    private const string Region = "country:US";
    private static readonly DateOnly End = new(2025, 12, 31);
    private static readonly DateOnly Start = new(2025, 1, 1);
    private static readonly DateOnly Filed = new(2026, 2, 1);

    [Fact]
    public void DirectProjection_PreservesPositionalValuesAndSameDayDuplicates()
    {
        var original = Fact();
        var amendment = original with
        {
            InputId = "row-2",
            AccessionNumber = "synthetic-filing-2",
            DocumentId = null,
            Decimals = int.MaxValue,
        };
        var alternate = amendment with
        {
            InputId = "row-3",
            AccessionNumber = null,
            DocumentId = "synthetic-document-3",
            Concept = "example:SegmentOperatingProfit",
            ConceptNamespace = "https://example.com/taxonomy",
            Value = -16m,
            PeriodStart = null,
            FiscalYear = 0,
            FiscalPeriod = null,
            Decimals = null,
        };
        var rows = new DimensionalRevenueEvidence[]
        {
            new(original, DimensionIndex: 1, ConceptRank: 4),
            new(amendment, DimensionIndex: 1, ConceptRank: 4),
            new(alternate, DimensionIndex: 1),
        };

        var projected = rows.Select(r => r.ToLegacy()).ToArray();

        var exact = new DimensionalRevenueRow(
            Segment,
            Member,
            End,
            -15m,
            "USD",
            Filed,
            Start,
            2025,
            4
        )
        {
            IsOperatingSegmentsQualified = true,
        };
        Assert.Equal(
            [
                exact,
                exact,
                new(Segment, Member, End, -16m, "USD", Filed)
                {
                    IsOperatingSegmentsQualified = true,
                },
            ],
            projected
        );
        var (axis, member, end, value, unit, filed, start, year, rank) = projected[0];
        Assert.Equal(Segment, axis);
        Assert.Equal(Member, member);
        Assert.Equal(End, end);
        Assert.Equal(-15m, value);
        Assert.Equal("USD", unit);
        Assert.Equal(Filed, filed);
        Assert.Equal(Start, start);
        Assert.Equal(2025, year);
        Assert.Equal(4, rank);
        Assert.Equal(new[] { "row-1", "row-2", "row-3" }, rows.Select(r => r.Fact.InputId));
        Assert.Equal(
            new[] { "synthetic-filing-1", "synthetic-filing-2", null },
            rows.Select(r => r.Fact.AccessionNumber)
        );
        Assert.Equal("synthetic-document-3", alternate.DocumentId);
        Assert.Equal("example:SegmentOperatingProfit", alternate.Concept);
        Assert.Equal("https://example.com/taxonomy", alternate.ConceptNamespace);
        Assert.Equal(new int?[] { -3, int.MaxValue, null }, rows.Select(r => r.Fact.Decimals));
        Assert.Equal(SecFiscalPeriod.FullYear, original.FiscalPeriod);
        var conceptOnly = original with { Concept = alternate.Concept };
        var differentConcept = rows[0] with { Fact = conceptOnly };
        Assert.Equal(exact, differentConcept.ToLegacy());
    }

    [Fact]
    public void CrossCutProjection_PreservesBothOrientationsAndExactSpan()
    {
        var fact = Fact();
        var forward = new CrossCutRevenueEvidence(fact, DimensionIndexA: 1, DimensionIndexB: 2);
        var reverse = new CrossCutRevenueEvidence(
            fact with
            {
                PeriodStart = null,
                FiscalYear = 0,
            },
            DimensionIndexA: 2,
            DimensionIndexB: 1,
            ConceptRank: 6
        );

        var expectedForward = new CrossCutRevenueRow(
            Segment,
            Member,
            Geography,
            Region,
            End,
            -15m,
            "USD",
            Filed,
            Start,
            2025
        )
        {
            IsOperatingSegmentsQualified = true,
        };
        Assert.Equal(expectedForward, forward.ToLegacy());

        var projected = reverse.ToLegacy();
        var (axisA, memberA, axisB, memberB, end, value, unit, filed, start, year, rank) =
            projected;
        Assert.Equal(Geography, axisA);
        Assert.Equal(Region, memberA);
        Assert.Equal(Segment, axisB);
        Assert.Equal(Member, memberB);
        Assert.Equal(End, end);
        Assert.Equal(-15m, value);
        Assert.Equal("USD", unit);
        Assert.Equal(Filed, filed);
        Assert.Null(start);
        Assert.Equal(0, year);
        Assert.Equal(6, rank);
        var expectedReverse = new CrossCutRevenueRow(
            Geography,
            Region,
            Segment,
            Member,
            End,
            -15m,
            "USD",
            Filed
        )
        {
            IsOperatingSegmentsQualified = true,
        };
        Assert.Equal(expectedReverse with { ConceptRank = 6 }, projected);
    }

    [Fact]
    public void ToLegacy_BareDimensions_PreservesTheKnownBasis()
    {
        var original = Fact();
        var bare = original with { Dimensions = [original.Dimensions[1], original.Dimensions[2]] };
        Assert.False(new DimensionalRevenueEvidence(bare).ToLegacy().IsOperatingSegmentsQualified);
        Assert.False(new CrossCutRevenueEvidence(bare).ToLegacy().IsOperatingSegmentsQualified);
    }

    [Fact]
    public void ToLegacy_UnknownDimensions_ReportsUnavailableContext()
    {
        var fact = Fact() with { Dimensions = null };
        var direct = new DimensionalRevenueEvidence(fact);
        var crossCut = new CrossCutRevenueEvidence(fact);

        Assert.Null(fact.Dimensions);
        var directError = Assert.Throws<InvalidOperationException>(() => direct.ToLegacy());
        var crossCutError = Assert.Throws<InvalidOperationException>(() => crossCut.ToLegacy());
        Assert.Contains("'row-1'", directError.Message);
        Assert.Contains("dimensions are unknown", directError.Message);
        Assert.Equal(directError.Message, crossCutError.Message);
    }

    [Fact]
    public void ToLegacy_NullSelectedDimension_ReportsMissingDimension()
    {
        var fact = Fact();
        fact = fact with { Dimensions = [fact.Dimensions[0], null] };
        var direct = new DimensionalRevenueEvidence(fact, DimensionIndex: 1);
        var crossCut = new CrossCutRevenueEvidence(fact);

        var directError = Assert.Throws<InvalidOperationException>(() => direct.ToLegacy());
        var crossCutError = Assert.Throws<InvalidOperationException>(() => crossCut.ToLegacy());
        Assert.Contains("'row-1'", directError.Message);
        Assert.Contains("dimension index 1 is null", directError.Message);
        Assert.Equal(directError.Message, crossCutError.Message);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void ToLegacy_OutOfRangeDimensionIndex_ReportsInvalidIndex(int index)
    {
        var fact = Fact();
        var direct = new DimensionalRevenueEvidence(fact, DimensionIndex: index);
        var crossCutA = new CrossCutRevenueEvidence(fact, DimensionIndexA: index);
        var crossCutB = new CrossCutRevenueEvidence(fact, DimensionIndexB: index);

        var directError = Assert.Throws<InvalidOperationException>(() => direct.ToLegacy());
        var errorA = Assert.Throws<InvalidOperationException>(() => crossCutA.ToLegacy());
        var errorB = Assert.Throws<InvalidOperationException>(() => crossCutB.ToLegacy());
        Assert.Contains("'row-1'", directError.Message);
        Assert.Contains($"dimension index {index} is out of range", directError.Message);
        Assert.Equal(directError.Message, errorA.Message);
        Assert.Equal(directError.Message, errorB.Message);
    }

    [Fact]
    public void ToLegacy_RepeatedCrossCutDimensionIndex_ReportsDuplicateSelection()
    {
        var crossCut = new CrossCutRevenueEvidence(Fact(), DimensionIndexA: 1, DimensionIndexB: 1);

        var error = Assert.Throws<InvalidOperationException>(() => crossCut.ToLegacy());
        Assert.Contains("'row-1'", error.Message);
        Assert.Contains("dimension index 1 is selected twice", error.Message);
    }

    [Fact]
    public void ParentEvidence_PreservesExplicitScopeAndSignedMeasure()
    {
        var fact = Fact();
        var consolidated = new RevenueParentEvidence(
            fact with
            {
                InputId = "consolidated",
                Dimensions = [],
                Measure = RevenueBreakdownMeasure.Revenue,
                Concept = "us-gaap:Revenues",
                Value = 100m,
            },
            RevenueParentScope.Consolidated
        );
        var subtotal = new RevenueParentEvidence(
            fact with
            {
                InputId = "subtotal",
                Dimensions = [fact.Dimensions[0]],
                Value = -23m,
            },
            RevenueParentScope.ScopedSubtotal
        );

        Assert.Equal(RevenueParentScope.Consolidated, consolidated.Scope);
        Assert.Equal(RevenueBreakdownMeasure.Revenue, consolidated.Fact.Measure);
        Assert.Empty(consolidated.Fact.Dimensions);
        Assert.Equal(RevenueParentScope.ScopedSubtotal, subtotal.Scope);
        Assert.Equal(RevenueBreakdownMeasure.OperatingIncome, subtotal.Fact.Measure);
        Assert.Equal(-23m, subtotal.Fact.Value);
        var qualifier = Assert.Single(subtotal.Fact.Dimensions);
        Assert.Equal(RevenueBreakdownCore.ConsolidationItemsAxis, qualifier.Axis);
        Assert.Equal(RevenueBreakdownCore.OperatingSegmentsMember, qualifier.Member);
    }

    [Fact]
    public void SeriesProjection_PreservesPositionalListsAndCellEvidence()
    {
        var first = Fact();
        var second = first with { InputId = "row-2", DocumentId = "synthetic-document-2" };
        var member = new AxisMemberSeries(Member, "Cloud", [-30m, null, 0m], [Start, null]);
        var withoutStarts = new AxisMemberSeries(Member, "Cloud", [null, 0m]);
        var legacy = new AxisSeries(
            "USD",
            [End, End.AddYears(-1), End],
            [member, withoutStarts, member, null, new AxisMemberSeries(Region, "Region", null, [])]
        );
        var evidence = new RevenueAxisSeriesEvidence(
            legacy,
            [new(0, 0, [first, second]), new(0, 1, []), new(1, 0, [second])]
        );

        var projected = evidence.ToLegacy();
        var (unit, ends, members) = projected;
        var (rawMember, label, values, starts) = members[0];
        Assert.Same(legacy, projected);
        Assert.Equal("USD", unit);
        Assert.Equal(new[] { End, End.AddYears(-1), End }, ends);
        Assert.Equal((Member, "Cloud"), (rawMember, label));
        Assert.Equal(new decimal?[] { -30m, null, 0m }, values);
        Assert.Equal(new DateOnly?[] { Start, null }, starts);
        Assert.Null(members[1].PeriodStarts);
        Assert.Same(member, members[2]);
        Assert.Null(members[3]);
        Assert.Null(members[4].Values);
        Assert.Empty(members[4].PeriodStarts);
        Assert.Equal(new[] { first, second }, evidence.Cells[0].Sources);
        Assert.Empty(evidence.Cells[1].Sources);
        Assert.Equal((1, 0), (evidence.Cells[2].MemberIndex, evidence.Cells[2].PeriodIndex));
        Assert.Same(second, Assert.Single(evidence.Cells[2].Sources));
        Assert.Null(members[1].Values[0]);

        var missing = new RevenueAxisSeriesEvidence(new AxisSeries(null, null, null));
        var (missingUnit, missingEnds, missingMembers) = missing.ToLegacy();
        Assert.Null(missingUnit);
        Assert.Null(missingEnds);
        Assert.Null(missingMembers);
    }

    private static RevenueFactEvidence Fact() =>
        new(
            InputId: "row-1",
            IssuerId: "synthetic-issuer",
            Concept: "us-gaap:OperatingIncomeLoss",
            Measure: RevenueBreakdownMeasure.OperatingIncome,
            Dimensions:
            [
                new()
                {
                    Axis = RevenueBreakdownCore.ConsolidationItemsAxis,
                    Member = RevenueBreakdownCore.OperatingSegmentsMember,
                },
                new() { Axis = Segment, Member = Member },
                new() { Axis = Geography, Member = Region },
            ],
            Unit: "USD",
            Value: -15m,
            PeriodEnd: End,
            FiledDate: Filed,
            AccessionNumber: "synthetic-filing-1",
            DocumentId: "synthetic-document-1",
            PeriodStart: Start,
            FiscalYear: 2025,
            FiscalPeriod: SecFiscalPeriod.FullYear,
            Decimals: -3
        );
}
