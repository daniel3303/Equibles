using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The depreciation-and-amortization alias reads one total a fiscal year. The filed figures are in
/// millions: McDonald's tags the total beside a slice of it (FY2025: 2,199 against 457), AES the
/// total beside the same charge with the other sign, Entergy the total beside the broader
/// accretion-net figure, and Microsoft no total at all, only depreciation and amortization of
/// intangible assets (FY2026: 34,300 plus 4,700). A fact under the <see cref="Constructed"/>
/// accession is made up for its test.
/// </summary>
public class DepreciationTotalTests
{
    private static readonly Guid DepletionTotal = Guid.NewGuid();
    private static readonly Guid AccretionTotal = Guid.NewGuid();
    private static readonly Guid PlainTotal = Guid.NewGuid();
    private static readonly Guid RespelledPlainTotal = Guid.NewGuid();
    private static readonly Guid Depreciation = Guid.NewGuid();
    private static readonly Guid Amortization = Guid.NewGuid();
    private static readonly Guid ImpairmentLine = Guid.NewGuid();
    private static readonly Guid ImpairmentAddBack = Guid.NewGuid();
    private static readonly Guid IfrsExpenseTotal = Guid.NewGuid();
    private static readonly Guid IfrsAddBackTotal = Guid.NewGuid();
    private static readonly Guid IfrsDepreciationAddBack = Guid.NewGuid();
    private static readonly Guid IfrsDepreciationExpense = Guid.NewGuid();
    private static readonly Guid IfrsAmortisationAddBack = Guid.NewGuid();
    private static readonly Guid IfrsAmortisationExpense = Guid.NewGuid();
    private static readonly Guid IfrsAmortizationExpenseUs = Guid.NewGuid();

    private static readonly DepreciationTotal.Concepts Concepts = new([
        (DepletionTotal, FactTaxonomy.UsGaap, "DepreciationDepletionAndAmortization"),
        (AccretionTotal, FactTaxonomy.UsGaap, "DepreciationAmortizationAndAccretionNet"),
        (PlainTotal, FactTaxonomy.UsGaap, "DepreciationAndAmortization"),
        (RespelledPlainTotal, FactTaxonomy.UsGaap, "DepreciationAndAmortization"),
        (IfrsExpenseTotal, FactTaxonomy.IfrsFull, "DepreciationAndAmortisationExpense"),
        (
            IfrsAddBackTotal,
            FactTaxonomy.IfrsFull,
            "AdjustmentsForDepreciationAndAmortisationExpense"
        ),
        (Depreciation, FactTaxonomy.UsGaap, "Depreciation"),
        (Amortization, FactTaxonomy.UsGaap, "AmortizationOfIntangibleAssets"),
        (
            ImpairmentLine,
            FactTaxonomy.IfrsFull,
            "DepreciationAmortisationAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss"
        ),
        (
            ImpairmentAddBack,
            FactTaxonomy.IfrsFull,
            "AdjustmentsForDepreciationAndAmortisationExpenseAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss"
        ),
        (IfrsDepreciationAddBack, FactTaxonomy.IfrsFull, "AdjustmentsForDepreciationExpense"),
        (IfrsDepreciationExpense, FactTaxonomy.IfrsFull, "DepreciationExpense"),
        (IfrsAmortisationAddBack, FactTaxonomy.IfrsFull, "AdjustmentsForAmortisationExpense"),
        (IfrsAmortisationExpense, FactTaxonomy.IfrsFull, "AmortisationExpense"),
        (IfrsAmortizationExpenseUs, FactTaxonomy.IfrsFull, "AmortizationExpense"),
    ]);

    // The alias's own order: US GAAP totals, then the IFRS expense total before the cash-flow add-back.
    private static readonly Dictionary<Guid, int> FamilyPriority = new()
    {
        [DepletionTotal] = 0,
        [AccretionTotal] = 1,
        [PlainTotal] = 2,
        [RespelledPlainTotal] = 2,
        [IfrsExpenseTotal] = 3,
        [IfrsAddBackTotal] = 4,
    };

