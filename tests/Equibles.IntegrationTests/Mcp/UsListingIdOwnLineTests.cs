using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.Data.Models;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using FluentAssertions.Execution;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The ID of a listing stays the key of its read all the way down, and the read keeps to that listing's own days: never
/// back to its ticker, which a co-registrant, a closed fund or a successor can share.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class UsListingIdOwnLineTests(ParadeDbFixture fixture) : UsListingIdTestBase(fixture)
{
    private static readonly DateOnly ListedAgain = new(2020, 1, 2);
    private static readonly DateOnly Then = new(2008, 12, 31);
    private static readonly DateOnly Now = new(2025, 9, 30);

    // SAME is one company's line and its co-registrant's too, so by ticker both file under it.
    [Fact]
    public async Task Filings_ByTheIdOfACurrentLine_AreItsCompanysAlone()
    {
        var (current, _, own, coRegistrants) = await SeedCoRegistrants();

        var listed = await Filings().ListFilings($"{current.Id}");
        var found = await Filings().SearchDocuments("orbital revenue", $"{current.Id}");
        var byTicker = await Filings().ListFilings("SAME");

        using var scope = new AssertionScope();
        foreach (var answer in new[] { listed, found })
            answer.Should().Contain($"{own}").And.NotContain($"{coRegistrants}");
        listed.Should().StartWith($"U.S. issuer (SAME), active, listing ID {current.Id}");
        byTicker.Should().Contain($"{own}").And.Contain($"{coRegistrants}");
    }

    // A co-registrant has no presentation row, which naming a listing never needs.
    [Fact]
    public async Task Filings_ByTheIdOfACoRegistrantsLine_AreFound()
    {
        var (_, coRegistrant, own, coRegistrants) = await SeedCoRegistrants();

        var listed = await Filings().ListFilings($"{coRegistrant.Id}");
        var found = await Filings().SearchDocuments("orbital revenue", $"{coRegistrant.Id}");

        using var scope = new AssertionScope();
        listed.Should().StartWith("U.S. co-registrant (COREG), active, listing ID");
        foreach (var answer in new[] { listed, found })
            answer.Should().Contain($"{coRegistrants}").And.NotContain($"{own}");
    }

    // One trust closed its fund BACK in 2009 and opened another BACK in 2020. Its 13F rows say BACK for both.
    [Fact]
    public async Task TopHolders_ByTheIdOfTheNewFund_LeaveOutTheClosedOnes()
    {
        var current = await SeedTrustWithTwoFundsOfOneTicker();

        var then = await Institutions().GetTopHolders($"{current.Id}", reportDate: "2008-12-31");
        var now = await Institutions().GetTopHolders($"{current.Id}");

        using var scope = new AssertionScope();
        then.Should().NotContain("Closed fund's holder");
        now.Should().Contain("New fund's holder").And.NotContain("Closed fund's holder");
    }

    [Fact]
    public async Task OtherHolderReads_ByTheIdOfTheNewFund_LeaveOutTheClosedOnes()
    {
        var current = await SeedTrustWithTwoFundsOfOneTicker();
        var id = $"{current.Id}";

        var history = await Institutions().GetInstitutionalOwnershipHistory(id);
        var movers = await Institutions().GetTopInstitutionalBuyersSellers(id);
        var mix = await Institutions().GetHolderMix(id);
        var blocks = await Ownership().GetBeneficialOwnership(id);

        using var scope = new AssertionScope();
        foreach (var answer in new[] { history, movers, mix, blocks })
            answer.Should().Contain("2025-09-30").And.NotContain("2008-12-31");
        blocks.Should().Contain("New fund's holder").And.NotContain("Closed fund's holder");
    }

    // The closed fund's last quarter is the one before the new fund's first, so any comparison would reach into it.
    [Fact]
    public async Task QuarterComparisons_ByTheIdOfTheNewFund_NeverReachTheClosedOnesQuarter()
    {
        var closedFunds = new DateOnly(2025, 6, 30);
        var current = await SeedTrustWithTwoFundsOfOneTicker(
            closedOn: new DateOnly(2025, 7, 15),
            listedOn: new DateOnly(2025, 8, 1),
            withHolders: false
        );
        var trust = current.Security.Issuer;
        var holder = new InstitutionalHolder { Cik = "413", Name = "Holder of both" };
        var more = Holding(trust, holder, Now);
        more.Shares = 20_000;
        DbContext.AddRange(holder, Holding(trust, holder, closedFunds), more);
        foreach (var quarter in new[] { closedFunds, Now })
        {
            DbContext.AddRange(
                new FundOwnershipQuarterState
                {
                    ReportDate = quarter,
                    InputFingerprint = "test",
                    ComputedAt = DateTime.UtcNow,
                },
                new StockQuarterlyFundOwnership
                {
                    EquityIssuerId = trust.Id,
                    ReportDate = quarter,
                    Bucket = FundOwnershipBucket.IndexFund,
                    Shares = 7_000,
                    Value = 70_000m,
                    SeriesCount = 1,
                    OldestReportPeriod = quarter,
                    NewestReportPeriod = quarter,
                }
            );
        }
        await DbContext.SaveChangesAsync();
        var id = $"{current.Id}";

        var movers = await Institutions().GetTopInstitutionalBuyersSellers(id);
        var mix = await Institutions().GetHolderMix(id);
        var funds = await Institutions().GetHolderMix(id, dimension: "fundtype");

        using var scope = new AssertionScope();
        foreach (var answer in new[] { movers, mix, funds })
            answer.Should().Contain("2025-09-30").And.NotContain("2025-06-30");
        movers.Should().Contain("No prior quarter is available").And.NotContain("Holder of both");
        funds.Should().Contain("7,000");
    }

    // They merge sources and quarters kept by ticker, so they answer before reading any: no reader is behind them here.
    [Fact]
    public async Task CurrentHolderReads_ByTheIdOfALineThatSharesItsTicker_AreRefused()
    {
        var current = await SeedTrustWithTwoFundsOfOneTicker();
        var id = $"{current.Id}";
        var signals = new HolderSignalsTools(
            Issuers(),
            null,
            null,
            ErrorManager,
            NullLogger<HolderSignalsTools>()
        );

        foreach (
            var refused in new[]
            {
                await Ownership().GetAllHolders(id),
                await Ownership().GetOwnershipSummary(id),
                await signals.GetOwnershipSignals(id),
                await signals.GetHolderTargets(id),
            }
        )
        {
            refused
                .Should()
                .Contain("had another US listing under this ticker")
                .And.EndWith("Ask for BACK to read the company's current one.");
        }
    }

    // The same company twice, not a fund: its 13F rows are read for the whole company, in the named line's quarters.
    [Fact]
    public async Task TopHolders_OfACompanyListedTwice_KeepToTheNamedLinesQuarters()
    {
        var (issuer, ended, current) = await SeedListedTwice();
        await SeedHolders(issuer);

        var then = await Institutions().GetTopHolders($"{ended.Id}");
        var now = await Institutions().GetTopHolders($"{current.Id}", reportDate: "2008-12-31");

        then.Should().Contain("BACK was delisted on 2009-03-02; showing 2008-12-31");
        then.Should().Contain("Closed fund's holder").And.NotContain("New fund's holder");
        now.Should().NotContain("Closed fund's holder");

        // Beside a line no date places, no quarter tells the two apart, and the read is the company's.
        AddLine(issuer, "BACK", null);
        await DbContext.SaveChangesAsync();
        (await Institutions().GetTopHolders($"{current.Id}")).Should().Contain("New fund's holder");
    }

    // A row left on the current line from before it was listed is not its own, by the recorded start or, without one, by
    // the end of the line that had the ticker before.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PricesAndDividends_ByTheIdOfTheCurrentLine_StartWhereItDid(bool recorded)
    {
        var (issuer, _, current) = await SeedListedTwice();
        current.ListedOn = recorded ? ListedAgain : null;
        DbContext.AddRange(
            Bar(current, new DateOnly(2009, 2, 10), 77m),
            Bar(current, new DateOnly(2026, 3, 2), 99.5m),
            Dividend(issuer, current, new DateOnly(2009, 2, 10), 0.77m),
            Dividend(issuer, current, new DateOnly(2026, 2, 3), 0.99m)
        );
        await DbContext.SaveChangesAsync();
        var id = $"{current.Id}";

        var then = await Prices().GetStockPrices(id, "2009-01-01", "2009-12-31");
        var all = await Prices().GetStockPrices(id, "2009-01-01", "2026-12-01");
        var dividends = await Dividends()
            .GetDividendHistory(id, startDate: new DateTime(2009, 1, 1));

        using var scope = new AssertionScope();
        then.Should().NotContain("77.00");
        all.Should().Contain("99.50").And.NotContain("77.00");
        dividends.Should().Contain("0.99").And.NotContain("0.77");
    }

    [Fact]
    public async Task ShortDataAndFails_ByTheIdOfAnEndedLine_StopWhereItDid()
    {
        var (_, ended, _) = await SeedListedTwice();
        DbContext.AddRange(
            ShortVolume(ended, new DateOnly(2026, 2, 10), 98_765),
            new ShortInterest
            {
                EquityListingId = ended.Id,
                ListedTicker = "BACK",
                SettlementDate = new DateOnly(2026, 2, 13),
                CurrentShortPosition = 98_765,
                PreviousShortPosition = 98_765,
                AverageDailyVolume = 500,
                DaysToCover = 2m,
            },
            new OffExchangeVolume
            {
                EquityListingId = ended.Id,
                ListedTicker = "BACK",
                WeekStartDate = new DateOnly(2026, 2, 9),
                AtsVolume = 98_765,
                AtsTradeCount = 7,
            },
            new FailToDeliver
            {
                EquityListingId = ended.Id,
                ListedTicker = "BACK",
                SettlementDate = new DateOnly(2026, 2, 10),
                Quantity = 98_765,
                Price = 3m,
            }
        );
        await DbContext.SaveChangesAsync();
        var id = $"{ended.Id}";

        var volume = await ShortData().GetShortVolume(id, "2026-01-01", "2026-03-31");
        var interest = await ShortData().GetShortInterest(id, "2026-01-01", "2026-03-31");
        var offExchange = await OffExchangeVolumes()
            .GetOffExchangeVolume(id, "2026-01-01", "2026-03-31");
        var fails = await Fails().GetFailsToDeliver(id, "2026-01-01", "2026-03-31");

        using var scope = new AssertionScope();
        foreach (var answer in new[] { volume, interest, offExchange, fails })
            answer.Should().StartWith(Opening(ended)).And.NotContain("98,765");
    }

    // BACK ended in 2009 and came back in 2020, so nobody's BACK traded in 2015.
    [Fact]
    public async Task CongressTrades_InTheGapBetweenTwoLines_BelongToNeither()
    {
        var (issuer, ended, current) = await SeedListedTwice();
        current.ListedOn = ListedAgain;
        var member = Member();
        DbContext.AddRange(
            member,
            Trade(member, issuer, new DateOnly(2015, 6, 1), "Between lines"),
            Trade(member, issuer, new DateOnly(2026, 1, 20), "Current line")
        );
        await DbContext.SaveChangesAsync();

        using var scope = new AssertionScope();
        foreach (var line in new[] { ended, current })
        {
            var trades = await Congress()
                .GetCongressionalTrades($"{line.Id}", startDate: "2009-01-01");
            var members = await Congress()
                .GetMemberTrades(member.Name, startDate: "2009-01-01", ticker: $"{line.Id}");

            foreach (var answer in new[] { trades, members })
            {
                answer.Should().NotContain("Between lines");
                answer.Contains("Current line").Should().Be(line == current);
            }
        }
    }

    // The split names only the ticker, which the successor had by then.
    [Fact]
    public async Task ShortVolume_OfAnUndatedLine_NeverTakesItsSuccessorsSplit()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "BACK", Name: "Listed again", Cik: "4401");
        issuer.Presentation.Listing.ListedOn = ListedAgain;
        var undated = AddLine(issuer, "BACK", null);
        DbContext.Add(issuer);
        DbContext.Add(Split(issuer, new DateOnly(2022, 6, 1), null));
        DbContext.Add(ShortVolume(undated, new DateOnly(2009, 2, 10), 100));
        await DbContext.SaveChangesAsync();

        var volume = await ShortData().GetShortVolume($"{undated.Id}", "2009-02-01", "2009-02-28");

        volume.Should().Contain("| 2009-02-10 | 100 |");
    }

    [Fact]
    public async Task LatestClose_ByTheIdOfACurrentLine_IsItsOwn()
    {
        var (_, ended, current) = await SeedListedTwice();
        var apple = EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc.", Cik: "320193");
        DbContext.AddRange(
            apple,
            Bar(current, new DateOnly(2026, 2, 27), 98.5m),
            Bar(current, new DateOnly(2026, 3, 2), 99.5m),
            Bar(ended, new DateOnly(2009, 3, 2), 12m),
            Bar(apple.Presentation.Listing, new DateOnly(2026, 3, 2), 55.5m)
        );
        await DbContext.SaveChangesAsync();
        var appleId = apple.Presentation.Listing.Id;

        var latest = await Prices().GetLatestClosingPrices([$"{current.Id}", "AAPL"]);
        var retired = await Prices().GetLatestClosingPrices([$"{ended.Id}"]);
        var twice = await Prices().GetLatestClosingPrices(["AAPL", $"{appleId}"]);

        latest.Should().Contain("| BACK | 2026-03-02 | 99.50 |");
        latest.Should().Contain("| AAPL | 2026-03-02 | 55.50 |");
        retired.Should().Contain("Not found").And.NotContain("12.00").And.NotContain("99.50");
        twice
            .Split("| 55.50 |")
            .Should()
            .HaveCount(2, "one listing is one row however it is named");
    }

    private StockOwnershipTools Ownership() =>
        new(
            Issuers(),
            null,
            new StockBeneficialOwnershipReader(
                new InstitutionalHoldingRepository(DbContext),
                new StockSplitRepository(DbContext)
            ),
            ErrorManager,
            NullLogger<StockOwnershipTools>()
        );

    private RagSearchTools Filings()
    {
        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(call => ((File)call[0]).FileContent.Bytes);
        return new RagSearchTools(
            new RagManager(
                HybridChunkSearcherFactory.Bm25Only(DbContext),
                Issuers(),
                NullLogger<RagManager>()
            ),
            new SecDocumentService(
                new DocumentRepository(DbContext),
                NullLogger<SecDocumentService>()
            ),
            Issuers(),
            new DocumentRepository(DbContext),
            files,
            ErrorManager,
            NullLogger<RagSearchTools>()
        );
    }

    // The fixture of NativeDocumentTickerScopeTests: SAME presents one company, and is a line of COREG too.
    private async Task<(
        EquityListing Current,
        EquityListing CoRegistrant,
        Guid Own,
        Guid CoRegistrants
    )> SeedCoRegistrants()
    {
        var us = EquityIssuerSeed.Create(Ticker: "SAME", Name: "U.S. issuer");
        var coRegistrant = EquityIssuerSeed.Create(
            Ticker: "COREG",
            Name: "U.S. co-registrant",
            SecondaryTickers: ["SAME"]
        );
        var line = coRegistrant.Presentation.Listing;
        coRegistrant.Presentation = null;
        var own = AddDocument(us);
        var coRegistrants = AddDocument(coRegistrant);
        await DbContext.SaveChangesAsync();
        var current = us.Presentation.Listing;
        DbContext.ChangeTracker.Clear();
        return (current, line, own.Id, coRegistrants.Id);
    }

    private Document AddDocument(EquityIssuer issuer)
    {
        var document = new Document
        {
            Issuer = issuer,
            Content = new File
            {
                Name = "10k",
                Extension = "htm",
                ContentType = "text/html",
                Size = 1,
                FileContent = new FileContent { Bytes = [1] },
            },
            DocumentType = DocumentType.TenK,
            ReportingDate = new DateOnly(2026, 9, 1),
            LineCount = 1,
        };
        DbContext.Add(
            new Chunk
            {
                Document = document,
                Ticker = "SAME",
                DocumentType = DocumentType.TenK,
                // Two passages of one text would be shown once.
                Content = $"Orbital revenue accelerated at the {issuer.Name}.",
                ReportingDate = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            }
        );
        return document;
    }

    private async Task<EquityListing> SeedTrustWithTwoFundsOfOneTicker(
        DateOnly? closedOn = null,
        DateOnly? listedOn = null,
        bool withHolders = true
    )
    {
        var trust = EquityIssuerSeed.Create(
            Ticker: "BACK",
            Name: "Fund trust",
            Cik: "4403",
            ReferenceTickers: ["BACK"]
        );
        trust.Presentation.Listing.ListedOn = listedOn ?? ListedAgain;
        AddLine(trust, "BACK", closedOn ?? new DateOnly(2009, 3, 2)).WasReferenceListed = true;
        DbContext.Add(trust);
        await DbContext.SaveChangesAsync();
        if (withHolders)
            await SeedHolders(trust);
        return trust.Presentation.Listing;
    }

    private async Task SeedHolders(EquityIssuer issuer)
    {
        var then = new InstitutionalHolder { Cik = "411", Name = "Closed fund's holder" };
        var now = new InstitutionalHolder { Cik = "412", Name = "New fund's holder" };
        DbContext.AddRange(then, now);
        DbContext.AddRange(
            Holding(issuer, then, Then),
            Holding(issuer, now, Now.AddMonths(-3)),
            Holding(issuer, now, Now),
            Holding(issuer, then, Then, FilingType.Schedule13G),
            // The same filer had both, so its first block on the new one changed nothing before it.
            Holding(issuer, now, Then, FilingType.Schedule13G),
            Holding(issuer, now, Now, FilingType.Schedule13G)
        );
        await DbContext.SaveChangesAsync();
    }

    private static DailyShortVolume ShortVolume(EquityListing line, DateOnly day, long shares) =>
        new()
        {
            EquityListingId = line.Id,
            ListedTicker = "BACK",
            Date = day,
            ShortVolume = shares,
            TotalVolume = 1_000_000,
            Market = "Q",
        };
}
