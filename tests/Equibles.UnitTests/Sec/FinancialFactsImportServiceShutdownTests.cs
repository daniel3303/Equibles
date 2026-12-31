#nullable enable

using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class FinancialFactsImportServiceShutdownTests
{
    [Fact]
    public async Task Import_CancellationTokenCancelledDuringGetCompanyFacts_ForwardsTokenAndRethrowsWithoutReporting()
    {
        await using var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new SyncStatusModule(),
            }
        );
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var provider = Substitute.For<IServiceProvider>();
        provider
            .GetService(typeof(FinancialFactsSyncStatusRepository))
            .Returns(new FinancialFactsSyncStatusRepository(db));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        scopeFactory.CreateScope().Returns(scope);

        using var stopping = new CancellationTokenSource();
        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetCompanyFacts("0000320193", stopping.Token)
            .Returns<Task<CompanyFactsResponse>>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });

        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );
        var logger = Substitute.For<ILogger<FinancialFactsImportService>>();
        var sut = new FinancialFactsImportService(
            scopeFactory,
            secEdgarClient,
            logger,
            errorReporter
        );
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );

        var act = () => sut.Import(stock, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await secEdgarClient.Received(1).GetCompanyFacts("0000320193", stopping.Token);
        errorScopeFactory.DidNotReceive().CreateScope();
        logger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private sealed class SyncStatusModule : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder) =>
            builder.Entity<FinancialFactsSyncStatus>();
    }
}
