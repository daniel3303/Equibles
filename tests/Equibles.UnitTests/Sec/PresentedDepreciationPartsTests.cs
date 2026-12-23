using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The depreciation and amortization a filing's own cash-flow statement adds back in two lines, and how the alias reads
/// it. The statements are the filings' own as-reported payloads (TestAssets/ReportedStatements/Presented), cut to their
/// operating and investing sections; figures are in USD millions.
/// </summary>
public class PresentedDepreciationPartsTests
{
    private const string AmdAnnual = "0000002488-26-000018";
    private const string FixAnnual = "0001104659-26-017530";
    private const string FixFirstQuarter = "0001104659-26-047689";
    private const string Constructed = "0000000000-00-000000";

    private static readonly Dictionary<string, Guid> Ids = new[]
    {
        "DepreciationDepletionAndAmortization",
        "DepreciationAndAmortization",
        "Depreciation",
        "OtherDepreciationAndAmortization",
        "AmortizationOfIntangibleAssets",
        "AdjustmentForAmortization",
    }.ToDictionary(tag => tag, _ => Guid.NewGuid());

    private static readonly Dictionary<Guid, string> Tags = Ids.ToDictionary(
        pair => pair.Value,
        pair => pair.Key
    );

    private static readonly DepreciationTotal.Concepts Concepts = new(
        Ids.Select(pair => (pair.Value, FactTaxonomy.UsGaap, pair.Key))
    );

    private static readonly Dictionary<Guid, int> FamilyPriority = new()
    {
        [Ids["DepreciationDepletionAndAmortization"]] = 0,
        [Ids["DepreciationAndAmortization"]] = 1,
    };

    private static ReportedStatementPayload Statement(string name) =>
        JsonSerializer.Deserialize<ReportedStatementPayload>(
            File.ReadAllText(
                Path.Combine("TestAssets", "ReportedStatements", "Presented", name + ".json")
            )
        );

    private static FinancialFact Fact(
        string tag,
        decimal millions,
        string start,
        string end,
        string accession,
        int fiscalYear = 2025
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            FinancialConceptId = Ids[tag],
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            Value = millions * 1_000_000m,
            FiscalYear = fiscalYear,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            FiledDate = new DateOnly(2026, 2, 19),
            AccessionNumber = accession,
        };

    private static FinancialFact Amd(string tag, decimal millions) =>
        Fact(tag, millions, "2024-12-29", "2025-12-27", AmdAnnual);

    private static FinancialFact Fix(string tag, decimal millions, string accession = FixAnnual) =>
        Fact(tag, millions, "2025-01-01", "2025-12-31", accession);

    // AMD's 10-K states two lines on its cash-flow statement and smaller figures in its notes.
    private static readonly FinancialFact[] AmdNotes =
    [
        Amd("Depreciation", 521m),
        Amd("AmortizationOfIntangibleAssets", 2_300m),
    ];

    private static readonly FinancialFact[] AmdLines =
    [
        Amd("OtherDepreciationAndAmortization", 750m),
        Amd("AdjustmentForAmortization", 2_254m),
    ];

    private static readonly FinancialFact[] FixLines =
    [
        Fix("Depreciation", 62.379m),
        Fix("AmortizationOfIntangibleAssets", 79.58m),
    ];

    private static List<FinancialFact> Sums(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> totals,
        ReportedStatementPayload statement,
        long scale
    ) => PresentedDepreciationParts.Sums(facts, totals, Tags, _ => [(statement, scale)]);

    private static List<FinancialFact> Sums(params FinancialFact[] fixTotals) =>
        Sums(FixLines, fixTotals, Statement("fix-10k-2025-cashflow"), 1_000);

    private static List<decimal> Fold(
        IReadOnlyCollection<FinancialFact> totals,
        IReadOnlyCollection<FinancialFact> parts,
        IReadOnlyCollection<FinancialFact> presented
    )
    {
        var (facts, _) = DepreciationTotal.Fold(totals, parts, Concepts, FamilyPriority, presented);
        return facts.OrderBy(f => f.PeriodEnd).Select(f => f.Value / 1_000_000m).ToList();
    }

    [Fact]
    public void Sums_TwoLinesOnTheStatementAndSmallerNotes_AddsTheTwoLines()
    {
        var sums = Sums(
            [.. AmdNotes, .. AmdLines],
            [],
            Statement("amd-10k-2025-cashflow"),
            1_000_000
        );

        sums.Should().ContainSingle().Which.Value.Should().Be(3_004_000_000m);
    }

