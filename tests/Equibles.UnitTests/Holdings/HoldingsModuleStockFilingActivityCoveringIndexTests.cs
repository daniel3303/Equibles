using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Holdings;

// Pins the stock shell's recent-filing access path. Without a stock+filing-date
// covering index, Postgres scans every historical holding for the stock through
// the ReportDate index, heap-filters the 30-day window, and times out under 13F
// ingest pressure (#6049). The badge also filters on the filing type and the listed
// ticker, so the index it reads carries both. Indexes on this key are matched by name,
// never by their columns, now that two share them.
public class HoldingsModuleStockFilingActivityCoveringIndexTests
{
    private const string IndexIncludeAnnotation = "Npgsql:IndexInclude";
    private const string IndexConcurrentAnnotation = "Npgsql:CreatedConcurrently";

    [Fact]
    public void FilingActivityIndex_CoversTheBadgesCountKeysAndFilters()
    {
        using var db = NewDb();

        var entity = db.Model.FindEntityType(typeof(InstitutionalHolding));
        entity.Should().NotBeNull();

        var filingActivityIndex = entity
            .GetIndexes()
            .Single(i => i.GetDatabaseName() == HoldingsModuleConfiguration.FilingActivityIndex);

        filingActivityIndex
            .Properties.Select(p => p.Name)
            .Should()
            .Equal(
                nameof(InstitutionalHolding.EquityIssuerId),
                nameof(InstitutionalHolding.FilingDate)
            );
        filingActivityIndex.GetFilter().Should().BeNull("both listing shapes read the same window");

        var includedColumns =
            filingActivityIndex.FindAnnotation(IndexIncludeAnnotation)?.Value
            as IReadOnlyList<string>;

        includedColumns
            .Should()
            .NotBeNull("the recent-filing aggregate must avoid heap reads under ingest pressure")
            .And.Contain(nameof(InstitutionalHolding.AccessionNumber))
            .And.Contain(nameof(InstitutionalHolding.InstitutionalHolderId))
            .And.Contain(nameof(InstitutionalHolding.FilingType))
            .And.Contain(nameof(InstitutionalHolding.ListedTicker));

        filingActivityIndex
            .FindAnnotation(IndexConcurrentAnnotation)
            ?.Value.Should()
            .Be(true, "a multi-million-row holdings index must not block live ingest writes");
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
