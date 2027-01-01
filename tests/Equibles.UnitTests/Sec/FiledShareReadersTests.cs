using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The readers that judge another figure by a stored weighted share count, and so decide differently now that
/// <see cref="FiledShareFigures"/> stores the count at its proven size.
/// </summary>
public class FiledShareReadersTests
{
    // A cover page a thousand times too large used to be kept because the filings' averages were off by as much.
    [Theory]
    [InlineData(1_000_000_000_000, 1_000_000_000_000)]
    [InlineData(1_000_000_000, 1_000_000_000)]
    public void CoverPageShareScale_ReadsTheCoverAtTheSizeOfTheStoredAverage(
        long average,
        long expected
    )
    {
        var cover = new FiledShareStatement(
            "0000000001-25-000001",
            new DateOnly(2025, 4, 30),
            new DateOnly(2025, 5, 5),
            1_000_000_000_000m
        );
        var earlier = new FiledShareStatement(
            "0000000001-24-000001",
            new DateOnly(2024, 4, 30),
            new DateOnly(2024, 5, 5),
            1_000_000_000m
        );
        FiledShareStatement[] averages =
        [
            cover with
            {
                AsOf = new DateOnly(2025, 3, 31),
                Shares = average,
            },
            earlier with
            {
                AsOf = new DateOnly(2024, 3, 31),
            },
        ];

        new CoverPageShareScale([cover, earlier], averages, []).Read(cover).Should().Be(expected);
    }

    // Income over shares proves a continuing figure to be the whole year's, which a count in thousands never could.
    [Theory]
    [InlineData(50_000, false)]
    [InlineData(50_000_000, true)]
    public void ContinuingOperationsEps_IsProvenByTheStoredCount(long shares, bool read)
    {
        string[] tags =
        [
            "IncomeLossFromContinuingOperationsPerDilutedShare",
            "IncomeLossFromContinuingOperations",
            "NetIncomeLoss",
            "WeightedAverageNumberOfDilutedSharesOutstanding",
            "NetIncomeLossAvailableToCommonStockholdersDiluted",
        ];
        var ids = tags.ToDictionary(tag => tag, _ => Guid.NewGuid());
        var year = Fact(tags[0], 2m, "USD/shares");

        var (facts, _) = ContinuingOperationsEps.Fold(
            [],
            [
                year,
                Fact(tags[1], 100_000_000m, "USD"),
                Fact(tags[2], 100_000_000m, "USD"),
                Fact(tags[3], shares, "shares"),
                Fact(tags[4], 100_000_000m, "USD"),
            ],
            new ContinuingOperationsEps.Concepts(
                ids.Select(pair => (pair.Value, FactTaxonomy.UsGaap, pair.Key))
            ),
            new Dictionary<Guid, int>()
        );

        facts.Contains(year).Should().Be(read);

        FinancialFact Fact(string tag, decimal value, string unit) =>
            new()
            {
                FinancialConceptId = ids[tag],
                Unit = unit,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2025, 1, 1),
                PeriodEnd = new DateOnly(2025, 12, 31),
                FiscalYear = 2025,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Value = value,
                Form = DocumentType.TenK,
                FiledDate = new DateOnly(2026, 2, 13),
                AccessionNumber = "0000000001-26-000001",
            };
    }
}
