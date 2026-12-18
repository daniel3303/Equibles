using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.HostedService.Services;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class CompanySyncServiceCoverNameChangeTests : ParadeDbMcpTestBase
{
    public CompanySyncServiceCoverNameChangeTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task SyncCompaniesFromSecApi_8KCoverRename_RenamesWithoutAliasPollutionPreventsRollbackAndPermitsLaterLegitimateName()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "798528",
            Ticker: "AOMC",
            Name: "Odyssey Marine Exploration Inc"
        );
        var doc = Seed8K(stock, "0001193125-26-493784", new DateOnly(2026, 12, 11));
        DbContext.AddRange(
            stock,
            doc,
            new IssuerCoverNameChange
            {
                EquityIssuerId = stock.Id,
                DocumentId = doc.Id,
                AccessionNumber = doc.AccessionNumber,
                Form = DocumentType.EightK,
                FiledDate = new DateOnly(2026, 12, 11),
                EventDate = new DateOnly(2026, 12, 9),
                RegistrantName = "AMERICAN OCEAN MINERALS CORPORATION",
                FormerName = "Odyssey Marine Exploration, Inc.",
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetActiveCompanies()
            .Returns([
                new CompanyInfo
                {
                    Cik = "0000798528",
                    Name = "ODYSSEY MARINE EXPLORATION INC",
                    Tickers = ["AOMC"],
                    EntityType = "operating",
                },
            ]);

        var sut = BuildSut(secEdgarClient);

        // Pass 1: stale EDGAR directory name triggers cover-rename override without polluting NameAliases.
        await sut.SyncCompaniesFromSecApi();
        await using (var verify1 = Fixture.CreateDbContext())
        {
            var saved = await verify1.Set<EquityIssuer>().AsNoTracking().SingleAsync();
            saved.Name.Should().Be("American Ocean Minerals Corporation");
            saved.NameAliases.Should().NotContain("Odyssey Marine Exploration Inc");
        }

        // Pass 2: EDGAR is still stale -> no rollback to the old name.
        DbContext.ChangeTracker.Clear();
        await sut.SyncCompaniesFromSecApi();
        await using (var verify2 = Fixture.CreateDbContext())
        {
            var saved = await verify2.Set<EquityIssuer>().AsNoTracking().SingleAsync();
            saved.Name.Should().Be("American Ocean Minerals Corporation");
            saved.NameAliases.Should().NotContain("Odyssey Marine Exploration Inc");
        }

        // Pass 3: EDGAR later updates to a new legitimate name -> permitted without old 8-K blocking it.
        secEdgarClient
            .GetActiveCompanies()
            .Returns([
                new CompanyInfo
                {
                    Cik = "0000798528",
                    Name = "DEEP SEA MINERALS CORP",
                    Tickers = ["AOMC"],
                    EntityType = "operating",
                },
            ]);
        DbContext.ChangeTracker.Clear();
        await sut.SyncCompaniesFromSecApi();
        await using (var verify3 = Fixture.CreateDbContext())
        {
            var saved = await verify3.Set<EquityIssuer>().AsNoTracking().SingleAsync();
            saved.Name.Should().Be("Deep Sea Minerals Corp");
        }
    }

    private CompanySyncService BuildSut(ISecEdgarClient secEdgarClient)
    {
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (
                typeof(EquityIdentityManager),
                new EquityIdentityManager(
                    new EquityIssuerRepository(DbContext),
                    Substitute.For<IBus>()
                )
            ),
            (typeof(EquiblesFinancialDbContext), DbContext)
        );
        return new CompanySyncService(
            scopeFactory,
            secEdgarClient,
            Options.Create(new WorkerOptions { TickersToSync = [] }),
            Substitute.For<ILogger<CompanySyncService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>()
        );
    }

    private static Document Seed8K(EquityIssuer stock, string accession, DateOnly filedDate) =>
        new()
        {
            EquityIssuerId = stock.Id,
            DocumentType = DocumentType.EightK,
            ReportingDate = filedDate,
            ReportingForDate = filedDate.AddDays(-2),
            AccessionNumber = accession,
            Content = new File
            {
                Name = "primary-doc",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
        };
}
