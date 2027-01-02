using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Extensions;
using Equibles.Holdings.BusinessLogic.Links;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.HostedService.Services.Signals;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The unified holder list reads every lane from Postgres: 13F quarters, 13D and 13G filings
/// with their cover pages, Forms 4 and N-PORT reports, nested by the stored rollups the link
/// refresh writes from 13F notices and other-manager lists.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockOwnershipReaderPostgresTests : ParadeDbMcpTestBase
{
    // Q3 2026 has closed, so the link refresh reads the Q3 notices; NVDA's newest 13F is Q2.
    private static readonly DateOnly Today = new(2026, 12, 1);
    private static readonly DateOnly Q1 = new(2026, 3, 31);
    private static readonly DateOnly Q2 = new(2026, 6, 30);
    private static readonly DateOnly Q3 = new(2026, 9, 30);
    private const string NvdaCusip = "67066G104";
    private const long SharesOutstanding = 10_000_000;

    // How long one read's forks may take to rent a connection and import its snapshot.
    private static readonly TimeSpan AdmissionBudget = TimeSpan.FromMilliseconds(40);

    // Bounds a wait for an event that should come at once, well under the small pool's timeout.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private EquityIssuer _nvda;
    private EquityIssuer _other;
    private readonly ITestOutputHelper _output;

    public StockOwnershipReaderPostgresTests(ParadeDbFixture fixture, ITestOutputHelper output)
        : base(fixture) => _output = output;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Seed();
        var links = new HolderLinkRefreshService(
            Fixture.CreateDbContext(),
            [],
            NullLogger<HolderLinkRefreshService>()
        );
        await links.Run(Today, CancellationToken.None);
        // The holdings worker's beat that lets the change log vouch for a cached read.
        await using var beat = Fixture.CreateDbContext();
        await new HolderListChangeRepository(beat).Heartbeat();
    }

    [Fact]
    public async Task ExactEtfReadNeverLoadsItsTrustsQuarterBook()
    {
        await using var write = Fixture.CreateDbContext();
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "IVV",
            Name: "Fund Trust",
            SecondaryTickers: ["AAXJ"]
        );
        foreach (var security in trust.Securities)
            security.SecurityType = EquitySecurityKind.ExchangeTradedFund;
        write.Add(trust);
        var holder = await write.Set<InstitutionalHolder>().SingleAsync(h => h.Cik == "315066");
        foreach (var date in new[] { Q1, Q2 })
        {
            var sibling = Position(trust, holder, date, 1_000_000, "sibling");
            var requested = Position(trust, holder, date, 250, "requested");
            requested.ListedTicker = "AAXJ";
            write.AddRange(sibling, requested);
        }
        await PublishBooks(write, trust.Id, Q1, Q2);
        var books = new Stock13FQuarterSummaryRepository(write);
        (await books.ReadCurrent(trust.Id, [Q1, Q2], CancellationToken.None)).Should().HaveCount(2);

        var statements = new StatementCapture();
        await using var read = Fixture.CreateDbContext(options =>
            options.AddInterceptors(statements)
        );
        var answer = await Reader(context: read, withQuarterBooks: true)
            .Read(trust, "AAXJ", complete: true);
        answer.ExactListing.Should().BeTrue();
        answer
            .Rows.Should()
            .ContainSingle(row => row.Source == StockHolderSource.Form13F)
            .Which.Shares.Should()
            .Be(250);
        statements
            .Texts.Should()
            .Contain(sql =>
                sql.Contains("FROM \"InstitutionalHolding\"", StringComparison.Ordinal)
                && sql.Contains("\"ListedTicker\" =", StringComparison.Ordinal)
                && sql.Contains("\"Shares\"", StringComparison.Ordinal)
            );
        statements
            .Texts.Should()
            .NotContain(sql =>
                sql.Contains("FROM \"Stock13FQuarterSummary\"", StringComparison.Ordinal)
            );
    }

    [Theory]
    [InlineData("missing trigger")]
    [InlineData("stale revision")]
    [InlineData("missing book")]
    [InlineData("malformed book")]
    [InlineData("old schema")]
    public async Task QuarterBookReadUsesTheStoredValueOnlyWhileTheBookIsUsable(string failure)
    {
        await using var write = Fixture.CreateDbContext();
        await PublishBooks(write, _nvda.Id, Q1, Q2);
        var holder = await write.Set<InstitutionalHolder>().SingleAsync(h => h.Cik == "315066");
        var books = write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2);
        var book = await books.AsNoTracking().SingleAsync();
        const int markedShares = 1_314_159;
        book.Shares[Array.IndexOf(book.Holders, holder.Id)] = markedShares;
        await books.ExecuteUpdateAsync(setters =>
            setters.SetProperty(row => row.Shares, book.Shares)
        );
        async Task<long> ReadShares()
        {
            await using var read = Fixture.CreateDbContext();
            var answer = await Reader(context: read, withQuarterBooks: true)
                .Read(_nvda, "NVDA", complete: true);
            return answer
                .Rows.Single(row =>
                    row.Source == StockHolderSource.Form13F
                    && row.InstitutionalHolderId == holder.Id
                )
                .Shares;
        }

        (await ReadShares()).Should().Be(markedShares);
        const string disable = """
            ALTER TABLE "InstitutionalHolding" DISABLE TRIGGER "HolderListChange_InstitutionalHoldingUpdate"
            """;
        const string enable = """
            ALTER TABLE "InstitutionalHolding" ENABLE ALWAYS TRIGGER "HolderListChange_InstitutionalHoldingUpdate"
            """;
        try
        {
            switch (failure)
            {
                case "missing trigger":
                    await write.Database.ExecuteSqlRawAsync(disable);
                    break;
                case "stale revision":
                    await books.ExecuteUpdateAsync(setters =>
                        setters.SetProperty(
                            row => row.PositionRevision,
                            row => row.PositionRevision - 1
                        )
                    );
                    break;
                case "missing book":
                    await books.ExecuteDeleteAsync();
                    break;
                case "malformed book":
                    var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
                        books.ExecuteUpdateAsync(setters =>
                            setters.SetProperty(row => row.Shares, new long[] { 1 })
                        )
                    );
                    rejected.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
                    // An older writer can still leave malformed arrays, but has no generation to certify them.
                    await books.ExecuteUpdateAsync(setters =>
                        setters
                            .SetProperty(row => row.Shares, new long[] { 1 })
                            .SetProperty(row => row.TriggerGeneration, (string)null)
                    );
                    break;
                case "old schema":
                    await write.Database.ExecuteSqlRawAsync(
                        """ALTER TABLE "Stock13FQuarterSummary" RENAME TO "Unpublished13FBook" """
                    );
                    break;
            }
            (await ReadShares()).Should().Be(1_200_000);
        }
        finally
        {
            if (failure == "missing trigger")
                await write.Database.ExecuteSqlRawAsync(enable);
            if (failure == "old schema")
                await write.Database.ExecuteSqlRawAsync(
                    """ALTER TABLE "Unpublished13FBook" RENAME TO "Stock13FQuarterSummary" """
                );
        }
    }

    [Fact]
    public async Task APositionWrittenWithATriggerDisabledInvalidatesTheBookAndTheCachedList()
    {
        await using var write = Fixture.CreateDbContext();
        await PublishBooks(write, _nvda.Id, Q1, Q2);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var reader = Reader(cache: cache, withQuarterBooks: true);
        var holder = await write.Set<InstitutionalHolder>().SingleAsync(h => h.Cik == "315066");
        long Shares(StockOwnershipRead answer) =>
            answer
                .DefaultRows.Single(row =>
                    row.Source == StockHolderSource.Form13F
                    && row.InstitutionalHolderId == holder.Id
                )
                .Shares;
        Shares(await reader.Read(_nvda, "NVDA")).Should().Be(1_200_000);
        var changes = write
            .Set<HolderListChange>()
            .Where(row => row.Key == HolderListChangeKeys.PositionsAt(_nvda.Id, Q2));
        var before = await changes.SumAsync(row => row.Weight);

        await using (var transaction = await write.Database.BeginTransactionAsync())
        {
            await write.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "InstitutionalHolding" DISABLE TRIGGER "HolderListChange_InstitutionalHoldingUpdate" """
            );
            await write
                .Set<InstitutionalHolding>()
                .Where(h =>
                    h.EquityIssuerId == _nvda.Id
                    && h.InstitutionalHolderId == holder.Id
                    && h.ReportDate == Q2
                    && h.FilingType == FilingType.Form13F
                )
                .ExecuteUpdateAsync(setters => setters.SetProperty(h => h.Shares, 654_321L));
            await write.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "InstitutionalHolding" ENABLE ALWAYS TRIGGER "HolderListChange_InstitutionalHoldingUpdate" """
            );
            await transaction.CommitAsync();
        }

        (await changes.SumAsync(row => row.Weight)).Should().Be(before);
        Shares(await reader.Read(_nvda, "NVDA")).Should().Be(654_321);
        Shares(await reader.Read(_nvda, "NVDA", complete: true)).Should().Be(654_321);
    }

    [Fact]
    public async Task WithdrawnCommonProof_StillExcludesMulticlassInsidersAndConsolidatedShares()
    {
        AddCoverCount(DbContext);
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(_nvda, ["NVDAB"]);
        var primary = _nvda.Presentation.Listing.Security;
        primary.RegistrationType = ListedSecurityType.CommonShares;
        var sibling = _nvda.Securities.Single(s => s.Id != primary.Id);
        sibling.RegistrationTitle = "Common";
        sibling.Listings.Single().Active = true;
        DbContext.Add(sibling);
        var cover = CoverFilingSeed.Create(_nvda.Id, "second-class", 29);
        var row = new IssuerSecurityRegistration
        {
            EquityIssuerId = _nvda.Id,
            Title = "Common",
            TradingSymbol = "NVDAB",
            AccessionNumber = cover.AccessionNumber,
            FullTitleDocumentId = cover.Id,
            FullTitleXbrlContentId = cover.XbrlContentId,
            FiledDate = cover.ReportingDate,
        };
        DbContext.AddRange(cover, row);
        await DbContext.SaveChangesAsync();
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(1);

        DbContext.Remove(row);
        await DbContext.SaveChangesAsync();
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(1);
        await DbContext.Entry(sibling).ReloadAsync();
        sibling.RegistrationType.Should().Be(ListedSecurityType.Other);

        var read = await Reader().Read(_nvda, "NVDA", complete: true);
        read.Summary.Insiders.Shares.Should().Be(0);
        read.Summary.InsidersNotSummedReason.Should().Contain("more than one class");
        var inputs = await StockHolderSignalsInputsLoader.LoadQuarter(
            DbContext,
            new SharesOutstandingAsOfReader(
                new FinancialFactRepository(DbContext),
                new FinancialConceptRepository(DbContext),
                new StockSplitRepository(DbContext)
            ),
            Q2,
            [],
            false,
            default
        );
        inputs.SharesOutstanding[_nvda.Id].Basis.Should().Be(SharesOutstandingBasis.ClassSum);
        inputs.InsiderShares.Should().NotContainKey(_nvda.Id);
    }

    // A line titled only "Common" may be a class, so its issuer's insider shares stay unsummed. The cover that prints its
    // whole title ends that: the sum returns unless the title names a second class of common shares.
    [Theory]
    [InlineData("Common Units", true)]
    [InlineData("Class A Common Stock", false)]
    public async Task PossibleClassTitledCommon_EndsWhenItsWholeTitleIsRead(
        string title,
        bool summed
    )
    {
        AddCoverCount(DbContext);
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(_nvda, ["NVDAB"]);
        var main = _nvda.Presentation.Listing.Security;
        main.RegistrationType = ListedSecurityType.Other;
        main.RegistrationTitle = "Common";
        var classB = _nvda.Securities.Single(security => security.Id != main.Id);
        classB.RegistrationType = ListedSecurityType.CommonShares;
        classB.RegistrationTitle = "Class B Common Stock";
        classB.Listings.Single().Active = true;
        DbContext.Add(classB);
        await DbContext.SaveChangesAsync();
        await AssertInsidersSummed(false);

        await ReadCover("NVDA", title);

        await DbContext.Entry(main).ReloadAsync();
        main.RegistrationTitle.Should().Be(title);
        await AssertInsidersSummed(summed);
    }

    // A whole title whose kind is open, because the newer row under its symbol is an unproven "Common", still names a
    // possible class.
    [Theory]
    [InlineData(ListedSecurityType.Other, false)]
    [InlineData(ListedSecurityType.PreferredShares, true)]
    public async Task ClassWhoseWholeTitleIsInDoubt_RespectsTheStoredKind(
        ListedSecurityType kind,
        bool summed
    )
    {
        AddCoverCount(DbContext);
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(_nvda, ["NVDAB"]);
        var main = _nvda.Presentation.Listing.Security;
        main.RegistrationType = ListedSecurityType.CommonShares;
        main.RegistrationTitle = "Class A Common Stock";
        var classB = _nvda.Securities.Single(security => security.Id != main.Id);
        classB.RegistrationType = kind;
        classB.RegistrationTitle = "Class B Common Stock";
        classB.Listings.Single().Active = true;
        DbContext.Add(classB);
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = _nvda.Id,
                TradingSymbol = "NVDAB",
                Title = "Common",
                AccessionNumber = "newer",
                FiledDate = Q2,
            }
        );
        await DbContext.SaveChangesAsync();

        using var assertions = new AssertionScope();
        await AssertInsidersSummed(summed);
    }

    [Theory]
    [InlineData("Common Units", ListedSecurityType.Units)]
    [InlineData("Preferred Stock", ListedSecurityType.PreferredShares)]
    public async Task CurrentBareTitleOverAWholeNonCommonTitle_LeavesAnActiveClassOpen(
        string title,
        ListedSecurityType kind
    )
    {
        AddCoverCount(DbContext);
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(_nvda, ["NVDAB"]);
        var main = _nvda.Presentation.Listing.Security;
        main.RegistrationType = ListedSecurityType.CommonShares;
        main.RegistrationTitle = "Class A Common Stock";
        main.Listings.Add(
            new EquityListing
            {
                Ticker = "NVDAA",
                MarketCountryCode = "US",
                Active = true,
            }
        );
        var sibling = _nvda.Securities.Single(security => security.Id != main.Id);
        sibling.RegistrationTitle = title;
        sibling.RegistrationType = kind;
        var line = sibling.Listings.Single();
        line.Active = true;
        DbContext.Add(sibling);
        await DbContext.SaveChangesAsync();
        await AssertInsidersSummed(true);

        var cover = CoverFilingSeed.Create(_nvda.Id, "sibling-cover", 28);
        var row = new IssuerSecurityRegistration
        {
            EquityIssuerId = _nvda.Id,
            TradingSymbol = line.Ticker,
            Title = "Common",
            AccessionNumber = cover.AccessionNumber,
            FiledDate = cover.ReportingDate,
            FullTitleDocumentId = cover.Id,
            FullTitleXbrlContentId = cover.XbrlContentId,
        };
        DbContext.AddRange(cover, row);
        await DbContext.SaveChangesAsync();
        await RegistrationTypeRestamp.Apply(DbContext);
        await DbContext.Entry(sibling).ReloadAsync();
        sibling.RegistrationType.Should().Be(ListedSecurityType.Other);
        sibling.RegistrationTitle.Should().Be(title);

        using var assertions = new AssertionScope();
        await AssertInsidersSummed(false);

        var priorKind = sibling.SecurityType;
        sibling.SecurityType = EquitySecurityKind.PreferredShare;
        await DbContext.SaveChangesAsync();
        await AssertInsidersSummed(true);

        sibling.SecurityType = priorKind;
        line.Active = false;
        await DbContext.SaveChangesAsync();
        await AssertInsidersSummed(true);

        line.Active = true;
        cover.XbrlFactsVersion = 29;
        await DbContext.SaveChangesAsync();
        await RegistrationTypeRestamp.Apply(DbContext);
        await DbContext.Entry(sibling).ReloadAsync();
        sibling.RegistrationType.Should().Be(ListedSecurityType.CommonShares);
        await AssertInsidersSummed(false);

        DbContext.Remove(row);
        await DbContext.SaveChangesAsync();
        await RegistrationTypeRestamp.Apply(DbContext);
        await DbContext.Entry(sibling).ReloadAsync();
        sibling.RegistrationType.Should().Be(kind);
        await AssertInsidersSummed(true);
    }

    private async Task AssertInsidersSummed(bool summed)
    {
        var read = await Reader().Read(_nvda, "NVDA", complete: true);
        read.Summary.Insiders.Shares.Should().Be(summed ? 800_000 : 0);
        if (summed)
            read.Summary.InsidersNotSummedReason.Should().BeNull();
        else
            read.Summary.InsidersNotSummedReason.Should().Contain("more than one class");
        var inputs = await StockHolderSignalsInputsLoader.LoadQuarter(
            DbContext,
            new SharesOutstandingAsOfReader(
                new FinancialFactRepository(DbContext),
                new FinancialConceptRepository(DbContext),
                new StockSplitRepository(DbContext)
            ),
            Q2,
            [],
            false,
            default
        );
        inputs
            .SharesOutstanding[_nvda.Id]
            .Basis.Should()
            .Be(summed ? SharesOutstandingBasis.Consolidated : SharesOutstandingBasis.ClassSum);
        inputs.InsiderShares.ContainsKey(_nvda.Id).Should().Be(summed);
    }

    // Reads a filing whose cover registers one security, as the sweep does.
    private async Task ReadCover(string symbol, string title)
    {
        var filing = CoverFilingSeed.Create(_nvda.Id, "whole-title", 0);
        filing.XbrlUncompressedSize = 1_000;
        DbContext.Add(filing);
        await DbContext.SaveChangesAsync();
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<Equibles.Media.Data.Models.File>())
            .Returns(
                GzipCompressor.Compress(
                    System.Text.Encoding.UTF8.GetBytes(
                        $"""
                        <html xmlns="http://www.w3.org/1999/xhtml" xmlns:ix="http://www.xbrl.org/2013/inlineXBRL"
                            xmlns:dei="http://xbrl.sec.gov/dei/2025"><body>
                        <ix:nonNumeric name="dei:Security12bTitle" contextRef="C">{title}</ix:nonNumeric>
                        <ix:nonNumeric name="dei:TradingSymbol" contextRef="C">{symbol}</ix:nonNumeric>
                        </body></html>
                        """
                    )
                )
            );
        await new XbrlFactExtractionService(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), DbContext),
                (typeof(FinancialConceptRepository), new FinancialConceptRepository(DbContext)),
                (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
                (
                    typeof(EquityIssuerTickerEvidenceRepository),
                    new EquityIssuerTickerEvidenceRepository(DbContext)
                ),
                (
                    typeof(IssuerSecurityRegistrationRepository),
                    new IssuerSecurityRegistrationRepository(DbContext)
                )
            ),
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            NullLogger<XbrlFactExtractionService>()
        ).Extract(filing, CancellationToken.None);
    }

    private FinancialFact AddCoverCount(EquiblesFinancialDbContext write)
    {
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        var fact = new FinancialFact
        {
            FinancialConceptId = cover.Id,
            EquityIssuerId = _nvda.Id,
            Unit = "shares",
            Value = SharesOutstanding,
            PeriodStart = Q2,
            PeriodEnd = Q2,
            FiledDate = Q2.AddDays(20),
            Form = DocumentType.TenQ,
            AccessionNumber = "shares-cover",
        };
        write.AddRange(cover, fact);
        return fact;
    }

    [Fact]
    public async Task SharesMemoSkipsTheRealProviderWorkAndRecomputesAfterACoverPageCorrection()
    {
        await using var write = Fixture.CreateDbContext();
        var fact = AddCoverCount(write);
        await write.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        async Task<(StockOwnershipRead Answer, int FactCommands)> Read()
        {
            var statements = new StatementCapture();
            await using var context = Fixture.CreateDbContext(options =>
                options.AddInterceptors(statements)
            );
            var provider = new SharesOutstandingProvider(
                new FinancialFactRepository(context),
                new FinancialConceptRepository(context),
                new StockSplitRepository(context)
            );
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var answer = await Reader(
                    context: context,
                    today: today,
                    cache: cache,
                    shareProvider: provider
                )
                .Read(_nvda, "NVDA");
            return (
                answer,
                statements.Texts.Count(sql =>
                    sql.Contains("\"FinancialFact\"", StringComparison.Ordinal)
                )
            );
        }

        // The version reads the share counts and the figures that can correct a cover page.
        const int versionReads = 2;
        var first = await Read();
        first.Answer.Summary.SharesOutstanding.Should().Be(SharesOutstanding);
        first.FactCommands.Should().BeGreaterThan(versionReads);
        var repeat = await Read();
        repeat.Answer.Complete.Should().BeFalse();
        repeat.Answer.Summary.SharesOutstanding.Should().Be(SharesOutstanding);
        repeat.FactCommands.Should().Be(versionReads);

        fact.Value = 20_000_000;
        await write.SaveChangesAsync();
        var corrected = await Read();
        corrected.Answer.Summary.SharesOutstanding.Should().Be(20_000_000);
        corrected.FactCommands.Should().BeGreaterThan(versionReads);
        var after = await Read();
        after.Answer.Complete.Should().BeFalse();
        after.Answer.Summary.SharesOutstanding.Should().Be(20_000_000);
        after.FactCommands.Should().Be(versionReads);
        _output.WriteLine(
            $"Financial-fact statements cold/repeat/corrected/repeat: {first.FactCommands}/{repeat.FactCommands}/{corrected.FactCommands}/{after.FactCommands}"
        );
    }

    [Fact]
    public async Task QuarterBookWorkerBoundsProbesAndMakesProgressDuringLargeIssuerWrites()
    {
        await using var write = Fixture.CreateDbContext();
        int[] counts = [18_000, 7_600, 6_800, 4_800, 128, 128, 128, 128, 128, 128];
        var issuers = counts
            .Select(
                (_, index) =>
                    Equibles.TestSupport.EquityIssuerSeed.Create(
                        Ticker: "BOOK" + index,
                        Name: "Book " + index
                    )
            )
            .ToArray();
        var ids = issuers.Select(stock => stock.Id).ToArray();
        write.AddRange(issuers);
        write.Add(new AumQuarterlySnapshot { ReportDate = Q2, StockCount = issuers.Length });
        write.AddRange(
            issuers.Select(
                (stock, index) =>
                    new StockQuarterlyActivity
                    {
                        EquityIssuerId = stock.Id,
                        ReportDate = Q2,
                        CurrentFilerCount = counts[index],
                    }
            )
        );
        await write.SaveChangesAsync();
        // A large trust can have several listed series from the same filer. Keep the fixture's
        // normal per-filer/series key. The synthetic rows have no previous observations to
        // reconcile, so skip that replay guard for the seed only. Keep the position journal on.
        await using (var seedTransaction = await write.Database.BeginTransactionAsync())
        {
            await write.Database.ExecuteSqlRawAsync(
                """
                ALTER TABLE "InstitutionalHolding" DISABLE TRIGGER equity_holding_observation_identity;
                INSERT INTO "InstitutionalHolder" ("Id", "Cik", "Name", "ConfidentialTreatmentRequested", "CreationTime")
                SELECT md5('quarter-book-filer:' || n)::uuid, (2500000000 + n)::text,
                    'Replay ' || n, false, now()
                FROM generate_series(1, 8000) n;

                WITH records AS MATERIALIZED (
                    SELECT jsonb_populate_record(NULL::"InstitutionalHolding", to_jsonb(seed) ||
                        jsonb_build_object('Id', gen_random_uuid(), 'EquityIssuerId', stock.issuer,
                            'InstitutionalHolderId', md5('quarter-book-filer:' || (1 + ((line.n - 1) % 8000)))::uuid,
                            'ListedTicker', CASE WHEN line.n > 8000 THEN 'SERIES-' || ((line.n - 1) / 8000) END,
                            'Cusip', lpad(line.n::text, 9, '0'), 'AccessionNumber', 'wave-' || line.n)) AS holding
                    FROM unnest({0}::uuid[], {1}::int[]) AS stock(issuer, size)
                    CROSS JOIN LATERAL generate_series(1, stock.size) AS line(n)
                    CROSS JOIN (
                        SELECT * FROM "InstitutionalHolding"
                        WHERE "EquityIssuerId" = {2} AND "FilingType" = 0 AND "ReportDate" = {3} LIMIT 1
                    ) seed
                )
                INSERT INTO "InstitutionalHolding" SELECT (holding).* FROM records;
                ALTER TABLE "InstitutionalHolding" ENABLE TRIGGER equity_holding_observation_identity;
                """,
                ids,
                counts,
                _nvda.Id,
                Q2
            );
            await seedTransaction.CommitAsync();
        }
        await write.Database.ExecuteSqlRawAsync("""ANALYZE "InstitutionalHolding" """);
        var books = new Stock13FQuarterSummaryRepository(write);
        var observations = new List<string>();
        async Task<Stock13FQuarterSummaryBatch> Batch(string phase)
        {
            var started = Stopwatch.GetTimestamp();
            var result = await books.RefreshBatch(4, CancellationToken.None);
            observations.Add(
                $"{phase} {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms: "
                    + $"{result.BooksProbed} probes, {result.PositionLines} lines, {result.Published} published, {result.Oversized} oversized, {result.Retired} retired"
            );
            result.BooksProbed.Should().BeLessThanOrEqualTo(4);
            result.PositionLines.Should().BeLessThanOrEqualTo(64_004);
            return result;
        }

        // A second worker gives up before reading positions while the first holds the lease.
        await using (var other = Fixture.CreateDbContext())
        await using (var transaction = await other.Database.BeginTransactionAsync())
        {
            await other.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(1734918431, 20261210)"
            );
            (await Batch("busy lock")).PositionLines.Should().Be(0);
        }

        var initial = await Batch("initial");
        initial.Oversized.Should().Be(1);
        initial.Published.Should().Be(3);
        initial.PositionLines.Should().Be(16_001 + 7_600 + 6_800 + 4_800);
        (await books.ReadCurrent(ids[0], [Q2], CancellationToken.None)).Should().BeEmpty();

        var large = ids[..4];
        async Task InvalidateLarge()
        {
            await write
                .Set<InstitutionalHolding>()
                .Where(h => large.Contains(h.EquityIssuerId) && h.Cusip == "000000001")
                .ExecuteUpdateAsync(setters =>
                    setters.SetProperty(h => h.Shares, h => h.Shares + 1)
                );
        }

        await InvalidateLarge();
        var second = await Batch("burst 1");
        second.Published.Should().Be(4);
        second.PositionLines.Should().Be(512);
        await InvalidateLarge();
        var third = await Batch("burst 2");
        third.Published.Should().Be(2);
        third.PositionLines.Should().Be(256);
        (await Batch("idle")).PositionLines.Should().Be(0);
        (
            await write
                .Set<Stock13FQuarterSummary>()
                .CountAsync(s => ids.Contains(s.EquityIssuerId) && !s.IsOversized)
        )
            .Should()
            .Be(9);
        _output.WriteLine(string.Join(Environment.NewLine, observations));
    }

    private static async Task PublishBooks(
        EquiblesFinancialDbContext db,
        Guid issuerId,
        params DateOnly[] dates
    )
    {
        foreach (var date in dates)
        {
            db.Add(new AumQuarterlySnapshot { ReportDate = date, StockCount = 1 });
            db.Add(
                new StockQuarterlyActivity
                {
                    EquityIssuerId = issuerId,
                    ReportDate = date,
                    CurrentFilerCount = 3,
                }
            );
        }
        await db.SaveChangesAsync();
        await new Stock13FQuarterSummaryRepository(db).RefreshBatch(4, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuarterBooksMatchLiveRowsAndRejectAnEditedSlice(bool openQuarter)
    {
        await using var write = Fixture.CreateDbContext();
        var beforeQ1 = new DateOnly(2025, 12, 31);
        var carried = await write
            .Set<InstitutionalHolder>()
            .SingleAsync(holder => holder.Cik == "2012383");
        var alreadyFiled = await write
            .Set<InstitutionalHolder>()
            .SingleAsync(holder => holder.Cik == "35368");
        InstitutionalHolding Shares(Guid holderId) =>
            new()
            {
                EquityIssuerId = _nvda.Id,
                InstitutionalHolderId = holderId,
                ReportDate = Q1,
                FilingDate = Q1.AddDays(40),
                AccessionNumber = "prior-stock",
                FilingType = FilingType.Form13F,
                ShareType = ShareType.Shares,
                Value = 100_000,
                Shares = 1_000,
            };
        write.AddRange(
            Shares(carried.Id),
            Shares(alreadyFiled.Id),
            new InstitutionalHolding
            {
                EquityIssuerId = _other.Id,
                InstitutionalHolderId = alreadyFiled.Id,
                ReportDate = Q2,
                FilingDate = Q2.AddDays(10),
                AccessionNumber = "current-option",
                FilingType = FilingType.Form13F,
                ShareType = ShareType.Shares,
                OptionType = OptionType.Call,
                Shares = 1_000,
            },
            new AumQuarterlySnapshot { ReportDate = beforeQ1, StockCount = 1 },
            new AumQuarterlySnapshot { ReportDate = Q1, StockCount = 1 },
            new AumQuarterlySnapshot { ReportDate = Q2, StockCount = 1 },
            new StockQuarterlyActivity { EquityIssuerId = _nvda.Id, ReportDate = beforeQ1 },
            new StockQuarterlyActivity
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = Q1,
                CurrentFilerCount = 3,
            },
            new StockQuarterlyActivity
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = Q2,
                CurrentFilerCount = 3,
            }
        );
        await write.SaveChangesAsync();
        var snapshots = new Stock13FQuarterSummaryRepository(write);
        (await snapshots.RefreshBatch(4, CancellationToken.None)).Published.Should().Be(3);
        (await snapshots.RefreshBatch(4, CancellationToken.None)).Published.Should().Be(0);

        var today = openQuarter ? Q2.AddDays(15) : Today;
        var source = await Reader(today: today, withQuarterBooks: false)
            .Read(_nvda, "NVDA", complete: true);
        var summary = await Reader(today: today, withQuarterBooks: true)
            .Read(_nvda, "NVDA", complete: true);
        summary.Anchor.IsCombined.Should().Be(openQuarter);
        if (openQuarter)
            summary
                .Rows.Where(row => row.Carried)
                .Should()
                .ContainSingle()
                .Which.InstitutionalHolderId.Should()
                .Be(carried.Id);
        summary.Should().BeEquivalentTo(source, options => options.WithStrictOrdering());

        // The existing snapshot still sees its original book. A new snapshot rejects only the
        // edited issuer and quarter, preserving the live path until the next bounded refresh.
        await new HolderListChangeRepository(DbContext).ReadInOneSnapshot(
            async (_, token) =>
            {
                var bookReader = new Stock13FQuarterSummaryRepository(DbContext);
                (await bookReader.ReadCurrent(_nvda.Id, [Q1, Q2], token)).Should().HaveCount(2);
                await write
                    .Set<InstitutionalHolding>()
                    .Where(row =>
                        row.EquityIssuerId == _nvda.Id
                        && row.FilingType == FilingType.Form13F
                        && row.ReportDate == Q2
                    )
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(row => row.ValuePending, true),
                        token
                    );
                (await bookReader.ReadCurrent(_nvda.Id, [Q1, Q2], token)).Should().HaveCount(2);
                return true;
            }
        );
        (await snapshots.ReadCurrent(_nvda.Id, [Q1, Q2], CancellationToken.None))
            .Should()
            .ContainSingle()
            .Which.ReportDate.Should()
            .Be(Q1);
        var fresh = await Reader(today: today, withQuarterBooks: false)
            .Read(_nvda, "NVDA", complete: true);
        var fallback = await Reader(today: today, withQuarterBooks: true)
            .Read(_nvda, "NVDA", complete: true);
        fallback.Should().BeEquivalentTo(fresh, options => options.WithStrictOrdering());
        (await snapshots.RefreshBatch(4, CancellationToken.None)).Published.Should().Be(0);
        await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(s => s.AttemptedAt, DateTime.UtcNow.AddMinutes(-3))
            );
        (await snapshots.RefreshBatch(4, CancellationToken.None)).Published.Should().Be(1);
        var rebuilt = await Reader(today: today, withQuarterBooks: true)
            .Read(_nvda, "NVDA", complete: true);
        rebuilt.Should().BeEquivalentTo(fresh, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task RefreshBatch_BookWithNoJournalRow_PublishesAtZeroAndStaysIdle()
    {
        await using var write = Fixture.CreateDbContext();
        var emptyIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "EMPTY",
            Name: "Empty Quarter Issuer"
        );
        write.Add(emptyIssuer);
        write.Add(new AumQuarterlySnapshot { ReportDate = Q2, StockCount = 1 });
        write.Add(
            new StockQuarterlyActivity
            {
                EquityIssuerId = emptyIssuer.Id,
                ReportDate = Q2,
                CurrentFilerCount = 0,
            }
        );
        await write.SaveChangesAsync();

        var key = HolderListChangeKeys.PositionsAt(emptyIssuer.Id, Q2);
        (await write.Set<HolderListChange>().CountAsync(c => c.Key == key)).Should().Be(0);

        var books = new Stock13FQuarterSummaryRepository(write);
        var first = await books.RefreshBatch(4, CancellationToken.None);
        first.Supported.Should().BeTrue();
        first.BooksProbed.Should().Be(1);
        first.Published.Should().Be(1);
        first.Oversized.Should().Be(0);
        first.Retired.Should().Be(0);
        first.PositionLines.Should().Be(0);

        var saved = await write
            .Set<Stock13FQuarterSummary>()
            .AsNoTracking()
            .SingleAsync(s => s.EquityIssuerId == emptyIssuer.Id && s.ReportDate == Q2);
        var expectedTruncateRevision = await write
            .Set<HolderListChange>()
            .Where(c => c.Key == HolderListChangeKeys.Positions)
            .SumAsync(c => c.Weight);
        saved.PositionRevision.Should().Be(0);
        saved.TruncateRevision.Should().Be(expectedTruncateRevision);
        saved.Holders.Should().BeEmpty();

        (await books.ReadCurrent(emptyIssuer.Id, [Q2], CancellationToken.None))
            .Should()
            .ContainSingle();

        // Advance past the retry cooldown so the idle check exercises revision matching, not cooldown.
        await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == emptyIssuer.Id && s.ReportDate == Q2)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(s => s.AttemptedAt, DateTime.UtcNow.AddMinutes(-5))
            );
        var idle = await books.RefreshBatch(4, CancellationToken.None);
        idle.BooksProbed.Should().Be(0);
        idle.Published.Should().Be(0);
        idle.PositionLines.Should().Be(0);
    }

    [Fact]
    public async Task RefreshBatch_MultipleJournalRowsAndCompaction_SumIdenticallyAndRefreshOnChange()
    {
        await using var write = Fixture.CreateDbContext();
        write.Add(new AumQuarterlySnapshot { ReportDate = Q2, StockCount = 1 });
        write.Add(
            new StockQuarterlyActivity
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = Q2,
                CurrentFilerCount = 3,
            }
        );
        var key = HolderListChangeKeys.PositionsAt(_nvda.Id, Q2);
        write.AddRange(
            new HolderListChange { Key = key, Weight = 2 },
            new HolderListChange { Key = key, Weight = 3 }
        );
        await write.SaveChangesAsync();

        var journal = write.Set<HolderListChange>().Where(c => c.Key == key);
        (await journal.CountAsync()).Should().BeGreaterThan(1);
        var expectedRevision = await journal.SumAsync(c => c.Weight);

        var books = new Stock13FQuarterSummaryRepository(write);
        var initial = await books.RefreshBatch(4, CancellationToken.None);
        initial.Published.Should().Be(1);
        var saved = await write
            .Set<Stock13FQuarterSummary>()
            .AsNoTracking()
            .SingleAsync(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2);
        saved.PositionRevision.Should().Be(expectedRevision);
        saved.Holders.Should().HaveCount(3);

        await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(s => s.AttemptedAt, DateTime.UtcNow.AddMinutes(-5))
            );
        (await books.RefreshBatch(4, CancellationToken.None)).BooksProbed.Should().Be(0);

        await new HolderListChangeRepository(write).Compact();
        (await journal.CountAsync()).Should().Be(1);
        (await journal.SumAsync(c => c.Weight)).Should().Be(expectedRevision);
        (await books.RefreshBatch(4, CancellationToken.None)).BooksProbed.Should().Be(0);

        var fmr = await write.Set<InstitutionalHolder>().SingleAsync(h => h.Cik == "315066");
        await write
            .Set<InstitutionalHolding>()
            .Where(h =>
                h.EquityIssuerId == _nvda.Id
                && h.InstitutionalHolderId == fmr.Id
                && h.ReportDate == Q2
                && h.FilingType == FilingType.Form13F
            )
            .ExecuteUpdateAsync(setters => setters.SetProperty(h => h.Shares, 1_250_000L));
        var afterUpdate = await books.RefreshBatch(4, CancellationToken.None);
        afterUpdate.Published.Should().Be(1);
        var updatedSummary = await write
            .Set<Stock13FQuarterSummary>()
            .AsNoTracking()
            .SingleAsync(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2);
        updatedSummary.PositionRevision.Should().BeGreaterThan(expectedRevision);
        updatedSummary.Shares.Should().Contain(1_250_000L);

        await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(s => s.AttemptedAt, DateTime.UtcNow.AddMinutes(-5))
            );
        var russell = await write.Set<InstitutionalHolder>().SingleAsync(h => h.Cik == "1692234");
        await write
            .Set<InstitutionalHolding>()
            .Where(h =>
                h.EquityIssuerId == _nvda.Id
                && h.InstitutionalHolderId == russell.Id
                && h.ReportDate == Q2
                && h.FilingType == FilingType.Form13F
            )
            .ExecuteDeleteAsync();
        var afterDelete = await books.RefreshBatch(4, CancellationToken.None);
        afterDelete.Published.Should().Be(1);
        var deletedSummary = await write
            .Set<Stock13FQuarterSummary>()
            .AsNoTracking()
            .SingleAsync(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2);
        deletedSummary.PositionRevision.Should().BeGreaterThan(updatedSummary.PositionRevision);
        deletedSummary.Holders.Should().HaveCount(2);
    }

    [Fact]
    public async Task RefreshBatch_ListingLabelKeys_DoNotMoveIssuerQuarterBook()
    {
        await using var write = Fixture.CreateDbContext();
        await PublishBooks(write, _nvda.Id, Q2);
        var initialRevision = await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2)
            .Select(s => s.PositionRevision)
            .SingleAsync();

        await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(s => s.AttemptedAt, DateTime.UtcNow.AddMinutes(-5))
            );

        // Include a listing-label key whose suffix is the quarter date itself so it passes the
        // rev CTE's right("Key", 10) prefilter and proves the exact full-key join isolates it.
        var dateText = Q2.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        write.AddRange(
            new HolderListChange
            {
                Key = HolderListChangeKeys.ListingPositionsAt(_nvda.Id, Q2, "NVDA"),
                Weight = 5,
            },
            new HolderListChange
            {
                Key = HolderListChangeKeys.ListingPositionsAt(_nvda.Id, Q2, ""),
                Weight = 5,
            },
            new HolderListChange
            {
                Key = HolderListChangeKeys.ListingPositionsAt(_nvda.Id, Q2, dateText),
                Weight = 7,
            },
            new HolderListChange
            {
                Key = HolderListChangeKeys.PositionsAt(_other.Id, Q2),
                Weight = 11,
            }
        );
        await write.SaveChangesAsync();

        var books = new Stock13FQuarterSummaryRepository(write);
        var batch = await books.RefreshBatch(4, CancellationToken.None);
        batch.BooksProbed.Should().Be(0);
        batch.Published.Should().Be(0);

        var currentRevision = await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q2)
            .Select(s => s.PositionRevision)
            .SingleAsync();
        currentRevision.Should().Be(initialRevision);
        (await books.ReadCurrent(_nvda.Id, [Q2], CancellationToken.None)).Should().ContainSingle();
    }

    [Fact]
    public async Task RefreshBatch_LockContentionAndUnsupportedTrigger_ReturnEmptyBatch()
    {
        await using var write = Fixture.CreateDbContext();
        var oldQuarter = new DateOnly(2025, 3, 31);
        var q3Prev = new DateOnly(2025, 9, 30);
        var q4Prev = new DateOnly(2025, 12, 31);
        write.AddRange(
            new AumQuarterlySnapshot { ReportDate = q3Prev, StockCount = 1 },
            new AumQuarterlySnapshot { ReportDate = q4Prev, StockCount = 1 },
            new AumQuarterlySnapshot { ReportDate = Q1, StockCount = 1 },
            new AumQuarterlySnapshot { ReportDate = Q2, StockCount = 1 },
            new StockQuarterlyActivity
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = Q2,
                CurrentFilerCount = 3,
            },
            new Stock13FQuarterSummary
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = oldQuarter,
                Holders = [],
                ListedTickers = [],
                Shares = [],
                Values = [],
                Unvalued = [],
                FilingDates = [],
                Accessions = [],
            }
        );
        await write.SaveChangesAsync();

        var books = new Stock13FQuarterSummaryRepository(write);
        await using (var holder = Fixture.CreateDbContext())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(1734918431, 20261210)"
            );
            var blocked = await books.RefreshBatch(4, CancellationToken.None);
            blocked.Supported.Should().BeTrue();
            blocked.BooksProbed.Should().Be(0);
            blocked.Published.Should().Be(0);
            blocked.Oversized.Should().Be(0);
            blocked.Retired.Should().Be(0);
            blocked.PositionLines.Should().Be(0);
        }

        (
            await write
                .Set<Stock13FQuarterSummary>()
                .AnyAsync(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == oldQuarter)
        )
            .Should()
            .BeTrue();

        try
        {
            await write.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "InstitutionalHolding" DISABLE TRIGGER "HolderListChange_InstitutionalHoldingUpdate" """
            );
            var unsupported = await books.RefreshBatch(4, CancellationToken.None);
            unsupported.Supported.Should().BeFalse();
            unsupported.BooksProbed.Should().Be(0);
            unsupported.Published.Should().Be(0);
            unsupported.Retired.Should().Be(0);
            unsupported.PositionLines.Should().Be(0);
        }
        finally
        {
            await write.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "InstitutionalHolding" ENABLE ALWAYS TRIGGER "HolderListChange_InstitutionalHoldingUpdate" """
            );
        }
    }

    [Fact]
    public async Task RefreshBatch_FewerThanFourQuartersOversizedRetryTruncateAndPruning_PreserveInvariants()
    {
        await using var write = Fixture.CreateDbContext();
        var oldQuarter = new DateOnly(2025, 6, 30);
        var q3Prev = new DateOnly(2025, 9, 30);
        var q4Prev = new DateOnly(2025, 12, 31);
        write.AddRange(
            new AumQuarterlySnapshot { ReportDate = Q1, StockCount = 1 },
            new AumQuarterlySnapshot { ReportDate = Q2, StockCount = 1 },
            new StockQuarterlyActivity
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = Q1,
                CurrentFilerCount = 1,
            },
            new StockQuarterlyActivity
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = Q2,
                CurrentFilerCount = 3,
            },
            new Stock13FQuarterSummary
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = oldQuarter,
                Holders = [],
                ListedTickers = [],
                Shares = [],
                Values = [],
                Unvalued = [],
                FilingDates = [],
                Accessions = [],
            }
        );
        await write.SaveChangesAsync();

        var books = new Stock13FQuarterSummaryRepository(write);

        // Fewer than 4 AumQuarterlySnapshot quarters publishes recent quarters without pruning older rows.
        var fewerQuarters = await books.RefreshBatch(4, CancellationToken.None);
        fewerQuarters.Published.Should().Be(2);
        fewerQuarters.Retired.Should().Be(0);
        (
            await write
                .Set<Stock13FQuarterSummary>()
                .AnyAsync(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == oldQuarter)
        )
            .Should()
            .BeTrue();

        // Once 4 recent quarters exist, quarters older than min(recent) are retired.
        write.AddRange(
            new AumQuarterlySnapshot { ReportDate = q3Prev, StockCount = 1 },
            new AumQuarterlySnapshot { ReportDate = q4Prev, StockCount = 1 }
        );
        await write.SaveChangesAsync();
        var pruned = await books.RefreshBatch(4, CancellationToken.None);
        pruned.Published.Should().Be(0);
        pruned.Retired.Should().Be(1);
        (
            await write
                .Set<Stock13FQuarterSummary>()
                .AnyAsync(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == oldQuarter)
        )
            .Should()
            .BeFalse();

        // A global holdings truncate bump invalidates every recent quarter book.
        var truncateBefore = await write
            .Set<HolderListChange>()
            .Where(c => c.Key == HolderListChangeKeys.Positions)
            .SumAsync(c => c.Weight);
        await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(s => s.AttemptedAt, DateTime.UtcNow.AddMinutes(-5))
            );
        write.Add(new HolderListChange { Key = HolderListChangeKeys.Positions, Weight = 1 });
        await write.SaveChangesAsync();
        var afterTruncate = await books.RefreshBatch(4, CancellationToken.None);
        afterTruncate.Published.Should().Be(2);
        (
            await write
                .Set<Stock13FQuarterSummary>()
                .Where(s => s.EquityIssuerId == _nvda.Id)
                .Select(s => s.TruncateRevision)
                .ToListAsync()
        )
            .Should()
            .OnlyContain(rev => rev == truncateBefore + 1);

        // An oversized book honors the 1800s retry window rather than the 120s normal cooldown.
        await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q1)
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(s => s.IsOversized, true)
                    .SetProperty(s => s.PositionRevision, s => s.PositionRevision - 1)
                    .SetProperty(s => s.AttemptedAt, DateTime.UtcNow.AddMinutes(-5))
            );
        var withinOversizeWindow = await books.RefreshBatch(4, CancellationToken.None);
        withinOversizeWindow.BooksProbed.Should().Be(0);
        withinOversizeWindow.Published.Should().Be(0);

        await write
            .Set<Stock13FQuarterSummary>()
            .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q1)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(s => s.AttemptedAt, DateTime.UtcNow.AddMinutes(-31))
            );
        var pastOversizeWindow = await books.RefreshBatch(4, CancellationToken.None);
        pastOversizeWindow.BooksProbed.Should().Be(1);
        pastOversizeWindow.Published.Should().Be(1);
        (
            await write
                .Set<Stock13FQuarterSummary>()
                .Where(s => s.EquityIssuerId == _nvda.Id && s.ReportDate == Q1)
                .Select(s => s.IsOversized)
                .SingleAsync()
        )
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task TrackedLaneReusesRowsUntilAWriteOrMissingTrigger()
    {
        await using var write = Fixture.CreateDbContext();
        await write.Database.ExecuteSqlRawAsync(
            """
            CREATE TRIGGER "OwnershipLaneChange_Test"
                AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "StockQuarterlyActivity"
                FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('test_ownership_lane')
            """
        );
        try
        {
            using var cache = new MemoryCache(new MemoryCacheOptions());
            using var storage = new MemoryCache(new MemoryCacheOptions { SizeLimit = 32 });
            using var rowMemo = new HolderSourceRowsMemo(storage);
            var statements = new StatementCapture();
            await using var read = Fixture.CreateDbContext(options =>
                options.AddInterceptors(statements)
            );
            var lane = new TrackedLane();
            var reader = Reader(cache: cache, lanes: [lane], context: read, rowMemo: rowMemo);
            System.Linq.Expressions.Expression<Func<string, bool>> loadsFundRows = sql =>
                sql.Contains("FROM \"NportHolding\"", StringComparison.Ordinal);

            await reader.Read(_nvda, "NVDA", complete: false);
            statements.Texts.Should().Contain(loadsFundRows);
            statements.Texts.Clear();
            await reader.Read(_nvda, "NVDA", complete: false);
            statements.Texts.Should().NotContain(loadsFundRows);
            lane.Reads.Should().Be(1);

            // N-PORT and the tracked source share the same limited row store across listings.
            await reader.Read(_other, "OTHR", complete: false);
            storage.Count.Should().BeInRange(3, 4);
            storage.Compact(1);
            statements.Texts.Clear();
            var fromSource = await reader.Read(_nvda, "NVDA", complete: false);
            fromSource.Complete.Should().BeFalse();
            // The fund lane's version outlives its evicted rows, so a cached repeat reads no fund
            // lines; the tracked lane hashes its rows, so it reads its source again.
            statements.Texts.Should().NotContain(loadsFundRows);
            lane.Reads.Should().Be(3);
            await reader.Read(_nvda, "NVDA", complete: false);
            lane.Reads.Should().Be(3);

            await write.Set<StockQuarterlyActivity>().ExecuteDeleteAsync();
            await reader.Read(_nvda, "NVDA", complete: false);
            lane.Reads.Should().Be(4);

            await write.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "StockQuarterlyActivity" DISABLE TRIGGER "OwnershipLaneChange_Test" """
            );
            await reader.Read(_nvda, "NVDA", complete: false);
            lane.Reads.Should().Be(5);
        }
        finally
        {
            await write.Database.ExecuteSqlRawAsync(
                """DROP TRIGGER "OwnershipLaneChange_Test" ON "StockQuarterlyActivity" """
            );
        }
    }

    private sealed class TrackedLane : IChangeTrackedHolderSourceContributor
    {
        public string ChangeKey => "test_ownership_lane";
        public IReadOnlyList<string> ChangeTriggers { get; } = ["OwnershipLaneChange_Test"];
        public int Reads { get; private set; }

        public Task<IReadOnlyList<StockHolderRow>> Read(
            StockOwnershipScope scope,
            CancellationToken cancellationToken = default
        )
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<StockHolderRow>>([]);
        }
    }

    [Fact]
    public async Task Read_NestsByConfirmedRollupsAndSumsEachHolderOnce()
    {
        var read = await Reader().Read(_nvda, "NVDA", complete: true);
        var rows = read.Rows.ToDictionary(row => (row.Source, row.Name));

        // The link refresh reads Russell's listing of BlackRock's 028 as unconfirmed, and 777's
        // Q3 notice as reporting through FMR.
        (await RollupOf("2012383"))
            ?.ReportingParentCik.Should()
            .BeNull();
        (await RollupOf("777")).ReportingParentCik.Should().Be("315066");

        var fmr = rows[(StockHolderSource.Form13F, "FMR LLC")];
        var fmrCo = rows[(StockHolderSource.Schedule13G, "Fidelity Management & Research Co")];
        var fund = rows[(StockHolderSource.Fund, "Fidelity Contrafund")];
        var blackRock = rows[(StockHolderSource.Schedule13G, "BlackRock, Inc.")];
        var spunOut = rows[(StockHolderSource.Schedule13G, "Spun Out Advisers")];
        var russell = rows[(StockHolderSource.Form13F, "Russell Investments")];

        fmrCo.ParentRowKey.Should().Be(fmr.RowKey);
        fund.ParentRowKey.Should().Be(fmr.RowKey);
        fmr.Children.Should().BeEquivalentTo([fmrCo, fund]);
        blackRock.ParentRowKey.Should().BeNull("Russell's 13F lists BlackRock's 028, unconfirmed");
        russell.Children.Should().BeEmpty();
        // 777 filed its own Q2 13F, so FMR's Q2 report does not hold it whatever its Q3 notice says.
        spunOut.ParentRowKey.Should().BeNull();
        spunOut.Covering13FCik.Should().BeNull();

        read.Summary.SharesOutstanding.Should().Be(SharesOutstanding);
        read.Summary.Institutional.Shares.Should().Be(1_350_000);
        read.Summary.Institutional.Holders.Should().Be(3);
        read.Summary.Insiders.Shares.Should().Be(800_000);
        read.Summary.Insiders.Holders.Should().Be(1);
        read.Summary.Schedule13DGOnly.Shares.Should().Be(1_100_000);
        read.Summary.Schedule13DGOnly.Holders.Should().Be(3);
        read.Summary.Remaining.Shares.Should().Be(6_750_000);
        read.Summary.Remaining.PercentOutstanding.Should().Be(67.5m);
        read.Summary.Funds.Shares.Should().Be(70_000);
        fmrCo.Has(StockHolderRowFlags.NotSummed).Should().BeTrue();
        rows[(StockHolderSource.Insider, "Family Office Founder")]
            .Has(StockHolderRowFlags.NotSummed)
            .Should()
            .BeTrue("the insider files the 13F the institutional line already counts");

        // 777 is its own holder for Q2, but its ultimate parent is still FMR, so its counted
        // block joins FMR's group; FMR Co's contained 13G never counts twice.
        read.UltimateGroups.Sum(group => group.Shares).Should().Be(3_250_000);
        var fmrGroup = read.UltimateGroups.Single(group => group.UltimateCik == "315066");
        fmrGroup.Members.Should().BeEquivalentTo([fmr, spunOut]);
        fmrGroup.Shares.Should().Be(1_500_000);
    }

    // Two funds that file without a series id stay two holders, not one shared empty series.
    [Fact]
    public async Task Read_TwoFundsWithoutASeriesId_StaySeparateHolders()
    {
        IdlessFund("31001", "Alpha Income Fund", 4_000m);
        IdlessFund("31002", "Beta Growth Fund", 6_000m);
        await DbContext.SaveChangesAsync();

        var read = await Reader().Read(_nvda, "NVDA", complete: true);

        var funds = read
            .Rows.Where(row =>
                row.Source == StockHolderSource.Fund
                && row.Name is "Alpha Income Fund" or "Beta Growth Fund"
            )
            .ToList();
        funds.Select(row => row.Shares).Should().BeEquivalentTo(new long?[] { 4_000, 6_000 });
        funds.Select(row => row.HolderKey).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Read_APredecessorsBlockNestsUnderTheSuccessorIts13FReportsMovedTo()
    {
        // Shaped on Vanguard Group: its NVIDIA 13G predates the split that moved its 13F reports
        // to new CIKs, so the successor's 13F already holds those shares.
        var predecessor = Holder("102909", "Vanguard Group Inc", null);
        var successor = Holder("2100119", "Vanguard Capital Management LLC", null);
        Form13F(_nvda, successor, Q2, 700_000);
        Schedule(
            _nvda,
            predecessor,
            FilingType.Schedule13G,
            new DateOnly(2023, 12, 29),
            900_000,
            "g-vg-1"
        );
        DbContext.Add(
            new HolderSuccession
            {
                PredecessorHolderId = predecessor.Id,
                SuccessorHolderId = successor.Id,
                PredecessorLastReportDate = new DateOnly(2025, 12, 31),
                SuccessorFirstReportDate = Q1,
                Basis = HolderSuccessionBasis.NoticeReportedBy,
                EvidenceAccession = "notice-vg",
            }
        );
        await DbContext.SaveChangesAsync();

        var read = await Reader().Read(_nvda, "NVDA", complete: true);
        var block = read.Rows.Single(row => row.Name == "Vanguard Group Inc");
        var filer = read.Rows.Single(row => row.Name == "Vanguard Capital Management LLC");

        block.ParentRowKey.Should().Be(filer.RowKey);
        block.Covering13FCik.Should().Be("2100119");
        block.Has(StockHolderRowFlags.NotSummed).Should().BeTrue();
        read.DefaultRows.Should().NotContain(block);
        read.Summary.Schedule13DGOnly.Shares.Should().Be(1_100_000);
        read.Summary.Schedule13DGOnly.Holders.Should().Be(3);
    }

    [Fact]
    public async Task ChangeNeverCrossesSources_EachRowComparesWithItsOwnLane()
    {
        var read = await Reader().Read(_nvda, "NVDA", complete: true);
        var rows = read.Rows.ToDictionary(row => (row.Source, row.Name));

        var fmr = rows[(StockHolderSource.Form13F, "FMR LLC")];
        fmr.ChangeShares.Should().Be(200_000);
        fmr.PriorAsOf.Should().Be(Q1);
        // FMR Co's 13G compares with its previous 13G, never with a 13F.
        var fmrCo = rows[(StockHolderSource.Schedule13G, "Fidelity Management & Research Co")];
        fmrCo.ChangeShares.Should().Be(100_000);
        fmrCo.PriorAsOf.Should().Be(new DateOnly(2025, 11, 1));
        var founder = rows[(StockHolderSource.Insider, "Jensen Founder")];
        founder.ChangeShares.Should().Be(-100_000);
        founder.Has(StockHolderRowFlags.IssuerWide).Should().BeTrue();
        var fund = rows[(StockHolderSource.Fund, "Fidelity Contrafund")];
        fund.ChangeShares.Should().Be(10_000);
        fund.PriorAsOf.Should().Be(new DateOnly(2026, 4, 30));
        // Russell filed no 13F the quarter before, so it is not compared.
        rows[(StockHolderSource.Form13F, "Russell Investments")].ChangeShares.Should().BeNull();
        // A 13D without an earlier one for the listing has no change.
        rows[(StockHolderSource.Schedule13D, "Activist Partners")].ChangeShares.Should().BeNull();
    }

    [Fact]
    public async Task Read_ACachedReadKeepsTheSummaryAndTheFirstDefaultRows()
    {
        var institutions = await DbContext
            .Set<InstitutionalHolder>()
            .Where(holder => holder.Cik == "315066" || holder.Cik == "35368")
            .ToListAsync();
        foreach (var institution in institutions)
            institution.Cik = institution.Cik.PadLeft(10, '0');
        await DbContext.SaveChangesAsync();

        var cache = new MemoryCache(new MemoryCacheOptions());
        var first = await Reader(cache).Read(_nvda, "NVDA");
        var second = await Reader(cache).Read(_nvda, "NVDA");

        first.Complete.Should().BeTrue();
        second.Complete.Should().BeFalse();
        second.Rows.Should().BeEmpty();
        second
            .DefaultRows.Select(row => row.RowKey)
            .Should()
            .Equal(first.DefaultRows.Select(row => row.RowKey));
        second.Summary.Should().BeSameAs(first.Summary);
        var fmr = second.DefaultRows.Single(row => row.Cik == "315066");
        fmr.StoredHolderCik.Should().Be("0000315066");
        fmr.Children.Single(row => row.Cik == "35368").StoredHolderCik.Should().Be("0000035368");
    }

    [Fact]
    public async Task Read_FundWritesRebuildOnlyWhenTheListingFundRowsChange()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var reader = Reader(cache);
        var first = await reader.Read(_nvda, "NVDA", cancellationToken: token);

        IdlessFund("31001", "Unrelated Income Fund", 4_000m, cusip: "037833100");
        await DbContext.SaveChangesAsync(token);
        var afterUnrelatedWrite = await reader.Read(_nvda, "NVDA", cancellationToken: token);
        afterUnrelatedWrite.Complete.Should().BeFalse();
        afterUnrelatedWrite.Summary.Should().BeSameAs(first.Summary);

        var prior = await DbContext
            .Set<NportHolding>()
            .SingleAsync(
                row =>
                    row.Cusip == NvdaCusip
                    && row.NportFiling.ReportPeriodDate == new DateOnly(2026, 4, 30),
                token
            );
        prior.Balance += 500m;
        await DbContext.SaveChangesAsync(token);
        var afterPriorWrite = await reader.Read(_nvda, "NVDA", cancellationToken: token);
        afterPriorWrite.Complete.Should().BeTrue();
        afterPriorWrite
            .Rows.Single(row => row.Source == StockHolderSource.Fund)
            .ChangeShares.Should()
            .Be(9_500);
    }

    [Fact]
    public async Task Read_OwnerUpdateInvalidatesAFirstFilingItCouldNotSee()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var owner = Owner("1900888", "New Director");
        await DbContext.SaveChangesAsync(token);
        await using var ownerWriter = Fixture.CreateDbContext();
        await using var update = await ownerWriter.Database.BeginTransactionAsync(token);
        await ownerWriter
            .Set<InsiderOwner>()
            .Where(row => row.Id == owner.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Name, "Renamed Director"), token);

        // The owner trigger has run, and the foreign key permits this filing to commit while
        // the name update is still open. The first read sees the filing with the old name.
        Form4(owner, Today.AddDays(-7), 12_500, "first-owner-filing");
        await DbContext.SaveChangesAsync(token);
        await using var readDb = Fixture.CreateDbContext();
        var reader = Reader(cache, context: readDb);
        var first = await reader.Read(_nvda, "NVDA", cancellationToken: token);
        first.Rows.Should().Contain(row => row.Name == "New Director");

        await update.CommitAsync(token);
        var second = await reader.Read(_nvda, "NVDA", cancellationToken: token);
        second.Complete.Should().BeTrue();
        second.Rows.Should().Contain(row => row.Name == "Renamed Director");
    }

    // A quarter waiting for its snapshot rebuild no longer turns the cache off: the 13F lane's
    // inputs key the read, so it is served from the cache until one of them changes.
    [Fact]
    public async Task Read_AQuarterAwaitingItsRebuildStillAnswersFromTheCache()
    {
        await using (var write = Fixture.CreateDbContext())
        {
            write.Add(new AumQuarterlySnapshot { ReportDate = Q2, DirtyAt = DateTime.UtcNow });
            await write.SaveChangesAsync();
        }
        var cache = new MemoryCache(new MemoryCacheOptions());

        var first = await Reader(cache).Read(_nvda, "NVDA");
        var second = await Reader(cache).Read(_nvda, "NVDA");

        first.Complete.Should().BeTrue();
        second.Complete.Should().BeFalse();
    }

    // A filer's restated position of the stock is a new key the moment it is written, rebuilt
    // snapshot or not.
    [Fact]
    public async Task Read_AChangedPositionReplacesTheCachedRead()
    {
        await using (var write = Fixture.CreateDbContext())
        {
            write.Add(new AumQuarterlySnapshot { ReportDate = Q2, DirtyAt = DateTime.UtcNow });
            await write.SaveChangesAsync();
        }
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Reader(cache).Read(_nvda, "NVDA");

        await using (var write = Fixture.CreateDbContext())
            await write
                .Set<InstitutionalHolding>()
                .Where(h =>
                    h.EquityIssuerId == _nvda.Id
                    && h.ReportDate == Q2
                    && h.AccessionNumber == "13f-315066-20260630"
                )
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(h => h.Shares, 1_300_000).SetProperty(h => h.Value, 130_000_000)
                );
        var read = await Reader(cache).Read(_nvda, "NVDA");

        read.Complete.Should().BeTrue();
        var fmr = read.Rows.Single(row =>
            row.Source == StockHolderSource.Form13F && row.Name == "FMR LLC"
        );
        fmr.Shares.Should().Be(1_300_000);
        fmr.ChangeShares.Should().Be(300_000);
    }

    // Russell held the stock in Q2 and filed nothing for Q1, so it is not compared. Its late Q1
    // 13F, of another stock only, makes its whole position new: the cached read must not survive
    // the filing although none of the stock's own rows changed.
    [Fact]
    public async Task Read_ALateFilingForTheComparedQuarterReplacesTheCachedRead()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var before = await Reader(cache).Read(_nvda, "NVDA");
        before.Rows.Single(row => row.Name == "Russell Investments").ChangeShares.Should().BeNull();

        await FileLateRussellQ1();
        var after = await Reader(cache).Read(_nvda, "NVDA");

        after.Complete.Should().BeTrue();
        var row = after.Rows.Single(row => row.Name == "Russell Investments");
        row.ChangeShares.Should().Be(50_000);
        row.PriorAsOf.Should().Be(Q1);
    }

    // A quarter waiting for its snapshot rebuild leaves the entry its whole lifetime: only a
    // committed change to an input replaces it, and the lifetime bounds memory, not staleness.
    [Fact]
    public async Task Read_AnEntryAnswersForItsWholeLifetimeWhileNoInputChanges()
    {
        await using (var write = Fixture.CreateDbContext())
        {
            write.Add(new AumQuarterlySnapshot { ReportDate = Q2, DirtyAt = DateTime.UtcNow });
            await write.SaveChangesAsync();
        }
        var clock = new CacheClock();
        var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        await Reader(cache).Read(_nvda, "NVDA");

        clock.Advance(TimeSpan.FromMinutes(29));
        var within = await Reader(cache).Read(_nvda, "NVDA");
        clock.Advance(TimeSpan.FromMinutes(2));
        var after = await Reader(cache).Read(_nvda, "NVDA");

        within.Complete.Should().BeFalse();
        after.Complete.Should().BeTrue();
    }

    public static TheoryData<string> ListInputs =>
        [
            "13D/G filing",
            "insider transaction",
            "insider owner",
            "fund report",
            "holder name",
            "holder profile",
            "holder succession",
            "holder metrics",
            "holder links",
            "split",
            "shares outstanding",
            "13D purpose",
            "withheld report",
            "zero restatement",
            "unversioned lane",
        ];

    // Every input of the list, each lane and the holder-level reads, replaces a cached read the
    // moment a write to it commits.
    [Theory]
    [MemberData(nameof(ListInputs))]
    public async Task Read_AWriteToAnyInputOfTheListReplacesTheCachedRead(string input)
    {
        var inputs = new MutableInputs();
        var cache = new MemoryCache(new MemoryCacheOptions());
        StockOwnershipReader Read() =>
            Reader(
                cache,
                purposeSource: inputs.Purposes,
                lanes: [inputs.Lane],
                sharesOutstanding: () => inputs.SharesOutstanding
            );
        (await Read().Read(_nvda, "NVDA")).Complete.Should().BeTrue();
        (await Read().Read(_nvda, "NVDA")).Complete.Should().BeFalse();

        await Write(input, _nvda, inputs);
        var read = await Read().Read(_nvda, "NVDA");

        read.Complete.Should().BeTrue(input);
    }

    public static TheoryData<string> StockInputs =>
        ["13F position", "13D/G filing", "insider transaction", "split"];

    // A stock-scoped input written for another stock leaves the cached read in place.
    [Theory]
    [MemberData(nameof(StockInputs))]
    public async Task Read_AWriteForAnotherStockKeepsTheCachedRead(string input)
    {
        var inputs = new MutableInputs();
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Reader(cache).Read(_nvda, "NVDA");

        await Write(input, _other, inputs);
        var read = await Reader(cache).Read(_nvda, "NVDA");

        read.Complete.Should().BeFalse(input);
    }

    // A succession stands only until its predecessor files a 13F for the successor's first
    // quarter, which can be older than every quarter the list hashes; that filing, with no row
    // for the stock, still replaces the cached read.
    [Fact]
    public async Task Read_APredecessorFilingItsSuccessorsFirstQuarterReplacesTheCachedRead()
    {
        var firstQuarter = Q1.AddMonths(-9);
        await using (var write = Fixture.CreateDbContext())
        {
            var fmr = await write.Set<InstitutionalHolder>().SingleAsync(h => h.Cik == "315066");
            var predecessor = new InstitutionalHolder
            {
                Cik = "4500",
                Name = "Old Fidelity Entity",
            };
            write.Add(predecessor);
            write.Add(
                new HolderSuccession
                {
                    PredecessorHolderId = predecessor.Id,
                    SuccessorHolderId = fmr.Id,
                    SuccessorFirstReportDate = firstQuarter,
                }
            );
            await write.SaveChangesAsync();
        }
        var cache = new MemoryCache(new MemoryCacheOptions());
        (await Reader(cache).Read(_nvda, "NVDA")).Complete.Should().BeTrue();
        (await Reader(cache).Read(_nvda, "NVDA")).Complete.Should().BeFalse();

        await using (var write = Fixture.CreateDbContext())
        {
            var predecessor = await write
                .Set<InstitutionalHolder>()
                .SingleAsync(h => h.Cik == "4500");
            write.Add(Rollup(predecessor, firstQuarter, "old-fid", 1));
            await write.SaveChangesAsync();
        }

        (await Reader(cache).Read(_nvda, "NVDA")).Complete.Should().BeTrue();
    }

    // In the open quarter's combined view a holder yet to file is carried at its previous
    // position. Its new 13F, without the stock, ends the position, although none of the stock's
    // own rows changed.
    [Fact]
    public async Task Read_ACarriedHolderFilingTheNewQuarterWithoutTheStockReplacesTheCachedRead()
    {
        var openQ2 = Q2.AddDays(20);
        Guid carriedId;
        await using (var write = Fixture.CreateDbContext())
        {
            var carried = new InstitutionalHolder { Cik = "4400", Name = "Carried Capital" };
            write.Add(carried);
            write.Add(Position(_nvda, carried, Q1, 40_000, "cc-q1"));
            write.Add(Rollup(carried, Q1, "cc-q1", 1));
            await write.SaveChangesAsync();
            carriedId = carried.Id;
        }
        var cache = new MemoryCache(new MemoryCacheOptions());
        var before = await Reader(cache, today: openQ2).Read(_nvda, "NVDA");
        before.Anchor.IsCombined.Should().BeTrue();
        before.Rows.Should().Contain(row => row.Name == "Carried Capital" && row.Carried);

        await using (var write = Fixture.CreateDbContext())
        {
            var carried = await write
                .Set<InstitutionalHolder>()
                .SingleAsync(h => h.Id == carriedId);
            write.Add(Position(_other, carried, Q2, 9_000, "cc-q2"));
            write.Add(Rollup(carried, Q2, "cc-q2", 1));
            await write.SaveChangesAsync();
        }
        var after = await Reader(cache, today: openQ2).Read(_nvda, "NVDA");

        after.Complete.Should().BeTrue();
        after.Rows.Should().NotContain(row => row.Name == "Carried Capital" && row.Carried);
    }

    // A complete read neither reads the version nor writes the slot.
    [Fact]
    public async Task Read_ACompleteReadLeavesTheSlotEmpty()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Reader(cache).Read(_nvda, "NVDA", complete: true);

        var read = await Reader(cache).Read(_nvda, "NVDA");

        read.Complete.Should().BeTrue();
    }

    // Without the database's change log no version can be trusted, so nothing is cached.
    [Fact]
    public async Task Read_WithoutTheChangeLogNothingIsCached()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Reader(cache, withChangeLog: false).Read(_nvda, "NVDA");

        var read = await Reader(cache, withChangeLog: false).Read(_nvda, "NVDA");

        read.Complete.Should().BeTrue();
    }

    // A replay re-flushing an amended book writes the original, then the amendment restoring what
    // was there. A read taking its version before the original and its rows after it would cache
    // the interim rows under a version that holds again once the amendment lands.
    [Fact]
    public async Task Read_AnInputChangedAndRestoredMidReadNeverLeavesTheInterimCached()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var original = new WriteOnFirstRead(() => SetFmrQ2Shares(1_300_000));

        var first = await Reader(cache, lanes: [original]).Read(_nvda, "NVDA");
        original
            .Wrote.Should()
            .BeTrue("the original flush landed between the version and the rows");
        await SetFmrQ2Shares(1_200_000);
        var second = await Reader(cache, lanes: [original]).Read(_nvda, "NVDA");

        FmrShares(first.Rows)
            .Should()
            .Be(1_200_000, "the read's rows come from its version's snapshot");
        FmrShares(second.DefaultRows).Should().Be(1_200_000);
    }

    // The 13D lane's rows enter the list's version by their hash, so their reporting persons come
    // in CIK order, never in the order the database returns them.
    [Fact]
    public async Task Read_A13DsReportingPersonsComeInCikOrder()
    {
        var zeta = Holder("1250", "Zeta Partners", null);
        Schedule(
            _nvda,
            zeta,
            FilingType.Schedule13D,
            new DateOnly(2026, 9, 1),
            150_000,
            "d-zeta-1",
            ("Zeta Partners LP", "1300", ReportingPersonTypes.Partnership, true)
        );
        await DbContext.SaveChangesAsync();
        // Stored after the first person, so an unordered read returns it last.
        var filing = await DbContext
            .Set<BeneficialOwnershipFiling>()
            .SingleAsync(filing => filing.AccessionNumber == "d-zeta-1");
        DbContext.Add(
            new BeneficialOwnershipReportingPerson
            {
                BeneficialOwnershipFilingId = filing.Id,
                Ordinal = 2,
                Name = "Alpha GP LLC",
                Cik = "1200",
                Types = ReportingPersonTypes.Other,
                AggregateAmountOwned = 150_000,
                PercentOfClass = 1.5m,
                SharedDispositivePower = 150_000,
            }
        );
        await DbContext.SaveChangesAsync();

        var read = await Reader().Read(_nvda, "NVDA", complete: true);

        read.Rows.Single(row => row.Name == "Zeta Partners")
            .ReportingPersonCiks.Should()
            .Equal("1200", "1300");
    }

    // A position stored without an accession still enters the 13F lane's version.
    [Fact]
    public async Task Read_AChangedPositionWithoutAnAccessionReplacesTheCachedRead()
    {
        await using (var write = Fixture.CreateDbContext())
            await write
                .Set<InstitutionalHolding>()
                .Where(FmrQ2Position)
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.AccessionNumber, (string)null));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var before = await Reader(cache).Read(_nvda, "NVDA");
        FmrShares(before.Rows).Should().Be(1_200_000);

        await SetFmrQ2Shares(1_300_000);
        var after = await Reader(cache).Read(_nvda, "NVDA");

        after.Complete.Should().BeTrue();
        FmrShares(after.Rows).Should().Be(1_300_000);
    }

    private static readonly System.Linq.Expressions.Expression<
        Func<InstitutionalHolding, bool>
    > FmrQ2Position = h =>
        h.InstitutionalHolder.Cik == "315066"
        && h.ReportDate == Q2
        && h.FilingType == FilingType.Form13F;

    private async Task SetFmrQ2Shares(long shares)
    {
        await using var write = Fixture.CreateDbContext();
        await write
            .Set<InstitutionalHolding>()
            .Where(FmrQ2Position)
            .Where(h => h.EquityIssuerId == _nvda.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(h => h.Shares, shares).SetProperty(h => h.Value, shares * 100)
            );
    }

    private static long FmrShares(IEnumerable<StockHolderRow> rows) =>
        rows.SelectMany(row => row.Children.Prepend(row))
            .Single(row => row.Source == StockHolderSource.Form13F && row.Name == "FMR LLC")
            .Shares;

    // A lane that runs a write on its first read: unversioned lanes are read after the versioned
    // lanes' versions and before their rows.
    private sealed class WriteOnFirstRead(Func<Task> write) : IHolderSourceContributor
    {
        public bool Wrote { get; private set; }

        public async Task<IReadOnlyList<StockHolderRow>> Read(
            StockOwnershipScope scope,
            CancellationToken cancellationToken = default
        )
        {
            if (!Wrote)
            {
                Wrote = true;
                await write();
            }
            return [];
        }
    }

    private async Task Write(string input, EquityIssuer stock, MutableInputs inputs)
    {
        await using var write = Fixture.CreateDbContext();
        var fmr = await write.Set<InstitutionalHolder>().SingleAsync(h => h.Cik == "315066");
        switch (input)
        {
            case "13F position":
                await write
                    .Set<InstitutionalHolding>()
                    .Where(h => h.EquityIssuerId == stock.Id && h.FilingType == FilingType.Form13F)
                    .ExecuteUpdateAsync(set => set.SetProperty(h => h.Shares, h => h.Shares + 1));
                return;
            case "13D/G filing":
                write.Add(
                    new InstitutionalHolding
                    {
                        EquityIssuerId = stock.Id,
                        InstitutionalHolderId = fmr.Id,
                        ReportDate = new DateOnly(2026, 10, 2),
                        FilingDate = new DateOnly(2026, 10, 9),
                        Shares = 600_000,
                        ShareType = ShareType.Shares,
                        InvestmentDiscretion = InvestmentDiscretion.Sole,
                        FilingType = FilingType.Schedule13G,
                        AccessionNumber = "g-fmr-new",
                    }
                );
                break;
            case "insider transaction":
                var owner = await write.Set<InsiderOwner>().FirstAsync();
                write.Add(
                    new InsiderTransaction
                    {
                        EquityIssuerId = stock.Id,
                        InsiderOwnerId = owner.Id,
                        TransactionDate = new DateOnly(2026, 11, 2),
                        FilingDate = new DateOnly(2026, 11, 4),
                        TransactionCode = TransactionCode.Sale,
                        Shares = 100,
                        PricePerShare = 50m,
                        AcquiredDisposed = AcquiredDisposed.Disposed,
                        SharesOwnedAfter = 700_000,
                        OwnershipNature = OwnershipNature.Direct,
                        SecurityTitle = "Common Stock",
                        AccessionNumber = "f4-new",
                        SecurityKind = InsiderSecurityKind.NonDerivative,
                    }
                );
                break;
            case "insider owner":
                var reporting = await write
                    .Set<InsiderTransaction>()
                    .Where(row => row.EquityIssuerId == stock.Id)
                    .Select(row => row.InsiderOwner)
                    .FirstAsync();
                reporting.Name += " Jr.";
                break;
            case "fund report":
                await write
                    .Set<FundSeries>()
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(
                            series => series.SeriesName,
                            series => series.SeriesName + " Fund"
                        )
                    );
                return;
            case "holder name":
                fmr.Name = "FMR LLC (Fidelity)";
                break;
            case "holder profile":
                write.Add(
                    new InstitutionalHolderProfile
                    {
                        InstitutionalHolderId = fmr.Id,
                        EntityType = HolderEntityType.RegisteredAdviser,
                    }
                );
                break;
            case "holder succession":
                var russell = await write
                    .Set<InstitutionalHolder>()
                    .SingleAsync(h => h.Cik == "1692234");
                write.Add(
                    new HolderSuccession
                    {
                        PredecessorHolderId = russell.Id,
                        SuccessorHolderId = fmr.Id,
                        SuccessorFirstReportDate = Q2,
                    }
                );
                break;
            case "holder metrics":
                write.Add(
                    new HolderQuarterlyMetrics
                    {
                        InstitutionalHolderId = fmr.Id,
                        ReportDate = Q2,
                        EquityAum = 1,
                        StyleBand = HolderStyleBand.IndexLike,
                    }
                );
                break;
            case "holder links":
                // The link refresh writes only a set that changed, as this one does.
                await write
                    .Set<HolderRollup>()
                    .Where(rollup => rollup.Cik == "35368")
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(rollup => rollup.HasConflictingEvidence, true)
                    );
                return;
            case "split":
                write.Add(
                    new StockSplit
                    {
                        EquityIssuerId = stock.Id,
                        EffectiveDate = Today.AddDays(-5),
                        Numerator = 2,
                        Denominator = 1,
                    }
                );
                break;
            case "shares outstanding":
                inputs.SharesOutstanding += 1_000;
                return;
            case "13D purpose":
                inputs.Purposes.Purpose = new StatedPurpose(StatedPurposeState.NoneStated, []);
                return;
            case "withheld report":
                write.Add(
                    new Form13FConfidentialFiling
                    {
                        AccessionNumber = "ct-q2",
                        FilerCik = "1692234",
                        ReportDate = Q2,
                        FilingDate = Q2.AddDays(45),
                        DisclosedPositionCount = 0,
                    }
                );
                break;
            case "zero restatement":
                write.Add(
                    new InstitutionalFiling
                    {
                        AccessionNumber = "zero-q2",
                        InstitutionalHolderId = fmr.Id,
                        ReportDate = Q2,
                        FilingDate = Q2.AddDays(90),
                        FilingType = FilingType.Form13F,
                        IsAmendment = true,
                        DeclaredTotalValue = 0,
                    }
                );
                break;
            case "unversioned lane":
                inputs.Lane.Shares += 1;
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(input), input, null);
        }
        await write.SaveChangesAsync();
    }

    // What a test changes outside the database: the share count, a 13D's purpose and an
    // unversioned lane's row.
    private sealed class MutableInputs
    {
        public long SharesOutstanding { get; set; } =
            StockOwnershipReaderPostgresTests.SharesOutstanding;
        public MutablePurposes Purposes { get; } = new();
        public MutableLane Lane { get; } = new();
    }

    private sealed class MutablePurposes : IBeneficialOwnershipPurposeSource
    {
        public StatedPurpose Purpose { get; set; } = new(StatedPurposeState.Stated, []);

        public Task<IReadOnlyDictionary<string, StatedPurpose>> Read(
            IReadOnlyCollection<string> accessionNumbers,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult<IReadOnlyDictionary<string, StatedPurpose>>(
                accessionNumbers.ToDictionary(accession => accession, _ => Purpose)
            );
    }

    private sealed class MutableLane : IHolderSourceContributor
    {
        public long Shares { get; set; } = 1_000;

        public Task<IReadOnlyList<StockHolderRow>> Read(
            StockOwnershipScope scope,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult<IReadOnlyList<StockHolderRow>>([
                new StockHolderRow
                {
                    HolderKey = new StockHolderKey(StockHolderKeyKind.Opaque, "outside"),
                    Source = StockHolderSource.NonUs,
                    Name = "Outside Holder",
                    Shares = Shares,
                    AsOf = Q2,
                },
            ]);
    }

    private static InstitutionalHolding Position(
        EquityIssuer stock,
        InstitutionalHolder holder,
        DateOnly quarter,
        long shares,
        string accession
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            InstitutionalHolderId = holder.Id,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(30),
            Shares = shares,
            Value = shares * 100,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            FilingType = FilingType.Form13F,
            AccessionNumber = accession,
        };

    private static InstitutionalFiling Rollup(
        InstitutionalHolder holder,
        DateOnly quarter,
        string accession,
        int positions
    ) =>
        new()
        {
            AccessionNumber = accession,
            InstitutionalHolderId = holder.Id,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(30),
            FilingType = FilingType.Form13F,
            PositionCount = positions,
            TotalValue = 1,
        };

    private async Task FileLateRussellQ1()
    {
        await using var write = Fixture.CreateDbContext();
        var russell = await write
            .Set<InstitutionalHolder>()
            .SingleAsync(holder => holder.Cik == "1692234");
        write.Add(
            new InstitutionalHolding
            {
                EquityIssuerId = _other.Id,
                InstitutionalHolderId = russell.Id,
                ReportDate = Q1,
                FilingDate = Q1.AddDays(120),
                Shares = 7_000,
                Value = 700_000,
                ShareType = ShareType.Shares,
                InvestmentDiscretion = InvestmentDiscretion.Sole,
                FilingType = FilingType.Form13F,
                AccessionNumber = "ru-q1-late",
            }
        );
        write.Add(
            new InstitutionalFiling
            {
                AccessionNumber = "ru-q1-late",
                InstitutionalHolderId = russell.Id,
                ReportDate = Q1,
                FilingDate = Q1.AddDays(120),
                FilingType = FilingType.Form13F,
                PositionCount = 1,
                TotalValue = 700_000,
            }
        );
        await write.SaveChangesAsync();
    }

    private sealed class CacheClock : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UtcNow;

        public void Advance(TimeSpan by) => UtcNow += by;
    }

    // A change no input of the stock's 13F lane sees, here another stock's position, keeps the
    // cached read.
    [Fact]
    public async Task Read_AnotherStocksPositionChangeKeepsTheCachedRead()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Reader(cache).Read(_nvda, "NVDA");

        await using (var write = Fixture.CreateDbContext())
            await write
                .Set<InstitutionalHolding>()
                .Where(h => h.EquityIssuerId == _other.Id && h.ReportDate == Q2)
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.Shares, 6_000));
        var read = await Reader(cache).Read(_nvda, "NVDA");

        read.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task Tools_RenderTheListTheSummaryAndThe13DGRecord()
    {
        var tools = new StockOwnershipTools(
            new EquityIssuerRepository(DbContext),
            Reader(),
            new StockBeneficialOwnershipReader(
                new InstitutionalHoldingRepository(DbContext),
                new StockSplitRepository(DbContext),
                new FixedTime(Today)
            ),
            ErrorManager,
            NullLogger<StockOwnershipTools>()
        );

        var holders = await tools.GetAllHolders("NVDA");
        holders
            .Should()
            .Contain(
                "| 1 | FMR LLC | CIK 315066 | 13F | 2026-06-30 | 1,200,000 | +200,000 | 12.00% |"
            );
        holders.Should().Contain("| 1.1 | ↳ Fidelity Management & Research Co | CIK 35368 | 13G |");
        holders.Should().Contain("↳ Fidelity Contrafund | S000006037 | Fund |");

        var summary = await tools.GetOwnershipSummary("NVDA", "ultimate");
        summary.Should().Contain("| Institutional (13F) | 3 | 1,350,000 | 13.50% | yes |");
        summary.Should().Contain("| Remaining | — | 6,750,000 | 67.50% | rest |");
        summary.Should().Contain("### Largest ultimate parents");

        // FMR's group lists its own 13F and the 13G of 777, which reports through FMR; a parent
        // holding alone through its own filing lists no member row.
        var ultimate = await tools.GetAllHolders("NVDA", view: "ultimate");
        ultimate
            .Should()
            .Contain("| 1 | FMR LLC | 315066 | — | 1,500,000 | 15.00% | 1,200,000 | 2 | — |");
        ultimate
            .Should()
            .Contain(
                "| 1.1 | ↳ FMR LLC | 315066 | 13F | 1,200,000 | 12.00% | 1,200,000 | — | the parent itself |"
            );
        ultimate.Should().Contain("| 1.2 | ↳ Spun Out Advisers | 777 | 13G |");
        ultimate.Should().Contain("| — | — | 13F reporting link |");
        ultimate.Should().NotContain("↳ Russell Investments");

        var record = await tools.GetBeneficialOwnership("NVDA");
        record.Should().Contain("### 1. BlackRock, Inc. (CIK 2012383)");
        record.Should().Contain("| Activist Partners LP (lead) | 900 | PN |");
        record.Should().Contain("| Activist GP LLC | 901 | OO |");
        record.Should().Contain("Reporting persons are not additive");

        (await tools.GetAllHolders("NVDA", source: "bogus")).Should().StartWith("Unknown source");
    }

    [Fact]
    public async Task Read_AnUnprovenShareCountGivesNoPercentAndSaysWhy()
    {
        var shares = Substitute.For<ISharesOutstandingProvider>();
        shares
            .GetCurrentSharesOutstanding(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns((long?)null);
        shares
            .GetCurrentSharesEvidence(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(
                new CurrentSharesOutstanding(
                    0,
                    Today,
                    Today,
                    SharesOutstandingSourceKind.PeriodicCover
                )
                {
                    Unproven = new(ShareCountCorrectionReason.OwnShares, 1_200, 200, Today),
                }
            );

        var read = await Reader(shareProvider: shares).Read(_nvda, "NVDA", complete: true);

        read.Summary.SharesOutstanding.Should().BeNull();
        read.Summary.PercentUnavailableReason.Should()
            .Be("the issuer's latest report does not state a reliable count of its common shares");
        read.Rows.Should().OnlyContain(row => row.PercentOutstanding == null);
    }

    [Fact]
    public async Task Read_AForeignPrivateIssuerHasNoSharesOutstandingOrRemaining()
    {
        var read = await Reader(foreignPrivateIssuer: true).Read(_nvda, "NVDA", complete: true);

        read.Summary.SharesOutstanding.Should().BeNull();
        read.Summary.Remaining.Should().BeNull();
        read.Summary.Institutional.Shares.Should().Be(1_350_000);
        read.Summary.Institutional.PercentOutstanding.Should().BeNull();
        read.Rows.Should().OnlyContain(row => row.PercentOutstanding == null);

        var tools = new StockOwnershipTools(
            new EquityIssuerRepository(DbContext),
            Reader(foreignPrivateIssuer: true),
            new StockBeneficialOwnershipReader(
                new InstitutionalHoldingRepository(DbContext),
                new StockSplitRepository(DbContext),
                new FixedTime(Today)
            ),
            ErrorManager,
            NullLogger<StockOwnershipTools>()
        );
        var summary = await tools.GetOwnershipSummary("NVDA");
        summary.Should().NotContain("Shares outstanding");
        summary.Should().NotContain("| Remaining |");
        summary
            .Should()
            .Contain("_% Out is unavailable: a foreign private issuer reports ordinary shares");
        (await tools.GetAllHolders("NVDA")).Should().NotContain("shares outstanding.");
    }

    [Fact]
    public async Task Purposes_DescribeEach13DOnTheListAndTheRecord()
    {
        var purposes = new StubPurposes(
            "d-act-1",
            new StatedPurpose(
                StatedPurposeState.Stated,
                [new("ControlOrBoard", "Control or board seats", "We intend to seek board seats.")]
            )
        );
        var tools = new StockOwnershipTools(
            new EquityIssuerRepository(DbContext),
            Reader(purposeSource: purposes),
            new StockBeneficialOwnershipReader(
                new InstitutionalHoldingRepository(DbContext),
                new StockSplitRepository(DbContext),
                new FixedTime(Today),
                purposes
            ),
            ErrorManager,
            NullLogger<StockOwnershipTools>()
        );

        var holders = await tools.GetAllHolders("NVDA", source: "13d");
        holders.Should().Contain("purpose: Control or board seats");
        var record = await tools.GetBeneficialOwnership("NVDA");
        record.Should().Contain("Purpose (Item 4): Control or board seats");
        record.Should().Contain("- Control or board seats: \"We intend to seek board seats.\"");
        record.Split("Purpose (Item 4)").Should().HaveCount(2, "a 13G states no Item 4 purpose");
        purposes
            .Requested.Should()
            .OnlyContain(accession => accession == "d-act-1", "only 13D accessions are described");
    }

    private sealed class StubPurposes(string accession, StatedPurpose purpose)
        : IBeneficialOwnershipPurposeSource
    {
        public List<string> Requested { get; } = [];

        public Task<IReadOnlyDictionary<string, StatedPurpose>> Read(
            IReadOnlyCollection<string> accessionNumbers,
            CancellationToken cancellationToken = default
        )
        {
            Requested.AddRange(accessionNumbers);
            IReadOnlyDictionary<string, StatedPurpose> read = accessionNumbers
                .Where(requested => requested == accession)
                .ToDictionary(requested => requested, _ => purpose);
            return Task.FromResult(read);
        }
    }

    [Fact]
    public async Task NonUsNotification_NestsUnderThe13FFilerWhoseProfileStatesItsLei()
    {
        const string lei = "5493001Z012YSB2A0K51";
        await using (var seed = Fixture.CreateDbContext())
        {
            var fmrId = await seed.Set<InstitutionalHolder>()
                .Where(holder => holder.Cik == "315066")
                .Select(holder => holder.Id)
                .SingleAsync();
            seed.Add(new InstitutionalHolderProfile { InstitutionalHolderId = fmrId, Lei = lei });
            await seed.SaveChangesAsync();
        }
        var notification = new StockHolderRow
        {
            HolderKey = new StockHolderKey(StockHolderKeyKind.Lei, lei),
            Source = StockHolderSource.NonUs,
            Name = "FMR LLC",
            Lei = lei,
            FiledPercentOfClass = 5.2m,
            AsOf = new DateOnly(2026, 9, 1),
            Flags = StockHolderRowFlags.NotSummed,
        };

        var read = await Reader(lanes: [new StubLane(notification)])
            .Read(_nvda, "NVDA", complete: true);

        var fmr = read.Rows.Single(row =>
            row.Source == StockHolderSource.Form13F && row.Name == "FMR LLC"
        );
        fmr.Lei.Should().Be(lei);
        notification.ParentRowKey.Should().Be(fmr.RowKey);
        notification.Has(StockHolderRowFlags.Stale).Should().BeFalse();
        notification
            .PercentOutstanding.Should()
            .BeNull("a voting percentage is not a share of outstanding");
        read.Summary.Institutional.Shares.Should().Be(1_350_000, "a notification is never summed");

        var tools = new StockOwnershipTools(
            new EquityIssuerRepository(DbContext),
            Reader(lanes: [new StubLane(notification)]),
            new StockBeneficialOwnershipReader(
                new InstitutionalHoldingRepository(DbContext),
                new StockSplitRepository(DbContext),
                new FixedTime(Today)
            ),
            ErrorManager,
            NullLogger<StockOwnershipTools>()
        );
        (await tools.GetAllHolders("NVDA", source: "nonus"))
            .Should()
            .Contain("| Non-US | 2026-09-01 | — | — | — |")
            .And.Contain("5.2% of voting rights as filed, no share count");

        // A percentage of one class is no share of the voting rights, so the note says which it is.
        notification.Flags |= StockHolderRowFlags.PercentOfClass;
        (await tools.GetAllHolders("NVDA", source: "nonus"))
            .Should()
            .Contain("5.2% of the class as filed, no share count");

        // A percentage of the whole share capital is neither, and stays visible like the others.
        notification.Flags =
            (notification.Flags & ~StockHolderRowFlags.PercentOfClass)
            | StockHolderRowFlags.PercentOfCapital;
        (await tools.GetAllHolders("NVDA", source: "nonus"))
            .Should()
            .Contain("5.2% of the share capital as filed, no share count");
    }

    // The list's type, style and location columns and its holder mix come from one profile read
    // and one style-band read: each was read again per use, as whole tracked rows, which cost a
    // tenth of a second on a stock with thousands of holders.
    [Fact]
    public async Task Read_ProfilesAndStyleBandsAreReadOnceForTheRowsAndTheMix()
    {
        await using (var seed = Fixture.CreateDbContext())
        {
            var fmr = await seed.Set<InstitutionalHolder>().SingleAsync(h => h.Cik == "315066");
            fmr.StateOrCountry = "X0";
            seed.Add(
                new InstitutionalHolderProfile
                {
                    InstitutionalHolderId = fmr.Id,
                    EntityType = HolderEntityType.RegisteredAdviser,
                }
            );
            seed.Add(
                new HolderQuarterlyMetrics
                {
                    InstitutionalHolderId = fmr.Id,
                    ReportDate = Q1,
                    EquityAum = 1,
                    StyleBand = HolderStyleBand.IndexLike,
                }
            );
            await seed.SaveChangesAsync();
        }
        var statements = new StatementCapture();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(statements)
        );

        var read = await Reader(context: context).Read(_nvda, "NVDA", complete: true);

        var row = read.Rows.Single(r =>
            r.Source == StockHolderSource.Form13F && r.Name == "FMR LLC"
        );
        row.EntityType.Should().Be(HolderEntityType.RegisteredAdviser);
        row.StyleBand.Should().Be(HolderStyleBand.IndexLike);
        read.Summary.ByHolderType.Should()
            .ContainSingle(line => line.Shares == row.Shares && line.Holders == 1)
            .Which.Token.Should()
            .NotBe("unk");
        read.Summary.ByStyle.Should()
            .ContainSingle(line => line.Label == "Index-like")
            .Which.Shares.Should()
            .Be(row.Shares);
        read.Summary.ByLocation.Should()
            .ContainSingle(line => line.Token == "nonus")
            .Which.Shares.Should()
            .Be(row.Shares);
        statements
            .Texts.Count(text => text.Contains("\"InstitutionalHolderProfile\""))
            .Should()
            .Be(1);
        statements.Texts.Count(text => text.Contains("\"StyleBand\"")).Should().Be(1);
        context.ChangeTracker.Entries<InstitutionalHolderProfile>().Should().BeEmpty();
        context.ChangeTracker.Entries<HolderQuarterlyMetrics>().Should().BeEmpty();
    }

    // The insider lane's version is its issuer's change key, so a cached read reads none of the
    // issuer's Forms 3, 4 and 5.
    [Fact]
    public async Task Read_ACachedReadNeverReadsTheInsiderRows()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Reader(cache).Read(_nvda, "NVDA");
        var statements = new StatementCapture();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(statements)
        );

        var read = await Reader(cache, context: context).Read(_nvda, "NVDA");

        read.Complete.Should().BeFalse();
        statements.Texts.Should().NotContain(text => text.Contains("\"InsiderTransaction\""));
    }

    // A rebuild says which parts of the version moved, so a list rebuilt too often names its cause.
    [Fact]
    public async Task Read_ARebuiltReadNamesTheVersionPartsThatMoved()
    {
        var log = new LogCapture();
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Reader(cache, logger: log).Read(_nvda, "NVDA");

        await Write("insider transaction", _nvda, new MutableInputs());
        await Reader(cache, logger: log).Read(_nvda, "NVDA");

        log.Messages.Should().HaveCount(2);
        log.Messages[0].Should().Contain("read rebuilt").And.Contain("(moved: new)");
        log.Messages[1].Should().Contain("read rebuilt").And.Contain("(moved: InsiderContributor)");
    }

    // With slots free, parts run on extra connections that import the read's snapshot: three
    // parts that wait for each other can only finish side by side, each sees the one snapshot,
    // and the list is the one a single connection reads.
    [Fact]
    public async Task Read_PartsReadSideBySideInTheReadsOneSnapshot()
    {
        var probes = new ProbeLog { Meeting = 3 };
        var clock = new AdmissionClock(Today);
        var log = new LogCapture();
        await using var services = PartsServices(
            new HolderListReadSlots(4),
            probes,
            Fixture.CreateDbContext,
            services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<ILogger<StockOwnershipReader>>(log);
            },
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>)
        );

        var read = await ReadThrough(services);

        probes.Met.Should().BeTrue("the three waiting parts ran at once");
        probes.Seen.Select(seen => seen.Pid).Distinct().Should().HaveCount(3);
        probes.Seen.Select(seen => seen.Snapshot).Distinct().Should().ContainSingle();
        ShouldAnswerAlike(read, await Reader().Read(_nvda, "NVDA"));
        // Each phase that forks starts one deadline, however many forks it covers.
        var forkedPhases = Regex.Count(log.Messages.Single(), @" on [1-9]\d* forks\]");
        forkedPhases.Should().BeGreaterThan(1);
        clock.Deadlines.Should().HaveCount(forkedPhases);
        clock.Deadlines.Should().OnlyContain(deadline => deadline.DueIn == AdmissionBudget);
        clock.Deadlines.Should().OnlyContain(deadline => deadline.Disposed);
    }

    // The deadline bounds admission only: forks that hold the snapshot read on after it passes.
    [Fact]
    public async Task Read_AdmittedForksReadOnPastTheAdmissionDeadline()
    {
        var clock = new AdmissionClock(Today);
        var probes = new ProbeLog { Meeting = 3, OnceMet = () => clock.Advance(AdmissionBudget) };
        // Two slots, so the three parts meet only once every fork is admitted.
        var slots = new HolderListReadSlots(2);
        await using var services = PartsServices(
            slots,
            probes,
            Fixture.CreateDbContext,
            services => services.AddSingleton<TimeProvider>(clock),
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>)
        );

        var read = await ReadThrough(services);

        probes.Met.Should().BeTrue("the three waiting parts ran at once");
        ShouldHaveReadEachProbeOnce(probes);
        probes.Seen.Select(seen => seen.Pid).Distinct().Should().HaveCount(3);
        slots.Free.Should().Be(slots.Capacity);
        ShouldAnswerAlike(read, await Reader().Read(_nvda, "NVDA"));
    }

    // The slots cap the extra connections across reads: with one, a read adds one connection. Two
    // parts wait for each other, so the slot's connection takes one however late it opens.
    [Fact]
    public async Task Read_AddsNoMoreConnectionsThanTheSlots()
    {
        var probes = new ProbeLog { Meeting = 2, SleepSeconds = 0.3 };
        await using var services = PartsServices(
            new HolderListReadSlots(1),
            probes,
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>)
        );

        await ReadThrough(services);

        probes.Met.Should().BeTrue("one part ran on the slot's connection");
        probes.Seen.Should().HaveCount(3);
        probes.MaxInFlight.Should().Be(2, "the read's own connection and one slot's");
    }

    // Every slot taken, the read runs its parts on its own connection at once: it never waits.
    [Fact]
    public async Task Read_WithEverySlotTakenRunsItsPartsOnItsOwnConnection()
    {
        var slots = new HolderListReadSlots(1);
        slots.TryTake().Should().BeTrue();
        var probes = new ProbeLog();
        var clock = new AdmissionClock(Today);
        await using var services = PartsServices(
            slots,
            probes,
            Fixture.CreateDbContext,
            services => services.AddSingleton<TimeProvider>(clock),
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>)
        );

        var read = await ReadThrough(services).WaitAsync(TimeSpan.FromSeconds(30));

        read.Complete.Should().BeTrue();
        probes.Seen.Should().HaveCount(2);
        probes.Seen.Select(seen => seen.Pid).Distinct().Should().ContainSingle();
        slots.Free.Should().Be(0);
        clock.Deadlines.Should().BeEmpty("no fork was attempted");
    }

    // A fork refused its connection or its snapshot gives up at once: the clock never moves here.
    // The request's first probe holds until every fork was refused, so each one really tried.
    [Theory]
    [InlineData("rental")]
    [InlineData("snapshot")]
    public async Task Read_WhenForkAdmissionFailsRunsUntouchedPartsOnTheOriginalSnapshot(
        string failure
    )
    {
        var single = await Reader().Read(_nvda, "NVDA");
        var clock = new AdmissionClock(Today);
        var slots = new HolderListReadSlots(4);
        var open = new ForkConnectionProbe { Reject = failure == "rental" };
        var import = new SnapshotImportProbe { Reject = failure == "snapshot" };
        var refused = 0;
        var probes = new ProbeLog
        {
            WhileRequestHolds = async () =>
            {
                await Reach(
                    () => slots.Free == slots.Capacity,
                    "every refused fork returns its slot"
                );
                refused = open.Attempts.Count;
            },
        };
        await using var services = PartsServices(
            slots,
            probes,
            RequestThenForks(Fixture.ConnectionString, open, import),
            services => services.AddSingleton<TimeProvider>(clock),
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>)
        );

        var read = await ReadThrough(services).WaitAsync(HangGuard * 2);

        // The first refusal stops the phase forking, so how many forks tried depends on how soon it
        // came. Later phases fork no more.
        refused.Should().BeInRange(1, slots.Capacity);
        open.Attempts.Should().HaveCount(refused);
        if (failure == "snapshot")
        {
            import.Attempts.Should().HaveCount(refused);
            import
                .Failures.Should()
                .HaveCount(refused)
                .And.AllBeOfType<PostgresException>("the database itself refused each import");
        }
        else
            import.Attempts.Should().BeEmpty();
        ShouldHaveStartedOneDeadline(clock);
        ShouldHaveReadOnOneConnection(probes);
        slots.Free.Should().Be(slots.Capacity);
        ShouldAnswerAlike(read, single);
    }

    // Rental and import share 40 ms. The clock moves only once every fork waits, in a pool with no
    // connection left or in its import, so the forks give up at the deadline and at no other time.
    [Theory]
    [InlineData("rental")]
    [InlineData("import")]
    public async Task Read_ForksWaitingForAdmissionGiveUpAtTheDeadline(string waiting)
    {
        var single = await Reader().Read(_nvda, "NVDA");
        var clock = new AdmissionClock(Today);
        var slots = new HolderListReadSlots(4);
        var open = new ForkConnectionProbe();
        var import = new SnapshotImportProbe { Importing = WaitForCancellation };
        await using var pool =
            waiting == "rental" ? await SmallPool.Open(Fixture.ConnectionString) : null;
        var probes = new ProbeLog
        {
            WhileRequestHolds = async () =>
            {
                var attempts = waiting == "rental" ? open.Attempts : import.Attempts;
                await Reach(
                    () => attempts.Count == slots.Capacity,
                    $"every fork waits in its {waiting}"
                );

                clock.Advance(AdmissionBudget - TimeSpan.FromMilliseconds(1));
                attempts.Should().OnlyContain(token => !token.IsCancellationRequested);
                slots.Free.Should().Be(0, "every fork still waits at 39 ms");

                clock.Advance(TimeSpan.FromMilliseconds(1));
                attempts.Should().OnlyContain(token => token.IsCancellationRequested);
                await Reach(() => slots.Free == slots.Capacity, "every late fork returns its slot");
            },
        };
        await using var services = PartsServices(
            slots,
            probes,
            RequestThenForks(pool?.ConnectionString ?? Fixture.ConnectionString, open, import),
            services => services.AddSingleton<TimeProvider>(clock),
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>)
        );

        var read = await ReadThrough(services).WaitAsync(HangGuard * 2);

        // Later phases fork no more: the first phase's forks made every attempt.
        open.Attempts.Should().HaveCount(slots.Capacity);
        if (waiting == "rental")
        {
            open.Opened.Should().Be(0);
            open.Failures.Should().BeEmpty("the pool's own timeout never came");
        }
        import.Imported.Should().Be(0);
        ShouldHaveStartedOneDeadline(clock);
        ShouldHaveReadOnOneConnection(probes);
        slots.Free.Should().Be(slots.Capacity);
        ShouldAnswerAlike(read, single);
    }

    // The same exhausted pool under the system's timers, as a host runs. The read's duration is not
    // measured: its forks leaving the pool long before the pool's own timeout proves the deadline.
    [Fact]
    public async Task Read_WithTheSystemClockForksLeaveAnExhaustedPool()
    {
        var single = await Reader().Read(_nvda, "NVDA");
        var slots = new HolderListReadSlots(4);
        var open = new ForkConnectionProbe();
        await using var pool = await SmallPool.Open(Fixture.ConnectionString);
        var probes = new ProbeLog
        {
            WhileRequestHolds = () =>
                Reach(() => slots.Free == slots.Capacity, "every fork leaves the pool"),
        };
        await using var services = PartsServices(
            slots,
            probes,
            RequestThenForks(pool.ConnectionString, open),
            services => services.AddSingleton<TimeProvider>(new FixedTime(Today)),
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>)
        );

        var read = await ReadThrough(services).WaitAsync(HangGuard * 2);

        open.Opened.Should().Be(0);
        open.Attempts.Count.Should()
            .BeLessThanOrEqualTo(slots.Capacity, "later phases fork no more");
        ShouldHaveReadOnOneConnection(probes);
        slots.Free.Should().Be(slots.Capacity);
        ShouldAnswerAlike(read, single);
    }

    // A read that ends while its forks still wait for a connection stops them: the clock never
    // reaches their deadline, and the pool would keep them past the guard.
    [Theory]
    [InlineData("request")]
    [InlineData("caller")]
    public async Task Read_AFailureStopsForksStillWaitingForAdmission(string failure)
    {
        using var caller = new CancellationTokenSource();
        var error = new InvalidOperationException("The part failed while the forks waited.");
        var clock = new AdmissionClock(Today);
        var slots = new HolderListReadSlots(4);
        var open = new ForkConnectionProbe();
        await using var pool = await SmallPool.Open(Fixture.ConnectionString);
        var probes = new ProbeLog
        {
            WhileRequestHolds = async () =>
            {
                await Reach(
                    () => open.Attempts.Count == slots.Capacity,
                    "every fork waits in its rental"
                );
                if (failure == "request")
                    throw error;
                await caller.CancelAsync();
            },
        };
        await using var services = PartsServices(
            slots,
            probes,
            RequestThenForks(pool.ConnectionString, open),
            services => services.AddSingleton<TimeProvider>(clock),
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>)
        );

        var read = () =>
            ReadThrough(services, cancellationToken: caller.Token).WaitAsync(HangGuard);
        if (failure == "caller")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(read);
        else
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(read));

        slots.Free.Should().Be(slots.Capacity);
        open.Attempts.Should().OnlyContain(token => token.IsCancellationRequested);
        open.Opened.Should().Be(0);
        open.Failures.Should().BeEmpty("the pool's own timeout never came");
        probes.Seen.Should().ContainSingle();
        ShouldHaveStartedOneDeadline(clock);
    }

    // The deadline can pass while the import runs, or just as it succeeds.
    [Theory]
    [InlineData("during")]
    [InlineData("after")]
    public async Task Read_AnImportPastTheAdmissionDeadlineDoesNotStartTheCallback(string deadline)
    {
        using var admission = new CancellationTokenSource();
        var import = new SnapshotImportProbe
        {
            Importing = async token =>
            {
                if (deadline != "during")
                    return;
                await admission.CancelAsync();
                await WaitForCancellation(token);
            },
            AfterImport = () => admission.CancelAsync(),
        };
        await using var request = Fixture.CreateDbContext();
        await using var fork = Fixture.CreateDbContext(options => options.AddInterceptors(import));
        var owner = new HolderListChangeRepository(request);
        var optional = new HolderListChangeRepository(fork);
        var started = false;

        var admitted = await owner.ReadInOneSnapshot(
            async (_, token) =>
            {
                var snapshot = await owner.ExportSnapshot(token);
                return await optional.TryReadInImportedSnapshot(
                    snapshot,
                    _ =>
                    {
                        started = true;
                        return Task.CompletedTask;
                    },
                    admission.Token,
                    token
                );
            }
        );

        import.Attempts.Should().ContainSingle();
        import.Imported.Should().Be(deadline == "after" ? 1 : 0);
        admitted.Should().BeFalse();
        started.Should().BeFalse();
        fork.Database.CurrentTransaction.Should().BeNull();
    }

    [Theory]
    [InlineData("request")]
    [InlineData("caller")]
    [InlineData("fork")]
    public async Task Read_AStartedPartIsNeverReplayedAndForksDrainBeforeFailureReturns(
        string failure
    )
    {
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forkCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var seen = new ConcurrentDictionary<Type, int>();
        var error = new InvalidOperationException("The part failed after it started.");
        var requestId = Guid.Empty;
        var probes = new ProbeLog
        {
            AfterProbe = async (tag, db, token) =>
            {
                seen.AddOrUpdate(tag, 1, (_, count) => count + 1);
                if (db.ContextId.InstanceId == requestId)
                {
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    if (failure == "request")
                        throw error;
                    if (failure == "caller")
                        await caller.CancelAsync();
                    token.ThrowIfCancellationRequested();
                    return;
                }

                started.TrySetResult();
                try
                {
                    if (failure == "fork")
                        throw error;
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    forkCancelled.TrySetResult();
                    throw;
                }
                finally
                {
                    finished.TrySetResult();
                }
            },
        };
        var slots = new HolderListReadSlots(1);
        var clock = new AdmissionClock(Today);
        await using var services = PartsServices(
            slots,
            probes,
            () =>
            {
                var context = Fixture.CreateDbContext();
                if (requestId == Guid.Empty)
                    requestId = context.ContextId.InstanceId;
                return context;
            },
            services => services.AddSingleton<TimeProvider>(clock),
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>)
        );

        var read = () => ReadThrough(services, cancellationToken: caller.Token);
        if (failure == "caller")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(read);
        else
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(read));

        Assert.True(finished.Task.IsCompletedSuccessfully);
        if (failure != "fork")
            Assert.True(forkCancelled.Task.IsCompletedSuccessfully);
        seen.Values.Should().OnlyContain(count => count == 1);
        slots.Free.Should().Be(1);
        ShouldHaveStartedOneDeadline(clock);
    }

    // The request loaded its issuer before the read's snapshot began. A fork loads its own copy in
    // the snapshot; when its listing structure differs, its parts run on the request's context, so
    // every part of one read reads through one issuer. The request's first probe holds until the
    // forks, which leave only an empty queue, have taken the other probes and handed them back.
    [Fact]
    public async Task Read_AForkSeeingAChangedIssuerHandsItsPartsBack()
    {
        var slots = new HolderListReadSlots(4);
        var import = new SnapshotImportProbe();
        var probes = new ProbeLog
        {
            WhileRequestHolds = () =>
                Reach(() => slots.Free == slots.Capacity, "every fork empties the queue"),
        };
        await using var services = PartsServices(
            slots,
            probes,
            RequestThenForks(Fixture.ConnectionString, import),
            typeof(ProbeLane<ProbeA>),
            typeof(ProbeLane<ProbeB>),
            typeof(ProbeLane<ProbeC>),
            typeof(ProbeLane<ProbeD>)
        );

        await ReadThrough(
            services,
            async () =>
            {
                await using var write = Fixture.CreateDbContext();
                await write
                    .Set<EquitySecurity>()
                    .Where(security => security.EquityIssuerId == _nvda.Id)
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(security => security.Isin, "US67066G1040")
                    );
            }
        );

        import.Imported.Should().BePositive("a fork read the changed issuer");
        import.Imported.Should().Be(import.Attempts.Count);
        probes
            .Seen.Should()
            .HaveCount(4)
            .And.OnlyContain(seen => !seen.Isins.Contains("US67066G1040"));
        probes.Seen.Select(seen => seen.Pid).Distinct().Should().ContainSingle();
    }

    // The start-up read runs every statement a host's first customer read runs, side-by-side
    // parts included, so that read finds them compiled; yet it leaves nothing in the shared caches
    // the same first read fills. Two tracked lanes that wait for each other can only finish on two
    // connections, so one stores its rows from a fork unless the fork keeps nothing too.
    [Fact]
    public async Task StartupRead_RunsAFirstReadsStatementsAndKeepsNothingEvenOnItsForks()
    {
        await AddTrackedLaneTrigger();
        try
        {
            await StoreQuarterActivity();
            await using var step = new StartupHarness(this, new ProbeLog { Meeting = 2 });
            await using var first = new StartupHarness(this, new ProbeLog { Meeting = 2 });

            (await step.RunStartupRead()).Should().Be(HolderListStartupOutcome.Ran);
            await ReadThrough(first.Services, first.StartOver);

            step.Probes.Met.Should().BeTrue("the tracked lanes read side by side");
            first.Cache.Count.Should().BePositive();
            first.Rows.Count.Should().BePositive();
            step.Cache.Count.Should().Be(0);
            step.Rows.Count.Should().Be(0);
            first.Statements.Texts.Except(step.Statements.Texts).Should().BeEmpty();
        }
        finally
        {
            await DropTrackedLaneTrigger();
        }
    }

    // Nothing the start-up read read answers the next read: it finds no list and runs every
    // statement a first read runs.
    [Fact]
    public async Task StartupRead_TheNextReadRebuildsFromTheDatabase()
    {
        await StoreQuarterActivity();
        // Lanes that wait for each other make every read load its issuer on a fork too.
        await using var step = new StartupHarness(this, new ProbeLog { Meeting = 2 });
        await using var first = new StartupHarness(this, new ProbeLog { Meeting = 2 });
        await ReadThrough(first.Services, first.StartOver);

        (await step.RunStartupRead()).Should().Be(HolderListStartupOutcome.Ran);
        step.Log.Messages.Clear();
        await ReadThrough(step.Services, step.StartOver);

        step.Probes.Met.Should().BeTrue("the lanes read side by side");
        step.Log.Messages.Should().ContainSingle().Which.Should().Contain("read rebuilt");
        step.Log.Messages[0].Should().Contain("(moved: new)");
        first.Statements.Texts.Except(step.Statements.Texts).Should().BeEmpty();
    }

    // A holdings worker restarting as the host starts leaves the first read unversioned, without
    // its version statements; the start-up read reads again once the worker beats.
    [Fact]
    public async Task StartupRead_WithoutALiveWriterReadsAgainOnceTheWriterBeats()
    {
        await StoreQuarterActivity();
        await using (var retire = Fixture.CreateDbContext())
            await new HolderListChangeRepository(retire).RetireHeartbeat();
        var beat = new WriteOnFirstRead(async () =>
        {
            await using var context = Fixture.CreateDbContext();
            await new HolderListChangeRepository(context).Heartbeat();
        });
        // Lanes that wait for each other make each host's read load its issuer on a fork too.
        await using var step = new StartupHarness(this, new ProbeLog { Meeting = 2 }, beat);
        await using var first = new StartupHarness(this, new ProbeLog { Meeting = 2 });

        (await step.RunStartupRead()).Should().Be(HolderListStartupOutcome.Ran);
        await ReadThrough(first.Services, first.StartOver);

        step.Probes.Met.Should().BeTrue("the lanes read side by side");
        step.Log.Messages.Should().HaveCount(2);
        step.Log.Messages[0].Should().Contain("read unversioned");
        step.Log.Messages[1].Should().Contain("read rebuilt");
        first.Statements.Texts.Except(step.Statements.Texts).Should().BeEmpty();
    }

    [Fact]
    public async Task StartupRead_WithNoStoredQuarterSkipsAndCompletes()
    {
        await using var step = new StartupHarness(this);

        (await step.RunStartupRead()).Should().Be(HolderListStartupOutcome.Skipped);
        step.Log.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task StartupRead_AFailingReadCompletesWithoutThrowing()
    {
        await StoreQuarterActivity();
        await using var step = new StartupHarness(this, lane: new FailingLane());

        (await step.RunStartupRead()).Should().Be(HolderListStartupOutcome.Failed);
    }

    // NVDA is the most held listing of the newest stored quarter; the other stock was held more in
    // an older one.
    private async Task StoreQuarterActivity()
    {
        await using var write = Fixture.CreateDbContext();
        write.AddRange(
            new StockQuarterlyActivity
            {
                EquityIssuerId = _nvda.Id,
                ReportDate = Q2,
                CurrentFilerCount = 3,
            },
            new StockQuarterlyActivity
            {
                EquityIssuerId = _other.Id,
                ReportDate = Q2,
                CurrentFilerCount = 1,
            },
            new StockQuarterlyActivity
            {
                EquityIssuerId = _other.Id,
                ReportDate = Q1,
                CurrentFilerCount = 50,
            }
        );
        await write.SaveChangesAsync();
    }

    private async Task AddTrackedLaneTrigger()
    {
        await using var write = Fixture.CreateDbContext();
        await write.Database.ExecuteSqlRawAsync(
            """
            CREATE TRIGGER "OwnershipLaneChange_Test"
                AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "StockQuarterlyActivity"
                FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('test_ownership_lane')
            """
        );
    }

    private async Task DropTrackedLaneTrigger()
    {
        await using var write = Fixture.CreateDbContext();
        await write.Database.ExecuteSqlRawAsync(
            """DROP TRIGGER "OwnershipLaneChange_Test" ON "StockQuarterlyActivity" """
        );
    }

    // A host's holder list with the start-up read, its side-by-side slots, and its own caches,
    // log and statement capture on every connection it opens.
    private sealed class StartupHarness : IAsyncDisposable
    {
        public StartupHarness(
            StockOwnershipReaderPostgresTests tests,
            ProbeLog probes = null,
            IHolderSourceContributor lane = null
        )
        {
            Probes = probes;
            Type[] trackedLanes =
                probes == null
                    ? []
                    : [typeof(TrackedProbeLane<ProbeA>), typeof(TrackedProbeLane<ProbeB>)];
            Services = tests.PartsServices(
                new HolderListReadSlots(HolderListReadSlots.DefaultCapacity),
                probes ?? new ProbeLog(),
                () => tests.Fixture.CreateDbContext(options => options.AddInterceptors(Statements)),
                services =>
                {
                    services.AddLogging();
                    services.AddSingleton<ILogger<StockOwnershipReader>>(Log);
                    services.AddSingleton(new HolderSourceRowsMemo(Rows));
                    if (lane != null)
                        services.TryAddEnumerable(
                            ServiceDescriptor.Singleton<IHolderSourceContributor>(lane)
                        );
                    services.AddHolderListStartupRead();
                },
                trackedLanes
            );
        }

        public ServiceProvider Services { get; }

        public ProbeLog Probes { get; }

        public StatementCapture Statements { get; } = new();

        public LogCapture Log { get; } = new();

        public MemoryCache Rows { get; } = new(new MemoryCacheOptions { SizeLimit = 24_000 });

        public MemoryCache Cache => (MemoryCache)Services.GetRequiredService<IMemoryCache>();

        public async Task<HolderListStartupOutcome> RunStartupRead()
        {
            var step = Services.GetRequiredService<HolderListStartupRead>();
            await step.StartAsync(CancellationToken.None);
            return await step.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        }

        // Passed as a read's after-load step, so only the reader's own statements are compared, and
        // its lanes wait for each other whatever this host read before.
        public Task StartOver()
        {
            Statements.Texts.Clear();
            Probes?.MeetAgain();
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            Rows.Dispose();
        }
    }

    // A probe lane whose rows the reader keeps across reads while its trigger stands.
    private sealed class TrackedProbeLane<TTag>(EquiblesFinancialDbContext db, ProbeLog log)
        : IChangeTrackedHolderSourceContributor
    {
        public string ChangeKey => "test_ownership_lane";

        public IReadOnlyList<string> ChangeTriggers { get; } = ["OwnershipLaneChange_Test"];

        public Task<IReadOnlyList<StockHolderRow>> Read(
            StockOwnershipScope scope,
            CancellationToken cancellationToken = default
        ) => new ProbeLane<TTag>(db, log).Read(scope, cancellationToken);
    }

    private sealed class FailingLane : IHolderSourceContributor
    {
        public Task<IReadOnlyList<StockHolderRow>> Read(
            StockOwnershipScope scope,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("The lane's source is unavailable.");
    }

    // The holder list through dependency injection as a host wires it, read in a request scope
    // whose issuer is loaded first; the write, if any, commits after that load.
    private async Task<StockOwnershipRead> ReadThrough(
        ServiceProvider services,
        Func<Task> afterLoad = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var request = services.CreateAsyncScope();
        var stock = await request
            .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
            .GetByIds([_nvda.Id])
            .SingleAsync(cancellationToken);
        if (afterLoad != null)
            await afterLoad();
        return await request
            .ServiceProvider.GetRequiredService<StockOwnershipReader>()
            .Read(stock, "NVDA", cancellationToken: cancellationToken);
    }

    private ServiceProvider PartsServices(
        HolderListReadSlots slots,
        ProbeLog probes,
        params Type[] probeLanes
    ) => PartsServices(slots, probes, Fixture.CreateDbContext, probeLanes);

    private ServiceProvider PartsServices(
        HolderListReadSlots slots,
        ProbeLog probes,
        Func<EquiblesFinancialDbContext> createContext,
        params Type[] probeLanes
    ) => PartsServices(slots, probes, createContext, configure: null, probeLanes);

    private ServiceProvider PartsServices(
        HolderListReadSlots slots,
        ProbeLog probes,
        Func<EquiblesFinancialDbContext> createContext,
        Action<IServiceCollection> configure,
        params Type[] probeLanes
    )
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => probes.NoteRequest(createContext()));
        services.AddScoped<InstitutionalHoldingRepository>();
        services.AddScoped<InstitutionalHolderRepository>();
        services.AddScoped<StockSplitRepository>();
        services.AddScoped<InsiderTransactionRepository>();
        services.AddScoped<NportFilingRepository>();
        services.AddScoped<FundSeriesRepository>();
        services.AddScoped<HolderListChangeRepository>();
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<StockCombinedQuarterService>();
        // Forks are admitted however slow the machine is, unless a test moves this clock.
        services.AddSingleton<TimeProvider>(new AdmissionClock(Today));
        var shares = Substitute.For<ISharesOutstandingProvider>();
        shares
            .GetCurrentSharesOutstanding(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(SharesOutstanding);
        services.AddSingleton(shares);
        services.AddSingleton(slots);
        services.AddSingleton(probes);
        foreach (var lane in probeLanes)
            services.TryAddEnumerable(
                ServiceDescriptor.Scoped(typeof(IHolderSourceContributor), lane)
            );
        configure?.Invoke(services);
        services.AddStockOwnership();
        return services.BuildServiceProvider();
    }

    // The first context is the request's; the forks', made after it, carry the interceptors.
    private Func<EquiblesFinancialDbContext> RequestThenForks(
        string connectionString,
        params IInterceptor[] onForks
    )
    {
        var contexts = 0;
        return () =>
        {
            var fork = Interlocked.Increment(ref contexts) > 1;
            var db = Fixture.CreateDbContext(options =>
            {
                if (fork)
                    options.AddInterceptors(onForks);
            });
            db.Database.SetConnectionString(connectionString);
            return db;
        };
    }

    private static async Task Reach(Func<bool> reached, string what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!reached())
        {
            if (Stopwatch.GetElapsedTime(started) > HangGuard)
                throw new InvalidOperationException($"This never happened: {what}.");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }
    }

    private static async Task WaitForCancellation(CancellationToken token)
    {
        await Task.Delay(HangGuard, token);
        throw new InvalidOperationException("The wait for admission was never cancelled.");
    }

    private static void ShouldHaveStartedOneDeadline(AdmissionClock clock)
    {
        var deadline = clock.Deadlines.Should().ContainSingle().Subject;
        deadline.DueIn.Should().Be(AdmissionBudget);
        deadline.Disposed.Should().BeTrue();
    }

    private static void ShouldHaveReadEachProbeOnce(ProbeLog probes) =>
        probes
            .Seen.Select(seen => seen.Probe)
            .Should()
            .BeEquivalentTo([typeof(ProbeA), typeof(ProbeB), typeof(ProbeC)]);

    private static void ShouldHaveReadOnOneConnection(ProbeLog probes)
    {
        ShouldHaveReadEachProbeOnce(probes);
        probes.Seen.Select(seen => seen.Pid).Distinct().Should().ContainSingle();
        probes.Seen.Select(seen => seen.Snapshot).Distinct().Should().ContainSingle();
    }

    private static void ShouldAnswerAlike(StockOwnershipRead read, StockOwnershipRead single)
    {
        Shape(read).Should().Equal(Shape(single));
        JsonSerializer
            .Serialize(read.Summary)
            .Should()
            .Be(JsonSerializer.Serialize(single.Summary));
    }

    private static List<(string, string, long, long?, decimal?)> Shape(StockOwnershipRead read) =>
        read
            .Rows.Select(row =>
                (
                    row.Source.ToString(),
                    row.Name,
                    row.Shares,
                    row.ChangeShares,
                    row.PercentOutstanding
                )
            )
            .ToList();

    private sealed class ProbeA;

    private sealed class ProbeB;

    private sealed class ProbeC;

    private sealed class ProbeD;

    // A pool of the test's own with one of its two connections taken. The request rents the other
    // and keeps it with its snapshot, so its forks find none. Its timeout outlasts every guard.
    private sealed class SmallPool(string connectionString) : IAsyncDisposable
    {
        private readonly NpgsqlConnection _held = new(connectionString);

        public string ConnectionString { get; } = connectionString;

        public static async Task<SmallPool> Open(string database)
        {
            var pool = new SmallPool(
                new NpgsqlConnectionStringBuilder(database)
                {
                    MaxPoolSize = 2,
                    Timeout = 120,
                    ApplicationName = Guid.NewGuid().ToString("N"),
                }.ToString()
            );
            await pool._held.OpenAsync();
            return pool;
        }

        // Idle connections would otherwise stay open and count against the shared server's limit.
        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearPool(_held);
            await _held.DisposeAsync();
        }
    }

    // What became of each fork's rental, with the token that bounded it. A cancelled rental is
    // neither opened nor failed: EF Core reports only errors, such as the pool's own timeout.
    private sealed class ForkConnectionProbe : DbConnectionInterceptor
    {
        private int _opened;

        public bool Reject { get; init; }

        public ConcurrentQueue<CancellationToken> Attempts { get; } = [];

        public ConcurrentQueue<Exception> Failures { get; } = [];

        public int Opened => _opened;

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            Attempts.Enqueue(cancellationToken);
            if (Reject)
                throw new NpgsqlException("The optional connection could not be rented.");
            return base.ConnectionOpeningAsync(connection, eventData, result, cancellationToken);
        }

        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _opened);
            return base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
        }

        public override Task ConnectionFailedAsync(
            DbConnection connection,
            ConnectionErrorEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Failures.Enqueue(eventData.Exception);
            return base.ConnectionFailedAsync(connection, eventData, cancellationToken);
        }
    }

    // What became of each fork's snapshot import, with the token that bounded it.
    private sealed class SnapshotImportProbe : DbCommandInterceptor
    {
        private int _imported;

        public bool Reject { get; init; }

        public Func<CancellationToken, Task> Importing { get; init; }

        public Func<Task> AfterImport { get; init; }

        public ConcurrentQueue<CancellationToken> Attempts { get; } = [];

        public ConcurrentQueue<Exception> Failures { get; } = [];

        public int Imported => _imported;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (IsImport(command))
            {
                Attempts.Enqueue(cancellationToken);
                if (Importing != null)
                    await Importing(cancellationToken);
                if (Reject)
                    command.CommandText = "SET TRANSACTION SNAPSHOT '00000000-00000000-0'";
            }
            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (IsImport(command))
            {
                Interlocked.Increment(ref _imported);
                if (AfterImport != null)
                    await AfterImport();
            }
            return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override Task CommandFailedAsync(
            DbCommand command,
            CommandErrorEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (IsImport(command))
                Failures.Enqueue(eventData.Exception);
            return base.CommandFailedAsync(command, eventData, cancellationToken);
        }

        private static bool IsImport(DbCommand command) =>
            command.CommandText.StartsWith("SET TRANSACTION SNAPSHOT", StringComparison.Ordinal);
    }

    // A lane recording the connection and snapshot it read in and the issuer it was handed.
    private sealed class ProbeLane<TTag>(EquiblesFinancialDbContext db, ProbeLog log)
        : IHolderSourceContributor
    {
        public async Task<IReadOnlyList<StockHolderRow>> Read(
            StockOwnershipScope scope,
            CancellationToken cancellationToken = default
        )
        {
            log.Enter();
            try
            {
                await Probe(scope, cancellationToken);
            }
            finally
            {
                log.Exit();
            }
            return [];
        }

        private async Task Probe(StockOwnershipScope scope, CancellationToken cancellationToken)
        {
            // One scalar, since an ad hoc entity type would have to satisfy the context's proxies.
            var sight = await db
                .Database.SqlQueryRaw<string>(
                    "SELECT pg_backend_pid()::text || '|' || pg_current_snapshot()::text AS \"Value\""
                )
                .SingleAsync(cancellationToken);
            var parts = sight.Split('|');
            log.Seen.Add(
                (
                    typeof(TTag),
                    int.Parse(parts[0], CultureInfo.InvariantCulture),
                    parts[1],
                    string.Join(",", scope.Stock.Securities.Select(security => security.Isin))
                )
            );
            if (log.AfterProbe != null)
                await log.AfterProbe(typeof(TTag), db, cancellationToken);
            await log.HoldRequest(db);
            await log.Hold(db, cancellationToken);
        }
    }

    private sealed class ProbeLog
    {
        private TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _gate = new();
        private Guid? _requestContext;
        private int _held;
        private int _arrived;
        private int _inFlight;

        public ConcurrentBag<(Type Probe, int Pid, string Snapshot, string Isins)> Seen { get; } =
        [];

        // How many probes must be reading at once before any returns; zero waits for none.
        public int Meeting { get; init; }

        // Runs once the probes have met, before any goes on to one more statement of its own.
        public Action OnceMet { get; init; }

        // Runs in the first probe the request itself reads. The phase's other probes stay queued
        // behind it, so a fork that starts late still finds work and asks for admission.
        public Func<Task> WhileRequestHolds { get; init; }

        public double SleepSeconds { get; init; }

        public Func<
            Type,
            EquiblesFinancialDbContext,
            CancellationToken,
            Task
        > AfterProbe { get; init; }

        public bool Met { get; private set; } = true;

        public int MaxInFlight { get; private set; }

        // The first context a host makes is its request's; the reader makes the forks' after it.
        public EquiblesFinancialDbContext NoteRequest(EquiblesFinancialDbContext db)
        {
            lock (_gate)
                _requestContext ??= db.ContextId.InstanceId;
            return db;
        }

        public async Task HoldRequest(EquiblesFinancialDbContext db)
        {
            if (
                WhileRequestHolds != null
                && db.ContextId.InstanceId == _requestContext
                && Interlocked.Exchange(ref _held, 1) == 0
            )
                await WhileRequestHolds();
        }

        public void MeetAgain()
        {
            _arrived = 0;
            _met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Enter()
        {
            lock (_gate)
            {
                MaxInFlight = Math.Max(MaxInFlight, ++_inFlight);
            }
        }

        public void Exit()
        {
            lock (_gate)
            {
                _inFlight--;
            }
        }

        public async Task Hold(EquiblesFinancialDbContext db, CancellationToken cancellationToken)
        {
            if (SleepSeconds > 0)
                await db.Database.ExecuteSqlAsync(
                    $"SELECT pg_sleep({SleepSeconds})",
                    cancellationToken
                );
            if (Meeting == 0)
                return;
            if (Interlocked.Increment(ref _arrived) == Meeting)
            {
                OnceMet?.Invoke();
                _met.TrySetResult();
            }
            var first = await Task.WhenAny(
                _met.Task,
                Task.Delay(TimeSpan.FromSeconds(10), cancellationToken)
            );
            if (first != _met.Task)
                Met = false;
            if (OnceMet != null)
                await db.Database.ExecuteSqlAsync($"SELECT 1", cancellationToken);
        }
    }

    private sealed class LogCapture : ILogger<StockOwnershipReader>
    {
        public List<string> Messages { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }

    private sealed class StatementCapture : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            // Side-by-side parts run statements on other threads.
            lock (Texts)
                Texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class StubLane(params StockHolderRow[] rows) : IHolderSourceContributor
    {
        public Task<IReadOnlyList<StockHolderRow>> Read(
            StockOwnershipScope scope,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<IReadOnlyList<StockHolderRow>>(rows);
    }

    private StockOwnershipReader Reader(
        IMemoryCache cache = null,
        bool foreignPrivateIssuer = false,
        IBeneficialOwnershipPurposeSource purposeSource = null,
        IReadOnlyList<IHolderSourceContributor> lanes = null,
        EquiblesFinancialDbContext context = null,
        DateOnly? today = null,
        Func<long> sharesOutstanding = null,
        bool withChangeLog = true,
        ILogger<StockOwnershipReader> logger = null,
        bool withQuarterBooks = false,
        HolderSourceRowsMemo rowMemo = null,
        ISharesOutstandingProvider shareProvider = null
    )
    {
        var db = context ?? DbContext;
        var memory = cache ?? new MemoryCache(new MemoryCacheOptions());
        var holdingRepository = new InstitutionalHoldingRepository(db);
        var holderRepository = new InstitutionalHolderRepository(db);
        var rollupReader = new HolderRollupReader(holderRepository);
        var changes = withChangeLog ? new HolderListChangeRepository(db) : null;
        var shares = Substitute.For<ISharesOutstandingProvider>();
        shares
            .GetCurrentSharesOutstanding(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(_ => sharesOutstanding?.Invoke() ?? SharesOutstanding);
        shares
            .IsForeignPrivateIssuer(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(foreignPrivateIssuer);
        return new StockOwnershipReader(
            [
                new Form13FContributor(
                    holdingRepository,
                    holderRepository,
                    memoryCache: memory,
                    quarterSummaries: withQuarterBooks
                        ? new Stock13FQuarterSummaryRepository(db)
                        : null
                ),
                new Schedule13DGContributor(holdingRepository),
                new InsiderContributor(new InsiderTransactionRepository(db), memoryCache: memory),
                new FundContributor(
                    new NportFilingRepository(db),
                    new FundSeriesRepository(db),
                    rollupReader,
                    changes,
                    rowMemo
                ),
                .. (lanes ?? []),
            ],
            holdingRepository,
            holderRepository,
            new StockSplitRepository(db),
            new StockCombinedQuarterService(holdingRepository, new StockSplitRepository(db)),
            rollupReader,
            memory,
            shareProvider ?? shares,
            new FixedTime(today ?? Today),
            purposeSource,
            changes,
            logger,
            rowMemo: rowMemo
        );
    }

    private async Task<HolderRollup> RollupOf(string cik)
    {
        await using var verify = Fixture.CreateDbContext();
        return await verify.Set<HolderRollup>().SingleOrDefaultAsync(rollup => rollup.Cik == cik);
    }

    private async Task Seed()
    {
        _nvda = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NVDA",
            Name: "NVIDIA Corp",
            Cik: "0001045810",
            Cusip: NvdaCusip
        );
        _other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OTHR",
            Name: "Other Corp",
            Cik: "0000000999",
            Cusip: "000000AA1"
        );
        DbContext.AddRange(_nvda, _other);

        var fmr = Holder("315066", "FMR LLC", "028-00451");
        var fmrCo = Holder("35368", "Fidelity Management & Research Co", "028-00450");
        var spunOut = Holder("777", "Spun Out Advisers", null);
        var blackRock = Holder("2012383", "BlackRock, Inc.", "028-24466");
        var russell = Holder("1692234", "Russell Investments", null);
        var familyOffice = Holder("1100", "Family Office Founder LLC", null);
        var activist = Holder("900", "Activist Partners", null);

        // 13F rows: FMR both quarters, Russell and the family office in Q2 only.
        Form13F(_nvda, fmr, Q1, 1_000_000);
        Form13F(_nvda, fmr, Q2, 1_200_000);
        Form13F(_nvda, russell, Q2, 50_000);
        Form13F(_nvda, familyOffice, Q2, 100_000);
        // 777 filed its own full 13F for Q2, on another stock.
        Form13F(_other, spunOut, Q2, 5_000);

        Filing(fmr, "fmr-q2", Q2);
        Filing(russell, "ru-q2", Q2);
        Filing(spunOut, "so-q2", Q2);
        // Shaped on Russell: its 13F lists BlackRock, Inc.'s file number and BlackRock never names it.
        OtherManager("ru-q2", 1, fileNumber: "028-24466");
        // FMR Co reports through FMR by its Q2 notice; 777 by a Q3 notice after its own Q2 13F.
        Notice("fmrco-q2", "35368", Q2, "000108281", ["315066"]);
        Notice("so-q3", "777", Q3, null, ["315066"]);

        Schedule(
            _nvda,
            fmrCo,
            FilingType.Schedule13G,
            new DateOnly(2025, 11, 1),
            400_000,
            "g-fmrco-1"
        );
        Schedule(
            _nvda,
            fmrCo,
            FilingType.Schedule13G,
            new DateOnly(2026, 8, 10),
            500_000,
            "g-fmrco-2"
        );
        Schedule(
            _nvda,
            blackRock,
            FilingType.Schedule13G,
            new DateOnly(2026, 7, 15),
            600_000,
            "g-br-1",
            ("BlackRock, Inc.", null, ReportingPersonTypes.ParentHoldingCompany, true)
        );
        Schedule(
            _nvda,
            spunOut,
            FilingType.Schedule13G,
            new DateOnly(2026, 8, 20),
            300_000,
            "g-so-1"
        );
        Schedule(
            _nvda,
            activist,
            FilingType.Schedule13D,
            new DateOnly(2025, 11, 3),
            200_000,
            "d-act-1",
            ("Activist Partners LP", "900", ReportingPersonTypes.Partnership, true),
            ("Activist GP LLC", "901", ReportingPersonTypes.Other, false)
        );

        var founder = Owner("1197647", "Jensen Founder");
        Form4(founder, new DateOnly(2026, 3, 1), 900_000, "f4-jf-1");
        Form4(founder, new DateOnly(2026, 9, 2), 800_000, "f4-jf-2");
        var familyInsider = Owner("1100", "Family Office Founder");
        Form4(familyInsider, new DateOnly(2026, 9, 10), 150_000, "f4-fo-1");

        AddFundReport("S000006037", "24238", 108281);
        Fund(
            "S000006037",
            "Fidelity Contrafund",
            new DateOnly(2026, 4, 30),
            60_000,
            isLatest: false
        );
        Fund(
            "S000006037",
            "Fidelity Contrafund",
            new DateOnly(2026, 7, 31),
            70_000,
            isLatest: true
        );

        await DbContext.SaveChangesAsync();
    }

    private InstitutionalHolder Holder(string cik, string name, string fileNumber)
    {
        var holder = new InstitutionalHolder
        {
            Cik = cik,
            Name = name,
            Form13FFileNumber = fileNumber,
        };
        DbContext.Add(holder);
        return holder;
    }

    private void Form13F(
        EquityIssuer stock,
        InstitutionalHolder holder,
        DateOnly quarter,
        long shares
    ) =>
        DbContext.Add(
            new InstitutionalHolding
            {
                EquityIssuerId = stock.Id,
                InstitutionalHolderId = holder.Id,
                ReportDate = quarter,
                FilingDate = quarter.AddDays(40),
                Shares = shares,
                Value = shares * 100,
                ShareType = ShareType.Shares,
                InvestmentDiscretion = InvestmentDiscretion.Sole,
                FilingType = FilingType.Form13F,
                AccessionNumber = $"13f-{holder.Cik}-{quarter:yyyyMMdd}",
            }
        );

    private void Filing(InstitutionalHolder holder, string accession, DateOnly quarter) =>
        DbContext.Add(
            new InstitutionalFiling
            {
                AccessionNumber = accession,
                InstitutionalHolderId = holder.Id,
                ReportDate = quarter,
                FilingDate = quarter.AddDays(40),
                FilingType = FilingType.Form13F,
                PositionCount = 1,
                TotalValue = 1_000_000L,
            }
        );

    private void OtherManager(string accession, int sequence, string fileNumber) =>
        DbContext.Add(
            new FilingOtherManager
            {
                AccessionNumber = accession,
                Direction = OtherManagerDirection.IncludedInReport,
                SequenceNumber = sequence,
                Form13FFileNumber = fileNumber,
            }
        );

    private void Notice(
        string accession,
        string filerCik,
        DateOnly quarter,
        string crd,
        string[] reporters
    )
    {
        var notice = new Form13FNotice
        {
            AccessionNumber = accession,
            FilerCik = filerCik,
            CrdNumber = crd,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            DataSetFileName = "01sep2026-30nov2026_form13f.zip",
        };
        for (var ordinal = 0; ordinal < reporters.Length; ordinal++)
            notice.Reporters.Add(
                new Form13FNoticeReporter
                {
                    Form13FNoticeId = notice.Id,
                    Ordinal = ordinal + 1,
                    Cik = reporters[ordinal],
                }
            );
        DbContext.Add(notice);
    }

    private void Schedule(
        EquityIssuer stock,
        InstitutionalHolder holder,
        FilingType type,
        DateOnly eventDate,
        long shares,
        string accession,
        params (string Name, string Cik, ReportingPersonTypes Types, bool Lead)[] persons
    )
    {
        DbContext.Add(
            new InstitutionalHolding
            {
                EquityIssuerId = stock.Id,
                InstitutionalHolderId = holder.Id,
                ReportDate = eventDate,
                FilingDate = eventDate.AddDays(10),
                Shares = shares,
                Value = 0,
                ShareType = ShareType.Shares,
                InvestmentDiscretion = InvestmentDiscretion.Sole,
                FilingType = type,
                AccessionNumber = accession,
            }
        );
        var filing = new BeneficialOwnershipFiling
        {
            AccessionNumber = accession,
            FilingType = type,
            FilingDate = eventDate.AddDays(10),
            DateOfEvent = eventDate,
            FilerCik = holder.Cik,
            IssuerCik = stock.Cik,
            IssuerCusip = NvdaCusip,
            Rules =
                type == FilingType.Schedule13G
                    ? Schedule13GRules.QualifiedInstitution
                    : Schedule13GRules.None,
        };
        for (var ordinal = 0; ordinal < persons.Length; ordinal++)
            filing.ReportingPersons.Add(
                new BeneficialOwnershipReportingPerson
                {
                    BeneficialOwnershipFilingId = filing.Id,
                    Ordinal = ordinal + 1,
                    Name = persons[ordinal].Name,
                    Cik = persons[ordinal].Cik,
                    Types = persons[ordinal].Types,
                    AggregateAmountOwned = shares,
                    PercentOfClass = 100m * shares / SharesOutstanding,
                    SoleVotingPower = persons[ordinal].Lead ? shares : 0,
                    SharedDispositivePower = shares,
                    IsLead = persons[ordinal].Lead,
                }
            );
        DbContext.Add(filing);
    }

    private InsiderOwner Owner(string cik, string name)
    {
        var owner = new InsiderOwner
        {
            OwnerCik = cik,
            Name = name,
            IsTenPercentOwner = true,
        };
        DbContext.Add(owner);
        return owner;
    }

    private void Form4(InsiderOwner owner, DateOnly date, long ownedAfter, string accession) =>
        DbContext.Add(
            new InsiderTransaction
            {
                EquityIssuerId = _nvda.Id,
                InsiderOwnerId = owner.Id,
                TransactionDate = date,
                FilingDate = date.AddDays(2),
                TransactionCode = TransactionCode.Sale,
                Shares = 100,
                PricePerShare = 50m,
                AcquiredDisposed = AcquiredDisposed.Disposed,
                SharesOwnedAfter = ownedAfter,
                OwnershipNature = OwnershipNature.Direct,
                SecurityTitle = "Common Stock",
                AccessionNumber = accession,
                SecurityKind = InsiderSecurityKind.NonDerivative,
            }
        );

    private void Fund(string seriesId, string name, DateOnly period, decimal balance, bool isLatest)
    {
        var filing = new NportFiling
        {
            RegistrantCik = "24238",
            RegistrantName = "Fidelity Contrafund Trust",
            AccessionNumber = $"nport-{seriesId}-{period:yyyyMMdd}",
            FilingDate = period.AddDays(55),
            SeriesId = seriesId,
            SeriesName = name,
            ReportPeriodDate = period,
            ReportPeriodEnd = new DateOnly(2026, 12, 31),
            ParserVersion = NportFiling.CurrentParserVersion,
        };
        filing.Holdings.Add(
            new NportHolding
            {
                NportFilingId = filing.Id,
                Name = "NVIDIA Corp",
                Cusip = NvdaCusip,
                Balance = balance,
                Units = FundContributor.SharesUnit,
                ValueUsd = balance * 100,
                PercentValue = 1.5m,
                PayoffProfile = "Long",
            }
        );
        DbContext.Add(filing);
        if (isLatest)
            DbContext.Add(
                new FundSeries
                {
                    IdentityKey = $"rc:24238:{seriesId}",
                    Slug = "fidelity-contrafund",
                    RegistrantCik = "24238",
                    SeriesId = seriesId,
                    SeriesName = name,
                    RegistrantName = filing.RegistrantName,
                    LatestReportPeriodDate = period,
                    LatestFilingDate = filing.FilingDate,
                    LatestNportFilingId = filing.Id,
                }
            );
    }

    private void IdlessFund(
        string registrantCik,
        string name,
        decimal balance,
        string cusip = NvdaCusip
    )
    {
        var period = Q3;
        var filing = new NportFiling
        {
            RegistrantCik = registrantCik,
            RegistrantName = name + " Trust",
            AccessionNumber = $"nport-{registrantCik}-{period:yyyyMMdd}",
            FilingDate = period.AddDays(55),
            SeriesId = "",
            SeriesName = name,
            ReportPeriodDate = period,
            ReportPeriodEnd = new DateOnly(2026, 12, 31),
            ParserVersion = NportFiling.CurrentParserVersion,
        };
        filing.Holdings.Add(
            new NportHolding
            {
                NportFilingId = filing.Id,
                Name = "NVIDIA Corp",
                Cusip = cusip,
                Balance = balance,
                Units = FundContributor.SharesUnit,
                ValueUsd = balance * 100,
                PercentValue = 1m,
                PayoffProfile = "Long",
            }
        );
        DbContext.Add(filing);
        DbContext.Add(
            new FundSeries
            {
                IdentityKey = $"rc:{registrantCik}",
                Slug = "fund-" + registrantCik,
                RegistrantCik = registrantCik,
                SeriesId = "",
                SeriesName = name,
                RegistrantName = filing.RegistrantName,
                LatestReportPeriodDate = period,
                LatestFilingDate = filing.FilingDate,
                LatestNportFilingId = filing.Id,
            }
        );
    }

    private void AddFundReport(string seriesId, string registrantCik, int crd)
    {
        var period = new DateOnly(2025, 12, 31);
        var accession = "ncen-" + seriesId;
        var report = new NCenRegistrantReport
        {
            AccessionNumber = accession,
            RegistrantCik = registrantCik,
            RegistrantName = "Registrant " + registrantCik,
            InvestmentCompanyType = "N-1A",
            FilingDate = period.AddMonths(2),
            ReportEndingPeriod = period,
        };
        var fund = new NCenFundReport
        {
            RegistrantReportId = report.Id,
            FundId = accession + "-F1",
            SeriesId = seriesId,
            FundName = "Fund " + seriesId,
            RegistrantCik = registrantCik,
            AccessionNumber = accession,
            FilingDate = report.FilingDate,
            ReportEndingPeriod = period,
        };
        fund.Advisers.Add(
            new NCenFundAdviser
            {
                FundReportId = fund.Id,
                Role = NCenAdviserRole.InvestmentAdviser,
                Name = "Adviser " + crd,
                Crd = crd,
            }
        );
        DbContext.AddRange(report, fund);
    }

    private sealed class FixedTime(DateOnly today) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new(today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }

    // The read's day, with timers that come due only as the test moves the clock.
    private sealed class AdmissionClock(DateOnly today) : TimeProvider
    {
        private TimeSpan _moved;

        public ConcurrentQueue<Deadline> Deadlines { get; } = [];

        public override DateTimeOffset GetUtcNow() => new FixedTime(today).GetUtcNow() + _moved;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var deadline = new Deadline(dueTime, _moved + dueTime, () => callback(state));
            Deadlines.Enqueue(deadline);
            return deadline;
        }

        public void Advance(TimeSpan by)
        {
            _moved += by;
            foreach (var deadline in Deadlines.Where(deadline => deadline.DueAt <= _moved))
                deadline.Fire();
        }
    }

    private sealed class Deadline(TimeSpan dueIn, TimeSpan dueAt, Action fire) : ITimer
    {
        private int _fired;

        public TimeSpan DueIn { get; } = dueIn;

        public TimeSpan DueAt { get; } = dueAt;

        public bool Disposed { get; private set; }

        public void Fire()
        {
            if (!Disposed && Interlocked.Exchange(ref _fired, 1) == 0)
                fire();
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) =>
            throw new NotSupportedException("A phase starts one deadline and never moves it.");

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
