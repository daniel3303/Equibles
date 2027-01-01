using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Holdings;

// Pins the partial composite index for per-holder quarter 13F lookups while ensuring the
// unfiltered holder FK index (non-13F lookups) and quarter-wide 13F index remain intact.
public class HoldingsModuleHolderQuarter13FIndexTests
{
    private const string IndexConcurrentAnnotation = "Npgsql:CreatedConcurrently";

    [Fact]
    public void HolderQuarter13FFilingsIndex_ConfiguredWithFilterAndExistingIndexesIntact()
    {
        using var db = NewDb();

        var entity = db.Model.FindEntityType(typeof(InstitutionalFiling));
        entity.Should().NotBeNull();

        var indexes = entity.GetIndexes().ToList();

        var holderQuarterIndex = indexes.Single(i =>
            i.GetDatabaseName() == HoldingsModuleConfiguration.HolderQuarter13FFilingsIndex
        );
        holderQuarterIndex.GetDatabaseName().Should().Be("IX_InstitutionalFiling_HolderQuarter13F");
        holderQuarterIndex
            .Properties.Select(p => p.Name)
            .Should()
            .Equal(
                nameof(InstitutionalFiling.InstitutionalHolderId),
                nameof(InstitutionalFiling.ReportDate)
            );
        holderQuarterIndex.IsUnique.Should().BeFalse();
        holderQuarterIndex.GetFilter().Should().Be("\"FilingType\" = 0");
        holderQuarterIndex
            .FindAnnotation(IndexConcurrentAnnotation)
            ?.Value.Should()
            .Be(true, "the filings table must remain writable while the index builds");

        var holderFkIndex = indexes.Single(i =>
            i.Properties.Select(p => p.Name)
                .SequenceEqual(new[] { nameof(InstitutionalFiling.InstitutionalHolderId) })
        );
        holderFkIndex.GetDatabaseName().Should().Be("IX_InstitutionalFiling_InstitutionalHolderId");
        holderFkIndex.IsUnique.Should().BeFalse();
        holderFkIndex
            .GetFilter()
            .Should()
            .BeNull("non-13F Schedule 13D/G lookups still rely on the unfiltered holder FK index");

        var quarter13FIndex = indexes.Single(i =>
            i.GetDatabaseName() == HoldingsModuleConfiguration.Quarter13FFilingsIndex
        );
        quarter13FIndex
            .Properties.Select(p => p.Name)
            .Should()
            .Equal(nameof(InstitutionalFiling.ReportDate));
        quarter13FIndex.IsUnique.Should().BeFalse();
        quarter13FIndex.GetFilter().Should().Be("\"FilingType\" = 0");
    }

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new HoldingsModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
    }
}
