using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.IntegrationTests.Finra;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>
/// A holding-company reorganization that reached the directory before its successor-issuer report
/// left two issuers: the predecessor, withdrawn but holding the history, and an empty shell under the
/// new CIK holding the live listing. The fold joins them on the predecessor's row.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class EquityIssuerSuccessorFoldTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Ticker = "SUCC";
    private const string PredecessorCik = "0001593538";
    private const string SuccessorCik = "0002152623";
    private const string OldCusip = "63938C108";
    private const string NewCusip = "63938D106";
    private const string ShellRetiredCusip = "63938C900";
    private const string NewIsin = "US63938D1063";
    private static readonly DateOnly Day1 = new(2026, 10, 27);
    private static readonly DateOnly Day2 = new(2026, 10, 28);
    private static readonly DateOnly Day3 = new(2026, 10, 29);
    private static readonly DateOnly Day4 = new(2026, 10, 30);

    private sealed record Pair(
        Guid Predecessor,
        Guid PredecessorListing,
        Guid PredecessorSecurity,
        Guid Shell,
        Guid ShellListing,
        Guid ShellSecurity,
        Guid Evidence
    );

    private EquityIssuerMergeManager Manager(IEquityListingFoldGuard guard = null) =>
        new(DbContext, new EquityIssuerRepository(DbContext), [], guard == null ? null : [guard]);

    // Records what it was asked, and whether the merge's transaction was open then.
    private sealed class RecordingGuard(EquiblesFinancialDbContext context, params string[] holds)
        : IEquityListingFoldGuard
    {
        public List<EquityListingFold> Asked { get; } = [];
        public bool AskedInsideTheMerge { get; private set; }

        public Task<IReadOnlyList<string>> Holds(
            IReadOnlyList<EquityListingFold> folds,
            CancellationToken cancellationToken
        )
        {
            Asked.AddRange(folds);
            AskedInsideTheMerge = context.Database.CurrentTransaction != null;
            return Task.FromResult<IReadOnlyList<string>>(holds);
        }
    }

    private static EquityIssuerMergeRequest Request(
        Pair pair,
        bool execute = true,
        bool successorFold = true
    ) =>
        new()
        {
            RetiredIssuerId = pair.Shell,
            SurvivingIssuerId = pair.Predecessor,
            EvidenceKind = "sec-successor-registration",
            EvidenceSourceRecordIds = [pair.Evidence],
            MergedBy = "successor-issuer-repair",
            Execute = execute,
            SuccessorFold = successorFold,
        };

    private static EquityDailyStockPrice Price(Guid listing, DateOnly date, decimal close) =>
        new()
        {
            EquityListingId = listing,
            SourceTicker = Ticker,
            Date = date,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            AdjustedClose = close,
            Volume = 1000,
        };

    private static CashDividend Dividend(
        Guid issuer,
        Guid listing,
        DateOnly exDate,
        decimal amount,
        string currency = "USD"
    ) =>
        new()
        {
            EquityIssuerId = issuer,
            EquityListingId = listing,
            Currency = currency,
            ExDate = exDate,
            AmountPerShare = amount,
            Source = CashDividendSource.ChartFeed,
        };

    // The predecessor's listing is a legacy row (no venue code, old CUSIP, no ISIN); the shell's came
    // from the directory with the successor's new CUSIP and ISIN, a venue code and a source identifier.
    private async Task<Pair> SeedSplitPair(
        string shellCik = SuccessorCik,
        string shellTicker = Ticker,
        string shellCurrency = "USD"
    )
    {
        var predecessor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: PredecessorCik,
            Ticker: Ticker,
            Name: "Navient Corp",
            Active: false,
            Website: "https://navient.com",
            Cusip: OldCusip,
            SecondaryTickers: ["SUCN"]
        );
        predecessor.Presentation.Listing.TradingCurrency = "USD";
        predecessor.SecRegistrantProfileReadOn = new DateOnly(2026, 10, 31);
        var shell = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: shellCik,
            Ticker: shellTicker,
            Name: "Navient Holdings, Inc.",
            EntityType: "other",
            Sic: "6211",
            Cusip: NewCusip,
            Isin: NewIsin
        );
        shell.Presentation.Listing.TradingCurrency = shellCurrency;
        shell.Presentation.Listing.MarketIdentifierCode = "XNAS";
        shell.Presentation.Listing.QuoteUnitMultiplier = 1m;
        shell.Presentation.Listing.IdentityState = EquityIdentityState.Verified;
        shell.Presentation.Listing.IdentitySourceUrl = "https://example.org/directory";
        var evidence = new EquityDirectorySourceRecord
        {
            Source = "sec-successor-registration",
            SourceRecordKey = "0001193125-26-436899",
            PayloadHash = Guid.NewGuid().ToString("N"),
            PayloadJson = "{}",
        };
        DbContext.AddRange(predecessor, shell, evidence);
        await DbContext.SaveChangesAsync();
        var predecessorListing = predecessor.Presentation.EquityListingId;
        var shellListing = shell.Presentation.EquityListingId;
        var predecessorSecurity = predecessor.Presentation.Listing.EquitySecurityId;
        var shellSecurity = shell.Presentation.Listing.EquitySecurityId;
        DbContext.AddRange(
            new EquitySecuritySourceIdentifier
            {
                EquitySecurityId = shellSecurity,
                Source = "sec-directory",
                Identifier = NewIsin,
                SourceRecordId = evidence.Id,
            },
            // A filing already cited the new CUSIP, which import resolution aliased to the predecessor.
            new EquityIssuerCusipAlias { EquityIssuerId = predecessor.Id, Cusip = NewCusip },
            // An older number of the shell's own share.
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = shell.Id,
                Cusip = ShellRetiredCusip,
                EquitySecurityId = shellSecurity,
            },
            new FailToDeliverCusipSpan
            {
                Cusip = OldCusip,
                Symbol = Ticker,
                FirstSettledOn = Day1,
                LastSettledOn = Day2,
            }
        );

        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        DbContext.Add(concept);
        DbContext.AddRange(
            Price(predecessorListing, Day1, 1m),
            Price(predecessorListing, Day2, 2m),
            Price(predecessorListing, Day3, 3m),
            Price(shellListing, Day2, 20m),
            Price(shellListing, Day3, 30m),
            Price(shellListing, Day4, 40m),
            Dividend(predecessor.Id, predecessorListing, Day1, 0.16m),
            Dividend(shell.Id, shellListing, Day1, 0.16m, shellCurrency),
            Dividend(shell.Id, shellListing, Day4, 0.17m, shellCurrency),
            new FailToDeliver
            {
                EquityListingId = shellListing,
                ListedTicker = Ticker,
                SettlementDate = Day4,
                Quantity = 1000,
                Price = 10m,
            },
            new CompanyFilingSyncState
            {
                EquityIssuerId = predecessor.Id,
                LastSyncedAt = new DateTime(2026, 10, 21, 0, 0, 0, DateTimeKind.Utc),
            },
            new CompanyFilingSyncState
            {
                EquityIssuerId = shell.Id,
                LastSyncedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = shell.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                Value = 1m,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2026, 7, 1),
                PeriodEnd = new DateOnly(2026, 9, 30),
                FiscalYear = 2026,
                FiscalPeriod = SecFiscalPeriod.Q3,
                Form = DocumentType.TenQ,
                FiledDate = new DateOnly(2026, 10, 30),
                AccessionNumber = "0001193125-26-437084",
                DimensionsKey = "",
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return new Pair(
            predecessor.Id,
            predecessorListing,
            predecessorSecurity,
            shell.Id,
            shellListing,
            shellSecurity,
            evidence.Id
        );
    }

    [Fact]
    public async Task TheShellFoldsIntoThePredecessor_WhichContinuesUnderTheSuccessorCik()
    {
        var pair = await SeedSplitPair();

        var report = await Manager().Merge(Request(pair));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityIssuer>().AnyAsync(row => row.Id == pair.Shell))
            .Should()
            .BeFalse();
        var issuer = await DbContext
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
            .SingleAsync(row => row.Id == pair.Predecessor);
        issuer.Cik.Should().Be(SuccessorCik);
        issuer.SecondaryCiks.Should().Equal(PredecessorCik);
        issuer.Name.Should().Be("Navient Holdings, Inc.");
        issuer.NameAliases.Should().Contain("Navient Corp");
        issuer.EntityType.Should().Be("other");
        issuer.Sic.Should().Be("6211");
        issuer.Website.Should().Be("https://navient.com");
        issuer
            .SecRegistrantProfileReadOn.Should()
            .BeNull("the profile is re-read under the new CIK");
        issuer.Presentation.EquityListingId.Should().Be(pair.PredecessorListing);

        var listings = await DbContext
            .Set<EquityListing>()
            .Where(row => row.Security.EquityIssuerId == issuer.Id)
            .ToListAsync();
        listings
            .Where(row => row.Ticker == Ticker)
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(pair.PredecessorListing);
        var listing = listings.Single(row => row.Id == pair.PredecessorListing);
        listing.Active.Should().BeTrue();
        listing.IsDirectoryListed.Should().BeTrue();
        listing.DelistedOn.Should().BeNull();
        listing.PriceHistoryBackfilled.Should().BeFalse("the series changed");
        (await DbContext.Set<EquityListing>().AnyAsync(row => row.Id == pair.ShellListing))
            .Should()
            .BeFalse();
        (await DbContext.Set<EquitySecurity>().CountAsync(row => row.EquityIssuerId == issuer.Id))
            .Should()
            .Be(2, "the predecessor's two securities stay and the shell's empty one goes");
        listing.MarketIdentifierCode.Should().Be("XNAS", "the venue identity is the shell's");
        listing.IdentityState.Should().Be(EquityIdentityState.Verified);
        listing.IdentitySourceUrl.Should().Be("https://example.org/directory");
        listing.TradingCurrency.Should().Be("USD");
        var security = await DbContext
            .Set<EquitySecurity>()
            .SingleAsync(row => row.Id == pair.PredecessorSecurity);
        security
            .Cusip.Should()
            .Be(NewCusip, "the registrant's current CUSIP identifies the security");
        security.Isin.Should().Be(NewIsin);
        (await DbContext.Set<EquitySecurity>().AnyAsync(row => row.Id == pair.ShellSecurity))
            .Should()
            .BeFalse();
        (await DbContext.Set<EquitySecuritySourceIdentifier>().SingleAsync())
            .EquitySecurityId.Should()
            .Be(pair.PredecessorSecurity);
        var aliases = await DbContext
            .Set<EquityIssuerCusipAlias>()
            .Where(row => row.EquityIssuerId == issuer.Id)
            .ToDictionaryAsync(row => row.Cusip);
        aliases
            .Keys.Should()
            .BeEquivalentTo(
                [OldCusip, ShellRetiredCusip],
                "filings keep citing the old CUSIPs, and the new one is no alias"
            );
        aliases
            .Values.Should()
            .OnlyContain(row => row.EquitySecurityId == pair.PredecessorSecurity);
        (aliases[OldCusip].FirstSettledOn, aliases[OldCusip].LastSettledOn)
            .Should()
            .Be((Day1, Day2));
        aliases[OldCusip].RuleVersion.Should().BeNull("the merge does not judge the number");

        var prices = await DbContext
            .Set<EquityDailyStockPrice>()
            .OrderBy(row => row.Date)
            .ToListAsync();
        prices
            .Select(row => row.EquityListingId)
            .Should()
            .AllBeEquivalentTo(pair.PredecessorListing);
        prices
            .Select(row => (row.Date, row.Close))
            .Should()
            .Equal(
                [(Day1, 1m), (Day2, 2m), (Day3, 3m), (Day4, 40m)],
                "overlapping days keep the predecessor's rows and new days follow"
            );
        var dividends = await DbContext
            .Set<CashDividend>()
            .OrderBy(row => row.ExDate)
            .ToListAsync();
        dividends
            .Select(row => (row.ExDate, row.EquityListingId, row.EquityIssuerId))
            .Should()
            .Equal([
                (Day1, (Guid?)pair.PredecessorListing, issuer.Id),
                (Day4, (Guid?)pair.PredecessorListing, issuer.Id),
            ]);
        (await DbContext.Set<FailToDeliver>().SingleAsync())
            .EquityListingId.Should()
            .Be(pair.PredecessorListing);
        (await DbContext.Set<FinancialFact>().SingleAsync()).EquityIssuerId.Should().Be(issuer.Id);
        (await DbContext.Set<CompanyFilingSyncState>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(issuer.Id);

        var audit = await DbContext.Set<EquityIssuerMerge>().SingleAsync();
        audit.RetiredIssuerId.Should().Be(pair.Shell);
        audit.SurvivingIssuerId.Should().Be(pair.Predecessor);
        var stored = JsonSerializer.Deserialize<EquityIssuerMergeReport>(audit.ReportJson);
        stored
            .Remaps.Should()
            .ContainSingle(remap =>
                remap.Table == "EquityListing"
                && remap.RetiredKey == pair.ShellListing
                && remap.SurvivorKey == pair.PredecessorListing
            );
        stored.Remaps.Should().NotContain(remap => remap.Table == "EquityDailyStockPrice");
        report
            .Changes.Should()
            .Contain(change =>
                change.Table == "EquityDailyStockPrice"
                && change.Moved == 1
                && change.DroppedDuplicates == 2
            );
    }

    // The split was judged on the predecessor's own closes; the shell's join them now.
    [Fact]
    public async Task TheFoldChangesTheSurvivorsCloses_ItsSplitLosesThePriceHistoryVerdict()
    {
        var pair = await SeedSplitPair();
        var restated = new DateTime(2026, 10, 31, 0, 0, 0, DateTimeKind.Utc);
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = pair.Predecessor,
                EquityListingId = pair.PredecessorListing,
                PriceSeriesTicker = Ticker,
                EffectiveDate = Day2,
                Numerator = 2,
                Denominator = 1,
                Source = StockSplitSource.ChartFeed,
                PriceAdjustmentAppliedTime = restated,
                PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Continuous,
                PriceHistoryEvidenceFrom = Day1,
                PriceHistoryEvidenceTo = Day4,
                PriceHistoryEvidenceTime = restated,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var report = await Manager().Merge(Request(pair));

        report.Executed.Should().BeTrue();
        DbContext.ChangeTracker.Clear();
        var split = await DbContext.Set<StockSplit>().SingleAsync();
        split.EquityListingId.Should().Be(pair.PredecessorListing);
        split.PriceAdjustmentAppliedTime.Should().Be(restated);
        split.PriceHistoryEvidence.Should().BeNull();
        split.PriceHistoryEvidenceFrom.Should().BeNull();
        split.PriceHistoryEvidenceTo.Should().BeNull();
        split.PriceHistoryEvidenceTime.Should().BeNull();
    }

    // Every US identity rule ignores second lines: the security continues as without one, and the line follows it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondLineOfTheShellsShare_FollowsTheSecurityThatContinues(bool active)
    {
        var pair = await SeedSplitPair();
        var second = new EquityListing
        {
            EquitySecurityId = pair.ShellSecurity,
            Ticker = "S9X",
            MarketIdentifierCode = "XETR",
            MarketCountryCode = "DE",
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = "https://example.org/venue/S9X",
            Active = active,
            IsDirectoryListed = active,
            IsSecondLine = true,
        };
        DbContext.Add(second);
        await DbContext.SaveChangesAsync();
        DbContext.AddRange(
            Price(second.Id, Day4, 35m),
            Dividend(pair.Shell, second.Id, Day4, 0.15m, "EUR")
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var report = await Manager().Merge(Request(pair));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquitySecurity>().AnyAsync(row => row.Id == pair.ShellSecurity))
            .Should()
            .BeFalse();
        var security = await DbContext
            .Set<EquitySecurity>()
            .SingleAsync(row => row.Id == pair.PredecessorSecurity);
        (security.Cusip, security.Isin).Should().Be((NewCusip, NewIsin));
        (await DbContext.Set<EquitySecuritySourceIdentifier>().SingleAsync())
            .EquitySecurityId.Should()
            .Be(pair.PredecessorSecurity);
        var aliases = await DbContext
            .Set<EquityIssuerCusipAlias>()
            .Where(row => row.EquityIssuerId == pair.Predecessor)
            .ToListAsync();
        aliases.Select(row => row.Cusip).Should().BeEquivalentTo([OldCusip, ShellRetiredCusip]);
        aliases.Should().OnlyContain(row => row.EquitySecurityId == pair.PredecessorSecurity);
        var line = await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == second.Id);
        (line.EquitySecurityId, line.Ticker, line.Active, line.IsSecondLine)
            .Should()
            .Be((pair.PredecessorSecurity, "S9X", active, true));
        (
            await DbContext
                .Set<EquityDailyStockPrice>()
                .SingleAsync(row => row.EquityListingId == second.Id)
        )
            .Close.Should()
            .Be(35m);
        (await DbContext.Set<CashDividend>().SingleAsync(row => row.EquityListingId == second.Id))
            .EquityIssuerId.Should()
            .Be(pair.Predecessor);
    }

    // A guard keeps the two listings apart: nothing moves, and the merge is held rather than refused for good.
    [Fact]
    public async Task AGuardHoldsTheFold_NothingMovesAndTheMergeIsHeld()
    {
        var pair = await SeedSplitPair();
        var guard = new RecordingGuard(DbContext, "Both listings must stay apart for now.");

        var report = await Manager(guard).Merge(Request(pair));

        report.Executed.Should().BeFalse();
        report.Held.Should().BeTrue();
        report.Refusals.Should().Equal("Both listings must stay apart for now.");
        guard
            .Asked.Should()
            .Equal(new EquityListingFold(pair.ShellListing, pair.PredecessorListing, Ticker));
        guard.AskedInsideTheMerge.Should().BeTrue();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityListing>().AnyAsync(row => row.Id == pair.ShellListing))
            .Should()
            .BeTrue();
        (await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == pair.Predecessor))
            .Cik.Should()
            .Be(PredecessorCik);
        (await DbContext.Set<EquityIssuerMerge>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task AGuardWithNoReason_LetsTheFoldThrough()
    {
        var pair = await SeedSplitPair();
        var guard = new RecordingGuard(DbContext);

        var report = await Manager(guard).Merge(Request(pair));

        report.Refusals.Should().BeEmpty();
        report.Executed.Should().BeTrue();
        report.Held.Should().BeFalse();
        guard.Asked.Should().ContainSingle();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityListing>().AnyAsync(row => row.Id == pair.ShellListing))
            .Should()
            .BeFalse();
    }

    // What each listing's start kept from it: from, before, and nothing when null.
    private async Task SeedFundStart(Guid listing, int startDay, int? from, int? before)
    {
        DbContext.Add(
            new EquityListingFundSymbolStart
            {
                EquityListingId = listing,
                Ticker = Ticker,
                FirstTradedOn = new DateOnly(2024, 6, startDay).AddDays(30),
                StartsOn = new DateOnly(2024, 6, startDay),
                ConfirmedAt = DateTime.UtcNow,
                WithdrawnFrom = Kept(from),
                OwedBefore = Kept(before),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private static DateOnly? Kept(int? day) =>
        day is { } value ? new DateOnly(2024, 6, value) : null;

    private Task<EquityListingFundSymbolStart> FundStart(Guid listing) =>
        DbContext
            .Set<EquityListingFundSymbolStart>()
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.EquityListingId == listing);

    [Fact]
    public async Task BothListingsHoldACompanyStart_TheSurvivorOwesWhatEitherKept()
    {
        var pair = await SeedSplitPair();
        EquityListingCompanySymbolStart CompanyStart(Guid listing, int from, int before) =>
            new()
            {
                EquityListingId = listing,
                Ticker = Ticker,
                StartsOn = Kept(before),
                ConfirmedAt = DateTime.UtcNow,
                WithdrawnFrom = Kept(from),
                FailsSkippedFrom = Kept(from + 1),
                OwedBefore = Kept(before),
                FailsReadCusips = ["100000108"],
            };
        DbContext.Add(CompanyStart(pair.ShellListing, 5, 20));
        DbContext.Add(CompanyStart(pair.PredecessorListing, 10, 15));
        foreach (var listing in new[] { pair.ShellListing, pair.PredecessorListing })
            DbContext.Add(
                new EquityListingCompanySymbolRows
                {
                    EquityListingId = listing,
                    Ticker = Ticker,
                    Dataset = CompanySymbolDataset.ShortInterest,
                    Outcome = CompanySymbolRowOutcome.NoNumber,
                    FirstOn = new DateOnly(2024, 6, 3),
                    LastOn = new DateOnly(2024, 6, 3),
                    RowCount = 1,
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        (await Manager().Merge(Request(pair))).Executed.Should().BeTrue();

        DbContext.ChangeTracker.Clear();
        var kept = await DbContext
            .Set<EquityListingCompanySymbolStart>()
            .AsNoTracking()
            .SingleAsync();
        kept.EquityListingId.Should().Be(pair.PredecessorListing);
        kept.ConfirmedAt.Should().BeNull("the joined listing is judged again");
        kept.WithdrawnFrom.Should().Be(Kept(5));
        kept.FailsSkippedFrom.Should().Be(Kept(6));
        kept.OwedBefore.Should().Be(Kept(20));
        kept.FailsReadCusips.Should().BeEmpty("the dropped listing's fails join it");
        (await DbContext.Set<EquityListingCompanySymbolRows>().AsNoTracking().SingleAsync())
            .EquityListingId.Should()
            .Be(pair.PredecessorListing);
    }

    private async Task RefreshFundStarts(bool acts)
    {
        await using var db = Fixture.CreateDbContext();
        await FundSymbolSeed.Service(db, acts).Refresh(CancellationToken.None);
    }

    [Theory]
    [InlineData(10, 20, 5, 15, 5, 20)] // overlapping
    [InlineData(1, 3, 10, 12, 1, 12)] // apart
    [InlineData(null, 20, 5, 15, 5, 20)]
    [InlineData(10, 20, null, null, 10, 20)]
    [InlineData(null, null, null, null, null, null)]
    public async Task BothListingsHoldAFundStart_TheSurvivorOwesWhatEitherKept(
        int? retiredFrom,
        int? retiredBefore,
        int? survivorFrom,
        int? survivorBefore,
        int? from,
        int? before
    )
    {
        var pair = await SeedSplitPair();
        await SeedFundStart(pair.ShellListing, 20, retiredFrom, retiredBefore);
        await SeedFundStart(pair.PredecessorListing, 15, survivorFrom, survivorBefore);

        (await Manager().Merge(Request(pair, execute: false))).Refusals.Should().BeEmpty();
        var untouched = await FundStart(pair.PredecessorListing);
        untouched.ConfirmedAt.Should().NotBeNull();
        untouched.WithdrawnFrom.Should().Be(Kept(survivorFrom));
        untouched.OwedBefore.Should().Be(Kept(survivorBefore));

        (await Manager().Merge(Request(pair))).Executed.Should().BeTrue();

        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityListingFundSymbolStart>().CountAsync()).Should().Be(1);
        var kept = await FundStart(pair.PredecessorListing);
        kept.ConfirmedAt.Should().BeNull("the joined series has another first price");
        kept.WithdrawnFrom.Should().Be(Kept(from));
        kept.OwedBefore.Should().Be(Kept(before));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task OneListingHoldsAFundStart_ItIsUnconfirmedAndPaysWhatItOwes(
        bool onTheRetired,
        bool offFirst
    )
    {
        var pair = await SeedSplitPair();
        await SeedFundStart(onTheRetired ? pair.ShellListing : pair.PredecessorListing, 20, 10, 20);
        (await Manager().Merge(Request(pair))).Executed.Should().BeTrue();
        DbContext.ChangeTracker.Clear();
        var moved = await FundStart(pair.PredecessorListing);
        moved.ConfirmedAt.Should().BeNull();
        moved.OwedBefore.Should().Be(Kept(20));
        foreach (var day in new[] { 9, 10, 19, 20 })
        {
            DbContext.Add(
                new FinraImportPartition
                {
                    Dataset = ShortVolumeImportService.Dataset,
                    ScopeKey = FinraImportScope.WholeUniverseKey,
                    PartitionDate = new DateOnly(2024, 6, day),
                }
            );
            DbContext.Add(
                new FinraImportPartition
                {
                    Dataset = ShortVolumeImportService.Dataset,
                    ScopeKey = FinraImportScope.ListingFilterPrefix + "test",
                    PartitionDate = new DateOnly(2024, 6, day),
                }
            );
        }
        await DbContext.SaveChangesAsync();

        if (offFirst)
        {
            await RefreshFundStarts(acts: false);
            (await DbContext.Set<FinraImportPartition>().CountAsync()).Should().Be(8);
            (await DbContext.Set<FinraListingCoverage>().CountAsync()).Should().Be(0);
        }
        await RefreshFundStarts(acts: true);

        (await FundStart(pair.PredecessorListing))
            .Should()
            .BeNull("its price history is not whole");
        (
            await DbContext
                .Set<FinraImportPartition>()
                .Where(row => row.ScopeKey == FinraImportScope.WholeUniverseKey)
                .OrderBy(row => row.PartitionDate)
                .Select(row => row.PartitionDate.Day)
                .ToListAsync()
        )
            .Should()
            .Equal(9, 10, 19, 20);
        (
            await DbContext
                .Set<FinraImportPartition>()
                .Where(row => row.ScopeKey == FinraImportScope.ListingFilterPrefix + "test")
                .OrderBy(row => row.PartitionDate)
                .Select(row => row.PartitionDate.Day)
                .ToListAsync()
        )
            .Should()
            .Equal(9, 20);
        var coverage = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .SingleAsync(row =>
                row.Dataset == ShortVolumeImportService.Dataset
                && row.EquityListingId == pair.PredecessorListing
                && row.SourceTicker == Ticker
            );
        coverage.OwedFrom.Should().Be(new DateOnly(2024, 6, 10));
        coverage.OwedThrough.Should().Be(new DateOnly(2024, 6, 19));
        (
            await DbContext
                .Set<BackfillState>()
                .Where(state => state.Name == "Ftd.SkippedTicker:" + Ticker)
                .Select(state => state.Floor)
                .ToListAsync()
        )
            .Should()
            .Equal(new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task APreviewOfTheFoldWritesNothing()
    {
        var pair = await SeedSplitPair();

        var report = await Manager().Merge(Request(pair, execute: false));

        report.IsClean.Should().BeTrue(string.Join(" ", report.Refusals));
        report.Executed.Should().BeFalse();
        report.Remaps.Should().ContainSingle(remap => remap.Table == "EquityListing");
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == pair.Predecessor))
            .Cik.Should()
            .Be(PredecessorCik);
        (await DbContext.Set<EquityListing>().AnyAsync(row => row.Id == pair.ShellListing))
            .Should()
            .BeTrue();
        (await DbContext.Set<EquityDailyStockPrice>().CountAsync()).Should().Be(6);
        (await DbContext.Set<EquityIssuerMerge>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("shell-without-cik")]
    [InlineData("ticker-not-on-survivor")]
    [InlineData("plain-merge")]
    [InlineData("currency-conflict")]
    public async Task AFoldNeedsTwoFilersSharingTheTicker(string defect)
    {
        var pair = await SeedSplitPair(
            shellCik: defect == "shell-without-cik" ? null : SuccessorCik,
            shellTicker: defect == "ticker-not-on-survivor" ? "OTHR" : Ticker,
            shellCurrency: defect == "currency-conflict" ? "CAD" : "USD"
        );

        var report = await Manager().Merge(Request(pair, successorFold: defect != "plain-merge"));

        report.Refusals.Should().NotBeEmpty();
        report.Executed.Should().BeFalse();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityIssuer>().AnyAsync(row => row.Id == pair.Shell))
            .Should()
            .BeTrue();
        (await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == pair.Predecessor))
            .Cik.Should()
            .Be(PredecessorCik);
    }
}
