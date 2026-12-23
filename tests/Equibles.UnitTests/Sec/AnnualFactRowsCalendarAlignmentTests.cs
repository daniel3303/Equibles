using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

namespace Equibles.UnitTests.Sec;

// A stated figure replaces a fiscal slice's pick before the calendar lines the slices up, so it is placed by its own
// dates like any filed fact: a January year end stated as fiscal 2026 still compares as calendar 2025.
public class AnnualFactRowsCalendarAlignmentTests
{
    private static readonly Guid Issuer = Guid.NewGuid();

    private static AnnualFactRows Stated(params AnnualFact[] figures) =>
        AnnualFactRows.From([
            (
                Issuer,
                new AnnualFactsReading(
                    new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
                    {
                        [AnnualFactsMetric.Revenue] = figures,
                    }
                )
            ),
        ]);

    private static AnnualFact Figure(
        int year,
        string start,
        string end,
        decimal value,
        bool comparable = true
    ) =>
        new()
        {
            FiscalYear = year,
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            Unit = "USD",
            FiledValue = value,
            FiledDate = DateOnly.Parse(end).AddDays(60),
            SplitKind = FactSplitKind.None,
            IsComparable = comparable,
        };

    private static Dictionary<Guid, Equibles.Sec.FinancialFacts.Data.Models.FinancialFact> Slice(
        AnnualFactRows rows,
        int year
    ) =>
        rows.ComparableFor(Issuer, AnnualFactsMetric.Revenue, year) is { } pick
            ? new() { [Issuer] = pick }
            : [];

    [Fact]
    public void Choose_JanuaryYearEndStatedUnderTheNextStamp_IsTheCalendarYearItMostlyCovers()
    {
        var rows = Stated(Figure(2026, "2025-01-27", "2026-01-25", 130m));

        var chosen = CalendarYearAlignment.Choose(2025, Slice(rows, 2025), Slice(rows, 2026));

        chosen[Issuer].Fact.Value.Should().Be(130m);
        chosen[Issuer].Stamp.Should().Be(2026);
    }

    [Fact]
    public void Choose_WithheldYear_LeavesTheIssuerOutRatherThanTheNeighbour()
    {
        // Calendar 2025 is the year ending 2025-12-31, which the host withholds; 2026's figure is never placed in 2025.
        var rows = Stated(Figure(2026, "2026-01-01", "2026-12-31", 140m));

        var chosen = CalendarYearAlignment.Choose(2025, Slice(rows, 2025), Slice(rows, 2026));

        chosen.Should().BeEmpty();
    }

    [Fact]
    public void Choose_PartYear_IsNeverCompared()
    {
        var rows = Stated(Figure(2025, "2025-07-01", "2025-12-31", 40m, comparable: false));

        var chosen = CalendarYearAlignment.Choose(2025, Slice(rows, 2025), Slice(rows, 2026));

        chosen.Should().BeEmpty();
    }
}