    private const string Constructed = "0000000000-00-000000";
    private const string McDonaldsAnnual = "0000063908-26-000035";
    private const string McDonaldsFirstQuarterReport = "0000063908-26-000051";
    private const string McDonaldsHalfYearReport = "0000063908-26-000073";
    private const string MicrosoftAnnual = "0001193125-26-323660";
    private const string MicrosoftFirstQuarterReport = "0001193125-26-436133";
    private const string WoltersKluwerAnnual = "724500TEM53I0U077B74-20251231-NL";

    // The fiscal year is the year the period ends in unless the test states another.
    private static FinancialFact Fact(
        Guid concept,
        decimal millions,
        string start,
        string end,
        string accession,
        string filed,
        int? fiscalYear = null
    )
    {
        var periodStart = DateOnly.Parse(start);
        var periodEnd = DateOnly.Parse(end);
        var annual = periodEnd.DayNumber - periodStart.DayNumber > 300;
        return new FinancialFact
        {
            Id = Guid.NewGuid(),
            FinancialConceptId = concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            Value = millions * 1_000_000m,
            FiscalYear = fiscalYear ?? periodEnd.Year,
            FiscalPeriod = annual ? SecFiscalPeriod.FullYear : SecFiscalPeriod.Q1,
            Form = annual ? DocumentType.TenK : DocumentType.TenQ,
            FiledDate = DateOnly.Parse(filed),
            AccessionNumber = accession,
        };
    }

    private static FinancialFact McDonaldsYear(Guid concept, decimal millions) =>
        Fact(concept, millions, "2025-01-01", "2025-12-31", McDonaldsAnnual, "2026-02-24");

    private static FinancialFact McDonaldsFirstQuarter(Guid concept, decimal millions) =>
        Fact(
            concept,
            millions,
            "2026-01-01",
            "2026-03-31",
            McDonaldsFirstQuarterReport,
            "2026-05-07"
        );

    private static FinancialFact McDonaldsHalfYear(Guid concept, decimal millions) =>
        Fact(concept, millions, "2026-01-01", "2026-06-30", McDonaldsHalfYearReport, "2026-08-07");

    // Microsoft's fiscal year runs July to June: FY2026 and the first quarter of FY2027.
    private static readonly FinancialFact[] MicrosoftParts =
    [
        Fact(Depreciation, 34_300m, "2025-07-01", "2026-06-30", MicrosoftAnnual, "2026-07-29"),
        Fact(Amortization, 4_700m, "2025-07-01", "2026-06-30", MicrosoftAnnual, "2026-07-29"),
        Fact(
            Depreciation,
            11_100m,
            "2026-07-01",
            "2026-09-30",
            MicrosoftFirstQuarterReport,
            "2026-10-28",
            fiscalYear: 2027
        ),
        Fact(
            Amortization,
            1_000m,
            "2026-07-01",
            "2026-09-30",
            MicrosoftFirstQuarterReport,
            "2026-10-28",
            fiscalYear: 2027
        ),
    ];

    private static List<decimal> Millions(IEnumerable<FinancialFact> facts, Guid concept) =>
        facts
            .Where(f => f.FinancialConceptId == concept)
            .OrderBy(f => f.PeriodEnd)
            .ThenBy(f => f.PeriodStart)
            .Select(f => f.Value / 1_000_000m)
            .ToList();

