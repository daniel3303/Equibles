using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The rules that drop a debt alias's own figures beside the balance sheet's one non-current debt line. The figures are
/// the filers' own, in USD millions; the recorded filers run through the loader in
/// <see cref="AnchoredStandInFactsDebtDropsTests"/>.
/// </summary>
public class AnchoredStandInDebtDropsTests
{
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly DateOnly December = new(2025, 12, 31);

    private static FinancialFact Debt(
        decimal millions,
        string accession = "10-K",
        string unit = "USD",
        string dimensions = ""
    ) =>
        new()
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = Guid.NewGuid(),
            Unit = unit,
            PeriodType = FactPeriodType.Instant,
            PeriodStart = December,
            PeriodEnd = December,
            Value = millions * 1_000_000m,
            AccessionNumber = accession,
            DimensionsKey = dimensions,
        };

    // Each line prints millions, so a figure and its leases within 1M of it make it up.
    private static PresentedDebtLine Line(decimal millions, bool combined = false) =>
        new("LongTermDebtAndCapitalLeaseObligations", millions * 1_000_000m, combined, 1_000_000m);

    private static HashSet<AnchoredStandIn.FactKey> Parts(
        FinancialFact fact,
        PresentedDebtLine line,
        decimal? leaseMillions = null,
        bool? presents = false
    ) =>
        AnchoredStandIn.UnpresentedParts(
            [fact],
            _ => presents,
            _ => line,
            _ => leaseMillions * 1_000_000m
        );

    // DuPont tags its long-term debt at -15,618M (31 December 2019); a zero and a segment's figure stay.
    [Fact]
    public void Negative_DropsOnlyConsolidatedFiguresBelowZero()
    {
        var negative = Debt(-15_618m);
        var zero = Debt(0m);
        var segment = Debt(-3m, dimensions: "srt:SegmentsAxis=dd:OtherMember");

        AnchoredStandIn
            .Negative([negative, zero, segment])
            .Should()
            .BeEquivalentTo([AnchoredStandIn.FactKey.Of(negative)]);
    }

    // Chevron's LongTermDebt (25,676M) leaves on the date its short-term rule read the balance sheet; Brunswick tags a
    // refinanced amount its current debt never held, so its short-term rule reads nothing and its figure stays.
    [Fact]
    public void UnpresentedOnPairedReclassification_OnlyOnADateTheShortTermRuleRead()
    {
        var chevron = Debt(25_676m);
        var line = Line(31_113m, combined: true);
        var read = new HashSet<(Guid, DateOnly, string)> { (Issuer, December, "USD") };

        AnchoredStandIn
            .UnpresentedOnPairedReclassification([chevron], _ => false, _ => line, read)
            .Should()
            .ContainSingle();
        AnchoredStandIn
            .UnpresentedOnPairedReclassification(
                [chevron],
                _ => false,
                _ => line,
                new HashSet<(Guid, DateOnly, string)>()
            )
            .Should()
            .BeEmpty();
        AnchoredStandIn
            .UnpresentedOnPairedReclassification([chevron], _ => null, _ => line, read)
            .Should()
            .BeEmpty();
    }

    // Marriott's "Other" debt (23M) beside its 14,995M line, which holds 109M of finance leases; JELD-WEN's zero beside
    // 1,152.4M holding 7.5M (31 December 2024); Carriage Services' 5.6M beside 528.3M of long-term debt alone.
    [Theory]
    [InlineData(23, 14_995, 109, true)]
    [InlineData(0, 1_152.449, 7.517, true)]
    [InlineData(5.581, 528.335, 0, false)]
    public void UnpresentedParts_AFigureBelowHalfTheLinesBorrowing_Leaves(
        decimal figure,
        decimal line,
        decimal leases,
        bool combined
    )
    {
        Parts(Debt(figure), Line(line, combined), leases).Should().ContainSingle();
    }

    // United Airlines' 17,170M is 85% of its line; a figure the balance sheet presents is the line itself, and one
    // whose filing's balance sheet was not read is unjudged.
    [Fact]
    public void UnpresentedParts_MostOfTheLineOrAPresentedFigure_Stays()
    {
        Parts(Debt(17_170m), Line(20_200m)).Should().BeEmpty();
        Parts(Debt(23m), Line(14_995m), presents: true).Should().BeEmpty();
        Parts(Debt(23m), Line(14_995m), presents: null).Should().BeEmpty();
    }

    // Saia's combined line (16.5M, 31 December 2022) holds no more than its 31.0M of finance leases, so its stated zero
    // stays; a combined line with no lease figure judges nothing. The last case is made up: a line the figure and its
    // leases make up to within the statement's rounding.
    [Fact]
    public void UnpresentedParts_ACombinedLine_JudgesOnlyTheBorrowingBeyondItsLeases()
    {
        Parts(Debt(0m), Line(16.489m, combined: true), leaseMillions: 31.008m).Should().BeEmpty();
        Parts(Debt(23m), Line(14_995m, combined: true), leaseMillions: null).Should().BeEmpty();
        Parts(Debt(0m), Line(16.489m, combined: true), leaseMillions: 15.9m).Should().BeEmpty();
    }

    // Carriage Services' 2025 10-K states its 5.6M of acquisition debt; a 10-Q restating that figure without
    // presenting it is the same part, a filing that presents it is not, and another figure is not a copy.
    [Fact]
    public void CopiesOf_TheSameFigureUnpresentedInAnotherFiling_Leaves()
    {
        var part = Debt(5.581m, "10-K");
        var copy = Debt(5.581m, "10-Q");
        var presented = Debt(5.581m, "10-Q presenting it");
        var other = Debt(528.335m, "10-Q");
        copy.FinancialConceptId =
            presented.FinancialConceptId =
            other.FinancialConceptId =
                part.FinancialConceptId;

        AnchoredStandIn
            .CopiesOf(
                [part, copy, presented, other],
                [part],
                f =>
                    f == presented ? true
                    : f == copy ? false
                    : null
            )
            .Should()
            .BeEquivalentTo([AnchoredStandIn.FactKey.Of(part), AnchoredStandIn.FactKey.Of(copy)]);
    }
}
