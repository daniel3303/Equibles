using System.IO.Compression;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.IntegrationTests.Worker;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Result = Equibles.Holdings.HostedService.Services.ListedCusipTransferService.Result;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Pins what the transfer pass does with a number whose symbol moved to another issuer, on the
/// recorded dates and reports of real funds: the number and its positions follow, under the label
/// an import would give them, and nothing of either issuer is lost or counted twice.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class MovedSymbolTransferTests : IAsyncLifetime
{
    private const string Lei = "5493005TVT7IVX82QV02";
    private static readonly DateOnly Quarter = new(2022, 6, 30);

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private readonly HoldingsRealtimeReplaySignal _signal = new();
    private readonly ILogger<ListedCusipTransferService> _logger = Substitute.For<
        ILogger<ListedCusipTransferService>
    >();
    private readonly InstitutionalHolder _holder = new()
    {
        Cik = "0001960144",
        Name = "Sample Capital",
    };
    private readonly InstitutionalHolder _otherHolder = new()
    {
        Cik = "0001960145",
        Name = "Other Capital",
    };
    private int _filings;
    private int _issuers;

    public MovedSymbolTransferTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        await Save(_holder, _otherHolder);
    }

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    // The importer names no label for the main US line, also while a home listing presents the company.
    [Theory]
    [InlineData(null)]
    [InlineData("BITH")]
    public async Task Transfer_FundsMainSymbol_StoresTheMovedPositionsWithoutALabel(string home)
    {
        var etc = await SeedIssuer("Exchange Traded Concepts Trust", "1452937", gone: "BITQ");
        var bitwise = await SeedIssuer("Bitwise Funds Trust", "1928561", main: "BITQ", home: home);
        var claim = await SeedClaim(etc, "BITQ", "09175C103");
        await SeedSpan("09175C103", "BITQ", new(2025, 10, 28), new(2026, 11, 30));
        await SeedReport(
            "BITQ",
            "S000093581",
            "1928561",
            "529900RV5VBFAXYSZE05",
            new(2025, 12, 31)
        );
        var quarter = new DateOnly(2025, 12, 31);
        await Save(new AumQuarterlySnapshot { ReportDate = quarter });
        var fund = await SeedHolding(etc, "BITQ", "09175C103", quarter);
        var trustsOther = await SeedHolding(etc, "OTHR", "301505707", quarter);

        var result = await Transfer();

        result.Should().Be(new Result(1, 1, 1, 0));
        RecoveryWasRequested().Should().BeFalse();
        var moved = await Reload(fund);
        moved.EquityIssuerId.Should().Be(bitwise);
        moved.ListedTicker.Should().BeNull();
        moved.Shares.Should().Be(fund.Shares);
        (await Reload(trustsOther)).EquityIssuerId.Should().Be(etc);
        await using var read = FreshContext();
        var evidence = await read.Set<EquityListingCusipEvidence>().SingleAsync(e => e.Id == claim);
        evidence.EquityIssuerId.Should().Be(bitwise);
        evidence.ListedTicker.Should().Be("BITQ");
        evidence.FirstSettledOn.Should().Be(new DateOnly(2025, 10, 28));
        evidence.LastSettledOn.Should().Be(new DateOnly(2026, 11, 30));
        (await read.Set<AumQuarterlySnapshot>().SingleAsync()).DirtyAt.Should().NotBeNull();
    }

    // A line the company left for another US line is no main line, so its positions name it.
    [Fact]
    public async Task Transfer_FundsFormerMainSymbol_KeepsTheLabelOnTheMovedPositions()
    {
        var etc = await SeedIssuer("Exchange Traded Concepts Trust", "1452937", gone: "BITQ");
        var bitwise = await SeedIssuer(
            "Bitwise Funds Trust",
            "1928561",
            main: "BITW",
            lists: "BITQ"
        );
        await using (var move = FreshContext())
        {
            var former = await move.Set<EquityListing>()
                .Where(line => line.Security.EquityIssuerId == bitwise && line.Ticker == "BITQ")
                .Select(line => (Guid?)line.Id)
                .SingleAsync();
            await move.Set<EquityIssuerPresentation>()
                .Where(row => row.EquityIssuerId == bitwise)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.PreviousEquityListingId, former)
                );
        }
        await SeedClaim(etc, "BITQ", "09175C103");
        await SeedSpan("09175C103", "BITQ", new(2025, 10, 28), new(2026, 11, 30));
        await SeedReport(
            "BITQ",
            "S000093581",
            "1928561",
            "529900RV5VBFAXYSZE05",
            new(2025, 12, 31)
        );
        var fund = await SeedHolding(etc, "BITQ", "09175C103", new(2025, 12, 31));

        await Transfer();

        var moved = await Reload(fund);
        moved.EquityIssuerId.Should().Be(bitwise);
        moved.ListedTicker.Should().Be("BITQ");
    }

    [Fact]
    public async Task Transfer_FundChangedItsSymbolToo_WritesTheLabelTheFundListsUnder()
    {
        // The fund traded as FDIV until 2022 and as HISF since; another trust's fund took FDIV.
        var ea = await SeedIssuer("EA Series Trust", "1592900", lists: "FDIV");
        var firstTrust = await SeedIssuer(
            "First Trust Exchange-Traded Fund IV",
            "1517936",
            lists: "HISF"
        );
        await SeedClaim(ea, "FDIV", "33739Q309");
        await SeedClaim(ea, "FDIV", "02072L417");
        await SeedSpan("33739Q309", "FDIV", new(2017, 6, 19), new(2022, 2, 25));
        await SeedSpan("33739Q309", "HISF", new(2022, 3, 1), new(2026, 11, 30));
        await SeedSpan("02072L417", "FDIV", new(2023, 9, 22), new(2026, 11, 30));
        await SeedReport(
            "HISF",
            "S000046109",
            "1517936",
            "549300OJJGOE7SUG3624",
            new(2024, 10, 31)
        );
        await SeedReport("FDIV", "S000081525", "1592900", "52990051EP6ZB90QPC79", new(2024, 7, 31));
        var quarter = new DateOnly(2024, 9, 30);
        var fund = await SeedHolding(ea, "FDIV", "33739Q309", quarter);
        // One position an import made of two lines while both numbers shared the label.
        var staying = await SeedHolding(ea, "FDIV", "02072L417", quarter, _otherHolder, lines: 2);

        var result = await Transfer();

        result.Should().Be(new Result(1, 1, 1, 0, Queued: 1));
        var moved = await Reload(fund);
        moved.EquityIssuerId.Should().Be(firstTrust);
        moved.ListedTicker.Should().Be("HISF");
        (await Reload(staying)).EquityIssuerId.Should().Be(ea);
        await using var read = FreshContext();
        (await read.Set<EquityListingCusipEvidence>().SingleAsync(e => e.Cusip == "33739Q309"))
            .ListedTicker.Should()
            .Be("HISF");
        (await Queued()).Should().Equal((staying.AccessionNumber, StoredReplay));
        RecoveryWasRequested().Should().BeTrue();
    }

    [Fact]
    public async Task Transfer_NumberOfASecurityThatIsNotTheMainOne_IsClearedThereAndClaimedByTheOwner()
    {
        var neos = await SeedIssuer("NEOS ETF Trust", "1848758", gone: "AAPY");
        var kurv = await SeedIssuer("Kurv ETF Trust", "1782952", lists: "AAPY");
        await using (var seed = FreshContext())
            await seed.Set<EquitySecurity>()
                .Where(security =>
                    security.EquityIssuerId == neos
                    && security.Listings.Any(listing => listing.Ticker == "AAPY")
                )
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(security => security.Cusip, "500948500")
                        .SetProperty(security => security.Isin, "US5009485002")
                );
        await SeedSpan("500948500", "AAPY", new(2024, 11, 19), new(2026, 11, 23));
        await SeedReport("AAPY", "S000086185", "1782952", "529900MPX9WJ8C4Z3I63", new(2025, 5, 31));
        var unlabelled = await SeedHolding(neos, null, "500948500", new(2025, 6, 30));

        (await Transfer()).Should().Be(new Result(1, 1, 1, 0));

        await using var read = FreshContext();
        (await read.Set<EquitySecurity>().Where(s => s.EquityIssuerId == neos).ToListAsync())
            .Should()
            .OnlyContain(security => security.Cusip == null && security.Isin == null);
        var claim = await read.Set<EquityListingCusipEvidence>().SingleAsync();
        claim.EquityIssuerId.Should().Be(kurv);
        claim.ListedTicker.Should().Be("AAPY");
        var moved = await Reload(unlabelled);
        moved.EquityIssuerId.Should().Be(kurv);
        moved.ListedTicker.Should().Be("AAPY");
        (await Transfer()).Should().Be(new Result(0, 0, 0, 0));
    }

    [Fact]
    public async Task Transfer_RetiredNumber_BecomesTheOwnersClaim()
    {
        var edgar = await SeedIssuer("Quality EDGAR Solutions, LLC", "1387131", gone: "GRNY");
        var tidal = await SeedIssuer("Tidal Trust III", "1722388", lists: "GRNY");
        await Save(new EquityIssuerCusipAlias { EquityIssuerId = edgar, Cusip = "886364231" });
        await Save(Watched(edgar, "886364231"));
        await Save(Watched(edgar, "000001100"));
        await SeedSpan("886364231", "GRNY", new(2024, 11, 8), new(2026, 11, 23));
        await SeedReport(
            "GRNY",
            "S000088227",
            "1722388",
            "2549006IMQU1DGTKW325",
            new(2025, 10, 31)
        );
        var holding = await SeedHolding(edgar, null, "886364231", new(2026, 3, 31));

        (await Transfer()).Should().Be(new Result(1, 1, 1, 0));

        await using var read = FreshContext();
        (await read.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        (await read.Set<EquityListingCusipEvidence>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(tidal);
        (await Reload(holding)).EquityIssuerId.Should().Be(tidal);
        var watched = await read.Set<LateCusipSeries>().ToDictionaryAsync(row => row.Cusip);
        (watched["886364231"].IsActive, watched["886364231"].IsConverted)
            .Should()
            .Be((false, false));
        watched["886364231"].DecisionVersion.Should().Be(2);
        (watched["000001100"].IsActive, watched["000001100"].DecisionVersion)
            .Should()
            .Be((true, 1L));
        // The number is free for the row of the issuer it went to.
        await Save(Watched(tidal, "886364231"));
    }

    private static LateCusipSeries Watched(Guid issuerId, string cusip) =>
        new()
        {
            EquityIssuerId = issuerId,
            Cusip = cusip,
            IsActive = true,
            IsConverted = true,
            LastSettledOn = new(2026, 11, 23),
            ChainStatus = LateCusipChainStatus.Unproven,
        };

    [Fact]
    public async Task Transfer_NewNumberStartsTheDayAfterTheListersLast_MovesNothing()
    {
        // The fund left Innovator for another trust that week and the directory still names
        // Innovator: the number before being the lister's says nothing of this one.
        var sageworth = await SeedIssuer("Sageworth Trust Co", "1482688", gone: "FFTY");
        var innovator = await SeedIssuer("Innovator ETFs Trust", "1415726", lists: "FFTY");
        var claim = await SeedClaim(sageworth, "FFTY", "14016P206");
        await SeedClaim(innovator, "FFTY", "45782C102");
        await SeedSpan("45782C102", "FFTY", new(2017, 11, 21), new(2026, 4, 27));
        await SeedSpan("14016P206", "FFTY", new(2026, 4, 28), new(2026, 11, 19));
        await SeedSpan("14016P107", "BOUT", new(2026, 4, 28), new(2026, 10, 27));
        await SeedReport(
            "FFTY",
            "S000047761",
            "1415726",
            "549300QQTQDDIU5RFC17",
            new(2025, 10, 31)
        );
        await Save(Fund(innovator, "S000047761", "FFTY"));
        var holding = await SeedHolding(sageworth, "FFTY", "14016P206", new(2026, 9, 30));

        (await Transfer()).Should().Be(new Result(0, 0, 0, 0));

        await using var read = FreshContext();
        (await read.Set<EquityListingCusipEvidence>().SingleAsync(e => e.Id == claim))
            .EquityIssuerId.Should()
            .Be(sageworth);
        (await Reload(holding)).EquityIssuerId.Should().Be(sageworth);
        Warnings()
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("NumberFamilyNotTheirs: FFTY 14016P206");
    }

    [Fact]
    public async Task Transfer_AnotherFundGivesTheNumberAWrongLei_StillMovesIt()
    {
        var edgar = await SeedIssuer("Quality EDGAR Solutions, LLC", "1387131", gone: "GRNY");
        var tidal = await SeedIssuer("Tidal Trust III", "1722388", lists: "GRNY");
        await SeedClaim(edgar, "GRNY", "886364231");
        await SeedSpan("886364231", "GRNY", new(2024, 11, 8), new(2026, 11, 23));
        await SeedReport(
            "GRNY",
            "S000088227",
            "1722388",
            "2549006IMQU1DGTKW325",
            new(2025, 10, 31)
        );
        var portfolio = new NportFiling
        {
            RegistrantCik = "1500001",
            AccessionNumber = "0003000000-26-000001",
            FilingDate = new DateOnly(2026, 5, 20),
            ReportPeriodDate = new DateOnly(2026, 3, 31),
            ReportPeriodEnd = new DateOnly(2026, 3, 31),
            SeriesId = "S000099999",
        };
        portfolio.Holdings.Add(
            new NportHolding
            {
                Name = "Granny Shots",
                Cusip = "886364231",
                Lei = "549300SPONSORCORP001",
                Balance = 10,
                Units = "NS",
                ValueUsd = 400,
            }
        );
        await Save(portfolio);
        var holding = await SeedHolding(edgar, "GRNY", "886364231", new(2026, 3, 31));

        (await Transfer()).Should().Be(new Result(1, 1, 1, 0));

        (await Reload(holding)).EquityIssuerId.Should().Be(tidal);
    }

    [Fact]
    public async Task Transfer_AHolderFiledBothNumbers_OneImportLaterItHoldsTheirSumUnderOneLabel()
    {
        var (etc, sprott) = await SeedUrnm();
        // Read while the old number is still on the earlier trust: one position on each issuer.
        await Import();
        var alone = await SeedHolding(etc, "URNM", "301505715", Quarter, _otherHolder);

        var result = await Transfer();

        result.Should().Be(new Result(1, 1, 1, 0, Queued: 1));
        (await Reload(alone)).EquityIssuerId.Should().Be(sprott);
        // The new number's row still stands, so no page warns of a filing being recovered.
        (await Queued())
            .Should()
            .Equal(("ACC-301", StoredReplay));
        (await PositionsOfTheHolder())
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<InstitutionalHolding>(position =>
                position.EquityIssuerId == sprott && position.Shares == 300
            );

        await Import();

        var summed = (await PositionsOfTheHolder()).Should().ContainSingle().Subject;
        summed.EquityIssuerId.Should().Be(sprott);
        summed.ListedTicker.Should().Be("URNM");
        summed.Shares.Should().Be(1_000);
        (await Transfer()).Should().Be(new Result(0, 0, 0, 0));
        (await PositionsOfTheHolder()).Should().ContainSingle().Which.Shares.Should().Be(1_000);
        // The old trust's reports still name the symbol, which must not read as a refusal.
        Warnings().Should().NotContain(warning => warning.Contains("stay where they are"));
    }

    [Fact]
    public async Task Transfer_CollidingPositionNoImportCanRebuild_KeepsTheNumberAndWarnsOnce()
    {
        var (etc, sprott) = await SeedUrnm();
        var stake = await SeedHolding(
            etc,
            "URNM",
            "301505715",
            Quarter,
            filingType: FilingType.Schedule13G
        );
        await SeedHolding(
            sprott,
            "URNM",
            "85208P303",
            Quarter,
            filingType: FilingType.Schedule13G,
            accession: stake.AccessionNumber
        );
        var free = await SeedHolding(etc, "URNM", "301505715", Quarter);

        (await Transfer()).Should().Be(new Result(0, 0, 0, 1));
        (await Transfer()).Should().Be(new Result(0, 0, 0, 1));

        (await Reload(stake)).EquityIssuerId.Should().Be(etc);
        (await Reload(free)).EquityIssuerId.Should().Be(etc);
        (await Queued()).Should().BeEmpty();
        Warnings().Should().ContainSingle().Which.Should().Contain("URNM 301505715 stays");
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "2022-07-01")]
    public async Task Transfer_OneImportCannotAddTheTwoPositionsUp_KeepsTheWholeNumber(
        bool sameFiling,
        string historyFloor
    )
    {
        // Two filings: an add-on amendment replaces the position it overlaps. One filing from
        // before the history floor: the recovery closes it without storing it.
        var (etc, sprott) = await SeedUrnm();
        var old = await SeedHolding(etc, "URNM", "301505715", Quarter);
        var added = await SeedHolding(
            sprott,
            "URNM",
            "85208P303",
            Quarter,
            accession: sameFiling ? old.AccessionNumber : null
        );
        var free = await SeedHolding(etc, "URNM", "301505715", Quarter, _otherHolder);
        DateTime? floor = historyFloor == null ? null : DateTime.Parse(historyFloor);

        (await Transfer(floor)).Should().Be(new Result(0, 0, 0, 1));
        (await Transfer(floor)).Should().Be(new Result(0, 0, 0, 1));

        (await Reload(old)).EquityIssuerId.Should().Be(etc);
        (await Reload(free)).EquityIssuerId.Should().Be(etc);
        (await Reload(added)).Shares.Should().Be(100);
        (await Queued()).Should().BeEmpty();
        Warnings().Should().ContainSingle().Which.Should().Contain("URNM 301505715 stays");
    }

    // The staying position can carry the main US symbol itself, whatever listing presents the company.
    [Theory]
    [InlineData(null, null)]
    [InlineData("QEDH", "QEDG")]
    public async Task Transfer_RetiredNumberMergedWithTheMainSecurity_ReadsBothFilingsAgain(
        string home,
        string stayingLabel
    )
    {
        // A retired number and the main security both resolve to no label, so an import stored a
        // manager's two lines as one position under either number.
        var edgar = await SeedIssuer(
            "Quality EDGAR Solutions, LLC",
            "1387131",
            main: "QEDG",
            gone: "GRNY",
            home: home
        );
        await SeedIssuer("Tidal Trust III", "1722388", lists: "GRNY");
        await using (var seed = FreshContext())
            await seed.Set<EquitySecurity>()
                .Where(security =>
                    security.EquityIssuerId == edgar
                    && security.Listings.Any(listing => listing.Ticker == "QEDG")
                )
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(security => security.Cusip, "74736A103")
                );
        await Save(new EquityIssuerCusipAlias { EquityIssuerId = edgar, Cusip = "886364231" });
        await SeedSpan("886364231", "GRNY", new(2024, 11, 8), new(2026, 11, 23));
        await SeedReport(
            "GRNY",
            "S000088227",
            "1722388",
            "2549006IMQU1DGTKW325",
            new(2025, 10, 31)
        );
        var quarter = new DateOnly(2026, 3, 31);
        var moved = await SeedHolding(edgar, null, "886364231", quarter, lines: 2);
        var staying = await SeedHolding(
            edgar,
            stayingLabel,
            "74736A103",
            quarter,
            _otherHolder,
            lines: 2
        );
        await SeedHolding(edgar, null, "74736A103", quarter.AddMonths(-3));

        (await Transfer()).Should().Be(new Result(1, 1, 1, 0, Queued: 2));

        (await Queued())
            .Should()
            .BeEquivalentTo([
                (moved.AccessionNumber, StoredReplay),
                (staying.AccessionNumber, StoredReplay),
            ]);
    }

    [Fact]
    public async Task Transfer_StoppedBeforeItsStepWasRecorded_QueuesEachFilingOnce()
    {
        var edgar = await SeedIssuer("Quality EDGAR Solutions, LLC", "1387131", gone: "GRNY");
        await SeedIssuer("Tidal Trust III", "1722388", lists: "GRNY");
        await using (var seed = FreshContext())
            await seed.Set<EquitySecurity>()
                .Where(security =>
                    security.EquityIssuerId == edgar
                    && security.Listings.Any(listing => listing.Ticker != "GRNY")
                )
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(security => security.Cusip, "74736A103")
                );
        await Save(new EquityIssuerCusipAlias { EquityIssuerId = edgar, Cusip = "886364231" });
        await SeedSpan("886364231", "GRNY", new(2024, 11, 8), new(2026, 11, 23));
        await SeedReport(
            "GRNY",
            "S000088227",
            "1722388",
            "2549006IMQU1DGTKW325",
            new(2025, 10, 31)
        );
        var quarter = new DateOnly(2026, 3, 31);
        await SeedHolding(edgar, null, "886364231", quarter, lines: 2);
        await SeedHolding(edgar, null, "74736A103", quarter, _otherHolder, lines: 2);
        await SeedHolding(edgar, null, "74736A103", quarter.AddMonths(-3));
        var passes = new List<Result>();
        List<HoldingsImportFailure> queued = null;

        await StoppedStep.RunTwice(
            _fixture,
            async _ => passes.Add(await Transfer()),
            async () => queued = await QueueRows()
        );

        passes[0].Queued.Should().Be(2);
        passes[1].Should().Be(new Result(0, 0, 0, 0));
        // Queuing a filing again restarts its attempt, which moves the row's times.
        (await QueueRows())
            .Should()
            .BeEquivalentTo(queued);
    }

    private async Task<List<HoldingsImportFailure>> QueueRows()
    {
        await using var read = FreshContext();
        return await read.Set<HoldingsImportFailure>().AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task Transfer_SecuritysOwnNumberMergedWithAClaimThatStays_ReadsBothFilingsAgain()
    {
        // The security resolves to its one symbol, the label of the claim beside it.
        var neos = await SeedIssuer("NEOS ETF Trust", "1848758", gone: "AAPY");
        await SeedIssuer("Kurv ETF Trust", "1782952", lists: "AAPY");
        await using (var seed = FreshContext())
            await seed.Set<EquitySecurity>()
                .Where(security =>
                    security.EquityIssuerId == neos
                    && security.Listings.Any(listing => listing.Ticker == "AAPY")
                )
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(security => security.Cusip, "500948500")
                );
        await SeedClaim(neos, "AAPY", "78433H725");
        await SeedSpan("78433H725", "AAPY", new(2023, 11, 1), new(2024, 11, 18));
        await SeedSpan("500948500", "AAPY", new(2024, 11, 19), new(2026, 11, 23));
        await SeedReport("AAPY", "S000086185", "1782952", "529900MPX9WJ8C4Z3I63", new(2025, 5, 31));
        var quarter = new DateOnly(2024, 12, 31);
        var moved = await SeedHolding(neos, "AAPY", "500948500", quarter, lines: 2);
        var staying = await SeedHolding(neos, "AAPY", "78433H725", quarter, _otherHolder, lines: 2);

        (await Transfer()).Should().Be(new Result(1, 1, 1, 0, Queued: 2));

        (await Queued())
            .Should()
            .BeEquivalentTo([
                (moved.AccessionNumber, StoredReplay),
                (staying.AccessionNumber, StoredReplay),
            ]);
    }

    [Fact]
    public async Task Reconcile_NumberOfAnotherIssuersFundNotMovedYet_IsNotWithdrawn()
    {
        // The transfer failed or held the number back this cycle, and the old issuer's own
        // listing looks like one another company used first.
        var (etc, _) = await SeedUrnm();
        await SeedClaim(etc, "URNM", "30151E104", new(2022, 6, 2), new(2026, 11, 23));
        Guid listingId;
        await using (var seed = FreshContext())
        {
            var listing = await seed.Set<EquityListing>()
                .SingleAsync(row => row.Ticker == "URNM" && row.Security.EquityIssuerId == etc);
            listing.IsReferenceListed = true;
            listing.PriceHistoryBackfilled = true;
            listingId = listing.Id;
            await seed.SaveChangesAsync();
        }
        await Save(FirstPrice(listingId, "URNM", new DateOnly(2022, 6, 1)));
        var holding = await SeedHolding(etc, "URNM", "301505715", new(2021, 12, 31));

        await new ReusedSymbolClaimService(
            ScopeFactory(),
            _signal,
            Substitute.For<ILogger<ReusedSymbolClaimService>>()
        ).Reconcile(CancellationToken.None);

        (await Reload(holding)).EquityIssuerId.Should().Be(etc);
        await using var read = FreshContext();
        (await read.Set<EquityListingCusipEvidence>().AnyAsync(e => e.Cusip == "301505715"))
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task Transfer_CompanyUsedTheSymbolFirst_MovesNothingAndWarnsOnce()
    {
        var luminar = await SeedIssuer("Luminar Technologies, Inc.", "1758057", gone: "LAZR");
        var tema = await SeedIssuer("Tema ETF Trust", "1944285", lists: "LAZR");
        await SeedClaim(luminar, "LAZR", "550424105");
        await SeedClaim(tema, "LAZR", "87975E743");
        await SeedSpan("550424105", "LAZR", new(2020, 12, 3), new(2024, 11, 21));
        await SeedSpan("87975E743", "LAZR", new(2026, 7, 1), new(2026, 11, 24));
        await Save(Fund(tema, "S000105991", "LAZR"));
        var holding = await SeedHolding(luminar, "LAZR", "550424105", new(2023, 3, 31));

        (await Transfer()).Should().Be(new Result(0, 0, 0, 0));
        (await Transfer()).Should().Be(new Result(0, 0, 0, 0));

        (await Reload(holding)).EquityIssuerId.Should().Be(luminar);
        Warnings().Should().ContainSingle().Which.Should().Contain("EarlierUser: LAZR 550424105");
    }

    [Fact]
    public async Task Transfer_FundThatLeftAClosedTrust_IsNotSentHomeToIt()
    {
        // The earlier trust reported a later year without the fund, which alone reads as a fund
        // that ended and belongs to its last trust.
        var (etc, sprott) = await SeedUrnm();
        await SeedReport("OTHR", "S000066760", "1452937", null, new(2024, 8, 31));
        // The earlier trust's other fund, which holds the same issuer number.
        await SeedClaim(etc, "OTHR", "301505707");
        await Save(Fund(etc, "S000066759", "URNM", new DateOnly(2022, 5, 31)));
        await using (var seed = FreshContext())
            await seed.Set<EquityListing>()
                .Where(listing =>
                    listing.Ticker == "URNM" && listing.Security.EquityIssuerId == etc
                )
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(listing => listing.DelistedOn, new DateOnly(2022, 5, 31))
                );
        var holding = await SeedHolding(etc, "URNM", "301505715", new(2021, 12, 31));

        (await Transfer()).Should().Be(new Result(1, 1, 1, 0));
        (await Transfer()).Should().Be(new Result(0, 0, 0, 0));

        (await Reload(holding)).EquityIssuerId.Should().Be(sprott);
    }

    [Fact]
    public async Task Reconcile_EarlierNumberOfAMovedFund_IsNotWithdrawnAsAnEarlierUsers()
    {
        // The new trust's own price history begins after the old number last settled, the shape
        // of a symbol another company used first.
        var (_, sprott) = await SeedUrnm(
            pricedSince: new DateOnly(2022, 6, 1),
            newNumberSince: new DateOnly(2022, 6, 2)
        );
        var holding = await SeedHolding(sprott, "URNM", "301505715", new(2021, 12, 31));
        await using (var move = FreshContext())
            await move.Set<EquityListingCusipEvidence>()
                .ExecuteUpdateAsync(set => set.SetProperty(e => e.EquityIssuerId, sprott));

        await new ReusedSymbolClaimService(
            ScopeFactory(),
            _signal,
            Substitute.For<ILogger<ReusedSymbolClaimService>>()
        ).Reconcile(CancellationToken.None);

        await using var read = FreshContext();
        (await read.Set<EquityListingCusipEvidence>().CountAsync()).Should().Be(2);
        (await Reload(holding)).EquityIssuerId.Should().Be(sprott);
    }

    private const HoldingsImportFailureReason StoredReplay =
        HoldingsImportFailureReason.StoredReplay;

    // The uranium fund that left Exchange Traded Concepts Trust for Sprott's in April 2022, with
    // its new number already on the new trust and the old one left behind.
    private async Task<(Guid Etc, Guid Sprott)> SeedUrnm(
        DateOnly? pricedSince = null,
        DateOnly? newNumberSince = null
    )
    {
        var etc = await SeedIssuer("Exchange Traded Concepts Trust", "1452937", gone: "URNM");
        var sprott = await SeedIssuer(
            "Sprott Funds Trust",
            "1728683",
            lists: "URNM",
            pricedSince: pricedSince
        );
        var since = newNumberSince ?? new DateOnly(2022, 4, 26);
        await SeedClaim(etc, "URNM", "301505715", new(2019, 12, 6), new(2022, 4, 25));
        await SeedClaim(sprott, "URNM", "85208P303", since, new(2026, 11, 23));
        await SeedSpan("301505715", "URNM", new(2019, 12, 6), new(2022, 4, 25));
        await SeedSpan("85208P303", "URNM", since, new(2026, 11, 23));
        await SeedReport("URNM", "S000066759", "1452937", Lei, new(2021, 8, 31));
        await SeedReport("URNM", "S000075060", "1728683", Lei, new(2023, 12, 31));
        return (etc, sprott);
    }

    private async Task<Guid> SeedIssuer(
        string name,
        string cik,
        string main = null,
        string lists = null,
        string gone = null,
        DateOnly? pricedSince = null,
        string home = null
    )
    {
        string[] live = [.. new[] { main, lists }.Where(ticker => ticker != null)];
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: main ?? $"PAAA{++_issuers}",
            Name: name,
            Cik: cik,
            EntityType: "investment",
            SecondaryTickers: [.. live],
            ReferenceTickers: [.. live],
            PriceHistoryBackfilledTickers: pricedSince == null ? [] : [.. live]
        );
        if (gone != null)
            UsEquityDirectory.GetOrAddListing(issuer, gone).Active = false;
        if (home != null)
            Equibles.TestSupport.EquityIssuerSeed.PresentAtHome(issuer, home);
        await Save(issuer);
        if (pricedSince is { } since)
            await Save(
                FirstPrice(
                    issuer
                        .Securities.SelectMany(security => security.Listings)
                        .Single(listing => listing.Ticker == lists)
                        .Id,
                    lists,
                    since
                )
            );
        return issuer.Id;
    }

    private static EquityDailyStockPrice FirstPrice(Guid listingId, string ticker, DateOnly date) =>
        new()
        {
            EquityListingId = listingId,
            SourceTicker = ticker,
            Date = date,
            Open = 25,
            High = 25,
            Low = 25,
            Close = 25,
            AdjustedClose = 25,
            Volume = 1_000,
        };

    private async Task<Guid> SeedClaim(
        Guid issuerId,
        string ticker,
        string cusip,
        DateOnly? first = null,
        DateOnly? last = null
    )
    {
        var claim = new EquityListingCusipEvidence
        {
            EquityIssuerId = issuerId,
            ListedTicker = ticker,
            Cusip = cusip,
            FirstSettledOn = first,
            LastSettledOn = last,
        };
        await Save(claim);
        return claim.Id;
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

    private static FundSeries Fund(
        Guid issuerId,
        string seriesId,
        string ticker,
        DateOnly? lastReport = null
    )
    {
        var period = lastReport ?? new DateOnly(2026, 9, 30);
        return new FundSeries
        {
            IdentityKey = $"cs:{issuerId}:{seriesId}",
            Slug = $"fund-{seriesId.ToLowerInvariant()}",
            EquityIssuerId = issuerId,
            SeriesId = seriesId,
            SeriesName = "Fund",
            ClassTickers = [ticker],
            LatestNportFilingId = Guid.NewGuid(),
            LatestReportPeriodDate = period,
            LatestFilingDate = period.AddDays(40),
        };
    }

    // One fund's row in its registrant's annual report.
    private Task SeedReport(
        string ticker,
        string seriesId,
        string registrantCik,
        string lei,
        DateOnly period
    )
    {
        var accession = $"0002000000-26-{++_filings:D6}";
        var report = new NCenRegistrantReport
        {
            AccessionNumber = accession,
            RegistrantCik = registrantCik,
            FilingDate = period.AddDays(70),
            ReportEndingPeriod = period,
            DataSetYear = period.Year + 1,
            DataSetQuarter = 1,
        };
        var fund = new NCenFundReport
        {
            FundId = $"{accession}:{seriesId}",
            SeriesId = seriesId,
            FundLei = lei,
            RegistrantCik = registrantCik,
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
        Guid issuerId,
        string ticker,
        string cusip,
        DateOnly reportDate,
        InstitutionalHolder holder = null,
        FilingType filingType = FilingType.Form13F,
        int lines = 1,
        string accession = null
    )
    {
        var holding = new InstitutionalHolding
        {
            InstitutionalHolderId = (holder ?? _holder).Id,
            EquityIssuerId = issuerId,
            FilingDate = reportDate.AddDays(40),
            ReportDate = reportDate,
            Shares = 100,
            Value = 2_500,
            ShareType = ShareType.Shares,
            FilingType = filingType,
            Cusip = cusip,
            ListedTicker = ticker,
            AccessionNumber = accession ?? $"0001960144-26-{++_filings:D6}",
        };
        for (var line = 0; line < lines; line++)
            holding.ManagerEntries.Add(new HoldingManagerEntry { Shares = 100 / lines });
        await Save(holding);
        return holding;
    }

    private async Task Save(params object[] entities)
    {
        await using var seed = _fixture.CreateDbContext();
        seed.AddRange(entities);
        await seed.SaveChangesAsync();
    }

    private async Task<InstitutionalHolding> Reload(InstitutionalHolding holding)
    {
        await using var read = FreshContext();
        return await read.Set<InstitutionalHolding>()
            .AsNoTracking()
            .SingleAsync(stored => stored.Id == holding.Id);
    }

    private async Task<List<InstitutionalHolding>> PositionsOfTheHolder()
    {
        await using var read = FreshContext();
        return await read.Set<InstitutionalHolding>()
            .AsNoTracking()
            .Where(holding => holding.InstitutionalHolderId == _holder.Id)
            .ToListAsync();
    }

    private async Task<List<(string Accession, HoldingsImportFailureReason Reason)>> Queued()
    {
        await using var read = FreshContext();
        return
        [
            .. (await read.Set<HoldingsImportFailure>().AsNoTracking().ToListAsync()).Select(
                failure => (failure.AccessionNumber, failure.Reason)
            ),
        ];
    }

    private IEnumerable<string> Warnings() =>
        _logger
            .ReceivedCalls()
            .Where(call =>
                call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning
            )
            .Select(call => call.GetArguments()[2]!.ToString());

    private bool RecoveryWasRequested() =>
        _signal.WaitForRecoveryAsync(CancellationToken.None).IsCompletedSuccessfully;

    private Task<Result> Transfer(DateTime? historyFloor = null) =>
        new ListedCusipTransferService(
            ScopeFactory(),
            _logger,
            new HoldingsCorpusCoverage(
                Options.Create(new WorkerOptions { MinSyncDate = historyFloor })
            ),
            _signal
        ).Transfer(CancellationToken.None);

    private EquiblesFinancialDbContext FreshContext()
    {
        var context = _fixture.CreateDbContext();
        _contexts.Add(context);
        return context;
    }

    private IServiceScopeFactory ScopeFactory()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = FreshContext();
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(context);
                provider
                    .GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(context));
                provider
                    .GetService(typeof(InstitutionalHolderRepository))
                    .Returns(new InstitutionalHolderRepository(context));
                provider
                    .GetService(typeof(InstitutionalHoldingRepository))
                    .Returns(new InstitutionalHoldingRepository(context));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return scopeFactory;
    }

    // Imports one 13F that reports 700 shares under the fund's old number and 300 under the new.
    private async Task Import()
    {
        var prices = Substitute.For<IStockPriceProvider>();
        prices
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromResult(
                    call.Arg<IEnumerable<(Guid, string, DateOnly)>>()
                        .Distinct()
                        .ToDictionary(key => key, _ => 50m)
                )
            );
        using var archive = BothNumbersArchive();
        await new HoldingsImportService(
            ScopeFactory(),
            Substitute.For<ILogger<HoldingsImportService>>(),
            Options.Create(new WorkerOptions()),
            prices,
            Substitute.For<MassTransit.IBus>()
        ).ImportDataSet(archive, new DateOnly(2022, 1, 1), CancellationToken.None);
    }

    private static ZipArchive BothNumbersArchive()
    {
        (string Name, string Body)[] entries =
        [
            (
                "SUBMISSION.tsv",
                "SUBMISSIONTYPE\tACCESSION_NUMBER\tFILING_DATE\tPERIODOFREPORT\tCIK\n"
                    + "13F-HR\tACC-301\t2022-08-08\t2022-06-30\t0001960144\n"
            ),
            (
                "COVERPAGE.tsv",
                "ACCESSION_NUMBER\tISAMENDMENT\tFILINGMANAGER_NAME\tFILINGMANAGER_CITY\tFILINGMANAGER_STATEORCOUNTRY\tFORM13FFILENUMBER\tCRDNUMBER\n"
                    + "ACC-301\tN\tSample Capital\tOmaha\tNE\t028-12345\t12345\n"
            ),
            (
                "INFOTABLE.tsv",
                "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMT\tSSHPRNAMTTYPE\tPUTCALL\tINVESTMENTDISCRETION\tVOTING_AUTH_SOLE\tVOTING_AUTH_SHARED\tVOTING_AUTH_NONE\tTITLEOFCLASS\tOTHERMANAGER\n"
                    + "ACC-301\t301505715\t700\tSH\t\tSOLE\t700\t0\t0\tNORTH SHORE GLO\t\n"
                    + "ACC-301\t85208P303\t300\tSH\t\tSOLE\t300\t0\t0\tURANIUM MINERS E\t\n"
            ),
        ];
        var buffer = new MemoryStream();
        using (var writer = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, body) in entries)
            {
                using var stream = writer.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(body));
            }
        }
        buffer.Position = 0;
        return new ZipArchive(buffer, ZipArchiveMode.Read);
    }
}
