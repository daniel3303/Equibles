using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The rules that drop a debt alias's own figures beside the balance sheet's one debt line. The figures are the filers'
/// own, in USD millions; the recorded filers run through the loader in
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
        bool? presents = false,
        decimal? operatingLeaseMillions = null
    ) =>
        AnchoredStandIn.UnpresentedParts(
            [fact],
            _ => presents,
            _ => line,
            _ => leaseMillions * 1_000_000m,
            _ => operatingLeaseMillions is { } operating ? [operating * 1_000_000m] : []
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

    // Chevron's 2018 10-K has no stored balance sheet and states 23,730M for 31 December 2018; its 2019 10-K presents
    // 28,733M for that date. A figure the later line repeats is that line and stays.
    [Theory]
    [InlineData(23_730, 1)]
    [InlineData(28_733, 0)]
    public void UnpresentedOnPairedReclassification_ALaterFilingsLine_JudgesAFigureWithoutABalanceSheet(
        decimal figure,
        int dropped
    )
    {
        AnchoredStandIn
            .UnpresentedOnPairedReclassification(
                [Debt(figure)],
                _ => null,
                _ => null,
                new HashSet<(Guid, DateOnly, string)> { (Issuer, December, "USD") },
                _ => Line(28_733m, combined: true)
            )
            .Should()
            .HaveCount(dropped);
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

    // Seneca Foods' current line (28.6M, 3 July 2021) adds only 7.7M of finance and 16.8M of operating leases to its
    // 4.0M of maturities. The second case is made up: operating leases that leave other borrowing in the line.
    [Theory]
    [InlineData(16.842, 0)]
    [InlineData(4, 1)]
    public void UnpresentedParts_ALineThatAddsOnlyLeases_KeepsTheFigure(
        decimal operatingLeases,
        int dropped
    )
    {
        Parts(
                Debt(4m),
                Line(28.558m, combined: true),
                leaseMillions: 7.716m,
                operatingLeaseMillions: operatingLeases
            )
            .Should()
            .HaveCount(dropped);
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

    // Tags that one alias reads, in its order: the debt a date's balance sheet may total, then its current maturities.
    private static readonly Guid DebtCurrent = Guid.NewGuid();
    private static readonly Guid LongTermDebtCurrent = Guid.NewGuid();
    private static readonly Dictionary<Guid, int> Order = new()
    {
        [DebtCurrent] = 0,
        [LongTermDebtCurrent] = 1,
    };

    private static FinancialFact Filed(
        Guid concept,
        decimal millions,
        int year,
        DocumentType form = null
    )
    {
        var fact = Debt(millions, $"{form?.Value ?? "10-K"} {year}");
        fact.FinancialConceptId = concept;
        fact.Form = form ?? DocumentType.TenK;
        fact.FiledDate = new DateOnly(year, 2, 20);
        return fact;
    }

    // The figures of the date that may not read it once the figures below zero left; presented gives a filing's balance
    // sheet debt, in millions.
    private static List<FinancialFact> Refused(
        FinancialFact[] figures,
        bool asOriginallyReported = false,
        Dictionary<string, decimal> presented = null
    ) =>
        VacatedDebtDate
            .Of(figures, AnchoredStandIn.Negative(figures), Order, asOriginallyReported)
            .SelectMany(date =>
                date.Refused(f =>
                    presented != null && presented.TryGetValue(f.AccessionNumber, out var millions)
                        ? (millions * 1_000_000m, 1_000_000m)
                        : null
                )
            )
            .ToList();

    // Exelon's 2020 10-K tags -4,710M where its 2019 10-K tags 4,710M (31 December 2019). Dynatronics tags its 368K of
    // current maturities at -368K as all its current debt, beside a 2.6M line of credit (30 June 2011), so the same
    // amount under another tag proves nothing. The last case is made up: another amount under the same tag.
    [Fact]
    public void Refused_BehindANegative_OnlyTheSameTagsOppositeSignStays()
    {
        var exelon = Filed(LongTermDebtCurrent, 4_710m, 2020);
        var dynatronics = Filed(LongTermDebtCurrent, 0.368m, 2011);
        var other = Filed(LongTermDebtCurrent, 4_700m, 2020);

        Refused([Filed(LongTermDebtCurrent, -4_710m, 2021), exelon]).Should().BeEmpty();
        Refused([Filed(DebtCurrent, -0.368m, 2011), dynatronics]).Should().Equal(dynatronics);
        Refused([Filed(LongTermDebtCurrent, -4_710m, 2021), other]).Should().Equal(other);
    }

    // S&P Global tags its current debt at -0.3M and then at zero (31 March 2011): a zero is a figure like any other, so
    // it needs a balance sheet that presents it. The sheets are made up.
    [Fact]
    public void Refused_AZeroBehindANegative_StaysOnlyWhereABalanceSheetPresentsZero()
    {
        var zero = Filed(LongTermDebtCurrent, 0m, 2011);
        FinancialFact[] figures = [Filed(DebtCurrent, -0.3m, 2011), zero];

        Refused(figures).Should().Equal(zero);
        Refused(figures, presented: new() { ["10-K 2011"] = 12m }).Should().Equal(zero);
        Refused(figures, presented: new() { ["10-K 2011"] = 0m }).Should().BeEmpty();
    }

    // Made up: another tag states the amount the dropped figure's balance sheet presents as the whole debt.
    [Fact]
    public void Refused_TheDebtABalanceSheetPresents_Stays()
    {
        FinancialFact[] figures =
        [
            Filed(DebtCurrent, -636m, 2011),
            Filed(LongTermDebtCurrent, 927m, 2011),
        ];

        Refused(figures, presented: new() { ["10-K 2011"] = 927m }).Should().BeEmpty();
        Refused(figures, presented: new() { ["10-K 2011"] = 636m }).Should().ContainSingle();
    }

    // As originally reported, a figure filed after the one it replaces never reads the date, whatever proves it.
    [Fact]
    public void Refused_AsOriginallyReported_ALaterFilingsFigureLeaves()
    {
        var later = Filed(LongTermDebtCurrent, 4_710m, 2021);
        FinancialFact[] figures = [Filed(LongTermDebtCurrent, -4_710m, 2020), later];
        var presented = new Dictionary<string, decimal> { ["10-K 2020"] = 4_710m };

        Refused(figures, asOriginallyReported: true, presented).Should().Equal(later);
        Refused(figures, asOriginallyReported: false, presented).Should().BeEmpty();
    }

    // DuPont's 2018 10-K states 38,299M; its 2019 10-K, after a separation, presents 12,624M beside a dropped -12,635M.
    // An 8-K of a later year that presents another amount never outdates a 10-K's figure (31 December 2019).
    [Fact]
    public void KeepsVintage_ANewerBalanceSheetPresentsAnotherAmount_RefusesTheOlderFigure()
    {
        var before = Filed(DebtCurrent, 38_299m, 2019);
        var restated = Filed(DebtCurrent, -12_635m, 2020);
        var eightK = Filed(DebtCurrent, -12_635m, 2020, DocumentType.EightK);

        bool Keeps(FinancialFact dropped, decimal presentedMillions) =>
            VacatedDebtDate
                .Of(
                    [dropped],
                    AnchoredStandIn.Negative([dropped]),
                    Order,
                    asOriginallyReported: false
                )
                .Single()
                .KeepsVintage(before, _ => (presentedMillions * 1_000_000m, 1_000_000m));

        Keeps(restated, 12_624m).Should().BeFalse();
        Keeps(restated, 38_299m).Should().BeTrue();
        Keeps(eightK, 12_624m).Should().BeTrue();
    }

    // A date that reads a stated figure keeps it, whatever else leaves.
    [Fact]
    public void Of_ADateWhosePickStays_IsNotVacated()
    {
        FinancialFact[] figures =
        [
            Filed(DebtCurrent, 927m, 2011),
            Filed(LongTermDebtCurrent, -636m, 2011),
        ];

        VacatedDebtDate
            .Of(figures, AnchoredStandIn.Negative(figures), Order, asOriginallyReported: false)
            .Should()
            .BeEmpty();
    }

    // A filing tags a consolidated figure below zero beside an instrument's row under the same tag: only the
    // consolidated one leaves the series, and the instrument never reads a date nothing consolidated states. Where a
    // consolidated figure still reads the date, the rows stay beside it. The figures are made up.
    [Fact]
    public void ForStatement_ADateTheDropEmpties_LeavesTheAliasNoDimensionalFact()
    {
        var negative = Filed(LongTermDebtCurrent, -636m, 2011);
        var instrument = Filed(LongTermDebtCurrent, 250m, 2011);
        instrument.DimensionsKey = "us-gaap:DebtInstrumentAxis=c:SeniorNotesMember";
        var otherLine = Filed(Guid.NewGuid(), 80m, 2011);
        otherLine.DimensionsKey = "us-gaap:StatementScenarioAxis=c:OtherMember";
        var stated = Filed(DebtCurrent, 927m, 2011);
        var dropped = AnchoredStandIn.Negative([negative, instrument]);

        List<FinancialFact> Statement(params FinancialFact[] folded) =>
            AnchoredStandIns.ShortTermDebtWithLeases.ForStatement(
                [negative, instrument, otherLine, .. folded],
                negative.FiscalYear,
                folded,
                new HashSet<Guid>(),
                dropped: dropped,
                familyConceptIds: Order.Keys.ToHashSet()
            );

        dropped.Should().Equal(AnchoredStandIn.FactKey.Of(negative));
        Statement().Should().Equal(otherLine);
        Statement(stated).Should().BeEquivalentTo([instrument, otherLine, stated]);
    }
}
