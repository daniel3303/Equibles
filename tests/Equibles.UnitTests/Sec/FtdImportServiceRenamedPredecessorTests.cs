using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The fails lane names a retired security as a renamed predecessor only when its ticker never
/// shared a 12(b) cover page with the presentation's, and heals renames older than the live replay
/// month from the stored spans once the CUSIP last traded under the presentation ticker.
/// </summary>
public class FtdImportServiceRenamedPredecessorTests
{
    private const string Cusip = "48576U205";
    private static readonly Guid IssuerId = Guid.NewGuid();
    private static readonly DateOnly Retired = new(2026, 11, 11);

    private static EquityIssuer Renamed(string presentationCusip = null)
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: IssuerId,
            Cik: "1503802",
            Ticker: "KPTIQ",
            Name: "Karyopharm Therapeutics",
            Cusip: presentationCusip
        );
        var listing = UsEquityDirectory.GetOrAddListing(stock, "KPTI");
        listing.Active = false;
        listing.DelistedOn = Retired;
        listing.Security.Cusip = Cusip;
        return stock;
    }

    private static FtdImportService.RenamedPredecessorCandidate Candidate(
        DateOnly? delistedOn = null
    ) => new(IssuerId, "KPTIQ", Cusip, [new("KPTI", delistedOn ?? Retired)]);

    private static FailToDeliverCusipSpan Span(string symbol, DateOnly first, DateOnly last) =>
        new()
        {
            Cusip = Cusip,
            Symbol = symbol,
            FirstSettledOn = first,
            LastSettledOn = last,
        };

    private static readonly Dictionary<
        Guid,
        List<(string Symbol, string Accession)>
    > NoRegistrations = [];
    private static readonly Dictionary<Guid, DateOnly> NoHandovers = [];

    private static readonly FailToDeliverCusipSpan[] RenameSpans =
    [
        Span("KPTI", new(2026, 1, 2), new(2026, 11, 9)),
        Span("KPTIQ", new(2026, 11, 12), new(2026, 11, 13)),
    ];

    [Fact]
    public void ResolveRenamedPredecessorTicker_NeverCoRegistered_NamesTheRetiredTicker()
    {
        FtdImportService
            .ResolveRenamedPredecessorTicker(Renamed(), Cusip, [("KPTI", "0001-26-1")])
            .Should()
            .Be("KPTI");
    }

    [Fact]
    public void ResolveRenamedPredecessorTicker_CoRegisteredClass_NamesNothing()
    {
        FtdImportService
            .ResolveRenamedPredecessorTicker(
                Renamed(),
                Cusip,
                [("KPTIQ", "0001-26-1"), ("KPTI", "0001-26-1")]
            )
            .Should()
            .BeNull();
    }

    [Fact]
    public void ResolveRenamedPredecessorTicker_PresentationHoldsACusip_NamesNothing()
    {
        FtdImportService
            .ResolveRenamedPredecessorTicker(Renamed("48576U999"), Cusip, [])
            .Should()
            .BeNull();
    }

    [Fact]
    public void PlanRenamedPredecessorHandovers_SpanAfterTheRetirement_PlansTheHandover()
    {
        FtdImportService
            .PlanRenamedPredecessorHandovers(
                [Candidate()],
                RenameSpans,
                NoRegistrations,
                NoHandovers
            )
            .Should()
            .Equal(
                new FtdImportService.RenamedPredecessorHandover(
                    IssuerId,
                    "KPTIQ",
                    Cusip,
                    "KPTI",
                    new DateOnly(2026, 11, 13)
                )
            );
    }

    [Fact]
    public void PlanRenamedPredecessorHandovers_AnotherSymbolTradedItLater_Abstains()
    {
        FtdImportService
            .PlanRenamedPredecessorHandovers(
                [Candidate()],
                [.. RenameSpans, Span("OTHER", new(2026, 11, 14), new(2026, 11, 20))],
                NoRegistrations,
                NoHandovers
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void PlanRenamedPredecessorHandovers_CoRegisteredClass_Abstains()
    {
        var registrations = new Dictionary<Guid, List<(string Symbol, string Accession)>>
        {
            [IssuerId] = [("KPTIQ", "0001-26-1"), ("KPTI", "0001-26-1")],
        };

        FtdImportService
            .PlanRenamedPredecessorHandovers([Candidate()], RenameSpans, registrations, NoHandovers)
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void PlanRenamedPredecessorHandovers_SpanEndsBeforeTheRetirement_Abstains()
    {
        FtdImportService
            .PlanRenamedPredecessorHandovers(
                [Candidate(delistedOn: new DateOnly(2026, 11, 20))],
                RenameSpans,
                NoRegistrations,
                NoHandovers
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void PlanRenamedPredecessorHandovers_SpanBeforeASuccessorHandover_Abstains()
    {
        var handovers = new Dictionary<Guid, DateOnly> { [IssuerId] = new(2026, 11, 20) };

        FtdImportService
            .PlanRenamedPredecessorHandovers([Candidate()], RenameSpans, NoRegistrations, handovers)
            .Should()
            .BeEmpty();
    }

    // The candidate read runs on PostgreSQL: it must translate, including the listing projection.
    [Fact]
    public void RenamedPredecessorCandidates_TranslatesToPostgreSql()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only", o => o.UseVector())
            .EnableServiceProviderCaching(false)
            .Options;
        using var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

        var sql = FtdImportService
            .RenamedPredecessorCandidates(new EquityIssuerRepository(ctx))
            .ToQueryString();

        sql.Should().MatchRegex("\"Cusip\"\\s+END IS NULL");
    }

    // The full SEC model carries provider-only types, so this lane's two tables register alone.
    private sealed class SpanAndRegistrationModuleConfiguration : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Entity<FailToDeliverCusipSpan>();
            builder.Entity<IssuerSecurityRegistration>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileRenamedPredecessorCusips_StoredSpan_HealsOnceAndThenFindsNothing(
        bool predecessorHasASecondLine
    )
    {
        var databaseName = Guid.NewGuid().ToString();
        EquiblesFinancialDbContext NewDb() =>
            new(
                new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                    .UseInMemoryDatabase(databaseName)
                    .Options,
                new IModuleConfiguration[]
                {
                    new CommonStocksModuleConfiguration(),
                    new SpanAndRegistrationModuleConfiguration(),
                }
            );
        await using (var seed = NewDb())
        {
            var renamed = Renamed();
            if (predecessorHasASecondLine)
            {
                var predecessor = renamed.Securities.Single(security => security.Cusip == Cusip);
                predecessor.Listings.Add(
                    new EquityListing
                    {
                        Security = predecessor,
                        EquitySecurityId = predecessor.Id,
                        Ticker = "K9X",
                        MarketIdentifierCode = "XETR",
                        MarketCountryCode = "DE",
                        IsDirectoryListed = true,
                        IsSecondLine = true,
                    }
                );
            }
            seed.Add(renamed);
            seed.AddRange(
                RenameSpans.Select(span =>
                    Span(span.Symbol, span.FirstSettledOn, span.LastSettledOn)
                )
            );
            await seed.SaveChangesAsync();
        }

        var contexts = new List<EquiblesFinancialDbContext>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx = NewDb();
                contexts.Add(ctx);
                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
                sp.GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(ctx));
                sp.GetService(typeof(FailToDeliverCusipSpanRepository))
                    .Returns(new FailToDeliverCusipSpanRepository(ctx));
                sp.GetService(typeof(EquityIdentityManager))
                    .Returns(
                        new EquityIdentityManager(
                            new EquityIssuerRepository(ctx),
                            Substitute.For<IBus>()
                        )
                    );
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });
        var sut = new FtdImportService(
            scopeFactory,
            Substitute.For<ISecEdgarClient>(),
            Substitute.For<ILogger<FtdImportService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions())
        );

        try
        {
            (await sut.ReconcileRenamedPredecessorCusips(CancellationToken.None)).Should().Be(1);
            (await sut.ReconcileRenamedPredecessorCusips(CancellationToken.None)).Should().Be(0);

            await using var read = NewDb();
            var securities = await read.Set<EquitySecurity>()
                .Include(security => security.Listings)
                .ToListAsync();
            securities
                .Single(security => security.Listings.Any(listing => listing.Ticker == "KPTIQ"))
                .Cusip.Should()
                .Be(Cusip);
            securities
                .Single(security => security.Listings.Any(listing => listing.Ticker == "KPTI"))
                .Cusip.Should()
                .BeNull();
        }
        finally
        {
            foreach (var ctx in contexts)
                await ctx.DisposeAsync();
        }
    }
}
