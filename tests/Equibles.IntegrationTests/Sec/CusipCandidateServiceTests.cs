using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// An issuer whose share traded under two numbers no record holds: one its present number follows,
/// and one known only by the symbol a cover page states.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CusipCandidateServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Main = "000009100";
    private const string Continued = "000001100";
    private const string Stated = "000004118";

    private ServiceProvider _services;
    private Guid _issuerId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => fixture.CreateDbContext());
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<EquityIssuerTickerEvidenceRepository>();
        services.AddScoped<FailToDeliverCusipSpanRepository>();
        services.AddScoped<IssuerSecurityRegistrationRepository>();
        services.AddScoped<BeneficialOwnershipFilingDetailRepository>();
        services.AddScoped<InstitutionalHoldingRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<BackfillStateRepository>();
        services.AddScoped<CusipHandoverCandidateRepository>();
        services.AddScoped<CusipHandoverEvidenceLoader>();
        services.AddScoped<CusipCandidateReader>();
        services.AddScoped<CusipCandidateService>();
        services.AddSingleton<CusipHandoverFilingLists>();
        services.AddSingleton(Substitute.For<ISecEdgarClient>());
        services.AddSingleton(TimeProvider.System);
        _services = services.BuildServiceProvider();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task Refresh_ArchiveRead_StoresBothOffersWithTheirClass()
    {
        await Seed();

        await Refresh();

        var rows = await Candidates();
        rows.Should().HaveCount(2);
        var continued = rows.Single(row => row.Cusip == Continued);
        continued.EquityIssuerId.Should().Be(_issuerId);
        (continued.IsContinued, continued.IsStated).Should().Be((true, false));
        (continued.NextCusip, continued.NextCusipAtQuarterAfter).Should().Be((Main, Main));
        continued.NextStartsOn.Should().Be(new DateOnly(2024, 10, 2));
        continued.QuarterBefore.Should().Be(new DateOnly(2024, 9, 30));
        continued.QuarterAfter.Should().Be(new DateOnly(2024, 12, 31));
        continued.ComparedCusips.Should().Equal(Main);
        continued.ChainCusips.Should().Equal(Main);
        continued.ChainStartsOn.Should().Equal(new DateOnly(2024, 10, 2));
        continued.RuleVersion.Should().Be(2);
        continued.OldClass.Should().Be("common (12b)");
        continued.IsNotCommon.Should().BeFalse();
        var stated = rows.Single(row => row.Cusip == Stated);
        (stated.IsContinued, stated.IsStated).Should().Be((false, true));
        stated.Symbol.Should().Be("COW");
        stated.OldClass.Should().Be("warrant (12b)");
        stated.IsNotCommon.Should().BeTrue();
        rows.Should().OnlyContain(row => row.ClosedOn == null);
    }

    [Fact]
    public async Task Refresh_RowDescribedBeforeTheChainWasStored_GainsIt()
    {
        await Seed();
        await Refresh();
        await using (var context = fixture.CreateDbContext())
            await context
                .Set<CusipHandoverCandidate>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.ChainCusips, (List<string>)null)
                        .SetProperty(row => row.ChainStartsOn, (List<DateOnly>)null)
                        .SetProperty(row => row.RuleVersion, 1)
                );

        await Refresh();

        var continued = (await Candidates()).Single(row => row.Cusip == Continued);
        continued.ChainCusips.Should().Equal(Main);
        continued.ChainStartsOn.Should().Equal(new DateOnly(2024, 10, 2));
        continued.RuleVersion.Should().Be(2);
    }

    [Fact]
    public async Task Refresh_CandidateGainsARecord_IsClosedAndKeepsItsRow()
    {
        await Seed();
        await Refresh();
        var before = (await Candidates()).Single(row => row.Cusip == Continued);
        await using (var context = fixture.CreateDbContext())
        {
            context.Add(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = _issuerId,
                    ListedTicker = "CO",
                    Cusip = Continued,
                }
            );
            await context.SaveChangesAsync();
        }

        await Refresh();

        var closed = (await Candidates()).Single(row => row.Cusip == Continued);
        closed.Id.Should().Be(before.Id);
        closed.ClosedOn.Should().NotBeNull();
        closed.ClosedReason.Should().Be(CusipCandidateClosure.Recorded);
        closed.LastSettledOn.Should().Be(before.LastSettledOn);
        (await Candidates()).Single(row => row.Cusip == Stated).ClosedOn.Should().BeNull();
    }

    [Fact]
    public async Task Refresh_InvestmentCompany_IsOfferedNothing()
    {
        await Seed(entityType: "investment");

        await Refresh();

        (await Candidates()).Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_ArchiveHalfRead_ChangesNothing()
    {
        await Seed(archiveRead: false);

        await Refresh();

        (await Candidates()).Should().BeEmpty();
    }

    private async Task Seed(string entityType = "operating", bool archiveRead = true)
    {
        await using var context = fixture.CreateDbContext();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CO",
            Name: "Company",
            Cik: "0001000001",
            Cusip: Main,
            EntityType: entityType
        );
        _issuerId = issuer.Id;
        context.Add(issuer);
        context.AddRange(
            Span(Continued, "CO", new(2018, 1, 2), new(2024, 10, 1)),
            Span(Main, "CO", new(2024, 10, 2), new(2026, 11, 30)),
            Span(Stated, "COW", new(2020, 1, 2), new(2022, 5, 10))
        );
        context.AddRange(
            Registration("CO", "Common Stock", new(2024, 8, 1)),
            Registration("COW", "Warrants to purchase Common Stock", new(2022, 3, 1))
        );
        context.Add(
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = issuer.Id,
                Ticker = "COW",
                FiledDate = new(2022, 3, 1),
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0001000001-22-000001",
            }
        );
        var fileNames = FtdImportService.GetFileNames(new DateOnly(2018, 1, 1));
        context.Add(
            new BackfillState
            {
                Name = FtdImportService.ListedCusipSettlementCursorName,
                Floor = FtdImportService.FrontierOf(archiveRead ? fileNames[^1] : fileNames[0]),
            }
        );
        await context.SaveChangesAsync();
    }

    private IssuerSecurityRegistration Registration(
        string symbol,
        string title,
        DateOnly filedOn
    ) =>
        new()
        {
            EquityIssuerId = _issuerId,
            TradingSymbol = symbol,
            Title = title,
            AccessionNumber = $"0001000001-{filedOn:yy}-{filedOn:MMdd}00",
            FiledDate = filedOn,
        };

    private static FailToDeliverCusipSpan Span(
        string cusip,
        string symbol,
        DateOnly first,
        DateOnly last
    ) =>
        new()
        {
            Cusip = cusip,
            Symbol = symbol,
            FirstSettledOn = first,
            LastSettledOn = last,
        };

    private async Task Refresh()
    {
        await using var scope = _services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<CusipCandidateService>()
            .Refresh(CancellationToken.None);
    }

    private async Task<List<CusipHandoverCandidate>> Candidates()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context.Set<CusipHandoverCandidate>().AsNoTracking().ToListAsync();
    }
}
