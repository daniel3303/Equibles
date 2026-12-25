using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.HostedService;
using Equibles.EquityMarkets.HostedService.Services.NordicNotices;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gleif.Models;
using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

// Contract: while a Nordic market's list cannot be read, its lines follow the exchange's recorded notices and the
// register, and the first list that answers again governs them all.
[Collection(ParadeDbCollection.Name)]
public class NordicNoticeApplierTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateTime LastList = Utc("2026-12-16T09:00:00Z");

    private static readonly Company Ovaro = new(
        NasdaqNordicMarket.Helsinki,
        "FI4000349113",
        "OVARO",
        "529900C4P88APHFZ5H47",
        "EUR",
        "notice.move-to-first-north.HEL.html",
        "b2b2926568cd757ed5bb8a131ec8dc0e0"
    );
    private static readonly Company Fastator = new(
        NasdaqNordicMarket.Stockholm,
        "SE0015407382",
        "FASTAT",
        "549300MI7ETWW4TQD242",
        "SEK",
        "notice.move-to-first-north.STO.html",
        "b792dbfc382b1ae8446f184a353cd8460"
    );
    private static readonly Company Impero = new(
        NasdaqNordicMarket.Copenhagen,
        "DK0061536828",
        "IMPERO",
        "8945000X3NEAA9H56B77",
        "DKK",
        "notice.removal.CPH.html",
        "bef400fd3a74370622d2c1a78fecfaed8"
    );

    // Another company of each market, which no notice names.
    private static readonly Company Sibling = new(
        null,
        "FI0009000681",
        "NOKIA",
        "549300A0JPRWG1KI7U06",
        "EUR",
        null,
        null
    );

    private static readonly Company Rainmaker = new(
        NasdaqNordicMarket.Helsinki,
        "FI4000620141",
        "RAINMKR",
        "743700RAINMAKERTES87",
        "EUR",
        "notice.admission.HEL.html",
        "1484250"
    );
    private static readonly Company VertevoA = new(
        NasdaqNordicMarket.Stockholm,
        "SE0030336236",
        "SKFVER-A",
        "636700IK9V7O68VGRA55",
        "SEK",
        "notice.admission-two-classes.STO.html",
        "1480180"
    );
    private static readonly Company VertevoB = VertevoA with
    {
        Isin = "SE0030336244",
        Symbol = "SKFVER-B",
    };
    private static readonly Company Donkey = new(
        NasdaqNordicMarket.Copenhagen,
        "DK0061540770",
        "DONKEY",
        "9845003RD8BES01DF148",
        "DKK",
        "notice.move-to-main-market.CPH.html",
        "1482486"
    );
    private static readonly Company Netel = new(
        NasdaqNordicMarket.Stockholm,
        "SE0016798417",
        "NETEL",
        "8945008LXPHO95822B45",
        "SEK",
        "notice.symbol-change-correction.STO.html",
        "1481760"
    );
    private static readonly Company Alligator = new(
        NasdaqNordicMarket.Stockholm,
        "SE0024173637",
        "ATORX",
        "549300E15VI0MB7LXV19",
        "SEK",
        "notice.isin-change.STO.html",
        "1481012"
    );
    private static readonly Company AlligatorAfter = Alligator with { Isin = "SE0031315098" };
    private static readonly Company Sveafastigheter = new(
        NasdaqNordicMarket.Stockholm,
        "SE0022243812",
        "SVEAF",
        "636700W1VM86O2G2AA36",
        "SEK",
        "notice.isin-and-symbol-change.STO.html",
        "1466001"
    );
    private static readonly Company SveafastigheterAfter = Sveafastigheter with
    {
        Isin = "SE0029856053",
        Symbol = "SVEAF-B",
    };

    private readonly Clock _clock = new();
    private readonly Gleif _gleif = new();
    private readonly ShareList _list = new();

    private ServiceProvider Services() => Services<EquityListingSuccessionManager>();

    private ServiceProvider Services<TSuccessions>()
        where TSuccessions : EquityListingSuccessionManager =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(_clock)
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddScoped<EquityMarketRegistrationRepository>()
            .AddScoped<FirdsImportRunRepository>()
            .AddScoped<FirdsInstrumentRecordRepository>()
            .AddSingleton<GleifIdentityClient>(_gleif)
            .AddSingleton<IEquityMarketDirectorySource>(_list)
            .AddScoped<EquityDirectoryIdentityImporter>()
            .AddScoped<EquityDirectorySnapshotManager>()
            .AddScoped<EquityListingSuccessionManager, TSuccessions>()
            .AddSingleton<Interruption>()
            .AddScoped<EquityMarketDirectoryRowPreparer>()
            .AddScoped<EquityMarketDirectoryImporter>()
            .AddSingleton<EquityMarketPassGate>()
            .AddSingleton<NordicNoticeArchive>()
            .AddSingleton<NordicNoticeSuccessions>()
            .AddSingleton<NordicNoticeApplier>()
            .BuildServiceProvider();

    [Theory]
    [InlineData("OVARO", "2026-12-22T22:00:00Z")]
    [InlineData("FASTAT", "2026-12-29T23:00:00Z")]
    public async Task AMove_AppliesFromTheMarketsOwnMidnightAndTakesThePresentationAlong(
        string symbol,
        string midnight
    )
    {
        var company = symbol == Ovaro.Symbol ? Ovaro : Fastator;
        await using var services = Services();
        await Listed(services, company, "main");
        await Register(company, FirstNorth(company), first: "2026-12-22T00:00:00Z");
        await Store(services, company);
        var before = Line(await Lines(), company, Main(company));

        var early = await Apply(services, company, Utc(midnight).AddMinutes(-1));

        (early.Admitted, early.Withdrawn).Should().Be((0, 0));
        early.Pending.Should().HaveCount(2).And.OnlyContain(line => line.Contains(company.Isin));
        Line(await Lines(), company, Main(company)).Active.Should().BeTrue();

        var due = await Apply(services, company, Utc(midnight).AddMinutes(1));

        (due.Admitted, due.Withdrawn).Should().Be((1, 1));
        due.Pending.Should().BeEmpty();
        var lines = await Lines();
        var (left, joined) = (
            Line(lines, company, Main(company)),
            Line(lines, company, FirstNorth(company))
        );
        (left.Active, left.IsDirectoryListed, left.DelistedOn).Should().Be((false, false, null));
        (
            joined.Active,
            joined.IsDirectoryListed,
            joined.IdentityState,
            joined.Ticker,
            joined.TradingCurrency,
            joined.QuoteUnitMultiplier
        )
            .Should()
            .Be((true, true, EquityIdentityState.Verified, symbol, company.Currency, 1m));
        (left.Id, joined.EquitySecurityId).Should().Be((before.Id, before.EquitySecurityId));
        joined.Security.Issuer.Presentation.EquityListingId.Should().Be(joined.Id);
        joined.IdentitySourceUrl.Should().Be(Address(company.NoticeId).ToString());
    }

    [Fact]
    public async Task AMove_WaitsUntilTheRegisterShowsTradingOnTheTargetBoardItself()
    {
        await using var services = Services();
        await Listed(services, Ovaro, "main");
        await Store(services, Ovaro);

        // The register still holds the board the share leaves, which must not stand for the one it joins.
        var missing = await Apply(services, Ovaro, Utc("2026-12-23T09:00:00Z"));

        (missing.Admitted, missing.Withdrawn).Should().Be((0, 0));
        missing
            .Pending.Should()
            .Contain(line => line.Contains("the register shows no share trading on that board yet"))
            .And.Contain(line => line.Contains("its line on the board it joins is not stored yet"));

        await Register(Ovaro, "FSME", first: "2026-12-24T00:00:00Z");
        var announced = await Apply(services, Ovaro, Utc("2026-12-23T10:00:00Z"));
        var traded = await Apply(services, Ovaro, Utc("2026-12-24T01:00:00Z"));

        (announced.Admitted, announced.Withdrawn).Should().Be((0, 0));
        (traded.Admitted, traded.Withdrawn).Should().Be((1, 1));
    }

    [Fact]
    public async Task OneNoticeOnBothBoards_IsOneMoveAndASecondRunChangesNothing()
    {
        await using var services = Services();
        await Listed(services, Fastator, "main");
        await Listed(services, Sibling with { Market = Fastator.Market }, "main");
        await Register(Fastator, "SSME", first: "2026-12-30T00:00:00Z");
        await Store(services, Fastator);
        await Store(services, Fastator, id: "b0597a844c6194f1e8d8386ed72ef1402");
        var registration = await Registration(Fastator);

        var first = await Apply(services, Fastator, Utc("2026-12-30T08:00:00Z"));
        var (lines, evidence, asked) = (await Lines(), await Evidence(), _gleif.Asked);
        var second = await Apply(services, Fastator, Utc("2026-12-30T08:10:00Z"));

        (first.Admitted, first.Withdrawn).Should().Be((1, 1));
        (second.Admitted, second.Withdrawn, second.Pending.Count).Should().Be((0, 0, 0));
        (await Evidence()).Should().BeEquivalentTo(evidence);
        _gleif.Asked.Should().Be(asked);
        var after = await Lines();
        after.Select(State).Should().BeEquivalentTo(lines.Select(State));
        after.Should().HaveCount(3);
        Line(after, Sibling, "XSTO").Active.Should().BeTrue("no notice names it");
        (await Registration(Fastator)).Should().BeEquivalentTo(registration);
    }

    [Fact]
    public async Task AMoveWithoutACurrency_IsHeldWhenNoVerifiedLineStatesIt()
    {
        await using var services = Services();
        await Failing(Ovaro);
        await Register(Ovaro, "FSME", first: "2026-12-23T00:00:00Z");
        await Store(services, Ovaro);

        var result = await Apply(services, Ovaro, Utc("2026-12-23T09:00:00Z"));

        result.Admitted.Should().Be(0);
        result.Pending.Should().ContainSingle(line => line.Contains("states its quotation unit"));
        (await Lines()).Should().BeEmpty();
    }

    // Paid subscription shares as the register files them: a share class without a vote that ends on a set day.
    [Theory]
    [InlineData("ESNUFR", "2027-01-20T23:59:59Z", false)]
    [InlineData("ESXXXX", "2027-01-20T23:59:59Z", false)]
    [InlineData("ESNUFR", null, true)]
    [InlineData("ESVUFR", "2027-01-20T23:59:59Z", true)]
    public async Task ATemporaryShare_IsNeverAdmitted(string cfi, string ends, bool admitted)
    {
        await using var services = Services();
        await Failing(Fastator);
        await Register(Fastator, "SSME", "2026-12-30T00:00:00Z", ends, cfi);
        await Store(services, Fastator);

        var result = await Apply(services, Fastator, Utc("2026-12-30T09:00:00Z"));

        result.Admitted.Should().Be(admitted ? 1 : 0);
        result
            .Pending.Any(line => line.Contains("the register files it as a temporary share"))
            .Should()
            .Be(!admitted);
    }

    // The second share is found by the register's issuer code or by the ISINs GLEIF states for the company.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewShareBesideAnotherOfItsIssuer_IsHeld(bool registerNamesTheIssuer)
    {
        await using var services = Services();
        var other = Fastator with { Isin = "SE0000115446", Symbol = "FASTAT-B" };
        await Listed(services, other, "main");
        if (!registerNamesTheIssuer)
        {
            await DbContext
                .Set<EquityIssuer>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(issuer => issuer.LegalEntityIdentifier, (string)null)
                );
            _gleif.Related[Fastator.Isin] = [Fastator.Isin, other.Isin];
        }
        await Register(Fastator, "SSME", first: "2026-12-30T00:00:00Z");
        await Store(services, Fastator);

        var result = await Apply(services, Fastator, Utc("2026-12-30T09:00:00Z"));

        result.Admitted.Should().Be(0);
        result
            .Pending.Should()
            .Contain(line => line.Contains("its issuer already has another share on the market"));
        (await Lines()).Should().ContainSingle();
    }

    [Fact]
    public async Task ARemoval_WithdrawsTheNamedLineAloneAfterItsLastDay()
    {
        await using var services = Services();
        await Listed(services, Impero, "first");
        await Listed(services, Sibling with { Market = Impero.Market }, "first");
        await Store(services, Impero);

        var lastDay = await Apply(services, Impero, Utc("2026-12-23T22:59:00Z"));
        var after = await Apply(services, Impero, Utc("2026-12-23T23:01:00Z"));

        (lastDay.Withdrawn, after.Withdrawn).Should().Be((0, 1));
        var lines = await Lines();
        var gone = Line(lines, Impero, "FNDK");
        (gone.Active, gone.IsDirectoryListed, gone.DelistedOn).Should().Be((false, false, null));
        Line(lines, Sibling, "FNDK").Active.Should().BeTrue();
    }

    [Fact]
    public async Task ARemoval_KeepsALineTheNoticeNamesByAnotherSymbol()
    {
        await using var services = Services();
        await Listed(services, Impero with { Symbol = "IMP" }, "first");
        await Store(services, Impero);

        var result = await Apply(services, Impero, Utc("2026-12-24T09:00:00Z"));

        result.Withdrawn.Should().Be(0);
        result
            .Pending.Should()
            .ContainSingle(line => line.Contains("the notice names IMPERO where the line is IMP"));
    }

    [Fact]
    public async Task AConditionalRemoval_WaitsUntilTheRegisterEndsTheLine()
    {
        await using var services = Services();
        await Listed(services, Impero, "first");
        await Store(
            services,
            Impero,
            html =>
                html.Replace("Reference is made", "This is subject to approval. Reference is made")
        );

        var open = await Apply(services, Impero, Utc("2026-12-24T09:00:00Z"));
        await End(Impero, "FNDK", "2026-12-23T22:59:59Z");
        var ended = await Apply(services, Impero, Utc("2026-12-24T10:00:00Z"));

        (open.Withdrawn, ended.Withdrawn).Should().Be((0, 1));
        open.Pending.Should().ContainSingle(line => line.Contains("its wording is conditional"));
    }

    [Fact]
    public async Task ALineTheRegisterEnds_IsWithdrawnWithoutANoticeOnceItsDayIsOver()
    {
        await using var services = Services();
        await Listed(services, Impero, "first");
        await End(Impero, "FNDK", "2026-12-18T21:59:59Z");

        var sameDay = await Apply(services, Impero, Utc("2026-12-18T22:30:00Z"));
        var after = await Apply(services, Impero, Utc("2026-12-18T23:01:00Z"));

        (sameDay.Withdrawn, after.Withdrawn).Should().Be((0, 1));
        Line(await Lines(), Impero, "FNDK").Active.Should().BeFalse();
        (await Evidence())
            .Should()
            .Contain((NordicNoticeApplier.Source, $"firds:ESMA:{Impero.Isin}:FNDK"));
    }

    // PDX and FLAT B kept their First North rows for months after they moved to the main market.
    [Fact]
    public async Task AnOldFirstNorthRowThatEndsLate_LeavesTheMainMarketLineAlone()
    {
        await using var services = Services();
        await Listed(services, Fastator, "main");
        await Register(Fastator, "FNSE", "2021-01-04T00:00:00Z", ends: "2026-12-18T23:59:59Z");

        var result = await Apply(services, Fastator, Utc("2026-12-21T09:00:00Z"));

        (result.Withdrawn, result.UnexplainedEnds.Count, result.Pending.Count)
            .Should()
            .Be((0, 0, 0));
        Line(await Lines(), Fastator, "XSTO").Active.Should().BeTrue();
    }

    [Fact]
    public async Task ALineTheRegisterMovesWithoutANotice_IsKeptAndCounted()
    {
        await using var services = Services();
        await Listed(services, Fastator, "main");
        await End(Fastator, "XSTO", "2026-12-18T22:59:59Z");
        await Register(Fastator, "SSME", first: "2026-12-21T00:00:00Z");

        var result = await Apply(services, Fastator, Utc("2026-12-21T09:00:00Z"));

        (result.Admitted, result.Withdrawn).Should().Be((0, 0));
        result.UnexplainedEnds.Should().ContainSingle(line => line.StartsWith(Fastator.Isin));
        result.UnexplainedStarts.Should().ContainSingle(line => line.StartsWith(Fastator.Isin));
        Line(await Lines(), Fastator, "XSTO").Active.Should().BeTrue();
    }

    [Fact]
    public async Task ALaterNoticeThatWasNotUnderstood_HoldsTheMove()
    {
        await using var services = Services();
        await Listed(services, Fastator, "main");
        await Register(Fastator, "SSME", first: "2026-12-30T00:00:00Z");
        await Store(services, Fastator);
        await Store(
            services,
            Fastator,
            html =>
                html.Replace("December 30, 2026", "a later day")
                    .Replace("content=\"1484583\"", "content=\"1484999\"")
                    .Replace("2026-12-22 15:11", "2026-12-23 15:11"),
            id: "b0000000000000000000000000000001"
        );

        var result = await Apply(services, Fastator, Utc("2026-12-30T09:00:00Z"));

        (result.Admitted, result.Withdrawn).Should().Be((0, 0));
        result
            .Pending.Should()
            .HaveCount(2)
            .And.OnlyContain(line => line.Contains("was not understood"));
        Line(await Lines(), Fastator, "XSTO").Active.Should().BeTrue();
    }

    [Fact]
    public async Task ARunningOrWorkingList_LeavesNothingToDecide()
    {
        await using var services = Services();
        await Listed(services, Impero, "first");
        await Store(services, Impero);
        var gate = services.GetRequiredService<EquityMarketPassGate>();
        var market = NordicNoticeApplier.Market(Impero.Market).Code;

        using (await gate.Enter(market, CancellationToken.None))
            (await Apply(services, Impero, Utc("2026-12-24T09:00:00Z"))).Should().BeNull();
        await DbContext
            .Set<EquityMarketRegistration>()
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.LastError, (string)null));
        (await Apply(services, Impero, Utc("2026-12-24T09:00:00Z"))).Should().BeNull();

        Line(await Lines(), Impero, "FNDK").Active.Should().BeTrue();
    }

    // The list that answers again confirms the moved line as the same row, and takes back a line the notices withdrew
    // and it still states, with the history that line already had.
    [Fact]
    public async Task TheListThatAnswersAgain_GovernsEveryLineWhicheverSourceWroteIt()
    {
        await using var services = Services();
        await Listed(services, Ovaro, "main");
        var ended = Sibling with { Market = Ovaro.Market };
        await Listed(services, ended, "main");
        await Register(Ovaro, "FSME", first: "2026-12-23T00:00:00Z");
        await End(ended, "XHEL", "2026-12-18T21:59:59Z");
        await Store(services, Ovaro);
        var applied = await Apply(services, Ovaro, Utc("2026-12-23T09:00:00Z"));
        (applied.Admitted, applied.Withdrawn).Should().Be((1, 2));
        var followed = await Lines();
        await End(ended, "XHEL", null);

        _list.Rows = [Row(Ovaro, "FNFI"), Row(ended, "XHEL")];
        var answered = await ReadList(services, Ovaro);
        await DbContext
            .Set<EquityMarketRegistration>()
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.LastError, (string)null));

        (answered.Error, answered.Failed, answered.Skipped).Should().Be((null, 0, 0));
        var governed = await Lines();
        governed.Should().HaveCount(3);
        (Line(governed, Ovaro, "FNFI").Id, Line(governed, Ovaro, "FNFI").Active)
            .Should()
            .Be((Line(followed, Ovaro, "FNFI").Id, true));
        Line(governed, Ovaro, "XHEL").Active.Should().BeFalse();
        (Line(governed, ended, "XHEL").Id, Line(governed, ended, "XHEL").Active)
            .Should()
            .Be((Line(followed, ended, "XHEL").Id, true));

        // The next list no longer states the moved share, so it withdraws the line a notice wrote.
        _list.Rows = [Row(ended, "XHEL")];
        await ReadList(services, Ovaro);

        Line(await Lines(), Ovaro, "FNFI").Active.Should().BeFalse();
        (await Apply(services, Ovaro, Utc("2026-12-24T09:00:00Z"))).Should().BeNull();
    }

    // A share that returns to a board takes back the line it had there, so its prices stay one history.
    [Fact]
    public async Task AShareThatReturnsToABoard_TakesBackItsLineThere()
    {
        await using var services = Services();
        await Listed(services, Fastator, "main");
        await Register(Fastator, "SSME", first: "2026-12-30T00:00:00Z");
        await Store(services, Fastator);
        await Apply(services, Fastator, Utc("2026-12-30T09:00:00Z"));
        await Store(
            services,
            Fastator,
            html =>
                html.Replace(
                        "first day of trading on Nasdaq First North Growth Market Sweden is expected to be December 30, 2026, and last day of trading on Nasdaq Stockholm is expected to be December 29, 2026",
                        "first day of trading on Nasdaq Stockholm is January 11, 2027, and last day of trading on Nasdaq First North Growth Market Sweden is January 8, 2027"
                    )
                    .Replace(">SSME<", ">XSTO<")
                    .Replace("2026-12-22 15:11", "2027-01-05 15:11"),
            id: "b0000000000000000000000000000002"
        );
        var before = await Lines();

        var result = await Apply(services, Fastator, Utc("2027-01-11T09:00:00Z"));

        (result.Admitted, result.Withdrawn).Should().Be((1, 1));
        var lines = await Lines();
        lines.Should().HaveCount(2);
        var back = Line(lines, Fastator, "XSTO");
        (back.Id, back.Active).Should().Be((Line(before, Fastator, "XSTO").Id, true));
        Line(lines, Fastator, "FNSE").Active.Should().BeFalse();
    }

    [Fact]
    public async Task ANoticeThatLeavesTheLineAsItIs_HoldsNoEarlierMove()
    {
        await using var services = Services();
        await Listed(services, Fastator, "main");
        await Register(Fastator, "SSME", first: "2026-12-30T00:00:00Z");
        await Store(services, Fastator);
        await Store(
            services,
            Fastator with
            {
                Notice = "notice.observation-status.STO.html",
            },
            html =>
                html.Replace("SE0030690368", Fastator.Isin)
                    .Replace("2026-12-18 16:36", "2026-12-23 16:36"),
            id: "1484009"
        );

        var result = await Apply(services, Fastator, Utc("2026-12-30T09:00:00Z"));

        (result.Admitted, result.Withdrawn, result.Pending.Count).Should().Be((1, 1, 0));
    }

    // Copenhagen writes one notice for each board; only the one of the board left states its last day, and neither the
    // unit, which the line left keeps.
    [Fact]
    public async Task TwoNoticesOfOneMove_AreAppliedAsOne()
    {
        await using var services = Services();
        await Listed(services, Donkey, "first");
        await Register(Donkey, "XCSE", first: "2026-12-16T07:00:00Z");
        await RefreshedAt("2026-12-14T09:00:00Z");
        await Store(services, Donkey);
        await Store(
            services,
            Donkey with
            {
                Notice = "notice.move-to-main-market-admission.CPH.html",
            },
            id: "1482491"
        );

        var result = await Apply(services, Donkey, Utc("2026-12-16T12:00:00Z"));

        (result.Admitted, result.Withdrawn, result.Pending.Count).Should().Be((1, 1, 0));
        var joined = Line(await Lines(), Donkey, "XCSE");
        (joined.Active, joined.TradingCurrency, joined.Ticker).Should().Be((true, "DKK", "DONKEY"));
    }

    // Helsinki states no currency. The market's own is taken only where the register agrees and every verified line of the
    // board is quoted in it.
    [Theory]
    [InlineData("EUR", "EUR", 1)]
    [InlineData("EUR", null, 0)]
    [InlineData("EUR", "SEK", 0)]
    [InlineData("SEK", "EUR", 0)]
    public async Task AnAdmissionWithoutACurrency_TakesTheMarketsOnlyWhereTheBoardQuotesNothingElse(
        string registered,
        string board,
        int admitted
    )
    {
        await using var services = Services();
        await Failing(Rainmaker);
        if (board != null)
        {
            await Listed(services, Sibling with { Market = Rainmaker.Market }, "first");
            if (board != "EUR")
                await DbContext
                    .Set<EquityListing>()
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(line => line.TradingCurrency, board)
                    );
        }
        await Register(
            Rainmaker with
            {
                Currency = registered,
            },
            "FSME",
            first: "2026-12-22T00:00:00Z"
        );
        await Store(services, Rainmaker);

        var result = await Apply(services, Rainmaker, Utc("2026-12-23T12:00:00Z"));

        result.Admitted.Should().Be(admitted);
        if (admitted == 1)
            Line(await Lines(), Rainmaker, "FNFI").TradingCurrency.Should().Be("EUR");
        else
            result
                .Pending.Should()
                .ContainSingle(line => line.Contains("states its quotation unit"));
    }

    [Fact]
    public async Task AnAdmissionOfTwoClasses_ListsBothUnderTheirCompany()
    {
        await using var services = Services();
        await Failing(VertevoA);
        await RefreshedAt("2026-11-30T17:00:00Z");
        await Register(VertevoA, "XSTO", first: "2026-12-01T07:00:00Z");
        await Register(VertevoB, "XSTO", first: "2026-12-01T07:00:00Z");
        await Store(services, VertevoA);

        var result = await Apply(services, VertevoA, Utc("2026-12-02T12:00:00Z"));

        (result.Admitted, result.Pending.Count).Should().Be((2, 0));
        var lines = await Lines();
        var (a, b) = (Line(lines, VertevoA, "XSTO"), Line(lines, VertevoB, "XSTO"));
        (a.Ticker, b.Ticker).Should().Be(("SKFVER-A", "SKFVER-B"));
        new[] { a, b }
            .Should()
            .OnlyContain(line =>
                line.IdentityState == EquityIdentityState.Verified && line.TradingCurrency == "SEK"
            );
        a.Security.EquityIssuerId.Should().Be(b.Security.EquityIssuerId);
    }

    [Fact]
    public async Task AChangeOfSymbol_RenamesTheLineInPlaceOnItsDay()
    {
        await using var services = Services();
        await Listed(services, Netel, "main");
        await RefreshedAt("2026-12-07T21:00:00Z");
        await Store(
            services,
            Netel with
            {
                Notice = "notice.symbol-change.STO.html",
            },
            id: "1481747"
        );
        await Store(services, Netel);
        var before = Line(await Lines(), Netel, "XSTO");

        // The first notice named the 8th; its correction of an hour later names the 9th.
        var early = await Apply(services, Netel, Utc("2026-12-08T22:59:00Z"));
        var due = await Apply(services, Netel, Utc("2026-12-08T23:01:00Z"));
        var again = await Apply(services, Netel, Utc("2026-12-09T12:00:00Z"));

        (early.Renamed, due.Renamed, again.Renamed).Should().Be((0, 1, 0));
        (due.Pending.Count, again.Pending.Count).Should().Be((0, 0));
        var after = (await Lines()).Should().ContainSingle().Subject;
        (after.Id, after.Ticker, after.Active, after.IdentityState, after.TradingCurrency)
            .Should()
            .Be((before.Id, "NINFRA", true, EquityIdentityState.Verified, "SEK"));
        after.Security.Issuer.Presentation.EquityListingId.Should().Be(before.Id);
    }

    [Fact]
    public async Task AChangeOfSymbol_LeavesALineThatNeverHadTheOldOne()
    {
        await using var services = Services();
        await Listed(services, Netel with { Symbol = "NET" }, "main");
        await RefreshedAt("2026-12-07T21:00:00Z");
        await Store(services, Netel);

        var result = await Apply(services, Netel, Utc("2026-12-09T12:00:00Z"));

        result.Renamed.Should().Be(0);
        result
            .Pending.Should()
            .ContainSingle(line => line.Contains("the notice names NETEL where the line is NET"));
        (await Lines()).Should().ContainSingle().Which.Ticker.Should().Be("NET");
    }

    // The register ends the old ISIN a day before it shows the new one; in between the company keeps its line.
    [Fact]
    public async Task AChangeOfIsin_SwapsTheLinesInOnePassOnceTheRegisterShowsTheNewOne()
    {
        await using var services = Services();
        await Listed(services, Alligator, "main");
        await RefreshedAt("2026-12-07T09:00:00Z");
        await End(Alligator, "XSTO", "2026-12-07T23:59:59Z");
        await Store(services, Alligator);

        var waiting = await Apply(services, Alligator, Utc("2026-12-08T12:00:00Z"));

        (waiting.Renumbered, waiting.Withdrawn, waiting.UnexplainedEnds.Count)
            .Should()
            .Be((0, 0, 0));
        waiting
            .Pending.Should()
            .ContainSingle(line =>
                line.StartsWith(AlligatorAfter.Isin)
                && line.Contains("the register shows no share trading on that board yet")
            );
        Line(await Lines(), Alligator, "XSTO").Active.Should().BeTrue();

        await Register(AlligatorAfter, "XSTO", first: "2026-12-08T07:00:00Z");
        var swapped = await Apply(services, Alligator, Utc("2026-12-09T12:00:00Z"));
        var again = await Apply(services, Alligator, Utc("2026-12-09T12:15:00Z"));

        (swapped.Renumbered, swapped.Admitted, swapped.Withdrawn, swapped.Pending.Count)
            .Should()
            .Be((1, 0, 0, 0));
        (again.Renumbered, again.Withdrawn, again.Pending.Count).Should().Be((0, 0, 0));
        again.UnexplainedStarts.Should().BeEmpty();
        var lines = await Lines();
        var (old, now) = (Line(lines, Alligator, "XSTO"), Line(lines, AlligatorAfter, "XSTO"));
        (old.Active, old.IsDirectoryListed, old.DelistedOn).Should().Be((false, false, null));
        (now.Active, now.Ticker, now.TradingCurrency, now.IdentityState)
            .Should()
            .Be((true, "ATORX", "SEK", EquityIdentityState.Verified));
        now.Security.EquityIssuerId.Should().Be(old.Security.EquityIssuerId);
        now.Security.Issuer.Presentation.EquityListingId.Should().Be(now.Id);
        // The new line answers the symbol itself, so there is no old one to keep.
        var recorded = await RecordSuccessions(services, Alligator);
        recorded.Should().Be(0);
        (await Successions()).Should().BeEmpty();
    }

    [Fact]
    public async Task AChangeOfIsinAndSymbol_LetsTheOldSymbolAnswerWithTheNewLine()
    {
        await using var services = Services();
        await Listed(services, Sveafastigheter, "main");
        await RefreshedAt("2026-09-17T09:00:00Z");
        await End(Sveafastigheter, "XSTO", "2026-09-17T23:59:59Z");
        await Register(SveafastigheterAfter, "XSTO", first: "2026-09-18T06:00:00Z");
        await Store(services, Sveafastigheter);
        (await RecordSuccessions(services, Sveafastigheter))
            .Should()
            .Be(0, "its line still stands");

        var swapped = await Apply(services, Sveafastigheter, Utc("2026-09-18T12:00:00Z"));

        swapped.Renumbered.Should().Be(1);
        var lines = await Lines();
        var now = Line(lines, SveafastigheterAfter, "XSTO");
        var succession = (await Successions()).Should().ContainSingle().Subject;
        (
            succession.MarketIdentifierCode,
            succession.ReplacedIsin,
            succession.Ticker,
            succession.EquityListingId,
            succession.Evidence,
            succession.EvidenceSource,
            succession.EffectiveOn
        )
            .Should()
            .Be(
                (
                    "XSTO",
                    Sveafastigheter.Isin,
                    "SVEAF",
                    now.Id,
                    EquityListingSuccessionEvidence.ExchangeNotice,
                    Address(Sveafastigheter.NoticeId).ToString(),
                    new DateOnly(2026, 9, 18)
                )
            );
        await using var db = Fixture.CreateDbContext();
        var issuers = new EquityIssuerRepository(db);
        foreach (var symbol in new[] { "XSTO:SVEAF", "SVEAF.ST" })
            (await issuers.FindReplacedListing(symbol))
                .Should()
                .Be(new ReplacedListing(symbol, "XSTO:SVEAF-B", new DateOnly(2026, 9, 18)));
        (await issuers.ResolveListing("XSTO:SVEAF-B")).Venue.Id.Should().Be(now.Id);
        // It is no recorded symbol of the new line, so nothing that reads those joins the two lines.
        var recordedSymbols = await issuers.GetListingTickerAliases().CountAsync();
        recordedSymbols.Should().Be(0);

        var again = await Apply(services, Sveafastigheter, Utc("2026-09-18T12:15:00Z"));

        again.Renumbered.Should().Be(0);
        (await RecordSuccessions(services, Sveafastigheter)).Should().Be(0);
        var kept = (await Successions()).Should().ContainSingle().Subject;
        (kept.EquityListingId, kept.RecordedAt)
            .Should()
            .Be((succession.EquityListingId, succession.RecordedAt));
        (await Lines()).Select(State).Should().BeEquivalentTo(lines.Select(State));
    }

    // A second line is a quotation the company never asked for, so its end says nothing of the share's own symbol.
    [Fact]
    public async Task AChangeOfIsinOfASecondLine_SwapsTheLinesAndRecordsNoSuccession()
    {
        await using var services = Services();
        await Listed(services, Sveafastigheter, "main");
        await RefreshedAt("2026-09-17T09:00:00Z");
        await End(Sveafastigheter, "XSTO", "2026-09-17T23:59:59Z");
        await Register(SveafastigheterAfter, "XSTO", first: "2026-09-18T06:00:00Z");
        await Store(services, Sveafastigheter);
        await DbContext
            .Set<EquityListing>()
            .Where(line => line.Security.Isin == Sveafastigheter.Isin)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(line => line.IsSecondLine, true)
                    .SetProperty(line => line.SecondLineIsin, Sveafastigheter.Isin)
            );

        var swapped = await Apply(services, Sveafastigheter, Utc("2026-09-18T12:00:00Z"));

        swapped.Renumbered.Should().Be(1);
        (await RecordSuccessions(services, Sveafastigheter)).Should().Be(0);
        (await Successions()).Should().BeEmpty();
    }

    // Both lines stood when the notice was followed. The old one's end is saved, and the process stops before the succession
    // is: the day's reading of the stored notices finds exactly that state and records it.
    [Fact]
    public async Task ASwapInterruptedBetweenTheEndAndTheSuccession_IsFinishedByTheDailyPass()
    {
        await using var services = Services<InterruptedSuccessions>();
        await Listed(services, Sveafastigheter, "main");
        await Listed(services, SveafastigheterAfter, "main");
        await RefreshedAt("2026-09-17T09:00:00Z");
        await End(Sveafastigheter, "XSTO", "2026-09-17T23:59:59Z");
        await DbContext
            .Set<FirdsInstrumentRecord>()
            .Where(row => row.Isin == SveafastigheterAfter.Isin)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.FirstTradeDate, Utc("2026-09-18T06:00:00Z"))
            );
        await Store(services, Sveafastigheter);
        var interruption = services.GetRequiredService<Interruption>();
        interruption.Pending = true;

        await Apply(services, Sveafastigheter, Utc("2026-09-18T12:00:00Z"));

        interruption
            .Pending.Should()
            .BeFalse("the write of the succession was reached and stopped");
        var lines = await Lines();
        Line(lines, Sveafastigheter, "XSTO").Active.Should().BeFalse();
        Line(lines, SveafastigheterAfter, "XSTO").Active.Should().BeTrue();
        (await Successions()).Should().BeEmpty();

        (await RecordSuccessions(services, Sveafastigheter)).Should().Be(1);

        (await Successions())
            .Should()
            .ContainSingle()
            .Which.EquityListingId.Should()
            .Be(Line(lines, SveafastigheterAfter, "XSTO").Id);
        (await Lines()).Select(State).Should().BeEquivalentTo(lines.Select(State));
    }

    // The exchange's own list, answering again, ended the old line and stored the new one before the notice was followed.
    [Fact]
    public async Task ASwapTheListAlreadyStored_IsRecordedFromTheHeldNoticeOnce()
    {
        await using var services = Services();
        await Listed(services, Sveafastigheter, "main");
        await Store(services, Sveafastigheter);
        await End(Sveafastigheter, "XSTO", "2026-09-17T23:59:59Z");
        await Register(SveafastigheterAfter, "XSTO", first: "2026-09-18T06:00:00Z");
        _list.Rows = [Row(SveafastigheterAfter, "XSTO")];
        (await ReadList(services, Sveafastigheter)).Error.Should().BeNull();
        var lines = await Lines();
        Line(lines, Sveafastigheter, "XSTO").Active.Should().BeFalse();

        var first = await RecordSuccessions(services, Sveafastigheter);
        var second = await RecordSuccessions(services, Sveafastigheter);

        (first, second).Should().Be((1, 0));
        (await Successions())
            .Should()
            .ContainSingle()
            .Which.EquityListingId.Should()
            .Be(Line(lines, SveafastigheterAfter, "XSTO").Id);
        (await Lines()).Select(State).Should().BeEquivalentTo(lines.Select(State));
    }

    [Theory]
    [InlineData("the register names another issuer")]
    [InlineData("already owned by another listing")]
    public async Task AChangeOfIsinThatCannotBeFinished_KeepsTheOldLine(string reason)
    {
        await using var services = Services();
        await Listed(services, Alligator, "main");
        var takesASymbolThatIsHeld = reason.StartsWith("already", StringComparison.Ordinal);
        if (takesASymbolThatIsHeld)
            await Listed(services, Sibling with { Market = Alligator.Market }, "main");
        await RefreshedAt("2026-12-07T09:00:00Z");
        await End(Alligator, "XSTO", "2026-12-07T23:59:59Z");
        await Register(
            takesASymbolThatIsHeld ? AlligatorAfter : AlligatorAfter with { Lei = Fastator.Lei },
            "XSTO",
            first: "2026-12-08T07:00:00Z"
        );
        await Store(
            services,
            Alligator with
            {
                Notice = "notice.isin-and-symbol-change.STO.html",
            },
            html =>
                html.Replace("SE0022243812", Alligator.Isin)
                    .Replace("SE0029856053", AlligatorAfter.Isin)
                    .Replace("New symbol: SVEAF B", $"New symbol: {Sibling.Symbol}")
                    .Replace("Old symbol: SVEAF", $"Old symbol: {Alligator.Symbol}")
                    .Replace("September 18, 2026", "December 08, 2026")
                    .Replace("2026-09-17 16:43:18 CEST", "2026-12-07 16:43:18 CET")
        );

        var result = await Apply(services, Alligator, Utc("2026-12-09T12:00:00Z"));

        (result.Renumbered, result.Withdrawn).Should().Be((0, 0));
        result.Pending.Should().ContainSingle(line => line.Contains(reason));
        var kept = Line(await Lines(), Alligator, "XSTO");
        (kept.Active, kept.IsDirectoryListed).Should().Be((true, true));
        kept.Security.Issuer.Presentation.EquityListingId.Should().Be(kept.Id);
        (await RecordSuccessions(services, Alligator)).Should().Be(0);
        (await Successions()).Should().BeEmpty();
    }

    // No notice was understood, but the register shows another share of the issuer where the ended line was.
    [Fact]
    public async Task ALineThatEndsWhileItsIssuersOtherShareStarts_IsKeptAndNamed()
    {
        await using var services = Services();
        await Listed(services, Alligator, "main");
        await RefreshedAt("2026-12-07T09:00:00Z");
        await End(Alligator, "XSTO", "2026-12-07T23:59:59Z");
        await Register(AlligatorAfter, "XSTO", first: "2026-12-08T07:00:00Z");

        var result = await Apply(services, Alligator, Utc("2026-12-09T12:00:00Z"));

        result.Withdrawn.Should().Be(0);
        result
            .UnexplainedEnds.Should()
            .ContainSingle(line =>
                line.StartsWith(Alligator.Isin) && line.Contains(AlligatorAfter.Isin)
            );
        result
            .UnexplainedStarts.Should()
            .ContainSingle(line => line.StartsWith(AlligatorAfter.Isin));
        Line(await Lines(), Alligator, "XSTO").Active.Should().BeTrue();
    }

    private static DateTime Utc(string time) => DateTimeOffset.Parse(time).UtcDateTime;

    private static string Main(Company company) => company.Market.MainMarketIdentifierCode;

    private static string FirstNorth(Company company) => company.Market.FirstNorthIdentifierCode;

    private static NasdaqNordicNoticeAddress Address(string id) =>
        NasdaqNordicNoticeAddress.TryParse($"https://view.news.eu.nasdaq.com/view?id={id}&lang=en");

    // The company's line as the last good list stored it, with its row in the register, on a market whose list now fails.
    private async Task Listed(ServiceProvider services, Company company, string board)
    {
        var mic = board == "main" ? Main(company) : FirstNorth(company);
        await Register(company, mic, first: "2018-01-02T00:00:00Z");
        await Failing(company);
        _list.Rows.Add(Row(company, mic));
        var read = await ReadList(services, company);
        (read.Error, read.Failed, read.Skipped).Should().Be((null, 0, 0));
        Line(await Lines(), company, mic).IdentityState.Should().Be(EquityIdentityState.Verified);
    }

    private async Task<EquityMarketDirectoryImportResult> ReadList(
        ServiceProvider services,
        Company company
    )
    {
        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<EquityMarketDirectoryImporter>()
            .Import(NordicNoticeApplier.Market(company.Market), CancellationToken.None);
    }

    private static EquityMarketDirectoryRow Row(Company company, string mic) =>
        new()
        {
            Isin = company.Isin,
            MarketIdentifierCode = mic,
            Symbol = company.Symbol,
            Name = company.Symbol,
            ReportedCurrency = company.Currency,
            SourceUrl = new Uri($"https://api.nasdaq.com/{company.Isin}-{mic}"),
        };

    private async Task Failing(Company company)
    {
        var code = NordicNoticeApplier.Market(company.Market).Code;
        if (await DbContext.Set<EquityMarketRegistration>().AnyAsync(row => row.Code == code))
            return;
        DbContext.Add(
            new EquityMarketRegistration
            {
                Code = code,
                DirectoryRefreshedAt = LastList,
                DirectoryListingCount = 7,
                LastError = "The list was refused.",
                UpdatedAt = LastList,
            }
        );
        DbContext.Add(
            new FirdsImportRun
            {
                Authority = "ESMA",
                Kind = FirdsFileKind.Full,
                FileName = "FULINS_E_20261219_01of01.zip",
                PublishedOn = new DateOnly(2026, 12, 19),
                ImportedAt = LastList,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private Task RefreshedAt(string at) =>
        DbContext
            .Set<EquityMarketRegistration>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.DirectoryRefreshedAt, (DateTime?)Utc(at))
            );

    private async Task Register(
        Company company,
        string mic,
        string first,
        string ends = null,
        string cfi = "ESVUFR"
    )
    {
        DbContext.Add(
            new FirdsInstrumentRecord
            {
                Authority = "ESMA",
                Isin = company.Isin,
                Mic = mic,
                IssuerRequested = true,
                Lei = company.Lei,
                Cfi = cfi,
                Currency = company.Currency,
                FirstTradeDate = Utc(first),
                TerminationDate = ends == null ? null : Utc(ends),
                RelevantCompetentAuthority = company.Isin[..2],
                RelevantTradingVenue = mic,
                ObservedAt = LastList,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private Task End(Company company, string mic, string at) =>
        DbContext
            .Set<FirdsInstrumentRecord>()
            .Where(row => row.Isin == company.Isin && row.Mic == mic)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.TerminationDate, at == null ? (DateTime?)null : Utc(at))
            );

    private static async Task Store(
        ServiceProvider services,
        Company company,
        Func<string, string> change = null,
        string id = null
    )
    {
        var recorded = await File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "EquityMarkets",
                "NasdaqNordic",
                company.Notice
            )
        );
        var html = change?.Invoke(recorded) ?? recorded;
        if (change != null)
            html.Should().NotBe(recorded);
        await services
            .GetRequiredService<NordicNoticeArchive>()
            .StorePage(
                Address(id ?? company.NoticeId),
                NasdaqNordicNoticeParser.ReadPage(html),
                CancellationToken.None
            );
    }

    private Task<NordicNoticePassResult> Apply(
        ServiceProvider services,
        Company company,
        DateTime at
    )
    {
        _clock.Now = at;
        return services
            .GetRequiredService<NordicNoticeApplier>()
            .Apply(company.Market, CancellationToken.None);
    }

    private sealed class Interruption
    {
        public bool Pending { get; set; }
    }

    private sealed class InterruptedSuccessions(
        IServiceScopeFactory scopeFactory,
        Interruption interruption
    ) : EquityListingSuccessionManager(scopeFactory)
    {
        public override Task<bool> Record(
            EquityListingSuccessionInput input,
            CancellationToken cancellationToken = default
        )
        {
            if (!interruption.Pending)
                return base.Record(input, cancellationToken);
            interruption.Pending = false;
            throw new InvalidOperationException("The process stopped here.");
        }
    }

    private static Task<int> RecordSuccessions(ServiceProvider services, Company company) =>
        services
            .GetRequiredService<NordicNoticeSuccessions>()
            .Record(company.Market, CancellationToken.None);

    private async Task<List<EquityListingSuccession>> Successions()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<EquityListingSuccession>().AsNoTracking().ToListAsync();
    }

    private async Task<List<EquityListing>> Lines()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<EquityListing>()
            .Include(line => line.Security)
                .ThenInclude(security => security.Issuer)
                    .ThenInclude(issuer => issuer.Presentation)
            .ToListAsync();
    }

    private static EquityListing Line(
        IEnumerable<EquityListing> lines,
        Company company,
        string mic
    ) =>
        lines.Single(line =>
            line.Security.Isin == company.Isin && line.MarketIdentifierCode == mic
        );

    private static object State(EquityListing line) =>
        new
        {
            line.Id,
            line.EquitySecurityId,
            line.Ticker,
            line.Active,
            line.IsDirectoryListed,
            line.IdentityState,
            line.IdentitySourceUrl,
            Presented = line.Security.Issuer.Presentation.EquityListingId,
        };

    private async Task<List<(string Source, string Key)>> Evidence()
    {
        await using var db = Fixture.CreateDbContext();
        return (
            await db.Set<EquityDirectorySourceRecord>()
                .Select(record => new { record.Source, record.SourceRecordKey })
                .ToListAsync()
        )
            .Select(record => (record.Source, record.SourceRecordKey))
            .ToList();
    }

    private async Task<EquityMarketRegistration> Registration(Company company)
    {
        var code = NordicNoticeApplier.Market(company.Market).Code;
        await using var db = Fixture.CreateDbContext();
        return await db.Set<EquityMarketRegistration>().SingleAsync(row => row.Code == code);
    }

    private sealed record Company(
        NasdaqNordicMarket Market,
        string Isin,
        string Symbol,
        string Lei,
        string Currency,
        string Notice,
        string NoticeId
    );

    private sealed class Clock : TimeProvider
    {
        public DateTime Now { get; set; } = LastList;

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    // Answers for the recorded companies as GLEIF does: Ovaro's ISIN is mapped to no entity there, so its LEI names it.
    private sealed class Gleif()
        : GleifIdentityClient(new HttpClient(), NullLogger<GleifIdentityClient>())
    {
        private static readonly Company[] Known =
        [
            Ovaro,
            Fastator,
            Impero,
            Sibling,
            Rainmaker,
            VertevoA,
            VertevoB,
            Donkey,
            Netel,
            Alligator,
            AlligatorAfter,
            Sveafastigheter,
            SveafastigheterAfter,
        ];

        public int Asked { get; private set; }
        public Dictionary<string, List<string>> Related { get; } = [];

        public override Task<GleifIssuerIdentity> GetIssuerForIsin(
            string isin,
            CancellationToken cancellationToken = default
        )
        {
            Asked++;
            var company =
                isin == Ovaro.Isin
                    ? null
                    : Known.SingleOrDefault(known => known.Isin == isin) ?? Fastator;
            var identity = company == null ? new GleifIssuerIdentity() : Entity(company);
            identity.RequestedIsin = isin;
            if (company != null)
                identity.RelatedIsins = Related.GetValueOrDefault(isin, [isin]);
            identity.RelatedIsinCount = identity.RelatedIsins.Count;
            return Task.FromResult(identity);
        }

        public override Task<GleifIssuerIdentity> GetIssuerForLei(
            string lei,
            CancellationToken cancellationToken = default
        )
        {
            Asked++;
            var identity = Entity(Known.First(known => known.Lei == lei));
            identity.RequestedLei = lei;
            return Task.FromResult(identity);
        }

        private static GleifIssuerIdentity Entity(Company company) =>
            new()
            {
                LegalEntityIdentifier = company.Lei,
                LegalName = company.Symbol + " Company",
                EntityStatus = "ACTIVE",
                RegistrationStatus = "ISSUED",
            };
    }

    // Stands in for the exchange's share list under its own source key.
    private sealed class ShareList : IEquityMarketDirectorySource
    {
        public string SourceKey => "nasdaq-nordic";

        public List<EquityMarketDirectoryRow> Rows { get; set; } = [];

        public bool Supports(EquityMarket market) => market.DirectorySource == SourceKey;

        public Task<EquityMarketDirectorySnapshot> Capture(
            EquityMarket market,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new EquityMarketDirectorySnapshot
                {
                    EvidenceSource = "nasdaq-nordic-test",
                    SourceUrl = new Uri("https://api.nasdaq.com/api/nordic/screener/shares"),
                    CapturedAt = DateTime.UtcNow,
                    PayloadJson = System.Text.Json.JsonSerializer.Serialize(
                        new { At = DateTime.UtcNow.Ticks, Rows }
                    ),
                    Rows = [.. Rows],
                }
            );

        public Task<EquityMarketDirectoryProduct> Resolve(
            EquityMarket market,
            EquityMarketDirectoryRow row,
            FirdsInstrumentRecord firds,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new EquityMarketDirectoryProduct
                {
                    SourceIssuerIdentifier = firds.Lei,
                    Name = row.Name,
                    SourceUrl = row.SourceUrl,
                    ReportedCurrency = row.ReportedCurrency,
                    Evidence = new { row.Isin },
                }
            );
    }
}
