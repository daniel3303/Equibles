using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// FINRA reports the short interest of foreign companies' US over-the-counter lines in the same
/// file as every US listing. Those lines store a country of their own, outside every US ticker map,
/// so the importer files them through <see cref="OverTheCounterLineRule"/>. The NSRGY and
/// RHHBY figures are FINRA's for the 2026-11-30 settlement.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ShortInterestImportServiceOverTheCounterTests : ParadeDbMcpTestBase
{
    // Past the correction lookback, so the import asks FINRA only for what a date lacks.
    private static readonly DateOnly Older = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-60);

    private readonly OverTheCounterUnlistedLines _unlisted = new();

    public ShortInterestImportServiceOverTheCounterTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Import_FilesForeignOverTheCounterLinesBesideTheUsListings()
    {
        var us = Us("HAVE");
        var nestle = OverTheCounter("NSRGY");
        var roche = OverTheCounter("RHHBY");
        var canadian = OverTheCounter("CDNAF");
        var notListed = OverTheCounter("CYSNF");
        var unverified = OverTheCounter("LEGCY", EquityIdentityState.Legacy);
        await Save();
        var client = NewDate(
            Older,
            Record("HAVE", 10, "NMS"),
            Record("NSRGY", 299_296, "OTC"),
            Record("RHHBY", 3_366_526, "OTC"),
            Record("CDNAF", 40, "OTC"),
            Record("LEGCY", 50, "OTC")
        );

        await Import(client);

        var rows = await Rows();
        rows[us].Should().Be(("HAVE", 10));
        rows[nestle].Should().Be(("NSRGY", 299_296));
        rows[roche].Should().Be(("RHHBY", 3_366_526));
        rows[canadian].Should().Be(("CDNAF", 40));
        rows.Should().NotContainKey(notListed).And.NotContainKey(unverified);
    }

    // An exchange-listed row of the same symbol is another security, and FINRA's compressed class
    // spelling is never tried for a line outside the US directory.
    [Fact]
    public async Task Import_FilesOnlyAnExactSymbolOfTheOverTheCounterClass()
    {
        Us("HAVE");
        OverTheCounter("NMSCL");
        OverTheCounter("CLS-A");
        await Save();

        await Import(
            NewDate(
                Older,
                Record("HAVE", 1, "NMS"),
                Record("NMSCL", 2, "NMS"),
                Record("CLSA", 3, "OTC")
            )
        );

        (await Rows()).Should().ContainSingle();
    }

    // SEC filers' lines carry the over-the-counter class too, so the class settles no contest: any
    // spelling an active US listing holds stays that listing's, even one two filers contest and one
    // the ticker filter leaves out.
    [Fact]
    public async Task Import_LeavesASymbolAnyActiveUsListingHolds()
    {
        var exact = Us("EXACT");
        var classShare = Us("DUAL-B");
        Us("TWICE");
        Us("TWICE");
        var line = OverTheCounter("EXACT");
        var compressed = OverTheCounter("DUALB");
        var ambiguous = OverTheCounter("TWICE");
        await Save();
        ShortInterestRecord[] records =
        [
            Record("EXACT", 1, "OTC"),
            Record("DUALB", 2, "OTC"),
            Record("TWICE", 3, "OTC"),
        ];

        await Import(NewDate(Older, records), "DUALB", "TWICE");
        (await Rows()).Should().BeEmpty("the holders stand outside the filter and keep the symbol");

        await Import(NewDate(Older, records));

        var rows = await Rows();
        rows[exact].Should().Be(("EXACT", 1));
        rows[classShare].Should().Be(("DUAL-B", 2));
        rows.Should()
            .NotContainKey(line)
            .And.NotContainKey(compressed)
            .And.NotContainKey(ambiguous);
    }

    [Fact]
    public async Task Import_AFormerSymbolSpanTakesTheRecordOnlyOnTheDatesItCovers()
    {
        var renamed = Us("NEWUS");
        var line = OverTheCounter("RECYC");
        DbContext.Add(
            new EquityListingFormerSymbol
            {
                EquityListingId = renamed,
                Ticker = "RECYC",
                HeldFrom = Older.AddDays(-400),
                HeldThrough = Older.AddDays(-1),
                EvidenceSource = ListingFormerSymbolService.EvidenceSource,
            }
        );
        await Save();
        var held = Older.AddDays(-15);
        var client = Substitute.For<IFinraClient>();
        client.GetShortInterestSettlementDates().Returns([Older, held]);
        client
            .GetShortInterest(Older)
            .Returns([Record("NEWUS", 1, "OTC"), Record("RECYC", 2, "OTC")]);
        client.GetShortInterest(held).Returns([Record("RECYC", 3, "OTC")]);

        await Import(client);

        (await Rows(Older))[line].Should().Be(("RECYC", 2));
        (await Rows(Older))[renamed].Should().Be(("NEWUS", 1));
        (await Rows(held)).Should().ContainSingle();
        (await Rows(held))[renamed].Should().Be(("RECYC", 3));
    }

    // A US listing withdrawn since keeps the rows filed while it traded under the symbol: the
    // record of such a date never files a second time under the line that carries the symbol now.
    [Theory]
    [InlineData("RECYC", "RECYC")]
    [InlineData("DUAL-B", "DUALB")]
    public async Task Import_ARecycledSymbol_LeavesTheDatesAWithdrawnUsListingHolds(
        string withdrawnTicker,
        string symbol
    )
    {
        var us = Us("HAVE");
        var withdrawn = Us(withdrawnTicker, active: false);
        var line = OverTheCounter(symbol);
        await Save();
        var earlier = Older.AddDays(-15);
        Store(us, "HAVE", Older);
        Store(us, "HAVE", earlier);
        Store(withdrawn, withdrawnTicker, earlier);
        await Save();
        var client = Stored();
        client
            .GetShortInterest(Arg.Any<DateOnly>(), Arg.Any<IReadOnlyList<string>>())
            .Returns([Record(symbol, 7, "OTC")]);

        await Import(client);

        (await Rows(Older))[line].Should().Be((symbol, 7));
        (await Rows(earlier)).Should().NotContainKey(line);
        await client.DidNotReceive().GetShortInterest(earlier, Arg.Any<IReadOnlyList<string>>());
    }

    // History fills on the gap retry of dates already stored, and only the missing symbols are
    // asked for.
    [Fact]
    public async Task Import_AStoredDate_AsksForTheMissingLineAndUpdatesNothingElse()
    {
        var us = Us("HAVE");
        var line = OverTheCounter("NSRGY");
        await Save();
        Store(us, "HAVE", Older);
        await Save();
        var client = Stored();
        IReadOnlyList<string> requested = null;
        client
            .GetShortInterest(Older, Arg.Any<IReadOnlyList<string>>())
            .Returns(call =>
            {
                requested = call.Arg<IReadOnlyList<string>>();
                return [Record("NSRGY", 299_296, "OTC")];
            });

        await Import(client);

        requested.Should().Equal("NSRGY");
        (await Rows(Older))[line].Should().Be(("NSRGY", 299_296));
        await client.DidNotReceive().GetShortInterest(Arg.Any<DateOnly>());
    }

    // The date keeps its filtered read although the lines no longer fit in one filter.
    [Fact]
    public async Task Import_LinesThatWouldPassTheFilterLimit_AreAskedForOnTheirOwn()
    {
        var us = Us("HAVE");
        // A class share is asked for under three spellings, so 1,666 of them and two more fill the limit.
        var names = Enumerable.Range(0, 1666).Select(i => $"C{i:D4}-A").ToList();
        foreach (var name in names)
            Us(name);
        Us("FILLA");
        Us("FILLB");
        OverTheCounter("NSRGY");
        await Save();
        Store(us, "HAVE", Older);
        await Save();
        var client = Stored();
        var requests = new List<IReadOnlyList<string>>();
        client
            .GetShortInterest(Older, Arg.Any<IReadOnlyList<string>>())
            .Returns(call =>
            {
                requests.Add(call.Arg<IReadOnlyList<string>>());
                return new List<ShortInterestRecord>();
            });

        await Import(client);

        requests.Select(request => request.Count).Should().Equal(5_000, 1);
        requests[1].Should().Equal("NSRGY");
        await client.DidNotReceive().GetShortInterest(Arg.Any<DateOnly>());
    }

    [Fact]
    public async Task Import_ACorrectionUpdatesTheLinesRowInPlace()
    {
        var us = Us("HAVE");
        var line = OverTheCounter("NSRGY");
        await Save();
        var recent = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-14);
        Store(us, "HAVE", recent);
        Store(line, "NSRGY", recent);
        await Save();
        var id = await DbContext
            .Set<ShortInterest>()
            .Where(row => row.EquityListingId == line)
            .Select(row => row.Id)
            .SingleAsync();
        var client = Stored();
        client
            .GetShortInterest(recent)
            .Returns([Record("HAVE", 1, "NMS"), Record("NSRGY", 299_296, "OTC")]);

        await Import(client);
        await Import(client);

        await using var verify = Fixture.CreateDbContext();
        var row = await verify.Set<ShortInterest>().SingleAsync(row => row.EquityListingId == line);
        row.Id.Should().Be(id);
        row.CurrentShortPosition.Should().Be(299_296);
    }

    [Theory]
    [InlineData(true, "TESTA")]
    [InlineData(false, "TESTB")]
    public async Task Import_CorrectionLeavesMarkedOrDifferentlyFiledRowsIntact(
        bool marked,
        string filedTicker
    )
    {
        var us = Us("TESTX");
        var line = OverTheCounter("TESTA");
        var recent = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-14);
        await Save();
        Store(us, "TESTX", recent);
        Store(line, filedTicker, recent);
        await DbContext.SaveChangesAsync();
        var original = await DbContext
            .Set<ShortInterest>()
            .SingleAsync(row => row.EquityListingId == line);
        original.CurrentShortPosition = 15;
        if (marked)
            original.OtcExtensionId = Guid.NewGuid();
        var marker = original.OtcExtensionId;
        await Save();
        var client = Stored();
        client
            .GetShortInterest(recent)
            .Returns([Record("TESTX", 5, "NMS"), Record("TESTA", 30, "OTC")]);

        await Import(client);

        await client.Received(1).GetShortInterest(recent);
        await using var verify = Fixture.CreateDbContext();
        var after = await verify
            .Set<ShortInterest>()
            .SingleAsync(row => row.EquityListingId == line);
        after.ListedTicker.Should().Be(filedTicker);
        after.CurrentShortPosition.Should().Be(15);
        after.OtcExtensionId.Should().Be(marker);
        (await verify.Set<ShortInterest>().SingleAsync(row => row.EquityListingId == us))
            .CurrentShortPosition.Should()
            .Be(5);
    }

    [Fact]
    public async Task Import_FilteredToALine_TracksThatLineAlone()
    {
        Us("HAVE");
        var line = OverTheCounter("NSRGY");
        OverTheCounter("RHHBY");
        await Save();
        var records = new[]
        {
            Record("HAVE", 1, "NMS"),
            Record("NSRGY", 299_296, "OTC"),
            Record("RHHBY", 3, "OTC"),
        };

        await Import(NewDate(Older, records), "NSRGY");

        var rows = await Rows();
        rows.Should().ContainSingle();
        rows[line].Should().Be(("NSRGY", 299_296));
    }

    // The first answer of an empty store names only lines: the US market's own rows for the date are
    // still to come, and every market-wide read would be dated by it.
    [Fact]
    public async Task Import_AnAnswerWithoutAnyUsListing_OpensNoSettlementDateInAnEmptyStore()
    {
        Us("HAVE");
        OverTheCounter("NSRGY");
        await Save();

        await Import(NewDate(Older, Record("NSRGY", 1, "OTC")));

        (await Rows()).Should().BeEmpty();
    }

    // The newest stored date dates every market-wide read, so these lines never open one, whichever
    // tickers the import is filtered to; a date another listing already dated takes them.
    [Theory]
    [InlineData]
    [InlineData("NSRGY")]
    public async Task Import_ALineAlone_OpensNoSettlementDateTheUsMarketHasNot(
        params string[] filter
    )
    {
        var us = Us("HAVE");
        var line = OverTheCounter("NSRGY");
        await Save();
        Store(us, "HAVE", Older);
        await Save();
        var next = Older.AddDays(15);
        var client = Stored();
        client.GetShortInterestSettlementDatesAfter(Older).Returns([next]);
        client.GetShortInterest(next).Returns([Record("NSRGY", 1, "OTC")]);
        List<ShortInterestRecord> older = [Record("NSRGY", 2, "OTC")];
        client.GetShortInterest(Older).Returns(older);
        client.GetShortInterest(Older, Arg.Any<IReadOnlyList<string>>()).Returns(older);

        await Import(client, filter);

        (await Rows(next)).Should().BeEmpty();
        (await Rows(Older))[line].Should().Be(("NSRGY", 2));
    }

    // FINRA does not list every line, and a settlement past the correction window gains none: its
    // silence is an answer until another line may take the date.
    [Fact]
    public async Task Import_ALineFinraDoesNotList_IsAskedForAgainOnlyWhenTheLinesChange()
    {
        var us = Us("HAVE");
        OverTheCounter("CYSNF");
        await Save();
        Store(us, "HAVE", Older);
        await Save();
        var client = Stored();
        var requests = new List<IReadOnlyList<string>>();
        client
            .GetShortInterest(Older, Arg.Any<IReadOnlyList<string>>())
            .Returns(call =>
            {
                requests.Add(call.Arg<IReadOnlyList<string>>());
                return new List<ShortInterestRecord>();
            });

        await Import(client);
        await Import(client);

        requests.Should().ContainSingle().Which.Should().Equal("CYSNF");

        OverTheCounter("NSRGY");
        await Save();
        await Import(client);

        requests.Should().HaveCount(2);
        requests[1].Should().BeEquivalentTo("CYSNF", "NSRGY");
    }

    // Only a completed answer without the line's record is FINRA's word that it does not list it: a
    // record of another market class was sent and refused, and a failed request said nothing.
    [Fact]
    public async Task Import_ARefusedRecordOrAFailedRequest_IsAskedForAgain()
    {
        var us = Us("HAVE");
        OverTheCounter("NMSCL");
        await Save();
        Store(us, "HAVE", Older);
        await Save();
        var client = Stored();
        var requests = 0;
        client
            .GetShortInterest(Older, Arg.Any<IReadOnlyList<string>>())
            .Returns<List<ShortInterestRecord>>(_ =>
                ++requests == 1
                    ? throw new HttpRequestException("reset")
                    : [Record("NMSCL", 2, "NMS")]
            );

        await Import(client);
        await Import(client);
        await Import(client);

        requests.Should().Be(3);
        (await Rows()).Should().ContainSingle();
    }

    // FINRA names a line by symbol alone, so only the dates on which the line's own identifier had
    // the symbol to itself are filed: an earlier holder's rows are another security's.
    [Fact]
    public async Task Import_FilesALineOnlyFromTheDayItsIdentifierHadTheSymbolToItself()
    {
        Us("HAVE");
        var sole = OverTheCounter("SOLED", cusip: "111111111");
        Settled("111111111", "SOLED", Older, Older.AddDays(20));
        var early = OverTheCounter("EARLY", cusip: "222222222");
        Settled("222222222", "EARLY", Older.AddDays(1), Older.AddDays(20));
        var overlap = OverTheCounter("OVERL", cusip: "333333333");
        Settled("333333333", "OVERL", Older.AddDays(-30), Older.AddDays(20));
        Settled("333333999", "OVERL", Older.AddDays(-90), Older);
        var competing = OverTheCounter("COMPT", cusip: "444444444");
        Settled("444444444", "COMPT", Older.AddDays(-30), Older.AddDays(20));
        Settled("444444999", "COMPT", Older.AddDays(5), Older.AddDays(20));
        var unseen = OverTheCounter("NOSPN", cusip: "555555555");
        Settled("555555999", "NOSPN", Older.AddDays(-90), Older.AddDays(-60));
        await Save();
        var next = Older.AddDays(1);
        ShortInterestRecord[] records =
        [
            Record("HAVE", 1, "NMS"),
            Record("SOLED", 2, "OTC"),
            Record("EARLY", 3, "OTC"),
            Record("OVERL", 4, "OTC"),
            Record("COMPT", 5, "OTC"),
            Record("NOSPN", 6, "OTC"),
        ];
        var client = Substitute.For<IFinraClient>();
        client.GetShortInterestSettlementDates().Returns([next, Older]);
        client.GetShortInterest(Arg.Any<DateOnly>()).Returns(_ => [.. records]);

        await Import(client);

        var first = await Rows(Older);
        first.Should().HaveCount(2).And.ContainKey(sole);
        var second = await Rows(next);
        second.Should().HaveCount(4).And.ContainKeys(sole, early, overlap);
        second.Should().NotContainKey(competing).And.NotContainKey(unseen);
    }

    // A date before a line's start is never asked for again, or each cycle would repeat the request.
    [Fact]
    public async Task Import_AStoredDateBeforeALinesStart_IsNotAskedFor()
    {
        var us = Us("HAVE");
        OverTheCounter("LATER", cusip: "111111111");
        Settled("111111111", "LATER", Older.AddDays(1), Older.AddDays(20));
        OverTheCounter("NOSPN", cusip: "222222222");
        await Save();
        Store(us, "HAVE", Older);
        await Save();
        var client = Stored();

        await Import(client);

        await client
            .DidNotReceive()
            .GetShortInterest(Arg.Any<DateOnly>(), Arg.Any<IReadOnlyList<string>>());
        await client.DidNotReceive().GetShortInterest(Arg.Any<DateOnly>());
    }

    [Fact]
    public async Task Import_StoresWhetherFinraFlagsASplitInTheCycle()
    {
        Us("HAVE");
        var split = OverTheCounter("SPLIT");
        var plain = OverTheCounter("PLAIN");
        await Save();
        var flagged = Record("SPLIT", 2, "OTC");
        flagged.StockSplitFlag = "S";

        await Import(NewDate(Older, Record("HAVE", 1, "NMS"), flagged, Record("PLAIN", 3, "OTC")));

        await using var verify = Fixture.CreateDbContext();
        var flags = await verify
            .Set<ShortInterest>()
            .ToDictionaryAsync(row => row.EquityListingId, row => row.SplitInCycle);
        flags[split].Should().BeTrue();
        flags[plain].Should().BeFalse();
    }

    // The volume markers are keyed by this hash, so a line entering it would re-import every date.
    [Fact]
    public async Task VolumeScope_IsUnchangedByTheOverTheCounterLines()
    {
        Us("HAVE");
        Us("DUAL-B");
        await Save();
        var before = await VolumeScope();

        OverTheCounter("NSRGY");
        await Save();

        (await VolumeScope()).Should().Be(before);
    }

    private async Task<string> VolumeScope()
    {
        var (lines, _) = await new TickerMapService(Scope()).BuildUnfilteredNativeListed(
            CancellationToken.None,
            StringComparer.Ordinal
        );
        return FinraImportScope.ResolveListingImportScope(lines, []);
    }

    private Guid Us(string ticker, bool active = true) =>
        OverTheCounterLineSeed.Us(DbContext, ticker, active);

    private Guid OverTheCounter(
        string ticker,
        EquityIdentityState state = EquityIdentityState.Verified,
        string cusip = null
    ) => OverTheCounterLineSeed.Line(DbContext, ticker, state, cusip);

    private void Settled(string cusip, string symbol, DateOnly first, DateOnly last) =>
        OverTheCounterLineSeed.Settled(DbContext, cusip, symbol, first, last);

    private void Store(Guid listingId, string ticker, DateOnly date) =>
        OverTheCounterLineSeed.Row(DbContext, listingId, ticker, date);

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task<Dictionary<Guid, (string Ticker, long Position)>> Rows(DateOnly? date = null)
    {
        await using var verify = Fixture.CreateDbContext();
        var rows = await verify
            .Set<ShortInterest>()
            .AsNoTracking()
            .Where(row => row.SettlementDate == (date ?? Older))
            .ToListAsync();
        return rows.ToDictionary(
            row => row.EquityListingId,
            row => (row.ListedTicker, row.CurrentShortPosition)
        );
    }

    private static ShortInterestRecord Record(string symbol, long position, string marketClass) =>
        new()
        {
            Symbol = symbol,
            CurrentShortPosition = position,
            MarketClassCode = marketClass,
        };

    // An empty store whose only settlement FINRA answers with these records.
    private static IFinraClient NewDate(DateOnly date, params ShortInterestRecord[] records)
    {
        var client = Substitute.For<IFinraClient>();
        client.GetShortInterestSettlementDates().Returns([date]);
        client.GetShortInterest(date).Returns([.. records]);
        return client;
    }

    // A store whose dates are all known: FINRA publishes no other.
    private static IFinraClient Stored()
    {
        var client = Substitute.For<IFinraClient>();
        client.GetShortInterestSettlementDatesAfter(Arg.Any<DateOnly>()).Returns([]);
        client
            .GetShortInterestSettlementDatesBetween(Arg.Any<DateOnly>(), Arg.Any<DateOnly>())
            .Returns([]);
        return client;
    }

    private Task Import(IFinraClient client, params string[] tickersToSync)
    {
        var scopeFactory = Scope();
        return new ShortInterestImportService(
            scopeFactory,
            Substitute.For<ILogger<ShortInterestImportService>>(),
            client,
            new TickerMapService(scopeFactory),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(
                new WorkerOptions
                {
                    TickersToSync = [.. tickersToSync],
                    MinSyncDate = DateTime.UtcNow.AddDays(-90),
                }
            ),
            _unlisted
        ).Import(CancellationToken.None);
    }

    private IServiceScopeFactory Scope() =>
        ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (typeof(EquityListingRepository), new EquityListingRepository(DbContext)),
            (typeof(ShortInterestRepository), new ShortInterestRepository(DbContext)),
            OverTheCounterLineSeed.Registration(DbContext)
        );
}
