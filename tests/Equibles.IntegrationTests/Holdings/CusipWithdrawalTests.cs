using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Withdraws the numbers a stored verdict gives to another security, on recorded SEC settlement
/// dates: two that stopped before the issuer first reported go, and every number that may have an
/// owner, a live listing or a doubt stays.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CusipWithdrawalTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Corvium = "22026V105";
    private const string Innovator = "0001415726";
    private static readonly DateOnly OpenEnded = new(2026, 11, 30);

    private readonly InstitutionalHolder _holder = new()
    {
        Cik = "0001960144",
        Name = "Sample Capital",
    };
    private readonly HoldingsRealtimeReplaySignal _signal = new();
    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private ServiceProvider _services;
    private int _filings;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        FirstReportIs(new(2021, 2, 12));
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
        services.AddScoped<CusipHandoverVerdictRepository>();
        services.AddScoped<CusipHandoverEvidenceLoader>();
        services.AddScoped<CusipWithdrawalProver>();
        services.AddScoped<CusipHandoverFilingLists>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_edgar);
        _services = services.BuildServiceProvider();
        await Save(_holder);
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task Reconcile_NumberStoppedBeforeTheIssuerReported_GoesWithItsPositions()
    {
        var checkmate = await SeedCheckmate();
        var quarter = new DateOnly(2020, 3, 31);
        await SeedHolding(checkmate, "CORV", Corvium, quarter);
        // Two filed lines in one position: one of them can be the company's own share.
        var merged = await SeedHolding(checkmate, null, Corvium, quarter.AddMonths(-3), lines: 2);
        var own = await SeedHolding(checkmate, null, "162818108", new(2021, 3, 31));

        var result = await Reconcile();

        result.Should().Be(new ReusedSymbolClaimService.Result(1, 1, 2, 1, 0));
        RecoveryWasRequested().Should().BeTrue();
        (await Claims()).Should().BeEmpty();
        await using var read = fixture.CreateDbContext();
        (await read.Set<InstitutionalHolding>().SingleAsync()).Id.Should().Be(own.Id);
        (await read.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be(merged.AccessionNumber);
        (await read.Set<CusipHandoverVerdict>().SingleAsync())
            .WithdrawalProof.Should()
            .Be(
                CusipWithdrawalProof.BeforeFirstReport,
                "the verdict keeps the sweeps from recording the pair again"
            );
        (await Reconcile()).Should().Be(new ReusedSymbolClaimService.Result(0, 0, 0, 0, 0));
        RecoveryWasRequested().Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_OneOfTwoNumbersUnderTheSymbolIsInDoubt_KeepsThatOne()
    {
        // Catapult Pharmaceuticals' own number, and one that stopped four years before it reported.
        var japan = await SeedIssuer("JFTH", "1857910", "26140D206", gone: "CPSL");
        await SeedNumber(
            japan,
            "CPSL",
            "16941J205",
            new(2017, 7, 10),
            new(2017, 7, 17),
            CusipWithdrawalProof.BeforeFirstReport
        );
        await SeedNumber(
            japan,
            "CPSL",
            "14903C102",
            new(2021, 5, 3),
            new(2021, 11, 3),
            CusipWithdrawalProof.InDoubt
        );

        (await Reconcile())
            .Should()
            .Be(new ReusedSymbolClaimService.Result(1, 1, 0, 0, 0, Kept: 1));

        (await Claims()).Should().Equal("14903C102");
    }

    [Theory]
    [InlineData("the issuer stated the symbol")]
    [InlineData("the number settled again after the first report")]
    [InlineData("the claim left the issuer")]
    public async Task Reconcile_ProofGoneSinceTheVerdict_DeletesNothing(string change)
    {
        var checkmate = await SeedCheckmate();
        await SeedHolding(checkmate, "CORV", Corvium, new(2020, 3, 31));
        await using (var edit = fixture.CreateDbContext())
        {
            switch (change)
            {
                case "the issuer stated the symbol":
                    edit.Add(
                        new EquityIssuerTickerEvidence
                        {
                            EquityIssuerId = checkmate,
                            Ticker = "CORV",
                            SourceDocumentId = Guid.NewGuid(),
                            AccessionNumber = "0001651431-20-000001",
                            FiledDate = new(2020, 8, 1),
                        }
                    );
                    await edit.SaveChangesAsync();
                    break;
                case "the number settled again after the first report":
                    await edit.Set<FailToDeliverCusipSpan>()
                        .Where(span => span.Cusip == Corvium)
                        .ExecuteUpdateAsync(row =>
                            row.SetProperty(span => span.LastSettledOn, new DateOnly(2021, 3, 1))
                        );
                    break;
                default:
                    var other = await SeedIssuer("OTHR", "77", "000077100");
                    await edit.Set<EquityListingCusipEvidence>()
                        .ExecuteUpdateAsync(row =>
                            row.SetProperty(claim => claim.EquityIssuerId, other)
                        );
                    break;
            }
        }

        var result = await Reconcile();

        result.Claims.Should().Be(0);
        result.Failed.Should().Be(0);
        (await Claims()).Should().Equal(Corvium);
        await using var read = fixture.CreateDbContext();
        (await read.Set<InstitutionalHolding>().CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("a report on the last settlement day")]
    [InlineData("a CIK joined the issuer during the read")]
    [InlineData("EDGAR does not answer")]
    public async Task Reconcile_FirstReportReadAgainNoLongerProvesIt_DeletesNothing(string change)
    {
        var checkmate = await SeedCheckmate();
        await SeedHolding(checkmate, "CORV", Corvium, new(2020, 3, 31));
        switch (change)
        {
            case "a report on the last settlement day":
                FirstReportIs(new(2020, 5, 29));
                break;
            case "a CIK joined the issuer during the read":
                _edgar
                    .GetCompanyFilings(default, default, default, default)
                    .ReturnsForAnyArgs(async _ =>
                    {
                        // This write would wait for ever if the locks were already held.
                        await using var edit = fixture.CreateDbContext();
                        await edit.Set<EquityIssuer>()
                            .Where(row => row.Id == checkmate)
                            .ExecuteUpdateAsync(row =>
                                row.SetProperty(
                                    issuer => issuer.SecondaryCiks,
                                    new List<string> { "77" }
                                )
                            );
                        return [Report(new(2021, 2, 12))];
                    });
                break;
            default:
                _edgar
                    .GetCompanyFilings(default, default, default, default)
                    .ThrowsAsyncForAnyArgs(new HttpRequestException("no answer"));
                break;
        }

        var result = await Reconcile();

        result.Claims.Should().Be(0);
        (await Claims()).Should().Equal(Corvium);
        await using var read = fixture.CreateDbContext();
        (await read.Set<InstitutionalHolding>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Reconcile_LaterUserOfASymbolTheIssuerStillLists_KeepsIt()
    {
        var q32 = await SeedIssuer("QTTB", "1661998", "746964105", lists: "FIXX");
        await SeedOwnLine(q32, "FIXX", "438083107", new(2018, 3, 29), new(2024, 3, 27));
        await SeedSpan("746964105", "QTTB", new(2024, 3, 26), OpenEnded);
        await SeedNumber(
            q32,
            "FIXX",
            "88340G801",
            new(2026, 8, 20),
            OpenEnded,
            CusipWithdrawalProof.LaterUser
        );

        (await Reconcile()).Kept.Should().Be(1);

        (await Claims()).Should().BeEquivalentTo(["438083107", "88340G801"]);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "PTNT")]
    [InlineData(true, "PTN")]
    [InlineData(false, null)]
    public async Task Reconcile_LaterUserNobodyIsKnownToOwn_GoesOnlyWithoutPositions(
        bool held,
        string label
    )
    {
        var palatin = await SeedIssuer("PTN", "911216", "696077601", gone: "PTNT");
        await SeedSpan("696077601", "PTNT", new(2025, 9, 22), new(2025, 11, 7));
        await SeedSpan("696077601", "PTN", new(2025, 11, 17), OpenEnded);
        await SeedOwnLine(palatin, "PTNT", "696077502", new(2025, 5, 9), new(2025, 8, 12));
        await SeedNumber(
            palatin,
            "PTNT",
            "218946648",
            new(2026, 6, 1),
            OpenEnded,
            CusipWithdrawalProof.LaterUser
        );
        if (held)
            await SeedHolding(palatin, label, "218946648", new(2026, 9, 30));

        var result = await Reconcile();

        (await Claims()).Contains("218946648").Should().Be(held);
        result.Kept.Should().Be(held ? 1 : 0);
        result.Claims.Should().Be(held ? 0 : 1);
    }

    [Fact]
    public async Task Reconcile_NumberWithAProvenOwner_WaitsForItsMove()
    {
        // The fund's own annual report states the symbol, so the number is its, not a stray one.
        var earth = await SeedIssuer("ETST", "1538495", "270311103", gone: "UNOV");
        await SeedSpan("270311103", "ETST", new(2017, 6, 15), OpenEnded);
        await SeedNumber(
            earth,
            "UNOV",
            "45782C565",
            new(2019, 11, 5),
            OpenEnded,
            CusipWithdrawalProof.OwnershipNamesOther
        );
        for (var filing = 1; filing <= 2; filing++)
            await Save(
                new BeneficialOwnershipFiling
                {
                    AccessionNumber = $"0001415726-24-{filing:D6}",
                    FilerCik = $"{filing}",
                    IssuerCik = Innovator,
                    IssuerCusip = "45782C565",
                }
            );
        // Without the owner the same number would go: nothing else holds it back.
        await using (var scope = _services.CreateAsyncScope())
            (
                await scope
                    .ServiceProvider.GetRequiredService<CusipWithdrawalProver>()
                    .Prove(earth, "UNOV", "45782C565", null, CancellationToken.None)
            )
                .Should()
                .Be(CusipWithdrawalProof.OwnershipNamesOther);
        await SeedIssuer("INVTR", Innovator, null, lists: "UNOV", entityType: "investment");
        await SeedFundReport("UNOV", new(2025, 10, 31));

        (await Reconcile()).Kept.Should().Be(1);

        (await Claims()).Should().Equal("45782C565");
    }

    private void FirstReportIs(DateOnly date) =>
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ReturnsForAnyArgs([Report(date)]);

    private static FilingData Report(DateOnly date) => new() { Form = "10-12G", FilingDate = date };

    private async Task<Guid> SeedCheckmate()
    {
        var checkmate = await SeedIssuer("CMPI", "1651431", "162818108", gone: "CORV");
        await SeedNumber(
            checkmate,
            "CORV",
            Corvium,
            new(2018, 5, 17),
            new(2020, 5, 29),
            CusipWithdrawalProof.BeforeFirstReport
        );
        return checkmate;
    }

    private async Task<Guid> SeedIssuer(
        string ticker,
        string cik,
        string cusip,
        string gone = null,
        string lists = null,
        string entityType = "operating"
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: ticker,
            Cik: cik,
            Cusip: cusip,
            EntityType: entityType,
            SecondaryTickers: lists == null ? [] : [lists],
            ReferenceTickers: lists == null ? [] : [lists]
        );
        if (gone != null)
            UsEquityDirectory.GetOrAddListing(issuer, gone).Active = false;
        await Save(issuer);
        await Save(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = ticker,
                Title = "Common Stock",
                AccessionNumber = $"{cik}-26-000001",
                FiledDate = new(2026, 8, 1),
            }
        );
        return issuer.Id;
    }

    private async Task SeedOwnLine(
        Guid issuer,
        string ticker,
        string cusip,
        DateOnly first,
        DateOnly last
    )
    {
        await Save(
            new EquityListingCusipEvidence
            {
                EquityIssuerId = issuer,
                ListedTicker = ticker,
                Cusip = cusip,
                FirstSettledOn = first,
                LastSettledOn = last,
            }
        );
        await SeedSpan(cusip, ticker, first, last);
    }

    private async Task SeedNumber(
        Guid issuer,
        string ticker,
        string cusip,
        DateOnly first,
        DateOnly last,
        CusipWithdrawalProof proof
    )
    {
        await SeedOwnLine(issuer, ticker, cusip, first, last);
        await Save(
            new CusipHandoverVerdict
            {
                EquityIssuerId = issuer,
                ListedTicker = ticker,
                Cusip = cusip,
                Verdict = CusipHandoverOutcome.Undecided,
                Reason = CusipHandoverReason.NoHandover,
                FirstSettledOn = first,
                LastSettledOn = last,
                BankruptcyCheckedThrough = last,
                WithdrawalProof = proof,
            }
        );
    }

    private Task SeedSpan(string cusip, string symbol, DateOnly first, DateOnly last) =>
        Save(
            new FailToDeliverCusipSpan
            {
                Cusip = cusip,
                Symbol = symbol,
                FirstSettledOn = first,
                LastSettledOn = last,
            }
        );

    private Task SeedFundReport(string ticker, DateOnly period)
    {
        const string accession = "0001415726-26-000009";
        var report = new NCenRegistrantReport
        {
            AccessionNumber = accession,
            RegistrantCik = Innovator,
            FilingDate = period.AddDays(70),
            ReportEndingPeriod = period,
            DataSetYear = 2026,
            DataSetQuarter = 1,
        };
        var fund = new NCenFundReport
        {
            FundId = $"{accession}:S000066000",
            SeriesId = "S000066000",
            RegistrantCik = Innovator,
            AccessionNumber = accession,
            FilingDate = report.FilingDate,
            ReportEndingPeriod = period,
        };
        fund.ExchangeListings.Add(
            new NCenFundExchangeListing { Exchange = "ARCX", Ticker = ticker }
        );
        report.Funds.Add(fund);
        return Save(report);
    }

    private async Task<InstitutionalHolding> SeedHolding(
        Guid issuer,
        string label,
        string cusip,
        DateOnly quarter,
        int lines = 1
    )
    {
        var holding = new InstitutionalHolding
        {
            InstitutionalHolderId = _holder.Id,
            EquityIssuerId = issuer,
            FilingDate = quarter.AddDays(40),
            ReportDate = quarter,
            FilingType = FilingType.Form13F,
            TitleOfClass = "COM",
            Cusip = cusip,
            ListedTicker = label,
            AccessionNumber = $"0001960144-26-{++_filings:D6}",
            Shares = 100,
            Value = 1000,
        };
        for (var line = 1; line <= lines; line++)
            holding.ManagerEntries.Add(
                new HoldingManagerEntry { ManagerNumber = line, Shares = 10 }
            );
        await Save(holding);
        return holding;
    }

    private async Task Save(object entity)
    {
        await using var context = fixture.CreateDbContext();
        context.Add(entity);
        await context.SaveChangesAsync();
    }

    private async Task<List<string>> Claims()
    {
        await using var read = fixture.CreateDbContext();
        return await read.Set<EquityListingCusipEvidence>()
            .Select(claim => claim.Cusip)
            .Order()
            .ToListAsync();
    }

    private bool RecoveryWasRequested() =>
        _signal.WaitForRecoveryAsync(CancellationToken.None).IsCompletedSuccessfully;

    private Task<ReusedSymbolClaimService.Result> Reconcile() =>
        new ReusedSymbolClaimService(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _signal,
            NullLogger<ReusedSymbolClaimService>.Instance
        ).Reconcile(CancellationToken.None);
}
