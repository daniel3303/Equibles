using System.Globalization;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.Data.Models;

namespace Equibles.UnitTests.Holdings.Ownership;

public class StockOwnershipCacheKeyTests
{
    private static readonly Guid StockId = Guid.Parse("8f1b6c33-7c5e-4a55-9a43-0c6f2f0a1d11");

    private static readonly StockQuarterAnchor Anchor = new()
    {
        ReportDate = new DateOnly(2026, 6, 30),
        PreviousReportDate = new DateOnly(2026, 3, 31),
        FilingWindowOpen = true,
    };

    [Fact]
    public void SlotKey_IsTheSameUnderEveryCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            var keys = new[] { "en-US", "de-DE", "ar-SA", "fa-IR", "" }
                .Select(name =>
                {
                    CultureInfo.CurrentCulture = new CultureInfo(name);
                    return StockOwnershipReader.SlotKey(StockId, "NVDA", Anchor);
                })
                .ToList();

            keys.Distinct().Should().ContainSingle();
            keys[0].Should().Contain("2026-06-30").And.Contain("2026-03-31");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // One slot per listing and presented quarters: another listing or quarter is another slot.
    [Fact]
    public void SlotKey_ChangesWithTheListingAndTheQuarters()
    {
        var key = StockOwnershipReader.SlotKey(StockId, "NVDA", Anchor);

        key.Should().NotBe(StockOwnershipReader.SlotKey(StockId, "NVDA-B", Anchor));
        key.Should()
            .NotBe(
                StockOwnershipReader.SlotKey(
                    StockId,
                    "NVDA",
                    new StockQuarterAnchor { ReportDate = new DateOnly(2026, 9, 30) }
                )
            );
        key.Should().NotBe(StockOwnershipReader.SlotKey(StockId, "NVDA", null));
    }

    [Fact]
    public void QuarterFilings_IsTheSameUnderEveryCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            var keys = new[] { "en-US", "de-DE", "ar-SA", "fa-IR", "" }
                .Select(name =>
                {
                    CultureInfo.CurrentCulture = new CultureInfo(name);
                    return HolderListChangeKeys.QuarterFilings(new DateOnly(2026, 12, 31));
                })
                .ToList();

            keys.Distinct()
                .Should()
                .ContainSingle()
                .Which.Should()
                .Be("institutional_filings:2026-12-31");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
