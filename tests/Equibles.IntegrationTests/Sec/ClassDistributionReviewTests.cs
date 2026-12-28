using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class ClassDistributionReviewTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly ExDate = new(2007, 2, 6);
    private static readonly DateOnly Filed = new(2007, 2, 8);
    private static readonly DateTime Applied = new(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
    private const decimal Value = 22.866093m;

    // 10-Q, note 4. https://www.sec.gov/Archives/edgar/data/887733/000119312507024206/d10q.htm
    private const string Evidence =
        "The stock dividend was in the form of two shares of the Company's Class A common stock for each outstanding share of the Company's common stock and Class B common stock. Class A common stock certificates were distributed to stockholders on February 5, 2007.";

    // Separate risk-factor bullets become adjacent Markdown tables ahead of Note 4.
    private static readonly string Report = $"""
        <table><tr><td>•</td><td>declining sales and margins in garden distribution;</td></tr></table>
        <table><tr><td>•</td><td>seasonality and fluctuations in our operating results and cash flows;</td></tr></table>
        <p><b>4. Shareholders’ Equity</b></p>
        <p>On January 3, 2007, the Company declared a stock dividend on the Company’s common stock to stockholders of record as of January 14, 2007.
        {Evidence}</p>
        """;

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly IFileManager _files = Substitute.For<IFileManager>();

    private ClassDistributionReview Review() =>
        new(
            DbContext,
            new CashDividendRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new EquityListingRepository(DbContext),
            new EquityDailyStockPriceRepository(DbContext),
            new StockSplitRepository(DbContext),
            new ClassDistributionFilings(
                new DocumentRepository(DbContext),
                _files,
                _edgar,
                new SecDocumentHtmlNormalizer(),
                new SecDocumentHtmlToMarkdownConverter()
            ),
            Options.Create(new WorkerOptions()),
            NullLogger<ClassDistributionReview>()
        );

    private async Task<CashDividend> Seed(
        bool priorTrade = false,
        decimal open = 11.60m,
        bool third = false,
        string ticker = "CENT",
        string cik = "887733",
        Guid? id = null
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Cik: cik,
            SecondaryTickers: third ? [ticker + "A", ticker + "B"] : [ticker + "A"]
        );
        var original = issuer.Presentation.Listing;
        var issued = issuer
            .Securities.SelectMany(s => s.Listings)
            .Single(l => l.Ticker == ticker + "A");
        original.TradingCurrency = issued.TradingCurrency = "USD";
        original.Security.SecurityType = issued.Security.SecurityType =
            EquitySecurityKind.OrdinaryShare;
        original.Security.RegistrationTitle = "Common Stock";
        issued.Security.RegistrationTitle = null;
        issued.Security.RegistrationType = ListedSecurityType.Unknown;
        DbContext.Add(issuer);
        void Trade(EquityListing line, DateOnly day, decimal opening, decimal close) =>
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = line.Id,
                    SourceTicker = line.Ticker,
                    Date = day,
                    Open = opening,
                    Close = close,
                    Volume = 100,
                }
            );
        Trade(original, ExDate.AddDays(-1), 34.4949m, 34.4949m);
        Trade(original, ExDate, 11.50m, 11.5035m);
        Trade(issued, ExDate, open, 12.04m);
        if (priorTrade)
            Trade(issued, ExDate.AddYears(-1), open, open);
        var row = new CashDividend
        {
            Id = id ?? Guid.NewGuid(),
            EquityIssuerId = issuer.Id,
            EquityListingId = original.Id,
            Currency = "USD",
            ExDate = ExDate,
            AmountPerShare = Value,
            PriceAdjustmentAppliedAmountPerShare = Value,
            PriceAdjustmentAppliedTime = Applied,
            Source = CashDividendSource.ChartFeed,
        };
        DbContext.Add(row);
        await DbContext.SaveChangesAsync();
        return row;
    }

    private void Archive(Func<Task> duringRead = null)
    {
        var filing = new FilingData
        {
            Cik = "0000887733",
            Form = "10-Q",
            FilingDate = Filed,
            ReportDate = new DateOnly(2006, 12, 30),
            AccessionNumber = "0001193125-07-024206",
            PrimaryDocument = "d10q.htm",
        };
        _edgar
            .GetCompanyFilings("887733", null, ExDate, ExDate.AddDays(45))
            .Returns(new List<FilingData> { filing });
        _edgar
            .GetDocumentFileBytesBehindOthers(
                "887733",
                filing.AccessionNumber,
                filing.PrimaryDocument,
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                if (duringRead != null)
                    await duringRead();
                return Encoding.UTF8.GetBytes(Report.Replace("Class A", "Class&nbsp;A"));
            });
    }

    private Task<CashDividend> Saved() =>
        DbContext.Set<CashDividend>().AsNoTracking().SingleAsync();

    private async Task<(Document Cover, IssuerSecurityRegistration Row)> BareLine(
        string ticker,
        bool proven
    )
    {
        var line = DbContext.Set<EquityListing>().Local.Single(line => line.Ticker == ticker);
        line.Security.SecurityType = EquitySecurityKind.Unknown;
        line.Security.RegistrationTitle = "Common";
        line.Security.RegistrationType = ListedSecurityType.CommonShares;
        var cover = CoverFilingSeed.Create(
            line.Security.EquityIssuerId,
            "0000887733-07-000001",
            29
        );
        var row = new IssuerSecurityRegistration
        {
            EquityIssuerId = cover.EquityIssuerId,
            TradingSymbol = ticker,
            Title = "Common",
            AccessionNumber = cover.AccessionNumber,
            FiledDate = cover.ReportingDate,
            FullTitleDocumentId = proven ? cover.Id : null,
            FullTitleXbrlContentId = proven ? cover.XbrlContentId : null,
        };
        DbContext.AddRange(cover, row);
        await DbContext.SaveChangesAsync();
        return (cover, row);
    }

    [Theory]
    [InlineData("CENT")]
    [InlineData("CENTA")]
    public async Task Run_StaleBareCommonOnEitherSide_DefersBeforeReadingUntilProofReturns(
        string symbol
    )
    {
        var dividend = await Seed();
        var (cover, row) = await BareLine(symbol, false);
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = cover.EquityIssuerId,
                TradingSymbol = symbol == "CENT" ? "CENTA" : "CENT",
                Title = "Common",
                FiledDate = cover.ReportingDate,
                AccessionNumber = cover.AccessionNumber,
                FullTitleDocumentId = cover.Id,
                FullTitleXbrlContentId = cover.XbrlContentId,
            }
        );
        await DbContext.SaveChangesAsync();
        Archive();
        await Review().Run(null, default);

        _edgar.ReceivedCalls().Should().BeEmpty();
        _files.ReceivedCalls().Should().BeEmpty();
        (await Saved()).InKindPerShare.Should().BeNull();
        (await DbContext.Set<CashDividendRefusal>().AnyAsync()).Should().BeFalse();

        row.FullTitleDocumentId = cover.Id;
        row.FullTitleXbrlContentId = cover.XbrlContentId;
        await DbContext.SaveChangesAsync();
        await Review().Run(null, default);
        var saved = await Saved();
        saved.Id.Should().Be(dividend.Id);
        saved.InKindPerShare.Should().Be(Value);
    }

    [Theory]
    [InlineData("CENT")]
    [InlineData("CENTA")]
    public async Task Run_StaleBareCommonDuringDownload_DoesNotApply(string symbol)
    {
        await Seed();
        var (_, row) = await BareLine(symbol, true);
        Archive(async () =>
        {
            await using var other = Fixture.CreateDbContext();
            await other
                .Set<IssuerSecurityRegistration>()
                .Where(r => r.Id == row.Id)
                .ExecuteDeleteAsync();
        });

        await Review().Run(null, default);

        (await DbContext.Set<IssuerSecurityRegistration>().AnyAsync()).Should().BeFalse();
        (await Saved()).InKindPerShare.Should().BeNull();
        (await DbContext.Set<CashDividendRefusal>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("CENT", false)]
    [InlineData("CENTA", false)]
    [InlineData("CENT", true)]
    [InlineData("CENTA", true)]
    public async Task Run_InactiveProvenSymbol_DefersEitherLineUntilItReturns(
        string symbol,
        bool duringRead
    )
    {
        using var deferrals = new TitleDeferralCounts(
            "equibles.class_distribution.bare_common.deferrals"
        );
        var dividend = await Seed();
        await BareLine(symbol, true);
        var line = DbContext.Set<EquityListing>().Local.Single(l => l.Ticker == symbol);
        // Keep a live alias outside the ordinary pair. It cannot prove the retired symbol.
        DbContext.Add(
            new EquityListing
            {
                EquitySecurityId = line.EquitySecurityId,
                MarketCountryCode = "US",
                Ticker = "OTHER",
                WasReferenceListed = true,
            }
        );
        line.Active = duringRead;
        await DbContext.SaveChangesAsync();
        var retireOnRead = duringRead;
        Archive(
            duringRead
                ? async () =>
                {
                    if (!retireOnRead)
                        return;
                    retireOnRead = false;
                    await using var other = Fixture.CreateDbContext();
                    await other
                        .Set<EquityListing>()
                        .Where(l => l.Id == line.Id)
                        .ExecuteUpdateAsync(set => set.SetProperty(l => l.Active, false));
                }
                : null
        );

        await Review().Run(null, default);

        if (!duringRead)
            _edgar.ReceivedCalls().Should().BeEmpty();
        (await Saved()).InKindPerShare.Should().BeNull();
        (await DbContext.Set<CashDividendRefusal>().AnyAsync()).Should().BeFalse();
        await DbContext.Entry(line).ReloadAsync();
        line.Active.Should().BeFalse();

        line.Active = true;
        await DbContext.SaveChangesAsync();
        await Review().Run(null, default);
        deferrals.Counts.Should().Equal(new Dictionary<string, long> { ["NoActiveMatch"] = 1 });
        var saved = await Saved();
        saved.Id.Should().Be(dividend.Id);
        saved.InKindPerShare.Should().Be(Value);
    }

    [Fact]
    public async Task Run_ThirdLineWithUnprovenCommon_StillVetoesThePair()
    {
        await Seed(third: true);
        await BareLine("CENTB", false);
        Archive();
        await Review().Run(null, default);

        _edgar.ReceivedCalls().Should().BeEmpty();
        (await Saved()).InKindPerShare.Should().BeNull();
    }

    [Fact]
    public async Task Run_OrdinaryShareDoesNotDependOnItsSavedCommonTitle()
    {
        await Seed();
        using var deferrals = new TitleDeferralCounts(
            "equibles.class_distribution.bare_common.deferrals"
        );
        await BareLine("CENT", false);
        var original = DbContext.Set<EquityListing>().Local.Single(line => line.Ticker == "CENT");
        original.Security.SecurityType = EquitySecurityKind.OrdinaryShare;
        original.Active = false;
        await DbContext.SaveChangesAsync();
        Archive();

        await Review().Run(null, default);

        deferrals.Counts.Should().BeEmpty();
        (await Saved()).InKindPerShare.Should().Be(Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_ProofOnAnAmbiguousSymbol_CannotQualifyEitherSecurity(bool siblingActive)
    {
        var dividend = await Seed();
        await BareLine("CENTA", true);
        var original = DbContext
            .Set<EquityListing>()
            .Local.Single(line => line.Id == dividend.EquityListingId);
        original.Ticker = "CENT-A";
        original.Active = siblingActive;
        await DbContext.SaveChangesAsync();
        Archive();

        await Review().Run(null, default);

        _edgar.ReceivedCalls().Should().BeEmpty();
        (await Saved()).InKindPerShare.Should().BeNull();
    }

    [Fact]
    public async Task Run_UnprovenPairsDoNotConsumeTheBatchOrAdvanceItsCursor()
    {
        using var deferrals = new TitleDeferralCounts(
            "equibles.class_distribution.bare_common.deferrals"
        );
        // Leave an entire page of unproven pairs ahead of the only eligible dividend.
        const int unproven = 32;
        for (var i = 1; i <= unproven; i++)
        {
            var ticker = $"TEST{i}";
            await Seed(ticker: ticker, cik: $"12345{i}", id: new Guid(i, 0, 0, new byte[8]));
            var line = DbContext.Set<EquityListing>().Local.Single(line => line.Ticker == ticker);
            if (i <= 2)
            {
                await BareLine(ticker, true);
                line.Active = false;
                // The second leg would also fail. Count each dividend once.
                await BareLine(ticker + "A", false);
            }
            else if (i <= 4)
            {
                await BareLine(ticker + "A", true);
                line.Ticker = ticker + "-A";
                line.Active = false;
            }
            else
            {
                line.Security.SecurityType = EquitySecurityKind.Unknown;
                line.Security.RegistrationTitle = "Common";
                line.Security.RegistrationType = ListedSecurityType.CommonShares;
            }
        }
        var target = await Seed(id: new Guid(unproven + 1, 0, 0, new byte[8]));
        Archive();

        (await Review().Run(null, default)).Should().BeNull();

        (
            await DbContext
                .Set<CashDividend>()
                .Where(row => row.InKindPerShare != null)
                .Select(row => row.Id)
                .ToListAsync()
        )
            .Should()
            .Equal(target.Id);
        deferrals
            .Counts.Should()
            .BeEquivalentTo(
                new Dictionary<string, long>
                {
                    ["NoActiveMatch"] = 2,
                    ["SiblingVeto"] = 2,
                    ["MissingProof"] = 28,
                }
            );
        await _edgar.ReceivedWithAnyArgs(1).GetCompanyFilings(default, default, default, default);
    }

    [Fact]
    public async Task Run_CandidateAtCursor_IsSkippedUntilNextPass()
    {
        var row = await Seed();
        Archive();
        await Review().Run(row.Id, default);

        (await Saved()).InKindPerShare.Should().BeNull();
        _edgar.ReceivedCalls().Should().BeEmpty();

        await Review().Run(null, default);
        (await Saved()).InKindPerShare.Should().Be(Value);
    }

    [Fact]
    public async Task Run_FirstTradeAfterExDate_SkipsFilingLookup()
    {
        var row = await Seed();
        var firstTrade = DbContext
            .Set<EquityDailyStockPrice>()
            .Local.Single(bar => bar.EquityListingId != row.EquityListingId);
        firstTrade.Date = ExDate.AddDays(1);
        await DbContext.SaveChangesAsync();

        await Review().Run(null, default);

        (await Saved()).IncomePerShare.Should().Be(Value);
        _edgar.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(EquitySecurityKind.PreferredShare, ListedSecurityType.CommonShares, false)]
    [InlineData(EquitySecurityKind.OrdinaryShare, ListedSecurityType.PreferredShares, false)]
    [InlineData(EquitySecurityKind.Unknown, ListedSecurityType.Unknown, false)]
    [InlineData(EquitySecurityKind.Unknown, ListedSecurityType.CommonShares, true)]
    public async Task Run_SiblingEligibility_RequiresOrdinaryOrRegisteredCommonShares(
        EquitySecurityKind kind,
        ListedSecurityType registration,
        bool eligible
    )
    {
        var row = await Seed();
        var sibling = DbContext
            .Set<EquityListing>()
            .Local.Single(line => line.Id != row.EquityListingId);
        sibling.Security.SecurityType = kind;
        sibling.Security.RegistrationType = registration;
        await DbContext.SaveChangesAsync();
        Archive();

        await Review().Run(null, default);

        (await Saved()).IncomePerShare.Should().Be(eligible ? 0m : Value);
        await _edgar
            .Received(eligible ? 1 : 0)
            .GetCompanyFilings("887733", null, ExDate, ExDate.AddDays(45));
    }

    [Fact]
    public async Task Run_ContemporaneousEdgarFiling_ClassifiesOnceAndPreservesAdjustment()
    {
        await Seed();
        Archive();
        await Review().Run(Guid.Empty, default);
        await Review().Run(null, default);

        var stored = await Saved();
        stored.Kinds.Should().Be(CashDividendKinds.DistributionInShares);
        stored.InKindPerShare.Should().Be(Value);
        stored.IncomePerShare.Should().Be(0);
        stored.ReturnOfCapitalPerShare.Should().Be(0);
        stored.AmountPerShare.Should().Be(Value);
        stored.PriceAdjustmentAppliedAmountPerShare.Should().Be(Value);
        stored.PriceAdjustmentAppliedTime.Should().Be(Applied);
        await _edgar.Received(1).GetCompanyFilings("887733", null, ExDate, ExDate.AddDays(45));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(" We also paid a cash dividend on February 5, 2007.", false)]
    public async Task Run_StoredFiling_UsesLocalTextAndHonorsCashCounterevidence(
        string addition,
        bool confirmed
    )
    {
        var row = await Seed();
        var bytes = Encoding.UTF8.GetBytes(Evidence + addition);
        DbContext.Add(
            new Document
            {
                EquityIssuerId = row.EquityIssuerId,
                ReportingDate = Filed,
                DocumentType = DocumentType.TenQ,
                AccessionNumber = "0001193125-07-024206",
                SourceUrl =
                    "https://www.sec.gov/Archives/edgar/data/0000887733/0001193125-07-024206.txt",
                Content = new File { Size = bytes.Length },
            }
        );
        await DbContext.SaveChangesAsync();
        _files.GetContent(Arg.Any<File>()).Returns(bytes);

        await Review().Run(null, default);

        var stored = await Saved();
        stored.IncomePerShare.Should().Be(confirmed ? 0 : Value);
        stored.InKindPerShare.Should().Be(confirmed ? Value : null);
        _edgar.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, 11.6, false)]
    [InlineData(false, 8, false)]
    [InlineData(false, 11.6, true)]
    public async Task Run_ExistingClassMismatchOrKnownCash_SkipsEdgar(
        bool priorTrade,
        double open,
        bool cash
    )
    {
        var row = await Seed(priorTrade, (decimal)open);
        if (cash)
        {
            row.InKindPerShare = 0m;
            await DbContext.SaveChangesAsync();
        }
        await Review().Run(null, default);

        (await Saved()).IncomePerShare.Should().Be(Value);
        _edgar.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Run_NoContemporaneousReport_LeavesPaymentUnconfirmed()
    {
        await Seed();
        _edgar
            .GetCompanyFilings("887733", null, ExDate, ExDate.AddDays(45))
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        Cik = "887733",
                        Form = "10-K",
                        FilingDate = new DateOnly(2020, 12, 1),
                    },
                }
            );

        await Review().Run(null, default);

        var stored = await Saved();
        stored.InKindPerShare.Should().BeNull();
        stored.IncomePerShare.Should().Be(Value);
        await _edgar
            .DidNotReceiveWithAnyArgs()
            .GetDocumentFileBytesBehindOthers(default, default, default, default);
    }

    [Fact]
    public async Task Run_CashConfirmedWhileReading_DoesNotOverwrite()
    {
        await Seed();
        Archive(async () =>
        {
            await using var other = Fixture.CreateDbContext();
            await other
                .Set<CashDividend>()
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.InKindPerShare, 0m));
        });
        await Review().Run(null, default);

        var stored = await Saved();
        stored.InKindPerShare.Should().Be(0m);
        stored.IncomePerShare.Should().Be(Value);
        stored.Kinds.Should().Be(CashDividendKinds.None);
    }
}
