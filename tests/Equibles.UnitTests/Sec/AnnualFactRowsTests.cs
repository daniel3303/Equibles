using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

// A host's annual figures replace the annual rows a tool reads and nothing else; a metric it leaves out reads as before.
public class AnnualFactRowsTests
{
    private static readonly Guid Issuer = Guid.NewGuid();

    private static AnnualFact Figure(
        int year,
        decimal value,
        bool comparable = true,
        DateOnly? end = null,
        FactSplitKind split = FactSplitKind.None,
        AnnualFactFlags flags = AnnualFactFlags.None
    ) =>
        new()
        {
            FiscalYear = year,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = end ?? new DateOnly(year, 12, 31),
            Unit = "USD",
            FiledValue = value,
            FiledDate = new DateOnly(year + 1, 2, 15),
            SplitKind = split,
            IsComparable = comparable,
            Flags = flags,
        };

    private static FinancialFact Filed(int year, SecFiscalPeriod period, decimal value) =>
        new()
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = Guid.NewGuid(),
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            Value = value,
            FiscalYear = year,
            FiscalPeriod = period,
            Form = DocumentType.TenK,
            FiledDate = new DateOnly(year + 1, 2, 1),
            AccessionNumber = "0000000000-25-000001",
        };

    private static AnnualFactRows Rows(AnnualFactsMetric metric, params AnnualFact[] figures) =>
        AnnualFactRows.From([
            (
                Issuer,
                new AnnualFactsReading(
                    new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
                    {
                        [metric] = figures,
                    }
                )
            ),
        ]);

    [Fact]
    public void ReplaceAnnual_StatedFigures_ReplaceTheYearsAndKeepTheQuarters()
    {
        var quarter = Filed(2025, SecFiscalPeriod.Q1, 25m);
        var rows = Rows(AnnualFactsMetric.Revenue, Figure(2025, 90m), Figure(2023, 70m));

        var replaced = rows.ReplaceAnnual(
            Issuer,
            AnnualFactsMetric.Revenue,
            [
                Filed(2025, SecFiscalPeriod.FullYear, 100m),
                Filed(2024, SecFiscalPeriod.FullYear, 80m),
                quarter,
            ]
        );

        replaced.Should().HaveCount(3);
        replaced.Should().Contain(quarter);
        replaced
            .Where(row => row.FiscalPeriod == SecFiscalPeriod.FullYear)
            .Select(row => (row.FiscalYear, row.Value))
            .Should()
            .BeEquivalentTo([(2025, 90m), (2023, 70m)], "2024 is withheld and 2023 is added");
    }

    [Fact]
    public void ReplaceAnnual_StatedYear_TakesThePlaceOfTheFiledYear()
    {
        // A year and its fourth quarter end on one day, so a sort keeping ties in order needs the stated year where
        // the filed one stood; a year the facts lack follows them.
        var q4 = Filed(2025, SecFiscalPeriod.Q4, 28m);
        var q3 = Filed(2025, SecFiscalPeriod.Q3, 25m);
        var rows = Rows(
            AnnualFactsMetric.Revenue,
            Figure(2022, 60m),
            Figure(2024, 80m),
            Figure(2025, 100m)
        );
        var stated = rows.Annual(Issuer, AnnualFactsMetric.Revenue);

        var replaced = rows.ReplaceAnnual(
            Issuer,
            AnnualFactsMetric.Revenue,
            [
                q4,
                Filed(2025, SecFiscalPeriod.FullYear, 100m),
                q3,
                Filed(2024, SecFiscalPeriod.FullYear, 80m),
            ]
        );

        replaced
            .Should()
            .Equal(
                [
                    q4,
                    stated.Single(r => r.FiscalYear == 2025),
                    q3,
                    stated.Single(r => r.FiscalYear == 2024),
                    stated.Single(r => r.FiscalYear == 2022),
                ],
                ReferenceEquals
            );
    }

    [Fact]
    public void FiledDateOf_FigureNamingNoFiling_IsNullAndOtherFactsKeepTheirs()
    {
        var rows = Rows(AnnualFactsMetric.Revenue, Figure(2025, 90m) with { FiledDate = null });
        var stated = rows.Annual(Issuer, AnnualFactsMetric.Revenue).Single();
        var filed = Filed(2025, SecFiscalPeriod.FullYear, 100m);

        rows.FiledDateOf(stated).Should().BeNull();
        rows.FiledDateOf(filed).Should().Be(new DateOnly(2026, 2, 1));
    }

    private static StockSplit Split(DateOnly effective, decimal numerator) =>
        new()
        {
            EffectiveDate = effective,
            Numerator = numerator,
            Denominator = 1m,
            EquityListingId = Listing,
            PriceSeriesTicker = "X",
        };

    private static readonly Guid Listing = Guid.NewGuid();

    private static (AnnualFactRows Rows, FinancialFact Row) PerShare(DateOnly? shareBasis)
    {
        var rows = Rows(
            AnnualFactsMetric.DilutedEps,
            Figure(2025, 4m, split: FactSplitKind.PerShare) with
            {
                Unit = "USD/shares",
                FiledDate = null,
                ShareBasisDate = shareBasis,
            }
        );
        return (rows, rows.Annual(Issuer, AnnualFactsMetric.DilutedEps).Single());
    }

    [Fact]
    public void Restate_StatedPerShareFigure_StartsFromItsShareBasisDate()
    {
        var (rows, row) = PerShare(new DateOnly(2026, 2, 15));
        StockSplit[] splits = [Split(new DateOnly(2026, 6, 1), 2m)];

        var restated = rows.Restate(row, FactSplitKind.PerShare, splits, Listing);

        restated.Value.Should().Be(2m);
        restated.Adjusted.Should().BeTrue();
    }

    [Fact]
    public void Restate_StatedPerShareFigureWithoutABasisDate_StaysAsFiledWhereASplitCouldMoveIt()
    {
        var (rows, row) = PerShare(null);

        var withSplit = rows.Restate(
            row,
            FactSplitKind.PerShare,
            [Split(new DateOnly(2026, 6, 1), 2m)],
            Listing
        );
        var withoutSplit = rows.Restate(row, FactSplitKind.PerShare, [], Listing);

        withSplit.Value.Should().Be(4m);
        withSplit.Unresolved.Should().BeTrue("no date says which side of the split it is on");
        withoutSplit.Value.Should().Be(4m);
        withoutSplit.Unresolved.Should().BeFalse();
    }

    [Fact]
    public void ReplaceAnnual_EmptyHistory_WithholdsEveryYear()
    {
        var quarter = Filed(2025, SecFiscalPeriod.Q2, 25m);

        var replaced = Rows(AnnualFactsMetric.NetIncome)
            .ReplaceAnnual(
                Issuer,
                AnnualFactsMetric.NetIncome,
                [Filed(2025, SecFiscalPeriod.FullYear, 100m), quarter]
            );

        replaced.Should().Equal(quarter);
    }

    [Fact]
    public void ReplaceAnnual_MetricNotStated_ReturnsTheRowsUnchanged()
    {
        var filed = new[] { Filed(2025, SecFiscalPeriod.FullYear, 100m) };

        var replaced = Rows(AnnualFactsMetric.Revenue, Figure(2025, 90m))
            .ReplaceAnnual(Issuer, AnnualFactsMetric.DilutedEps, filed);

        replaced.Should().Equal(filed);
    }

    [Fact]
    public void Empty_StatesNothing()
    {
        AnnualFactRows.Empty.IsEmpty.Should().BeTrue();
        AnnualFactRows.Empty.Overrides(Issuer, AnnualFactsMetric.Revenue).Should().BeFalse();
        AnnualFactRows.Empty.Annual(Issuer, AnnualFactsMetric.Revenue).Should().BeNull();
    }

    [Fact]
    public void From_NullReading_StatesNothing() =>
        AnnualFactRows.From([(Issuer, null)]).IsEmpty.Should().BeTrue();

    [Fact]
    public void Row_FigureWithoutConceptOrFiling_CarriesNoneOfThem()
    {
        var rows = Rows(AnnualFactsMetric.Revenue, Figure(2025, 90m));
        var row = rows.Annual(Issuer, AnnualFactsMetric.Revenue).Single();

        row.FinancialConceptId.Should().Be(Guid.Empty);
        row.Form.Should().BeNull();
        row.AccessionNumber.Should().BeNull();
        row.DocumentId.Should().BeNull();
        row.FiscalPeriod.Should().Be(SecFiscalPeriod.FullYear);
        row.PeriodType.Should().Be(FactPeriodType.Duration);
        row.EquityIssuerId.Should().Be(Issuer);
        rows.FiledDateOf(row).Should().Be(new DateOnly(2026, 2, 15));
    }

    [Fact]
    public void Row_FigureWithFiling_CarriesItsEvidence()
    {
        var document = Guid.NewGuid();
        var concept = Guid.NewGuid();
        var rows = Rows(
            AnnualFactsMetric.Revenue,
            Figure(2025, 90m) with
            {
                Form = DocumentType.TenK,
                AccessionNumber = "0000000000-26-000001",
                DocumentId = document,
                FinancialConceptId = concept,
            }
        );

        var row = rows.Annual(Issuer, AnnualFactsMetric.Revenue).Single();

        row.Form.Should().Be(DocumentType.TenK);
        row.AccessionNumber.Should().Be("0000000000-26-000001");
        row.DocumentId.Should().Be(document);
        row.FinancialConceptId.Should().Be(concept);
        rows.FigureOf(row)!.FiledValue.Should().Be(90m);
    }

    [Fact]
    public void ComparableFor_SkipsAPartYearAndTakesTheLatestEndOfTwo()
    {
        var rows = Rows(
            AnnualFactsMetric.Revenue,
            Figure(2025, 30m, comparable: false, end: new DateOnly(2025, 12, 31)),
            Figure(2024, 80m, end: new DateOnly(2024, 6, 30)),
            Figure(2024, 85m, end: new DateOnly(2024, 12, 31))
        );

        rows.ComparableFor(Issuer, AnnualFactsMetric.Revenue, 2025).Should().BeNull();
        rows.ComparableFor(Issuer, AnnualFactsMetric.Revenue, 2024)!.Value.Should().Be(85m);
    }

    [Fact]
    public void For_MatchesTheYearAndThePeriodEnd()
    {
        var rows = Rows(AnnualFactsMetric.Revenue, Figure(2025, 90m, comparable: false));

        rows.For(Issuer, AnnualFactsMetric.Revenue, 2025, new DateOnly(2025, 12, 31))!
            .Value.Should()
            .Be(90m, "a statement shows a part year whose period it is anchored to");
        rows.For(Issuer, AnnualFactsMetric.Revenue, 2025, new DateOnly(2025, 9, 30))
            .Should()
            .BeNull();
        rows.For(Issuer, AnnualFactsMetric.Revenue, 2024, new DateOnly(2025, 12, 31))
            .Should()
            .BeNull();
    }

    [Fact]
    public void SplitKind_StatedRowTakesTheHostsClassificationAndOtherFactsTheirConcepts()
    {
        var rows = Rows(
            AnnualFactsMetric.DilutedEps,
            Figure(2025, 4m, split: FactSplitKind.PerShare) with
            {
                Unit = "USD/shares",
            }
        );
        var stated = rows.Annual(Issuer, AnnualFactsMetric.DilutedEps).Single();
        var shares = Filed(2025, SecFiscalPeriod.FullYear, 1_000m);
        shares.Unit = "shares";

        rows.SplitKind(stated, null).Should().Be(FactSplitKind.PerShare);
        rows.SplitKind(
                shares,
                new FinancialConceptAliases.ConceptRef(
                    FactTaxonomy.UsGaap,
                    "WeightedAverageNumberOfDilutedSharesOutstanding"
                )
            )
            .Should()
            .Be(FactSplitKind.StatedShareCount);
    }

    [Fact]
    public void IsSignCorrected_ReadsTheFiguresFlag()
    {
        var rows = Rows(
            AnnualFactsMetric.NetIncome,
            Figure(2025, -5m, flags: AnnualFactFlags.SignCorrected),
            Figure(2024, 7m)
        );
        var annual = rows.Annual(Issuer, AnnualFactsMetric.NetIncome);

        rows.IsSignCorrected(annual.Single(row => row.FiscalYear == 2025)).Should().BeTrue();
        rows.IsSignCorrected(annual.Single(row => row.FiscalYear == 2024)).Should().BeFalse();
        rows.IsSignCorrected(Filed(2025, SecFiscalPeriod.FullYear, 1m)).Should().BeFalse();
    }

    [Fact]
    public void StatedFigureOf_ComparedStatedRow_GivesItsFigureAndAStoredFactNone()
    {
        // A comparison reader outside the tools takes a stated row's provenance from its figure, whose filed date
        // may be empty, never from the row's own date.
        var figure = Figure(2025, 90m) with
        {
            FiledDate = null,
        };
        var rows = Rows(AnnualFactsMetric.Revenue, figure);
        var stated = rows.Annual(Issuer, AnnualFactsMetric.Revenue).Single();
        var stored = Filed(2025, SecFiscalPeriod.FullYear, 100m);
        var comparison = new FinancialFactComparison(
            new Dictionary<Guid, FinancialFact> { [Issuer] = stated },
            new HashSet<Guid>(),
            new Dictionary<Guid, FinancialConceptAliases.ConceptRef>()
        )
        {
            Annual = rows,
        };

        comparison.StatedFigureOf(stated).Should().BeSameAs(figure);
        comparison.StatedFigureOf(stored).Should().BeNull();
    }

    [Fact]
    public async Task Read_NoReader_IsEmpty() =>
        (await AnnualFactRows.Read(null, [new EquityIssuer { Id = Issuer }]))
            .IsEmpty.Should()
            .BeTrue();

    [Fact]
    public async Task Read_SameIssuerTwice_ReadsItOnce()
    {
        var reader = Substitute.For<IAnnualFinancialFactsReader>();
        var issuer = new EquityIssuer { Id = Issuer };
        reader
            .Read(issuer, Arg.Any<CancellationToken>())
            .Returns(
                new AnnualFactsReading(
                    new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
                    {
                        [AnnualFactsMetric.Revenue] = [Figure(2025, 90m)],
                    }
                )
            );

        var rows = await AnnualFactRows.Read(reader, [issuer, issuer]);

        await reader.Received(1).Read(issuer, Arg.Any<CancellationToken>());
        rows.Annual(Issuer, AnnualFactsMetric.Revenue).Should().ContainSingle();
    }
}
