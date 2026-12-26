using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.UnitTests.Esef;

// Each recorded report keeps its main lines and the figures dated after its last full year; see TestAssets/Esef/README.md.
public class EsefReportYearTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Dividend =
        "DividendsProposedOrDeclaredBeforeFinancialStatementsAuthorisedForIssueButNotRecognisedAsDistributionToOwners";
    private static readonly DateOnly Start = new(2025, 1, 1);
    private static readonly DateOnly End = new(2025, 12, 31);
    private static readonly DateOnly Filed = new(2026, 3, 5);

    [Theory]
    // A dividend declared after the year, on its own day.
    [InlineData("aviva-2025", "2025-12-31")]
    // Month ends instead of the 52-week end.
    [InlineData("greencore-2024", "2024-09-27")]
    [InlineData("go-ahead-2022", "2022-07-02")]
    // Mistyped years and days.
    [InlineData("clas-ohlson-2024", "2024-04-30")]
    [InlineData("castellum-2022", "2022-12-31")]
    [InlineData("hana-tour-2022", "2022-12-31")]
    [InlineData("juventus-2024", "2024-06-30")]
    [InlineData("morrison-2023", "2023-10-29")]
    // Income statement columns shifted by a year.
    [InlineData("selcodis-2023", null)]
    // The balance sheet stands on another day than the flows end.
    [InlineData("de-la-rue-2022", null)]
    [InlineData("rank-2026", null)]
    [InlineData("wickes-2021", null)]
    // Half-years and a year of eighteen months that state the last full year beside them.
    [InlineData("amigo-2025", null)]
    [InlineData("newcap-2023", null)]
    [InlineData("seed-capital-2023", null)]
    [InlineData("tinc-2023", null)]
    // The register states a filing day a year too early, so the real year lies after it.
    [InlineData("victrex-2024", null)]
    public void Find_RecordedReport_TakesTheYearOnlyWhenTheLaterFiguresAreNoStatement(
        string report,
        string expected
    )
    {
        var (facts, filed) = Recorded(report);

        var year = EsefReportYear.Find(facts, Lei, filed);

        (year?.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Should().Be(expected);
        facts.Should().Contain(fact => fact.PeriodEnd > (year == null ? default : year.End));
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void Find_BalanceLinesOnOneLaterDay_StandUpToFour(int lines, bool stands)
    {
        var day = new DateOnly(2026, 1, 31);
        var later = Enumerable.Range(0, lines).Select(line => Balance($"Line{line}", day)).ToList();

        Finds([.. Statement(), .. later]).Should().Be(stands);
        // Repeated values of the same lines, and a second later day, are no further lines of that day.
        Finds([.. Statement(), .. later, .. later, Balance("Other", day.AddDays(1))])
            .Should()
            .Be(stands);
    }

    [Theory]
    [InlineData(4, "2025-01-02", true)]
    [InlineData(5, "2025-01-02", false)]
    // A year's own flows typed to a later end begin on its first day.
    [InlineData(13, "2025-01-01", true)]
    public void Find_FlowsBegunAfterTheFirstDay_StandUpToFour(int lines, string start, bool stands)
    {
        var later = Enumerable
            .Range(0, lines)
            .Select(line => Flow($"Line{line}", DateOnly.Parse(start), new(2026, 1, 31)));

        Finds([.. Statement(), .. later]).Should().Be(stands);
    }

    [Theory]
    [InlineData("Assets")]
    [InlineData("EquityAndLiabilities")]
    public void Find_TotalAssetsOnALaterDay_DescribesAnotherPeriod(string tag)
    {
        var day = new DateOnly(2026, 2, 1);

        Finds([.. Statement(), Balance(tag, day)]).Should().BeFalse();
        Finds([.. Statement(), Flow(tag, day, day)]).Should().BeFalse();
    }

    [Fact]
    public void Find_DeclaredDividends_AreNotCounted() =>
        Finds([
                .. Statement(),
                .. Enumerable
                    .Range(0, 9)
                    .SelectMany(line =>
                        new[]
                        {
                            Balance($"{Dividend}{line}", new(2026, 3, 2)),
                            Flow($"{Dividend}{line}", new(2026, 1, 1), new(2026, 3, 2)),
                        }
                    ),
            ])
            .Should()
            .BeTrue();

    [Fact]
    public void Find_YearWithoutItsOwnStatement_IsNoYear()
    {
        var later = Balance(Dividend, new(2026, 3, 2));

        Finds([Flow("ProfitLoss", Start, End), Balance("Equity", End), later]).Should().BeFalse();
        Finds([Flow("Revenue", Start, End), Balance("Assets", End), later]).Should().BeFalse();
        EsefReportYear
            .Find([.. Statement(), later], Lei, End.AddDays(-1))
            .Should()
            .BeNull("the year had not ended on the filing day");
    }

    [Fact]
    public void Prove_CatalogueDateOfOneLaterFigure_GivesTheReportsOwnYear()
    {
        var declared = new DateOnly(2026, 3, 2);
        List<ParsedXbrlFact> facts = [.. Statement(), Balance(Dividend, declared)];

        EsefAnnualPeriod.Prove(facts, Lei, declared, Filed).Should().Be(End);
        EsefAnnualPeriod.Prove(facts, Lei, End, Filed).Should().Be(End);
        EsefAnnualPeriod.IsProven(facts, Lei, declared).Should().BeFalse();
    }

    [Theory]
    [InlineData("EsefAnnualReport", "2022-12-31", "2023-04-04", "2022-12-31")]
    [InlineData("EsefAnnualReport", "2032-12-31", "2023-04-04", "2023-04-04")]
    [InlineData("EsefAnnualReport", "2023-04-04", "2023-04-04", "2023-04-04")]
    [InlineData("EsefAnnualReport", null, "2023-04-04", "2023-04-04")]
    [InlineData("EsefAnnualReport", "2022-12-31", null, "2022-12-31")]
    [InlineData("EsefAnnualReport", null, null, null)]
    [InlineData("EsefReport", "2022-12-31", "2023-04-04", "2023-04-04")]
    [InlineData("EsefReport", "2022-12-31", null, null)]
    [InlineData("EsefReport", "2022-12-31", "9999-12-31", null)]
    public void FigureCutoff_UsesOnlyAvailableBounds(
        string form,
        string period,
        string filing,
        string expected
    )
    {
        static DateOnly Day(string value) =>
            value == null ? default : DateOnly.Parse(value, CultureInfo.InvariantCulture);
        var cutoff = EsefReportYear.FigureCutoff(
            DocumentType.FromValue(form),
            Day(period),
            Day(filing)
        );

        cutoff.Should().Be(expected == null ? null : Day(expected));
    }

    [Fact]
    public void Prove_FutureCatalogueDate_CannotProveItselfOrSubstituteFilingDay()
    {
        var future = new DateOnly(2032, 12, 31);
        var filed = new DateOnly(2023, 4, 4);
        var end = new DateOnly(2022, 12, 31);
        List<ParsedXbrlFact> facts =
        [
            Flow("Revenue", new(2032, 1, 1), future),
            Balance("Equity", future),
        ];
        EsefAnnualPeriod.IsProven(facts, Lei, future).Should().BeTrue();
        EsefAnnualPeriod.Prove(facts, Lei, future, filed).Should().BeNull();
        EsefAnnualPeriod
            .Prove(
                [Flow("Revenue", filed.AddYears(-1).AddDays(1), filed), Balance("Equity", filed)],
                Lei,
                future,
                filed
            )
            .Should()
            .BeNull();

        facts.AddRange([Flow("ProfitLoss", new(2022, 1, 1), end), Balance("Assets", end)]);
        EsefAnnualPeriod.Prove(facts, Lei, future, filed).Should().Be(end);
        EsefAnnualPeriod.Prove(facts, "other", future, filed).Should().BeNull();
        EsefAnnualPeriod.Prove(Statement(), Lei, End, End).Should().Be(End);
    }

    [Fact]
    public void EndingBy_LeavesOutEveryLaterFigure()
    {
        var qualified = Balance("Equity", End.AddDays(1));
        qualified.Dimensions.Add(new ParsedXbrlDimension { Axis = "axis", Member = "member" });

        EsefReportYear
            .EndingBy([.. Statement(), Balance("Equity", End.AddDays(1)), qualified], End)
            .Should()
            .BeEquivalentTo(Statement());
    }

    private static bool Finds(List<ParsedXbrlFact> facts) =>
        EsefReportYear.Find(facts, Lei, Filed) == new EsefReportYear(Start, End);

    private static List<ParsedXbrlFact> Statement() =>
        [Flow("ProfitLoss", Start, End), Balance("Assets", End)];

    private static ParsedXbrlFact Balance(string tag, DateOnly day) => Fact(tag, true, day, day);

    private static ParsedXbrlFact Flow(string tag, DateOnly start, DateOnly end) =>
        Fact(tag, false, start, end);

    private static ParsedXbrlFact Fact(string tag, bool instant, DateOnly start, DateOnly end) =>
        new()
        {
            Taxonomy = "ifrs-full",
            Namespace = "https://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full",
            ConsolidatedLei = Lei,
            Tag = tag,
            Unit = "EUR",
            Value = 1,
            IsInstant = instant,
            PeriodStart = start,
            PeriodEnd = end,
        };

    private static (List<ParsedXbrlFact> Facts, DateOnly Filed) Recorded(string report)
    {
        var rows = File.ReadLines(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "Esef",
                    "figures-after-the-year.tsv"
                )
            )
            .Skip(1)
            .Select(line => line.Split('\t'))
            .Where(row => row[0] == report)
            .ToList();
        return (
            rows.Select(row =>
                    row[3] == ""
                        ? Balance(row[2], DateOnly.Parse(row[4], CultureInfo.InvariantCulture))
                        : Flow(
                            row[2],
                            DateOnly.Parse(row[3], CultureInfo.InvariantCulture),
                            DateOnly.Parse(row[4], CultureInfo.InvariantCulture)
                        )
                )
                .ToList(),
            DateOnly.Parse(rows[0][1], CultureInfo.InvariantCulture)
        );
    }
}
