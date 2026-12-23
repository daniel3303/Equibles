using System.Data.Common;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Links;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The reads of one exact listing of a fund trust: the 13F lane of the unified holder list and
/// the importer's read of a quarter's other holders. The trust's own
/// listing keeps a few rows under no ticker beside thousands of sibling-series rows, while most
/// rows of the table carry no ticker, so the planner expects thousands of own-listing rows and
/// answers a read an index covers from that index, through every filer or sibling series.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FundTrustOwnListingReadTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Primary = "TRST";
    private const string Sibling = "SER03";
    private const int Series = 30;
    private const int Holders = 60;

    // Enough rows under no ticker that visiting the expected own-listing rows costs more than a
    // covered walk: with them, the read without its row key plans on the quarter-slice index.
    private const int PlannedOrdinaryIssuers = 300;
    private const int OrdinaryIssuers = 40;
    private static readonly DateOnly Q1 = new(2026, 6, 30);
    private static readonly DateOnly Q2 = new(2026, 9, 30);

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        // The holdings worker's beat that lets the change log vouch for a cached read.
        await using var context = fixture.CreateDbContext();
        await new HolderListChangeRepository(context).Heartbeat();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Each stored label of the listing is one seek of the positions index, read inside it: a single
    // predicate for both labels walked the quarter of every sibling series.
    [Fact]
    public async Task Read_AFundTrustsOwnListing_SeeksEachLabelInsideThePositionsIndex()
    {
        var stock = await Seed(PlannedOrdinaryIssuers);
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await LoadIssuer(context, stock);

        var rows = await new Form13FContributor(
            new InstitutionalHoldingRepository(context),
            new InstitutionalHolderRepository(context)
        ).Read(Scope(issuer, Primary));

        // Holder 4 holds the listing in the newer quarter only and its other positions prove it
        // filed the older one, so its whole position is new; the option, principal and 13G rows
        // of the listing and every sibling series stay out.
        rows.OrderBy(row => row.Name)
            .Select(row => (row.Name, row.Shares, row.ChangeShares, row.Value, row.Detail))
            .Should()
            .Equal(
                ("Holder 00", 500, 100, 25_000, null),
                ("Holder 01", 551, 151, 27_550, null),
                ("Holder 02", 502, 102, 25_100, null),
                ("Holder 03", 503, 103, null, null),
                ("Holder 04", 504, 504, 25_200, null),
                ("Holder 05", 700, 300, 35_000, null)
            );
        rows.Should()
            .OnlyContain(row =>
                row.AsOf == Q2 && row.FilingDate == Q2.AddDays(40) && row.Country == "NY"
            );
        rows.Single(row => row.Name == "Holder 01").Accession.Should().StartWith("13f-");

        var command = capture
            .Commands.Should()
            .ContainSingle(c =>
                c.Text.Contains("\"InstitutionalHolding\"")
                && c.Text.Contains("\"ListedTicker\" IS NULL")
            )
            .Subject;
        var plan = await Explain(command);
        Regex
            .Matches(plan, "\"IX_InstitutionalHolding_\\w+\"")
            .Select(match => match.Value.Trim('"'))
            .Distinct()
            .Should()
            .Equal([HoldingsModuleConfiguration.StockQuarterPositionsIndex], plan);
        Regex
            .Matches(
                plan,
                $"Index Only Scan using \"{HoldingsModuleConfiguration.StockQuarterPositionsIndex}\""
            )
            .Should()
            .HaveCount(2, plan);
        Regex.Matches(plan, "Index Cond: .*\"ListedTicker\" IS NULL").Should().ContainSingle(plan);
        Regex.Matches(plan, "Index Cond: .*\"ListedTicker\" = ").Should().ContainSingle(plan);
    }

    // The importer judges a split-basis suspect by the quarter's other holders of the same listed
    // series. For a trust's unlabelled rows that read seeks the listing index, and it returns the
    // rows the covered read returned: the option, principal and 13G rows stay out.
    [Fact]
    public async Task ValuedSharePositionsOfListedSeries_SeeksATrustsUnlabelledRowsInTheListingIndex()
    {
        var stock = await Seed(PlannedOrdinaryIssuers);
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );

        var rows = await context
            .Set<InstitutionalHolding>()
            .AsNoTracking()
            .ValuedSharePositionsOfListedSeries(stock, null, Q2)
            .ToListAsync();

        var covered = await context
            .Set<InstitutionalHolding>()
            .AsNoTracking()
            .Where(h =>
                h.EquityIssuerId == stock
                && h.ReportDate == Q2
                && h.ListedTicker == null
                && h.FilingType == FilingType.Form13F
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
                && h.Shares > 0
                && h.FiledValue > 0
            )
            .Select(h => new { h.Shares, h.FiledValue })
            .ToListAsync();
        rows.Select(row => new { row.Shares, row.FiledValue }).Should().BeEquivalentTo(covered);
        rows.Select(row => row.Shares).Should().BeEquivalentTo([500L, 501, 502, 503, 504]);
        var plan = await Explain(capture.Commands[0]);
        Regex
            .Matches(plan, "\"IX_InstitutionalHolding_\\w+\"")
            .Select(match => match.Value.Trim('"'))
            .Distinct()
            .Should()
            .Equal([HoldingsModuleConfiguration.ListingQuarterIndex], plan);
    }

    // The one read returns what the two reads it replaces returned: the presented quarter's rows
    // and, summed in memory, each filer's shares per listed ticker in both quarters.
    [Theory]
    [InlineData(Primary, 7)]
    [InlineData(Sibling, Holders)]
    public async Task Get13FSharePositionsByListing_MatchesThePresentedAndTheSummedReads(
        string listedTicker,
        int presentedRows
    )
    {
        var stock = await Seed(OrdinaryIssuers);
        await using var context = fixture.CreateDbContext();
        var issuer = await LoadIssuer(context, stock);
        var repository = new InstitutionalHoldingRepository(context);
        DateOnly[] dates = [Q1, Q2];

        var rows = await repository
            .Get13FSharePositionsByListing(issuer, listedTicker, dates)
            .ToListAsync();

        var presented = await repository
            .Get13FByListing(issuer, listedTicker, Q2)
            .Where(h => h.ShareType == ShareType.Shares && h.OptionType == null)
            .Select(h => new
            {
                h.InstitutionalHolderId,
                h.ReportDate,
                h.ListedTicker,
                h.Shares,
                h.Value,
                Unvalued = h.ValuePending || h.ValueUnavailable,
                h.FilingDate,
                h.AccessionNumber,
                h.InstitutionalHolder.Cik,
                h.InstitutionalHolder.Name,
                h.InstitutionalHolder.StateOrCountry,
            })
            .ToListAsync();
        var summed = await repository
            .Get13FHistoryByListing(issuer, listedTicker)
            .Where(h =>
                dates.Contains(h.ReportDate)
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
            )
            .GroupBy(h => new
            {
                h.ReportDate,
                h.InstitutionalHolderId,
                h.ListedTicker,
            })
            .Select(g => new
            {
                g.Key.ReportDate,
                g.Key.InstitutionalHolderId,
                g.Key.ListedTicker,
                Shares = g.Sum(h => h.Shares),
            })
            .ToListAsync();

        presented.Should().HaveCount(presentedRows);
        rows.Where(row => row.ReportDate == Q2)
            .Select(row => new
            {
                row.InstitutionalHolderId,
                row.ReportDate,
                row.ListedTicker,
                row.Shares,
                row.Value,
                row.Unvalued,
                row.FilingDate,
                row.AccessionNumber,
                Cik = row.HolderCik,
                Name = row.HolderName,
                StateOrCountry = row.HolderStateOrCountry,
            })
            .Should()
            .BeEquivalentTo(presented);
        rows.GroupBy(row => new
            {
                row.ReportDate,
                row.InstitutionalHolderId,
                row.ListedTicker,
            })
            .Select(g => new
            {
                g.Key.ReportDate,
                g.Key.InstitutionalHolderId,
                g.Key.ListedTicker,
                Shares = g.Sum(row => row.Shares),
            })
            .Should()
            .BeEquivalentTo(summed);
    }

    // One listing's version moves with that listing's rows only: a sibling series' change leaves
    // it, so a trust's cached list survives the other series' filings.
    [Fact]
    public async Task ReadVersion_ASiblingSeriesChangeKeepsTheListingsVersion()
    {
        var stock = await Seed(OrdinaryIssuers);
        var before = await Version(stock, Primary);
        var sibling = await Version(stock, Sibling);

        await using (var write = fixture.CreateDbContext())
            await write
                .Set<InstitutionalHolding>()
                .Where(h => h.EquityIssuerId == stock && h.ListedTicker == Sibling)
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.Shares, h => h.Shares + 1));

        (await Version(stock, Primary)).Should().Be(before);
        (await Version(stock, Sibling)).Should().NotBe(sibling);
    }

    // Label convergence moving a row onto the listing changes the listing's version.
    [Fact]
    public async Task ReadVersion_ARowRelabelledOntoTheListingChangesItsVersion()
    {
        var stock = await Seed(OrdinaryIssuers);
        var before = await Version(stock, Primary);

        await using (var write = fixture.CreateDbContext())
            await write
                .Set<InstitutionalHolding>()
                .Where(h =>
                    h.EquityIssuerId == stock
                    && h.ListedTicker == Sibling
                    && h.ReportDate == Q2
                    && h.InstitutionalHolder.Cik == "8000000007"
                )
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.ListedTicker, Primary));

        (await Version(stock, Primary)).Should().NotBe(before);
    }

    // The reader keeps the listing's cached list through a sibling series' change and replaces it
    // once a row is relabelled onto the listing; a fresh read is complete, a cached one is not.
    [Fact]
    public async Task Read_AListingsCachedListOutlivesASiblingsChangeAndNotItsOwn()
    {
        var stock = await Seed(OrdinaryIssuers);
        var cache = new MemoryCache(new MemoryCacheOptions());
        (await ReadList(stock, cache)).Complete.Should().BeTrue();

        await using (var write = fixture.CreateDbContext())
            await write
                .Set<InstitutionalHolding>()
                .Where(h => h.EquityIssuerId == stock && h.ListedTicker == Sibling)
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.Shares, h => h.Shares + 1));
        (await ReadList(stock, cache)).Complete.Should().BeFalse();

        await using (var write = fixture.CreateDbContext())
            await write
                .Set<InstitutionalHolding>()
                .Where(h =>
                    h.EquityIssuerId == stock
                    && h.ListedTicker == Sibling
                    && h.ReportDate == Q2
                    && h.InstitutionalHolder.Cik == "8000000007"
                )
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.ListedTicker, Primary));
        (await ReadList(stock, cache)).Complete.Should().BeTrue();
    }

    private async Task<StockOwnershipRead> ReadList(Guid stock, IMemoryCache cache)
    {
        await using var context = fixture.CreateDbContext();
        var issuer = await LoadIssuer(context, stock);
        var holdings = new InstitutionalHoldingRepository(context);
        var holders = new InstitutionalHolderRepository(context);
        var splits = new StockSplitRepository(context);
        return await new StockOwnershipReader(
            [new Form13FContributor(holdings, holders, memoryCache: cache)],
            holdings,
            holders,
            splits,
            new StockCombinedQuarterService(holdings, splits),
            new HolderRollupReader(holders),
            cache,
            timeProvider: new FixedTime(Q2.AddDays(60)),
            changeRepository: new HolderListChangeRepository(context)
        ).Read(issuer, Primary);
    }

    private async Task<string> Version(Guid stock, string listedTicker)
    {
        await using var context = fixture.CreateDbContext();
        var issuer = await LoadIssuer(context, stock);
        // The change digests vouch for nothing until a holdings worker of this release beats.
        var changes = new HolderListChangeRepository(context);
        await changes.Heartbeat();
        return await new Form13FContributor(
            new InstitutionalHoldingRepository(context),
            new InstitutionalHolderRepository(context),
            changeRepository: changes
        ).ReadVersion(Scope(issuer, listedTicker));
    }

    private static StockOwnershipScope Scope(EquityIssuer issuer, string listedTicker) =>
        new()
        {
            Stock = issuer,
            ListedTicker = listedTicker,
            ExactListing = true,
            Anchor = new StockQuarterAnchor { ReportDate = Q2, PreviousReportDate = Q1 },
            Today = Q2.AddDays(60),
        };

    private static Task<EquityIssuer> LoadIssuer(DbContext context, Guid stock) =>
        context
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .SingleAsync(row => row.Id == stock);

    // A trust whose thirty series every holder holds in both quarters, the given number of
    // ordinary companies every holder holds under no ticker, and the trust's own listing. Holders
    // 0 to 3 and 5 held 400 shares under no ticker in the older quarter; in the newer one holders
    // 0 to 4 hold 500 and up under no ticker (holder 1 also 50 under the listing's ticker, holder
    // 3 unvalued) and holder 5 holds 700 under the ticker. Holder 2 adds a put, holder 3 a
    // principal amount and holder 4 a Schedule 13G dated at the quarter end.
    private async Task<Guid> Seed(int ordinaryIssuers)
    {
        await using var context = fixture.CreateDbContext();
        EquityIssuer trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: Primary,
            Name: "Series Trust",
            Cik: "0000000778",
            ReferenceTickers: [Primary]
        );
        context.Add(trust);
        var holders = Enumerable
            .Range(0, Holders)
            .Select(h => new InstitutionalHolder
            {
                Cik = $"8{h:D9}",
                Name = $"Holder {h:D2}",
                StateOrCountry = "NY",
            })
            .ToList();
        context.AddRange(holders);
        DateOnly[] quarters = [Q1, Q2];
        foreach (var quarter in quarters)
        {
            foreach (var holder in holders)
            {
                for (var series = 1; series <= Series; series++)
                    context.Add(Holding(trust, holder, $"SER{series:D2}", quarter, 1_000));
            }
        }
        for (var company = 0; company < ordinaryIssuers; company++)
        {
            EquityIssuer ordinary = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: $"ORD{company:D3}",
                Name: $"Ordinary {company:D3}",
                Cik: $"{1000 + company:D10}"
            );
            context.Add(ordinary);
            foreach (var quarter in quarters)
            {
                foreach (var holder in holders)
                    context.Add(Holding(ordinary, holder, null, quarter, 1_000));
            }
        }
        foreach (var h in new[] { 0, 1, 2, 3, 5 })
            context.Add(Holding(trust, holders[h], null, Q1, 400));
        for (var h = 0; h <= 4; h++)
            context.Add(Holding(trust, holders[h], null, Q2, 500 + h));
        context.Add(Holding(trust, holders[1], Primary, Q2, 50));
        context.Add(Holding(trust, holders[5], Primary, Q2, 700));
        context
            .ChangeTracker.Entries<InstitutionalHolding>()
            .Single(entry =>
                entry.Entity.EquityIssuerId == trust.Id
                && entry.Entity.InstitutionalHolderId == holders[3].Id
                && entry.Entity.ReportDate == Q2
                && entry.Entity.ListedTicker == null
            )
            .Entity.ValuePending = true;
        var put = Holding(trust, holders[2], null, Q2, 9_000);
        put.OptionType = OptionType.Put;
        var principal = Holding(trust, holders[3], null, Q2, 8_000);
        principal.ShareType = ShareType.Principal;
        var disclosure = Holding(trust, holders[4], null, Q2, 7_000);
        disclosure.FilingType = FilingType.Schedule13G;
        disclosure.AccessionNumber = $"13g-{holders[4].Cik}";
        context.AddRange(put, principal, disclosure);
        await context.SaveChangesAsync();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        // Testcontainers runs Postgres with synchronous_commit off; the checkpoint flushes the
        // seed's commit record so VACUUM can mark the pages all-visible for an index-only scan.
        await using (var checkpoint = new NpgsqlCommand("CHECKPOINT;", connection))
            await checkpoint.ExecuteNonQueryAsync();
        await using (
            var vacuum = new NpgsqlCommand("VACUUM (ANALYZE) \"InstitutionalHolding\";", connection)
        )
            await vacuum.ExecuteNonQueryAsync();
        // The filers are counted too: left at an emptied table's statistics, the planner drives
        // the join from one expected filer and never weighs the listing read on its own.
        await using var analyze = new NpgsqlCommand("ANALYZE \"InstitutionalHolder\";", connection);
        await analyze.ExecuteNonQueryAsync();
        return trust.Id;
    }

    private static InstitutionalHolding Holding(
        EquityIssuer issuer,
        InstitutionalHolder holder,
        string listedTicker,
        DateOnly reportDate,
        long shares
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InstitutionalHolderId = holder.Id,
            ListedTicker = listedTicker,
            ReportDate = reportDate,
            FilingDate = reportDate.AddDays(40),
            FilingType = FilingType.Form13F,
            Shares = shares,
            Value = 50 * shares,
            FiledValue = 50 * shares,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"13f-{holder.Cik}-{reportDate:yyyyMMdd}",
        };

    // Index-only scans stay available, as in production, so the plan is the planner's own choice
    // between a covered walk of an issuer-keyed index and a seek of the listing index.
    private async Task<string> Explain(CapturedCommand command)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (
            var settings = new NpgsqlCommand(
                "SET enable_seqscan = off; SET max_parallel_workers_per_gather = 0;",
                connection
            )
        )
        {
            await settings.ExecuteNonQueryAsync();
        }
        await using var explain = new NpgsqlCommand("EXPLAIN " + command.Text, connection);
        foreach (var parameter in command.Parameters)
        {
            explain.Parameters.Add(parameter.Clone());
        }
        await using var reader = await explain.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }
        return string.Join('\n', lines);
    }

    private sealed class FixedTime(DateOnly today) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new(today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }

    private sealed record CapturedCommand(string Text, List<NpgsqlParameter> Parameters);

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<CapturedCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(
                new CapturedCommand(
                    command.CommandText,
                    command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList()
                )
            );
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
