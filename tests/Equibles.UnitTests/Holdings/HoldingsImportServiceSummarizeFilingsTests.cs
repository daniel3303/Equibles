using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.HostedService.Services;

namespace Equibles.UnitTests.Holdings;

/// <summary>
/// A flush upserts its filings' rollups with its positions, holding their row locks until it
/// commits, so every flush writes them in accession order and two flushes sharing filings wait on
/// each other instead of deadlocking.
/// </summary>
public class HoldingsImportServiceSummarizeFilingsTests
{
    private static readonly Guid Holder = Guid.NewGuid();
    private static readonly DateOnly Quarter = new(2026, 9, 30);

    [Fact]
    public void SummarizeFilings_ReturnsOneRollupPerAccessionInAccessionOrder()
    {
        var summaries = HoldingsImportService.SummarizeFilings(
            [
                Row("0000000003-26-000001", positions: 4),
                Row("0000000001-26-000001", positions: 2),
                // The same accession under mixed metadata collapses to its dominant variant.
                Row("0000000002-26-000001", positions: 1, amendment: true),
                Row("0000000002-26-000001", positions: 5),
            ],
            new HashSet<(Guid, DateOnly, FilingType)> { (Holder, Quarter, FilingType.Form13F) },
            new Dictionary<string, (int? EntryTotal, long? ValueTotal)>
            {
                ["0000000001-26-000001"] = (2, 200),
            }
        );

        summaries
            .Select(summary => summary.AccessionNumber)
            .Should()
            .Equal("0000000001-26-000001", "0000000002-26-000001", "0000000003-26-000001");
        summaries[0].DeclaredPositionCount.Should().Be(2);
        summaries[1].PositionCount.Should().Be(5);
        summaries[1].IsAmendment.Should().BeFalse();
    }

    private static FilingSummaryRow Row(string accession, int positions, bool amendment = false) =>
        new(
            accession,
            Holder,
            Quarter.AddDays(40),
            Quarter,
            amendment,
            FilingType.Form13F,
            positions,
            positions * 100L
        );
}
