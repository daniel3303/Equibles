using System.Net;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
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
/// Runs the whole verdict pass on a renamed company: its former share, its former warrant, and an
/// alias that names a right it once listed.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CusipHandoverVerdictServiceTests : IAsyncLifetime
{
    private const string MainCusip = "000002100";
    private const string FormerCusip = "000001100";
    private const string WarrantCusip = "000001118";
    private const string RetiredCusip = "000003100";
    private const string Cik = "0001000001";

    private readonly ParadeDbFixture _fixture;
    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private Func<List<FilingData>> _filings = () =>
        [Filing("8-K", new DateOnly(2019, 5, 1), "2.02,9.01")];
    private ServiceProvider _services;
    private Guid _issuerId;

    public CusipHandoverVerdictServiceTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ReturnsForAnyArgs(_ => _filings());
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _fixture.CreateDbContext());
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<EquityIssuerTickerEvidenceRepository>();
        services.AddScoped<FailToDeliverCusipSpanRepository>();
        services.AddScoped<IssuerSecurityRegistrationRepository>();
        services.AddScoped<BeneficialOwnershipFilingDetailRepository>();
        services.AddScoped<InstitutionalHoldingRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<BackfillStateRepository>();
        services.AddScoped<CusipHandoverVerdictRepository>();
        services.AddScoped<CusipHandoverEvidenceLoader>();
        services.AddScoped<CusipHandoverVerdictService>();
        services.AddSingleton<CusipHandoverFilingLists>();
        services.AddSingleton<ErrorReporter>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_edgar);
        _services = services.BuildServiceProvider();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    // The judgement is about the company's US line, also while a home listing presents the company.
    [Theory]
    [InlineData(null)]
    [InlineData("HOME")]
    public async Task Refresh_ArchiveRead_StoresVerdictsAndMovesNoIdentity(string home)
    {
        await Seed(archiveRead: true, home);
        var before = await Identities();

        (await Refresh()).Should().BeFalse("no issuer is left without a verdict");

        var verdicts = await Verdicts();
        verdicts.Should().HaveCount(3);
        var share = verdicts.Single(row => row.Cusip == FormerCusip);
        share.ListedTicker.Should().Be("OLD");
        share.Verdict.Should().Be(CusipHandoverOutcome.Proven);
        share.Reason.Should().Be(CusipHandoverReason.OwnRecord);
        share.HandoverPath.Should().Be("direct");
        share.NextCusip.Should().Be(MainCusip);
        // Read from what the 13F filers call it: it never had a registration title.
        share.OldClass.Should().Be("common A (filers)");
        share.MainClass.Should().Be("common A (12b)");
        share.BankruptcyCheckedThrough.Should().Be(new DateOnly(2019, 12, 31));
        share.RuleVersion.Should().Be(CusipHandoverRule.Version);
        verdicts
            .Single(row => row.Cusip == WarrantCusip)
            .Reason.Should()
            .Be(CusipHandoverReason.OldNotCommon);
        var alias = verdicts.Single(row => row.Cusip == RetiredCusip);
        alias.ListedTicker.Should().BeEmpty();
        alias.Reason.Should().Be(CusipHandoverReason.OldNotCommon);
        (await Identities()).Should().Equal(before);
    }

    [Fact]
    public async Task Refresh_SameDataAgain_ChangesOnlyTheEvaluationTime()
    {
        await Seed(archiveRead: true);
        await Refresh();
        var first = await Verdicts();
        _edgar.ClearReceivedCalls();

        await Refresh();

        var second = await Verdicts();
        second.Should().BeEquivalentTo(first, options => options.Excluding(row => row.EvaluatedAt));
        second.Should().OnlyContain(row => row.EvaluatedAt > first.Max(old => old.EvaluatedAt));
        // The stretch ended in 2019, and its 8-K list was read through then.
        await _edgar
            .DidNotReceiveWithAnyArgs()
            .GetCompanyFilings(default, default, default, default);
    }

    [Fact]
    public async Task Refresh_ArchiveHalfRead_JudgesNothing()
    {
        await Seed(archiveRead: false);

        (await Refresh()).Should().BeFalse();

        (await Verdicts()).Should().BeEmpty();
    }

    // A listing gets a verdict even when its class is unread. Aliases only get one on a conflict.
    [Theory]
    [InlineData(29, true, "common (12b)")]
    [InlineData(29, false, null)]
    [InlineData(24, true, null)]
    [InlineData(25, true, null)]
    [InlineData(26, true, null)]
    [InlineData(27, true, null)]
    [InlineData(28, true, null)]
    public async Task Refresh_CommonTitle_NamesTheClassOnlyWhenReadInFull(
        int version,
        bool read,
        string expectedClass
    )
    {
        await Seed(archiveRead: true);
        await using (var context = _fixture.CreateDbContext())
        {
            var row = await context
                .Set<IssuerSecurityRegistration>()
                .SingleAsync(row => row.TradingSymbol == "OLDW");
            row.Title = "Common";
            var filing = CoverFilingSeed.Create(_issuerId, row.AccessionNumber, version);
            row.FullTitleDocumentId = read ? filing.Id : null;
            row.FullTitleXbrlContentId = read ? filing.XbrlContentId : null;
            context.Add(filing);
            await context.SaveChangesAsync();
        }

        await Refresh();

        var verdict = (await Verdicts()).Single(row => row.Cusip == WarrantCusip);
        verdict.OldClass.Should().Be(expectedClass);
    }

    // The title was read in full, but the symbol it is filed under was another security's too, so it may be that one's.
    [Theory]
    [InlineData("OLD-W")]
    [InlineData("OTHER")]
    public async Task Refresh_CommonTitleUnderASymbolTwoSecuritiesHad_NamesNoClass(string now)
    {
        await Seed(archiveRead: true);
        await using (var context = _fixture.CreateDbContext())
        {
            var row = await context
                .Set<IssuerSecurityRegistration>()
                .SingleAsync(row => row.TradingSymbol == "OLDW");
            row.Title = "Common";
            var filing = CoverFilingSeed.Create(_issuerId, row.AccessionNumber, 29);
            row.FullTitleDocumentId = filing.Id;
            row.FullTitleXbrlContentId = filing.XbrlContentId;
            var sibling = new EquitySecurity { EquityIssuerId = _issuerId };
            var line = new EquityListing
            {
                EquitySecurityId = sibling.Id,
                MarketCountryCode = "US",
                Ticker = "OLD-W",
            };
            sibling.Listings.Add(line);
            context.AddRange(filing, sibling);
            await context.SaveChangesAsync();
            line.Ticker = now;
            await context.SaveChangesAsync();
        }

        await Refresh();

        (await Verdicts()).Single(row => row.Cusip == WarrantCusip).OldClass.Should().BeNull();
    }

    [Fact]
    public async Task Refresh_FilingListUnavailable_StaysOpenAndIsReadNextTime()
    {
        await Seed(archiveRead: true);
        _filings = () =>
            throw new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable);

        await Refresh();
        (await Verdicts())
            .Single(row => row.Cusip == FormerCusip)
            .Reason.Should()
            .Be(CusipHandoverReason.BankruptcyUnread);

        _filings = () => [Filing("8-K", new DateOnly(2019, 11, 4), "1.03,9.01")];
        await Refresh();

        var verdict = (await Verdicts()).Single(row => row.Cusip == FormerCusip);
        verdict.Reason.Should().Be(CusipHandoverReason.Bankruptcy);
        verdict.BankruptcyOn.Should().Be(new DateOnly(2019, 11, 4));
    }

    private async Task Seed(bool archiveRead, string home = null)
    {
        await using var context = _fixture.CreateDbContext();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NEW",
            Name: "Renamed Company",
            Cik: Cik,
            Cusip: MainCusip,
            EntityType: "operating"
        );
        var retired = UsEquityDirectory.GetOrAddListing(issuer, "OLDW");
        retired.Active = false;
        retired.Security.Cusip = WarrantCusip;
        if (home != null)
            Equibles.TestSupport.EquityIssuerSeed.PresentAtHome(issuer, home);
        _issuerId = issuer.Id;
        context.Add(issuer);
        context.Add(
            new EquityListingCusipEvidence
            {
                EquityIssuerId = issuer.Id,
                ListedTicker = "OLD",
                Cusip = FormerCusip,
            }
        );
        context.Add(
            new EquityIssuerCusipAlias { EquityIssuerId = issuer.Id, Cusip = RetiredCusip }
        );
        context.AddRange(
            Span(FormerCusip, "OLD", new(2018, 1, 2), new(2019, 12, 31)),
            Span(WarrantCusip, "OLDW", new(2018, 1, 2), new(2019, 12, 31)),
            Span(RetiredCusip, "RTS", new(2017, 7, 3), new(2017, 9, 1)),
            Span(MainCusip, "NEW", new(2020, 1, 2), new(2026, 11, 30))
        );
        context.AddRange(
            Registration("NEW", "Class A Common Stock", new(2026, 11, 2)),
            Registration("OLDW", "Warrants to purchase Common Stock", new(2019, 11, 1)),
            Registration("RTS", "Rights to receive one share", new(2017, 8, 1))
        );
        for (var filer = 0; filer < CusipClassReading.MinimumFilers; filer++)
        {
            var holder = new InstitutionalHolder
            {
                Cik = $"{9000 + filer}",
                Name = $"Filer {filer}",
            };
            context.Add(holder);
            context.Add(
                new InstitutionalHolding
                {
                    InstitutionalHolderId = holder.Id,
                    EquityIssuerId = issuer.Id,
                    FilingDate = new(2019, 11, 14),
                    ReportDate = new(2019, 9, 30),
                    FilingType = FilingType.Form13F,
                    TitleOfClass = "Com Cl A",
                    Cusip = FormerCusip,
                    ListedTicker = "OLD",
                    AccessionNumber = $"0000009000-19-00000{filer}",
                    Shares = 100,
                    Value = 1000,
                }
            );
        }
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

    private static FilingData Filing(string form, DateOnly filedOn, string items) =>
        new()
        {
            Form = form,
            FilingDate = filedOn,
            Items = items,
        };

    private async Task<bool> Refresh()
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<CusipHandoverVerdictService>()
            .Refresh(CancellationToken.None);
    }

    private async Task<List<CusipHandoverVerdict>> Verdicts()
    {
        await using var context = _fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context.Set<CusipHandoverVerdict>().AsNoTracking().ToListAsync();
    }

    // Every identity and position row, down to PostgreSQL's own row version.
    private async Task<List<string>> Identities()
    {
        await using var context = _fixture.CreateDbContext();
        return await context
            .Database.SqlQueryRaw<string>(
                """
                SELECT 'claim ' || c.xmin || c::text AS "Value" FROM "EquityListingCusipEvidence" c
                UNION ALL SELECT 'alias ' || a.xmin || a::text FROM "EquityIssuerCusipAlias" a
                UNION ALL SELECT 'security ' || s.xmin || s::text FROM "EquitySecurity" s
                UNION ALL SELECT 'listing ' || l.xmin || l::text FROM "EquityListing" l
                UNION ALL SELECT 'holding ' || h.xmin || h::text FROM "InstitutionalHolding" h
                ORDER BY 1
                """
            )
            .ToListAsync();
    }
}
