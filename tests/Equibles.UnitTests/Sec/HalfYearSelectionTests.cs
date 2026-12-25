using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

public class HalfYearSelectionTests
{
    // Recorded figures in millions; a star marks a second half worked out from the year.
    [Theory]
    // HSBC states both halves of its profit and only the first of its revenue.
    [InlineData(
        "HSBC",
        "net-income",
        null,
        "2023 H1 18071, 2023 H2 6488, 2024 H1 17665, 2024 H2 7334, 2025 H1 12441, 2025 H2 10690, 2026 H1 15321"
    )]
    [InlineData(
        "HSBC",
        "revenue",
        null,
        "2023 H1 36876, 2023 H2 29182*, 2024 H1 37292, 2024 H2 28562*, 2025 H1 34122, 2025 H2 34152*, 2026 H1 37742"
    )]
    // The rows are the owners' profit. Sanofi states the second half of 2025 for the whole group only, at 2,014.
    [InlineData(
        "Sanofi",
        "net-income",
        null,
        "2024 H1 2246, 2024 H2 3314*, 2025 H1 5812, 2025 H2 2001*, 2026 H1 1957"
    )]
    // The first half of 2024 was restated from 3,044 to 2,768 and its year was not.
    [InlineData(
        "Sanofi",
        "operating-income",
        null,
        "2024 H1 2768, 2025 H1 3759, 2025 H2 2585*, 2026 H1 3168"
    )]
    // The revenue of 2024 is negative as a year, so a second half worked out from it would be too.
    [InlineData(
        "Nanobiotix",
        "revenue",
        null,
        "2024 H1 9.289, 2025 H1 26.638, 2025 H2 5.955*, 2026 H1 5.551"
    )]
    [InlineData(
        "Nanobiotix",
        "net-income",
        null,
        "2024 H1 -21.872, 2024 H2 -46.26*, 2025 H1 -5.383, 2025 H2 -18.578*, 2026 H1 -34.288"
    )]
    // Its first 10-K restates 2023 and 2024 under other accounting rules, which its half-years never followed.
    [InlineData(
        "Diversified Energy",
        "revenue",
        "2025-12-31",
        "2023 H1 487.305, 2023 H2 380.958*, 2024 H1 368.674, 2024 H2 426.167*, 2025 H1 778.065"
    )]
    [InlineData("Diversified Energy", "revenue", null, "2023 H1 487.305, 2024 H1 368.674")]
    // Its first 10-K shows discontinued operations in the same loss for 2024, which the first half did not show.
    [InlineData(
        "Chaince Digital",
        "net-income",
        "2026-01-31",
        "2024 H1 -3.834465, 2024 H2 -0.699932*, 2025 H1 -2.988592"
    )]
    [InlineData("Chaince Digital", "net-income", null, "2024 H1 -3.834465")]
    public void ForSeries_RecordedFilings_ShowsEachHalfOnceAndWorksOutTheSecondWhereTheYearAllows(
        string company,
        string alias,
        string filedBy,
        string expected
    )
    {
        Text(Rows(company, alias, filedBy)).Should().Be(expected);
    }

    // A reader who asks for filed figures, by form or as first reported, gets no worked-out half.
    [Fact]
    public void ForSeries_FiledFiguresOnly_WorksOutNothing()
    {
        Text(Rows("HSBC", "revenue", form: DocumentType.SixK))
            .Should()
            .Be("2023 H1 36876, 2024 H1 37292, 2025 H1 34122, 2026 H1 37742");
        Text(Rows("Sanofi", "operating-income", asOriginallyReported: true))
            .Should()
            .Be("2024 H1 3044, 2025 H1 3759, 2026 H1 3168");
    }

    private static List<FinancialFact> Rows(
        string company,
        string alias,
        string filedBy = null,
        bool asOriginallyReported = false,
        DocumentType form = null
    )
    {
        var recorded = RecordedHalfYears.Of(company, filedBy);
        FinancialConceptAliases.TryResolve(alias, out var tags).Should().BeTrue();
        var places = recorded
            .Concepts.Select(c =>
                (
                    c.Id,
                    Place: tags.ToList().FindIndex(t => t.Taxonomy == c.Taxonomy && t.Tag == c.Tag)
                )
            )
            .Where(c => c.Place >= 0)
            .ToDictionary(c => c.Id, c => c.Place);
        var line = recorded.Facts.Where(f => places.ContainsKey(f.FinancialConceptId)).ToList();
        var years = line.Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear)
            .GroupBy(f => f.FiscalYear)
            .Select(year =>
                FinancialFactSeriesShaper.PickBestFact(year, places, asOriginallyReported, line)
            )
            .ToList();
        return HalfYearSelection.ForSeries(
            alias,
            HalfYearFilings.Judge(recorded.Facts, recorded.Concepts),
            line,
            places,
            years,
            asOriginallyReported: asOriginallyReported,
            formFilter: form
        );
    }

    private static string Text(IEnumerable<FinancialFact> rows) =>
        string.Join(
            ", ",
            rows.OrderBy(f => f.PeriodStart)
                .Select(f =>
                    FormattableString.Invariant(
                        $"{f.FiscalYear} {f.FiscalPeriod} {f.Value / 1_000_000m:0.######}{(f.WorkedOutFrom == null ? "" : "*")}"
                    )
                )
        );
}