    [Fact]
    public void Fold_TotalBesideASlice_LeavesTheSliceOutOfTheYearAndTheQuartersAfterIt()
    {
        var (facts, _) = DepreciationTotal.Fold(
            [
                McDonaldsYear(PlainTotal, 2_199m),
                McDonaldsYear(DepletionTotal, 457m),
                McDonaldsFirstQuarter(PlainTotal, 566m),
                McDonaldsFirstQuarter(DepletionTotal, 111m),
                McDonaldsHalfYear(PlainTotal, 1_131m),
                McDonaldsHalfYear(DepletionTotal, 222m),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        Millions(facts, DepletionTotal).Should().BeEmpty();
        Millions(facts, PlainTotal).Should().Equal(2_199m, 566m, 1_131m);
    }

    [Fact]
    public void Fold_SliceStatesQuartersTheTotalDoesNot_LeavesThemAbsent()
    {
        // The year reads the total, so its quarters never read the slice: a rolling twelve months
        // would add one concept's year to the other's quarters. The total's own quarters are left
        // out of this history on purpose.
        var (facts, _) = DepreciationTotal.Fold(
            [
                McDonaldsYear(PlainTotal, 2_199m),
                McDonaldsYear(DepletionTotal, 457m),
                Fact(DepletionTotal, 121m, "2025-07-01", "2025-09-30", Constructed, "2025-11-05"),
                McDonaldsFirstQuarter(DepletionTotal, 111m),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        Millions(facts, DepletionTotal).Should().BeEmpty();
        Millions(facts, PlainTotal).Should().Equal(2_199m);
    }

    [Fact]
    public void Fold_SliceInOneYearTheOnlyTotalInTheNext_KeepsTheLaterYear()
    {
        // A constructed next year: the concept that was a slice is the only one stating it.
        var (facts, _) = DepreciationTotal.Fold(
            [
                McDonaldsYear(PlainTotal, 2_199m),
                McDonaldsYear(DepletionTotal, 457m),
                Fact(DepletionTotal, 2_260m, "2026-01-01", "2026-12-31", Constructed, "2027-02-23"),
                Fact(DepletionTotal, 566m, "2026-01-01", "2026-03-31", Constructed, "2026-05-07"),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        Millions(facts, DepletionTotal).Should().Equal(566m, 2_260m);
    }

    [Fact]
    public void Fold_RespelledConcept_IsJudgedAsTheTagItRespells()
    {
        // A respelled concept is a separate row with its own id; it is still the plain total.
        var (facts, _) = DepreciationTotal.Fold(
            [McDonaldsYear(RespelledPlainTotal, 2_199m), McDonaldsYear(DepletionTotal, 457m)],
            [],
            Concepts,
            FamilyPriority
        );

        facts.Should().ContainSingle().Which.FinancialConceptId.Should().Be(RespelledPlainTotal);
    }

    [Fact]
    public void Fold_TotalBelowTheAccretionNetFigure_KeepsBoth()
    {
        // Entergy FY2025: the accretion-net figure adds accretion to the same charge, so the
        // total under it is no slice and the alias's own order still picks it.
        const string entergyAnnual = "0000065984-26-000174";
        var (facts, priority) = DepreciationTotal.Fold(
            [
                Fact(
                    DepletionTotal,
                    2_305.6m,
                    "2025-01-01",
                    "2025-12-31",
                    entergyAnnual,
                    "2026-02-19"
                ),
                Fact(
                    AccretionTotal,
                    2_537.1m,
                    "2025-01-01",
                    "2025-12-31",
                    entergyAnnual,
                    "2026-02-19"
                ),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        facts.Should().HaveCount(2);
        FinancialFactSeriesShaper.PickBestFact(facts, priority).Value.Should().Be(2_305_600_000m);
    }

    [Fact]
    public void Fold_AccretionNetWithTheOtherSign_ReadsTheTotal()
    {
        // AES FY2025 tags the charge as 1,457 and, under the accretion-net concept, as -1,457.
        const string aesAnnual = "0000874761-26-000063";
        var (facts, priority) = DepreciationTotal.Fold(
            [
                Fact(AccretionTotal, -1_457m, "2025-01-01", "2025-12-31", aesAnnual, "2026-03-02"),
                Fact(PlainTotal, 1_457m, "2025-01-01", "2025-12-31", aesAnnual, "2026-03-02"),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        FinancialFactSeriesShaper.PickBestFact(facts, priority).Value.Should().Be(1_457_000_000m);
    }

    [Fact]
    public void Fold_TotalWithTheOtherSignBesideAccretionNet_ReadsTheAccretionNetFigure()
    {
        // Constructed: a total that states no charge gives way to the accretion-net figure.
        var (facts, priority) = DepreciationTotal.Fold(
            [
                Fact(DepletionTotal, -900m, "2025-01-01", "2025-12-31", Constructed, "2026-03-02"),
                Fact(AccretionTotal, 900m, "2025-01-01", "2025-12-31", Constructed, "2026-03-02"),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        FinancialFactSeriesShaper.PickBestFact(facts, priority).Value.Should().Be(900_000_000m);
    }

    [Fact]
    public void Fold_NoTotalTagged_SumsDepreciationAndAmortizationOfIntangibles()
    {
        var (facts, priority) = DepreciationTotal.Fold(
            [],
            MicrosoftParts,
            Concepts,
            FamilyPriority
        );

        Millions(facts, DepreciationTotal.ConceptId).Should().Equal(39_000m, 12_100m);
        facts.Should().OnlyContain(fact => DepreciationTotal.IsSum(fact));
        priority[DepreciationTotal.ConceptId].Should().Be(int.MaxValue);
    }

    [Fact]
    public void Fold_YearTheAliasStates_GetsNoSumNorDoesTheOpenYearAfterIt()
    {
        // Constructed: a total tagged for the year the parts state. One measure a fiscal year, so
        // the total stands, and the quarter after it waits for its own annual report, where a
        // total may be tagged again.
        var (facts, _) = DepreciationTotal.Fold(
            [Fact(PlainTotal, 38_534m, "2025-07-01", "2026-06-30", Constructed, "2026-07-29")],
            MicrosoftParts,
            Concepts,
            FamilyPriority
        );

        Millions(facts, PlainTotal).Should().Equal(38_534m);
        Millions(facts, DepreciationTotal.ConceptId).Should().BeEmpty();
    }

    [Fact]
    public void Fold_TotalStoppedAndTheYearClosedOnItsParts_SumsThatYear()
    {
        // Constructed: a total tagged the year before. This year closed with the two parts and no
        // total, so the filer has stopped tagging it: the year reads the sum, and so does the
        // quarter after it.
        var (facts, _) = DepreciationTotal.Fold(
            [Fact(PlainTotal, 34_153m, "2024-07-01", "2025-06-30", Constructed, "2025-07-30")],
            MicrosoftParts,
            Concepts,
            FamilyPriority
        );

        Millions(facts, DepreciationTotal.ConceptId).Should().Equal(39_000m, 12_100m);
    }

    [Fact]
    public void Fold_DepreciationAlone_SumsNothing()
    {
        // A filer that states depreciation and no amortization of intangibles: one part is no total.
        var (facts, priority) = DepreciationTotal.Fold(
            [],
            MicrosoftParts.Where(f => f.FinancialConceptId == Depreciation).ToList(),
            Concepts,
            FamilyPriority
        );

        facts.Should().BeEmpty();
        priority.Should().NotContainKey(DepreciationTotal.ConceptId);
    }

    private const string SpotifyAnnual = "0001628280-26-006874";
    private const string WppAnnual = "0001628280-26-019643";

    [Fact]
    public void Fold_IfrsAddBacksOfBothParts_SumsThem()
    {
        // Spotify's 20-F FY2025 adds back 79M of depreciation and 23M of amortisation and tags no total.
        var (facts, _) = DepreciationTotal.Fold(
            [],
            [
                Fact(
                    IfrsDepreciationAddBack,
                    79m,
                    "2025-01-01",
                    "2025-12-31",
                    SpotifyAnnual,
                    "2026-02-10"
                ),
                Fact(
                    IfrsAmortisationAddBack,
                    23m,
                    "2025-01-01",
                    "2025-12-31",
                    SpotifyAnnual,
                    "2026-02-10"
                ),
            ],
            Concepts,
            FamilyPriority
        );

        Millions(facts, DepreciationTotal.ConceptId).Should().Equal(102m);
        facts.Should().OnlyContain(fact => DepreciationTotal.IsSum(fact));
    }

    [Fact]
    public void Fold_IfrsExpensesBesideTheirAddBacks_PairsLikeWithLike()
    {
        // Constructed: one filing tags both parts as expenses and as add-backs, the add-backs higher
        // (capitalised depreciation). The sum adds the add-backs, never one part's expense to the
        // other's add-back.
        var (facts, _) = DepreciationTotal.Fold(
            [],
            [
                Fact(
                    IfrsDepreciationExpense,
                    600m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-01"
                ),
                Fact(
                    IfrsDepreciationAddBack,
                    680m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-01"
                ),
                Fact(
                    IfrsAmortisationExpense,
                    8m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-01"
                ),
                Fact(
                    IfrsAmortisationAddBack,
                    9m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-01"
                ),
            ],
            Concepts,
            FamilyPriority
        );

        Millions(facts, DepreciationTotal.ConceptId).Should().Equal(689m);
    }

    [Fact]
    public void Fold_IfrsDepreciationAlone_ReadsNothing()
    {
        // WPP's 20-F FY2025 adds back 142M of depreciation beside no amortisation part and no total:
        // one part is no total, so the year has no figure.
        var (facts, _) = DepreciationTotal.Fold(
            [],
            [
                Fact(
                    IfrsDepreciationAddBack,
                    142m,
                    "2025-01-01",
                    "2025-12-31",
                    WppAnnual,
                    "2026-03-18"
                ),
            ],
            Concepts,
            FamilyPriority
        );

        facts.Should().BeEmpty();
    }

    [Fact]
    public void Fold_IfrsExpenseSliceBesideLargerAddBackTotal_DropsTheSlice()
    {
        // Ero Copper FY2025: 1.54M on the income statement beside 115.71M on the cash-flow add-back.
        var (facts, priority) = DepreciationTotal.Fold(
            [
                Fact(
                    IfrsExpenseTotal,
                    1.54m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-03-06"
                ),
                Fact(
                    IfrsAddBackTotal,
                    115.71m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-03-06"
                ),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        Millions(facts, IfrsExpenseTotal).Should().BeEmpty();
        FinancialFactSeriesShaper.PickBestFact(facts, priority).Value.Should().Be(115_710_000m);
    }

    [Fact]
    public void Fold_IfrsAddBackSmallerThanExpenseTotal_KeepsTheExpenseTotal()
    {
        // Bradesco FY2025: 7,063.27M expense total beside a smaller 2,445.48M cash-flow add-back.
        var (facts, priority) = DepreciationTotal.Fold(
            [
                Fact(
                    IfrsExpenseTotal,
                    7_063.27m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-03-10"
                ),
                Fact(
                    IfrsAddBackTotal,
                    2_445.48m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-03-10"
                ),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        Millions(facts, IfrsAddBackTotal).Should().BeEmpty();
        FinancialFactSeriesShaper.PickBestFact(facts, priority).Value.Should().Be(7_063_270_000m);
    }

    [Fact]
    public void Fold_IfrsExpenseNegativeBesidePositiveAddBack_ReadsThePositiveAddBack()
    {
        // Sabesp FY2025: -2,208.76M expense beside +2,208.76M cash-flow add-back.
        var (facts, priority) = DepreciationTotal.Fold(
            [
                Fact(
                    IfrsExpenseTotal,
                    -2_208.76m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-28"
                ),
                Fact(
                    IfrsAddBackTotal,
                    2_208.76m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-28"
                ),
            ],
            [],
            Concepts,
            FamilyPriority
        );

        Millions(facts, IfrsExpenseTotal).Should().BeEmpty();
        FinancialFactSeriesShaper.PickBestFact(facts, priority).Value.Should().Be(2_208_760_000m);
    }

    [Fact]
    public void Fold_IfrsMixedAddBackAndExpenseParts_SumsNothing()
    {
        // Patria FY2025 tags its cash-flow depreciation add-back (46.35M) beside an income-statement
        // amortisation expense (39.71M); mixing kinds can double-count amortisation already inside
        // the add-back, and StatesBothParts refuses mixed kinds too.
        var (facts, _) = DepreciationTotal.Fold(
            [],
            [
                Fact(
                    IfrsDepreciationAddBack,
                    46.35m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-03-20"
                ),
                Fact(
                    IfrsAmortisationExpense,
                    39.71m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-03-20"
                ),
            ],
            Concepts,
            FamilyPriority
        );

        facts.Should().BeEmpty();
        DepreciationTotal
            .StatesBothParts(part =>
                part.Taxonomy == FactTaxonomy.IfrsFull
                && part.Tag is "AdjustmentsForDepreciationExpense" or "AmortisationExpense"
            )
            .Should()
            .BeFalse();
        DepreciationTotal
            .StatesBothParts(part =>
                part.Taxonomy == FactTaxonomy.IfrsFull
                && part.Tag is "DepreciationExpense" or "AmortizationExpense"
            )
            .Should()
            .BeTrue();
    }

    [Fact]
    public void Fold_ZeroAddBackBesidePositiveExpenseParts_SumsThePositiveExpenses()
    {
        var (facts, _) = DepreciationTotal.Fold(
            [],
            [
                Fact(
                    IfrsDepreciationAddBack,
                    0m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-01"
                ),
                Fact(
                    IfrsAmortisationAddBack,
                    10m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-01"
                ),
                Fact(
                    IfrsDepreciationExpense,
                    60m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-01"
                ),
                Fact(
                    IfrsAmortizationExpenseUs,
                    15m,
                    "2025-01-01",
                    "2025-12-31",
                    Constructed,
                    "2026-04-01"
                ),
            ],
            Concepts,
            FamilyPriority
        );

        Millions(facts, DepreciationTotal.ConceptId).Should().Equal(75m);
    }

    [Fact]
    public void ForStatement_TotalBesideASlice_DropsTheSliceFromTheStatement()
    {
        var total = McDonaldsYear(PlainTotal, 2_199m);
        var slice = McDonaldsYear(DepletionTotal, 457m);
        var otherLine = McDonaldsYear(Guid.NewGuid(), 9_500m);
        var (folded, _) = DepreciationTotal.Fold([total, slice], [], Concepts, FamilyPriority);

        var statement = DepreciationTotal.ForStatement(
            [slice, total, otherLine],
            2025,
            folded,
            Concepts
        );

        statement.Should().Equal(total, otherLine);
    }

    [Fact]
    public void ForStatement_NoTotalTagged_AddsTheFiscalYearsSums()
    {
        var otherLine = Fact(
            Guid.NewGuid(),
            136_162m,
            "2025-07-01",
            "2026-06-30",
            MicrosoftAnnual,
            "2026-07-29"
        );
        var (folded, _) = DepreciationTotal.Fold([], MicrosoftParts, Concepts, FamilyPriority);

        var statement = DepreciationTotal.ForStatement([otherLine], 2026, folded, Concepts);

        Millions(statement, DepreciationTotal.ConceptId).Should().Equal(39_000m);
        statement.Should().Contain(otherLine);
    }

    [Fact]
    public void ForStatement_DimensionalFactOfASlice_PassesThrough()
    {
        // A segment's figure is evidence a statement measures with; only consolidated slices go.
        var total = McDonaldsYear(PlainTotal, 2_199m);
        var slice = McDonaldsYear(DepletionTotal, 457m);
        var segment = McDonaldsYear(DepletionTotal, 120m);
        segment.DimensionsKey = "a3f1";
        var (folded, _) = DepreciationTotal.Fold([total, slice], [], Concepts, FamilyPriority);

        var statement = DepreciationTotal.ForStatement([slice, segment], 2025, folded, Concepts);

        statement.Should().ContainSingle().Which.Should().BeSameAs(segment);
    }

    // Wolters Kluwer's FY2025 report tags its charge only as the cash-flow add-back that includes
    // impairment: 477M.
    private static FinancialFact WoltersKluwerYear(Guid concept, decimal millions) =>
        Fact(concept, millions, "2025-01-01", "2025-12-31", WoltersKluwerAnnual, "2026-03-18");

    [Fact]
    public void Fold_OnlyALineWithImpairment_ReadsItAsIncludingImpairment()
    {
        var (facts, priority) = DepreciationTotal.Fold(
            [],
            [WoltersKluwerYear(ImpairmentAddBack, 477m)],
            Concepts,
            FamilyPriority
        );

        var picked = FinancialFactSeriesShaper.PickBestFact(facts, priority);
        picked.Value.Should().Be(477_000_000m);
        DepreciationTotal.IsImpairmentInclusive(picked).Should().BeTrue();
        DepreciationTotal.MarkerFor(picked).Should().Be(DepreciationTotal.ImpairmentMarker);
        DepreciationTotal.NoteFor(picked).Should().Be(DepreciationTotal.ImpairmentNote);
    }

    [Fact]
    public void Fold_TotalBesideALineWithImpairment_KeepsTheTotal()
    {
        var (facts, _) = DepreciationTotal.Fold(
            [WoltersKluwerYear(PlainTotal, 420m)],
            [WoltersKluwerYear(ImpairmentAddBack, 477m)],
            Concepts,
            FamilyPriority
        );

        facts.Should().ContainSingle().Which.FinancialConceptId.Should().Be(PlainTotal);
    }

    [Fact]
    public void Fold_PartsBesideALineWithImpairment_ReadsTheSum()
    {
        var (facts, _) = DepreciationTotal.Fold(
            [],
            [
                WoltersKluwerYear(Depreciation, 300m),
                WoltersKluwerYear(Amortization, 150m),
                WoltersKluwerYear(ImpairmentAddBack, 477m),
            ],
            Concepts,
            FamilyPriority
        );

        facts
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<FinancialFact>(f => DepreciationTotal.IsSum(f) && f.Value == 450_000_000m);
    }

    [Fact]
    public void Fold_StatementLineBesideTheAddBack_ReadsTheStatementLine()
    {
        var (facts, _) = DepreciationTotal.Fold(
            [],
            [WoltersKluwerYear(ImpairmentAddBack, 477m), WoltersKluwerYear(ImpairmentLine, 481m)],
            Concepts,
            FamilyPriority
        );

        facts.Should().ContainSingle().Which.Value.Should().Be(481_000_000m);
    }

    [Fact]
    public void ForStatement_LineWithImpairment_JoinsItsYearOnly()
    {
        var (folded, _) = DepreciationTotal.Fold(
            [],
            [
                WoltersKluwerYear(ImpairmentAddBack, 477m),
                Fact(
                    ImpairmentAddBack,
                    455m,
                    "2024-01-01",
                    "2024-12-31",
                    WoltersKluwerAnnual,
                    "2026-03-18"
                ),
            ],
            Concepts,
            FamilyPriority
        );

        var statement = DepreciationTotal.ForStatement([], 2025, folded, Concepts);

        statement.Should().ContainSingle().Which.Value.Should().Be(477_000_000m);
    }

    // Legrand's FY2025 report states the charge only in four lines of its own, 409.1M in all
    // (ReportedDepreciationParts).
    private static FinancialFact LegrandReportedSum() =>
        Fact(
            DepreciationTotal.ImpairmentInclusiveSumConceptId,
            409.1m,
            "2025-01-01",
            "2025-12-31",
            "969500XXRPGD7HCAFA90-20251231-FR",
            "2026-04-09"
        );

    [Fact]
    public void Fold_ReportedSumInAYearNothingStates_ReadsItAsASumWithImpairment()
    {
        var (facts, priority) = DepreciationTotal.Fold(
            [],
            [],
            Concepts,
            FamilyPriority,
            [LegrandReportedSum()]
        );

        var picked = FinancialFactSeriesShaper.PickBestFact(facts, priority);
        picked.Value.Should().Be(409_100_000m);
        DepreciationTotal.IsSum(picked).Should().BeTrue();
        DepreciationTotal.IsImpairmentInclusive(picked).Should().BeTrue();
        DepreciationTotal.IsStandIn(picked).Should().BeTrue();
    }

    [Fact]
    public void Fold_ReportedSumInAYearTheAliasStates_KeepsTheTotal()
    {
        // Constructed: a total tagged for the year the lines state.
        var total = Fact(PlainTotal, 400m, "2025-01-01", "2025-12-31", Constructed, "2026-04-09");

        var (facts, _) = DepreciationTotal.Fold(
            [total],
            [],
            Concepts,
            FamilyPriority,
            [LegrandReportedSum()]
        );

        facts.Should().ContainSingle().Which.Should().BeSameAs(total);
    }

    [Fact]
    public void Fold_ReportedSumBesideATaggedLineWithImpairment_ReadsTheTaggedLine()
    {
        var (facts, _) = DepreciationTotal.Fold(
            [],
            [WoltersKluwerYear(ImpairmentAddBack, 477m)],
            Concepts,
            FamilyPriority,
            [LegrandReportedSum()]
        );

        facts.Should().ContainSingle().Which.Value.Should().Be(477_000_000m);
    }
}
