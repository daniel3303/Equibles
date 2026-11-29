using Equibles.CommonStocks.Data;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Sec;

public class DocumentNormalizationPriorityQueryTranslationTests
{
    private const string Accession = "0001045810-26-000021";

    // The in-memory provider runs any LINQ. On PostgreSQL the lookup by accession has to reach the accession's index,
    // which it cannot once the match on the address shares its statement.
    [Fact]
    public void PriorityByAccession_ComparesTheAccessionAndNeverTheAddress()
    {
        using var context = NewContext();
        var pending = new DocumentRepository(context).GetPendingNormalizedContent();

        var sql = DocumentNormalizationBackfillService
            .PriorityByAccession(pending, Accession, [])
            .ToQueryString();

        sql.Should().Contain("\"AccessionNumber\" = @accession");
        // The pending filter compares the address to a constant; only the address match compares it to a parameter.
        sql.Should().NotContain("LIKE @");
    }

    [Fact]
    public void PriorityByAddress_MatchesTheEndOfTheAddressOfAFilingStoredWithoutAnAccession()
    {
        using var context = NewContext();
        var pending = new DocumentRepository(context).GetPendingNormalizedContent();

        var sql = DocumentNormalizationBackfillService
            .PriorityByAddress(pending, Accession, [])
            .ToQueryString();

        sql.Should().Contain("LIKE @sourceSuffix");
        sql.Should().NotContain("\"AccessionNumber\" = @accession");
    }

    private static EquiblesFinancialDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only", o => o.UseVector())
            .EnableServiceProviderCaching(false)
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
            }
        );
    }
}
