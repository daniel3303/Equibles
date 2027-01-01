using System.ComponentModel;
using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data.Models;
using Equibles.Congress.Mcp.Tools;
using Equibles.Congress.Repositories;
using Equibles.IntegrationTests.Helpers;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class CongressToolsTests : ParadeDbMcpTestBase
{
    private CongressTools Sut() =>
        new(
            new CongressionalTradeRepository(DbContext),
            new CongressMemberRepository(DbContext),
            new CongressionalAnnualDisclosureRepository(DbContext),
            new CongressMemberTermRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<CongressTools>()
        );

    public CongressToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static EquityIssuer NvdaStock() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NVDA",
            Name: "NVIDIA Corporation",
            Cik: "0001045810"
        );

    private static CongressMember PelosiMember() =>
        new() { Name = "Nancy Pelosi", Position = CongressPosition.Representative };

    private static CongressMember CrenshawMember() =>
        new() { Name = "Dan Crenshaw", Position = CongressPosition.Representative };

    private CongressionalTrade TradeFor(
        CongressMember member,
        EquityIssuer stock,
        DateOnly transactionDate,
        CongressTransactionType type = CongressTransactionType.Purchase,
        long amountFrom = 1_000,
        long amountTo = 15_000,
        string assetName = "Common Stock",
        string ownerType = "Self",
        string assetType = "ST",
        string subholding = ""
    ) =>
        new()
        {
            CongressMember = member,
            CongressMemberId = member.Id,
            Issuer = Equibles
                .TestSupport.NativeListingSeed.ForStock(DbContext, stock)
                .Security.Issuer,
            EquityIssuerId = stock.Id,
            TransactionDate = transactionDate,
            FilingDate = transactionDate.AddDays(30),
            TransactionType = type,
            OwnerType = ownerType,
            AssetName = assetName,
            AssetType = assetType,
            Subholding = subholding,
            AmountFrom = amountFrom,
            AmountTo = amountTo,
        };

    // ── GetCongressionalTrades ───────────────────────────────────────────

    [Fact]
    public async Task GetCongressionalTrades_UnknownTicker_ReturnsNotFoundMessage()
    {
        var result = await Sut().GetCongressionalTrades("ZZZZ");

        result.Should().Be("Stock 'ZZZZ' not found.");
    }

    [Fact]
    public async Task GetCongressionalTrades_NoTrades_ReturnsEmptyRangeMessage()
    {
        DbContext.Set<EquityIssuer>().Add(NvdaStock());
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades("NVDA", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("No congressional trades found for NVDA");
    }

    [Fact]
    public async Task GetCongressionalTrades_RendersTradeRowsWithMemberName()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext
            .Set<CongressionalTrade>()
            .Add(
                TradeFor(
                    pelosi,
                    stock,
                    new DateOnly(2026, 3, 15),
                    amountFrom: 1_000_001,
                    amountTo: 5_000_000
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades("NVDA", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("Congressional trades for NVDA (NVIDIA Corporation)");
        result.Should().Contain("Nancy Pelosi");
        result.Should().Contain("Representative");
        result.Should().Contain("Purchase");
        result.Should().Contain("$1,000,001");
    }

    [Fact]
    public async Task GetCongressionalTrades_OptionAsset_IsAttributedAsInstrumentAndTableSafe()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext
            .Set<CongressionalTrade>()
            .Add(
                TradeFor(
                    pelosi,
                    stock,
                    new DateOnly(2026, 3, 15),
                    assetName: "NVDA put option \\| $100 strike",
                    assetType: "OP",
                    subholding: "Brokerage \\| IRA"
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades("NVDA", startDate: "2026-01-01", endDate: "2026-04-30");
        var description = typeof(CongressTools)
            .GetMethod(nameof(CongressTools.GetCongressionalTrades))!
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;

        result.Should().Contain("NVDA put option \\\\\\| $100 strike");
        result.Should().Contain("| Options |");
        result.Should().Contain("Brokerage \\\\\\| IRA");
        description.Should().Contain("securities transactions");
        description.Should().Contain("Asset identifies the filed instrument");
        description.Should().NotContain("bought or sold shares");
    }

    [Fact]
    public async Task GetCongressionalTrades_FiltersByTransactionType()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext
            .Set<CongressionalTrade>()
            .AddRange(
                TradeFor(
                    pelosi,
                    stock,
                    new DateOnly(2026, 3, 10),
                    CongressTransactionType.Purchase,
                    amountFrom: 1_000,
                    amountTo: 15_000,
                    assetName: "Common Stock"
                ),
                TradeFor(
                    pelosi,
                    stock,
                    new DateOnly(2026, 3, 20),
                    CongressTransactionType.Sale,
                    amountFrom: 50_000,
                    amountTo: 100_000,
                    assetName: "Common Stock Sale"
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades(
                "NVDA",
                transactionType: "Sale",
                startDate: "2026-01-01",
                endDate: "2026-04-30"
            );

        result.Should().Contain("Sale");
        result.Should().Contain("$50,000");
        result.Should().NotContain("$1,000–$15,000");
    }

    [Fact]
    public async Task GetCongressionalTrades_OrdersByTransactionDateDescending()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext
            .Set<CongressionalTrade>()
            .AddRange(
                TradeFor(pelosi, stock, new DateOnly(2026, 1, 10), assetName: "Older Position"),
                TradeFor(pelosi, stock, new DateOnly(2026, 3, 15), assetName: "Newer Position")
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades("NVDA", startDate: "2026-01-01", endDate: "2026-04-30");

        // Newest first — the March row must precede the January row in the rendered output.
        result.IndexOf("2026-03-15").Should().BeLessThan(result.IndexOf("2026-01-10"));
    }

    [Fact]
    public async Task GetCongressionalTrades_TiedDates_UseRowIdentityBeforeTheLimit()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        var day = new DateOnly(2026, 3, 15);
        var alpha = TradeFor(pelosi, stock, day, assetName: "Alpha Lot");
        var bravo = TradeFor(pelosi, stock, day, assetName: "Bravo Lot");
        var charlie = TradeFor(pelosi, stock, day, assetName: "Charlie Lot");
        var delta = TradeFor(pelosi, stock, day, assetName: "Delta Lot");
        alpha.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        bravo.Id = Guid.Parse("00000000-0000-0000-0000-000000000002");
        charlie.Id = Guid.Parse("00000000-0000-0000-0000-000000000003");
        delta.Id = Guid.Parse("00000000-0000-0000-0000-000000000004");
        DbContext.Set<CongressionalTrade>().AddRange(delta, charlie, bravo, alpha);
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades(
                "NVDA",
                startDate: "2026-01-01",
                endDate: "2026-04-30",
                maxResults: 2
            );

        result.Should().Contain("Alpha Lot");
        result.Should().Contain("Bravo Lot");
        result.Should().NotContain("Charlie Lot");
        result.Should().NotContain("Delta Lot");

        var secondPage = await Sut()
            .GetCongressionalTrades(
                "NVDA",
                startDate: "2026-01-01",
                endDate: "2026-04-30",
                maxResults: 2,
                offset: 2
            );
        var pastEnd = await Sut()
            .GetCongressionalTrades(
                "NVDA",
                startDate: "2026-01-01",
                endDate: "2026-04-30",
                offset: 4
            );

        secondPage.Should().Contain("Charlie Lot").And.Contain("Delta Lot");
        secondPage.Should().NotContain("Alpha Lot").And.NotContain("Bravo Lot");
        secondPage.Should().Contain("Showing results 3-4 of 4 (the last page)");
        pastEnd.Should().Contain("No results at offset 4 - only 4 trades match");
    }

    // ── GetMemberTrades ──────────────────────────────────────────────────

    [Fact]
    public async Task GetMemberTrades_UnknownMember_ReturnsNotFoundMessageWithSearchHint()
    {
        var result = await Sut().GetMemberTrades("Nonexistent Person");

        result
            .Should()
            .Be(
                "Member 'Nonexistent Person' not found in the tracked congressional roster. Use SearchCongressMembers to inspect the tracked roster and find the exact filed name."
            );
    }

    [Fact]
    public async Task GetMemberNetWorth_UnknownMember_ReturnsTrackedRosterBoundary()
    {
        var result = await Sut().GetMemberNetWorth("Nonexistent Person");

        result
            .Should()
            .Be(
                "Member 'Nonexistent Person' not found in the tracked congressional roster. Use SearchCongressMembers to inspect the tracked roster and find the exact filed name."
            );
    }

    [Fact]
    public async Task GetMemberTrades_NoTrades_ReturnsEmptyRangeMessage()
    {
        DbContext.Set<CongressMember>().Add(PelosiMember());
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades("Nancy Pelosi", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("No trades found for Nancy Pelosi (Representative)");
    }

    [Fact]
    public async Task GetMemberTrades_RendersTradeRowsForMember()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        var crenshaw = CrenshawMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().AddRange(pelosi, crenshaw);
        DbContext
            .Set<CongressionalTrade>()
            .AddRange(
                TradeFor(pelosi, stock, new DateOnly(2026, 3, 15), assetName: "Pelosi Trade"),
                TradeFor(crenshaw, stock, new DateOnly(2026, 3, 16), assetName: "Crenshaw Trade")
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades("Nancy Pelosi", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("Trades by Nancy Pelosi (Representative)");
        result.Should().Contain("NVDA");
        result.Should().Contain("Pelosi Trade");
        result.Should().NotContain("Crenshaw Trade");
    }

    [Fact]
    public async Task GetMemberTrades_OffsetPaging_TiedDatesSplitCleanlyAcrossPages()
    {
        // Four trades tied on transaction AND filing date so only the Id tiebreak orders
        // them — exactly where a partial order would repeat or skip rows between pages.
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        var markers = new[] { "Alpha Lot", "Bravo Lot", "Charlie Lot", "Delta Lot" };
        DbContext
            .Set<CongressionalTrade>()
            .AddRange(
                markers.Select(m =>
                    TradeFor(pelosi, stock, new DateOnly(2026, 3, 15), assetName: m)
                )
            );
        await DbContext.SaveChangesAsync();

        var page1 = await Sut()
            .GetMemberTrades(
                "Nancy Pelosi",
                startDate: "2026-01-01",
                endDate: "2026-04-30",
                maxResults: 2
            );
        var page2 = await Sut()
            .GetMemberTrades(
                "Nancy Pelosi",
                startDate: "2026-01-01",
                endDate: "2026-04-30",
                maxResults: 2,
                offset: 2
            );

        var onPage1 = markers.Where(m => page1.Contains(m)).ToList();
        var onPage2 = markers.Where(m => page2.Contains(m)).ToList();
        onPage1.Should().HaveCount(2);
        onPage2.Should().HaveCount(2);
        onPage1.Intersect(onPage2).Should().BeEmpty();
        onPage1.Concat(onPage2).Should().BeEquivalentTo(markers);
        page2.Should().Contain("Showing results 3-4 of 4 (the last page).");
    }

    [Fact]
    public async Task GetMemberTrades_TickerFilterUsesResolvedStockIdentity()
    {
        EquityIssuer nvda = NvdaStock();
        EquityIssuer apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().AddRange(nvda, apple);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext
            .Set<CongressionalTrade>()
            .AddRange(
                TradeFor(pelosi, nvda, new DateOnly(2026, 3, 15), assetName: "Nvidia Position"),
                TradeFor(pelosi, apple, new DateOnly(2026, 3, 16), assetName: "Apple Position")
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades(
                "Nancy Pelosi",
                startDate: "2026-01-01",
                endDate: "2026-04-30",
                ticker: "NVDA"
            );

        result.Should().Contain("Nvidia Position").And.NotContain("Apple Position");
        result.Should().Contain("in NVDA");
    }

    [Fact]
    public async Task GetCongressionalTrades_DashedShareClass_FindsTheTradesFiledWithoutTheDash()
    {
        await SeedDashedClassTrades();

        var dashed = await Sut()
            .GetCongressionalTrades("DUAL-B", startDate: "2026-01-01", endDate: "2026-04-30");
        var sibling = await Sut()
            .GetCongressionalTrades("DUAL-A", startDate: "2026-01-01", endDate: "2026-04-30");

        dashed.Should().Contain("Class B Position").And.NotContain("Class A Position");
        sibling.Should().Contain("Class A Position").And.NotContain("Class B Position");
    }

    [Fact]
    public async Task GetMemberTrades_DashedShareClass_FiltersByItAndPrintsTheListedSpelling()
    {
        await SeedDashedClassTrades();

        var filtered = await Sut()
            .GetMemberTrades(
                "Nancy Pelosi",
                startDate: "2026-01-01",
                endDate: "2026-04-30",
                ticker: "DUAL-B"
            );
        var all = await Sut()
            .GetMemberTrades("Nancy Pelosi", startDate: "2026-01-01", endDate: "2026-04-30");

        filtered.Should().Contain("| DUAL-B |").And.Contain("Class B Position");
        filtered.Should().NotContain("Class A Position").And.NotContain("Unlisted Position");
        all.Should().Contain("| DUAL-A |").And.Contain("| DUAL-B |").And.NotContain("| DUALB |");
        all.Should().Contain("| DUALP |", "no listing of the company matches what was filed");
    }

    [Theory]
    [InlineData(true, false, "DUAL-B")]
    [InlineData(true, true, "DUALB")]
    [InlineData(false, false, "DUALB")]
    public async Task GetMemberTrades_TwoSpellingsOfOneIdentity_PrintTheOnlyActiveOne(
        bool dashedActive,
        bool plainActive,
        string printed
    )
    {
        EquityIssuer dual = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "DUAL",
            Name: "Dual Class Holdings",
            SecondaryTickers: ["DUAL-B", "DUALB"]
        );
        foreach (var line in dual.Securities.SelectMany(security => security.Listings))
        {
            line.Active = line.Ticker switch
            {
                "DUAL-B" => dashedActive,
                "DUALB" => plainActive,
                _ => true,
            };
        }
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(dual);
        DbContext.Set<CongressMember>().Add(pelosi);
        await DbContext.SaveChangesAsync();
        var trade = TradeFor(pelosi, dual, new DateOnly(2026, 3, 15));
        trade.FiledTicker = "DUALB";
        DbContext.Set<CongressionalTrade>().Add(trade);
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades("Nancy Pelosi", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain($"| {printed} |");
    }

    private async Task SeedDashedClassTrades()
    {
        EquityIssuer dual = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "DUAL-B",
            Name: "Dual Class Holdings",
            SecondaryTickers: ["DUAL-A"]
        );
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(dual);
        DbContext.Set<CongressMember>().Add(pelosi);
        await DbContext.SaveChangesAsync();
        foreach (
            var (filedTicker, assetName) in new[]
            {
                ("DUALB", "Class B Position"),
                ("DUALA", "Class A Position"),
                ("DUALP", "Unlisted Position"),
            }
        )
        {
            var trade = TradeFor(pelosi, dual, new DateOnly(2026, 3, 15), assetName: assetName);
            trade.FiledTicker = filedTicker;
            DbContext.Set<CongressionalTrade>().Add(trade);
        }
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetMemberTrades_FiltersByDateRange()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext
            .Set<CongressionalTrade>()
            .AddRange(
                TradeFor(pelosi, stock, new DateOnly(2025, 6, 1), assetName: "In range"),
                TradeFor(pelosi, stock, new DateOnly(2026, 3, 1), assetName: "Outside range")
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades("Nancy Pelosi", startDate: "2025-01-01", endDate: "2025-12-31");

        result.Should().Contain("In range");
        result.Should().NotContain("Outside range");
    }

    // ── SearchCongressMembers ────────────────────────────────────────────

    [Fact]
    public async Task SearchCongressMembers_NoMatches_ReturnsNotFoundMessage()
    {
        DbContext.Set<CongressMember>().Add(PelosiMember());
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchCongressMembers("Smith");

        result
            .Should()
            .Be(
                "No match for 'Smith' in the tracked congressional roster. This result describes only the tracked roster."
            );
    }

    [Fact]
    public async Task SearchCongressMembers_MatchesByPartialName_ReturnsMembers()
    {
        // Real Postgres ILike is what's being exercised here — InMemory provider doesn't
        // implement ILike at all (the production code uses EF.Functions.ILike), so this
        // assertion only holds against a real Postgres backend.
        DbContext
            .Set<CongressMember>()
            .AddRange(
                PelosiMember(),
                CrenshawMember(),
                new CongressMember { Name = "Ted Cruz", Position = CongressPosition.Senator }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchCongressMembers("Cr");

        result.Should().Contain("Dan Crenshaw");
        result.Should().Contain("Ted Cruz");
        result.Should().NotContain("Nancy Pelosi");
    }

    [Fact]
    public async Task SearchCongressMembers_IsCaseInsensitive()
    {
        DbContext.Set<CongressMember>().Add(PelosiMember());
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchCongressMembers("pelosi");

        result.Should().Contain("Nancy Pelosi");
    }

    [Fact]
    public async Task SearchCongressMembers_PublicNicknameAlias_ReturnsFiledRosterName()
    {
        DbContext
            .Set<CongressMember>()
            .Add(
                new CongressMember
                {
                    Name = "Daniel Crenshaw",
                    Position = CongressPosition.Representative,
                }
            );
        await DbContext.SaveChangesAsync();

        var search = await Sut().SearchCongressMembers("Dan Crenshaw");
        var tradesLookup = await Sut().GetMemberTrades("Dan Crenshaw");

        search.Should().Contain("Daniel Crenshaw");
        tradesLookup.Should().Contain("Daniel Crenshaw");
        tradesLookup.Should().NotContain("Member 'Dan Crenshaw' not found");
    }

    [Fact]
    public async Task SearchCongressMembers_MoreMatchesThanMaxResults_AppendsTruncationNote()
    {
        DbContext
            .Set<CongressMember>()
            .AddRange(
                new CongressMember
                {
                    Name = "Dan Crenshaw",
                    Position = CongressPosition.Representative,
                },
                new CongressMember
                {
                    Name = "Daniel Goldman",
                    Position = CongressPosition.Representative,
                },
                new CongressMember
                {
                    Name = "Daniel Meuser",
                    Position = CongressPosition.Representative,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchCongressMembers("Dan", maxResults: 2);

        // Alphabetical order means later-alphabet members are cut; the caller must be told.
        result.Should().Contain("Showing first 2 of 3 results - raise maxResults to see more.");
        result.Should().NotContain("Daniel Meuser");
    }

    [Fact]
    public async Task SearchCongressMembers_PositionFilter_ReturnsOnlyThatChamber()
    {
        DbContext
            .Set<CongressMember>()
            .AddRange(
                new CongressMember { Name = "Rick Scott", Position = CongressPosition.Senator },
                new CongressMember
                {
                    Name = "Austin Scott",
                    Position = CongressPosition.Representative,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchCongressMembers("Scott", position: "Senator");

        result.Should().Contain("Rick Scott");
        result.Should().NotContain("Austin Scott");
    }

    [Fact]
    public async Task SearchCongressMembers_UnknownPosition_ErrorsListingAcceptedValues()
    {
        var result = await Sut().SearchCongressMembers("Scott", position: "Governor");

        result.Should().Be("Unknown position 'Governor'. Accepted: Senator or Representative.");
    }

    // ── strict arguments and result framing ──────────────────────────────

    [Fact]
    public async Task GetCongressionalTrades_MalformedStartDate_ErrorsWithAcceptedFormat()
    {
        DbContext.Set<EquityIssuer>().Add(NvdaStock());
        await DbContext.SaveChangesAsync();

        // US-style dates must correct the caller, never silently fall back to the default
        // 1-year window (the caller could not tell which range was applied).
        var result = await Sut().GetCongressionalTrades("NVDA", startDate: "06/01/2026");

        result.Should().Be("Unknown startDate '06/01/2026'. Accepted: yyyy-MM-dd.");
    }

    [Fact]
    public async Task GetMemberTrades_InvertedDateRange_ErrorsExplicitly()
    {
        DbContext.Set<CongressMember>().Add(PelosiMember());
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades("Nancy Pelosi", startDate: "2026-01-01", endDate: "2025-01-01");

        result.Should().Be("Invalid date range: startDate 2026-01-01 is after endDate 2025-01-01.");
    }

    [Fact]
    public async Task GetCongressionalTrades_TitleEchoesEffectiveDateWindow()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext.Set<CongressionalTrade>().Add(TradeFor(pelosi, stock, new DateOnly(2026, 3, 15)));
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades("NVDA", startDate: "2026-01-01", endDate: "2026-04-30");

        // The applied window must be visible: a default-window result is otherwise
        // indistinguishable from an all-time history.
        result
            .Should()
            .Contain(
                "Congressional trades for NVDA (NVIDIA Corporation), 2026-01-01 to 2026-04-30:"
            );
    }

    [Fact]
    public async Task GetCongressionalTrades_MoreTradesThanMaxResults_AppendsTruncationNote()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext
            .Set<CongressionalTrade>()
            .AddRange(
                TradeFor(pelosi, stock, new DateOnly(2026, 3, 10), assetName: "First"),
                TradeFor(pelosi, stock, new DateOnly(2026, 3, 11), assetName: "Second"),
                TradeFor(pelosi, stock, new DateOnly(2026, 3, 12), assetName: "Third")
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades(
                "NVDA",
                startDate: "2026-01-01",
                endDate: "2026-04-30",
                maxResults: 2
            );

        result
            .Should()
            .Contain(
                "Showing results 1-2 of 3 - raise maxResults (max 500) or pass offset=2 to continue."
            );
    }

    [Fact]
    public async Task GetCongressionalTrades_HouseOwnerCode_RenderedAsSenateLabel()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext
            .Set<CongressionalTrade>()
            .Add(TradeFor(pelosi, stock, new DateOnly(2026, 3, 15), ownerType: "SP"));
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetCongressionalTrades("NVDA", startDate: "2026-01-01", endDate: "2026-04-30");

        // One vocabulary: the raw House code renders as the Senate label.
        result.Should().Contain("| Spouse |");
        result.Should().NotContain("| SP |");
    }

    [Fact]
    public async Task GetMemberTrades_RendersFilingDateColumn()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        // Filed 30 days after the trade: STOCK Act disclosures lag, so the date the market
        // learned of the trade must be visible next to the transaction date.
        DbContext
            .Set<CongressionalTrade>()
            .Add(TradeFor(pelosi, stock, new DateOnly(2026, 3, 15)));
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades("Nancy Pelosi", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("| Date | First disclosed |");
        result.Should().Contain("| 2026-03-15 | 2026-04-14 |");
    }

    // ── member resolution ────────────────────────────────────────────────

    [Fact]
    public async Task GetMemberTrades_MemberNameWrongCase_StillResolves()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().Add(pelosi);
        DbContext.Set<CongressionalTrade>().Add(TradeFor(pelosi, stock, new DateOnly(2026, 3, 15)));
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades("nancy pelosi", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("Trades by Nancy Pelosi (Representative)");
    }

    [Fact]
    public async Task GetMemberTrades_UniquePartialName_ResolvesUnambiguously()
    {
        EquityIssuer stock = NvdaStock();
        var pelosi = PelosiMember();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<CongressMember>().AddRange(pelosi, CrenshawMember());
        DbContext.Set<CongressionalTrade>().Add(TradeFor(pelosi, stock, new DateOnly(2026, 3, 15)));
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetMemberTrades("Pelosi", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("Trades by Nancy Pelosi (Representative)");
    }

    [Fact]
    public async Task GetMemberTrades_AmbiguousPartialName_StaysNotFound()
    {
        DbContext
            .Set<CongressMember>()
            .AddRange(
                new CongressMember { Name = "Rick Scott", Position = CongressPosition.Senator },
                new CongressMember
                {
                    Name = "Austin Scott",
                    Position = CongressPosition.Representative,
                }
            );
        await DbContext.SaveChangesAsync();

        // Two members match: guessing either would silently answer about the wrong person.
        var result = await Sut().GetMemberTrades("Scott");

        result
            .Should()
            .Be(
                "Member 'Scott' not found in the tracked congressional roster. Use SearchCongressMembers to inspect the tracked roster and find the exact filed name."
            );
    }
}