    [Fact]
    public void Fold_NotesSmallerThanTheStatement_ReadsTheStatementAsASum()
    {
        var presented = Sums(
            [.. AmdNotes, .. AmdLines],
            [],
            Statement("amd-10k-2025-cashflow"),
            1_000_000
        );

        var (facts, _) = DepreciationTotal.Fold([], AmdNotes, Concepts, FamilyPriority, presented);

        var fact = facts.Should().ContainSingle().Subject;
        fact.Value.Should().Be(3_004_000_000m);
        DepreciationTotal.IsSum(fact).Should().BeTrue();
    }

    [Fact]
    public void Fold_ATotalThatRepeatsTheDepreciationLine_ReadsBothLines()
    {
        var total = Fix("DepreciationAndAmortization", 62.4m);

        Fold([total], FixLines, Sums(total)).Should().Equal(141.959m);
    }

    // Its first 2026 10-Q stamps a quarter's parts (14.01 and 20.115) with the whole of 2025.
    [Fact]
    public void Fold_AQuartersPartsStampedWithTheYear_NeverReplaceTheStatement()
    {
        FinancialFact[] misstamped =
        [
            Fix("Depreciation", 14.01m, FixFirstQuarter),
            Fix("AmortizationOfIntangibleAssets", 20.115m, FixFirstQuarter),
        ];

        Fold([], [.. FixLines, .. misstamped], Sums()).Should().Equal(141.959m);
    }

    [Fact]
    public void Sums_ATrueTotalAnyFilingStates_GivesNothing()
    {
        Sums(Fix("DepreciationAndAmortization", 150m, Constructed)).Should().BeEmpty();
    }

    // The line may hold other amortization already, so a total equal to it can be the whole charge.
    [Fact]
    public void Sums_ATotalEqualToALineNotTaggedAsDepreciationAlone_GivesNothing()
    {
        Sums(
                AmdLines,
                [Amd("DepreciationAndAmortization", 750m)],
                Statement("amd-10k-2025-cashflow"),
                1_000_000
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void Sums_AThirdLineOfTheCharge_GivesNothing()
    {
        var statement = Statement("fix-10k-2025-cashflow");
        statement.Rows.Insert(
            3,
            new ReportedStatementRow
            {
                Taxonomy = "fix",
                Concept = "DepreciationOfRentalFleet",
                Label = "Depreciation of rental fleet",
                Values = [1_000m, 900m, 800m],
            }
        );

        Sums(FixLines, [], statement, 1_000).Should().BeEmpty();
    }

    // The amortization of a note may already be inside the statement's one line.
    [Fact]
    public void Sums_AnAmortizationOnlyANoteStates_GivesNothing()
    {
        var statement = Statement("fix-10k-2025-cashflow");
        statement.Rows.RemoveAll(row => row.Concept == "AmortizationOfIntangibleAssets");

        Sums(FixLines, [], statement, 1_000).Should().BeEmpty();
    }

    // The nine-month total has no sum, so dropping the year's totals would leave it empty.
    [Fact]
    public void Fold_AYearTheSumsDoNotCover_KeepsItsStatedTotals()
    {
        var annual = Fix("DepreciationAndAmortization", 62.4m);
        var nineMonths = Fact(
            "DepreciationAndAmortization",
            45m,
            "2025-01-01",
            "2025-09-30",
            Constructed
        );

        Fold([annual, nineMonths], [], Sums(annual)).Should().Equal(45m, 62.4m);
    }

    // After a year with its own total, the next year's sums wait for its annual report, so a first quarter's total that
    // repeats its depreciation line stays rather than leave the quarter empty.
    [Fact]
    public void Fold_AQuarterAfterAStatedYear_KeepsItsTotalUntilTheAnnualReport()
    {
        var priorYear = Fix("DepreciationAndAmortization", 150m, Constructed);
        var quarter = Fact(
            "DepreciationAndAmortization",
            14.01m,
            "2026-01-01",
            "2026-03-31",
            FixFirstQuarter,
            2026
        );
        var presentedQuarter = Fact(
            "Depreciation",
            34.125m,
            "2026-01-01",
            "2026-03-31",
            FixFirstQuarter,
            2026
        );
        presentedQuarter.FinancialConceptId = PresentedDepreciationParts.ConceptId;

        Fold([priorYear, quarter], [], [presentedQuarter]).Should().Equal(150m, 14.01m);
    }

    // A single quarter's total derives from the year-to-date sums, so it leaves with the year.
    [Fact]
    public void Fold_AQuarterTotalInsideAReplacedYear_LeavesWithIt()
    {
        var annual = Fix("DepreciationAndAmortization", 62.4m);
        var quarter = Fact(
            "DepreciationAndAmortization",
            16m,
            "2025-10-01",
            "2025-12-31",
            Constructed
        );

        Fold([annual, quarter], [], Sums(annual)).Should().Equal(141.959m);
    }
}
