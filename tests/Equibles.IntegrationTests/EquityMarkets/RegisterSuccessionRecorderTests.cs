using System.Globalization;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Firds;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

// Contract: the register's reading is written only for lines the directory already withdrew, once, and never beside or
// over what an exchange notice says; no line, symbol record or identifier changes with it. It stands only while no split is
// stored for the change and the closes run on.
[Collection(ParadeDbCollection.Name)]
public class RegisterSuccessionRecorderTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Old = "DE000A2YNT30";
    private const string New = "DE000A41YHG1";
    private const string Lei = "8945004EL7WZK3ERG181";
    private static readonly DateOnly Changed = new(2026, 9, 17);
    private static readonly DateTime Now = Utc("2026-12-23T12:00:00Z");
    private static readonly EquityMarket Xetra = EquityMarketCatalog.TryGet("xetra");

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<FirdsImportRunRepository>()
            .AddScoped<FirdsInstrumentRecordRepository>()
            .AddScoped<EquityDailyStockPriceRepository>()
            .AddScoped<StockSplitRepository>()
            .AddScoped<EquityListingSuccessionManager>()
            .AddScoped<RegisterSuccessionRecorder>()
            .BuildServiceProvider();

    // Alzchem's two lines as Xetra's directory and the register hold them.
    [Fact]
    public async Task AProvenSuccession_IsWrittenOnceAndChangesNoLine()
    {
        await using var services = Services();
        await Alzchem();
        var before = await Lines();

        (await Record(services)).Should().Be(1);
        var written = (await Successions()).Should().ContainSingle().Subject;
        (await Record(services)).Should().Be(0);

        var kept = (await Successions()).Should().ContainSingle().Subject;
        kept.RecordedAt.Should().Be(written.RecordedAt);
        (written.MarketIdentifierCode, written.ReplacedIsin, written.Ticker, written.EffectiveOn)
            .Should()
            .Be(("XETR", Old, "ACT", new DateOnly(2026, 9, 17)));
        (written.Evidence, written.EvidenceSource)
            .Should()
            .Be(
                (EquityListingSuccessionEvidence.InstrumentRegister, $"firds:ESMA:XETA:{Old}:{New}")
            );
        (await Lines()).Should().Equal(before);
        await using var db = Fixture.CreateDbContext();
        var issuers = new EquityIssuerRepository(db);
        (await issuers.FindReplacedListing("XETR:ACT"))
            .Should()
            .Be(new ReplacedListing("XETR:ACT", "XETR:ACT0", new DateOnly(2026, 9, 17)));
        (await issuers.ResolveListing("XETR:ACT")).Venue.Should().BeNull();
        (await issuers.GetListingTickerAliases().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("no full register import")]
    [InlineData("the old line is still listed")]
    [InlineData("the new line is unverified")]
    [InlineData("the old line is unverified")]
    [InlineData("the old line is another company's")]
    [InlineData("the company lists a second share")]
    [InlineData("the lines are quoted in different units")]
    [InlineData("the new line kept the symbol")]
    [InlineData("the register proves nothing")]
    [InlineData("the old line is a second line")]
    [InlineData("the new line is a second line")]
    [InlineData("the old line has no close")]
    [InlineData("the new line has no close")]
    [InlineData("the closes show a consolidation")]
    public async Task OneConditionShort_WritesNothing(string because)
    {
        await using var services = Services();
        var (issuer, old, now) = await Alzchem(
            full: because != "no full register import",
            successor: because == "the new line kept the symbol" ? "ACT" : "ACT0"
        );
        switch (because)
        {
            case "the old line is still listed":
                old.Active = true;
                break;
            case "the new line is unverified":
                now.IdentityState = EquityIdentityState.Legacy;
                break;
            case "the old line is unverified":
                old.IdentityState = EquityIdentityState.Legacy;
                break;
            case "the old line is another company's":
                var other = new EquityIssuer { Name = "Another company" };
                DbContext.Add(other);
                old.Security.Issuer = other;
                old.Security.EquityIssuerId = other.Id;
                break;
            case "the company lists a second share":
                AddLine(issuer, "DE000CBK1001", "ACT3", active: true);
                break;
            case "the lines are quoted in different units":
                old.QuoteUnitMultiplier = 0.01m;
                break;
            case "the old line is a second line":
                (old.IsSecondLine, old.SecondLineIsin) = (true, Old);
                break;
            case "the new line is a second line":
                (now.IsSecondLine, now.SecondLineIsin) = (true, New);
                break;
            case "the old line has no close":
                await Bars(old).ExecuteDeleteAsync();
                break;
            case "the new line has no close":
                await Bars(now).Where(bar => bar.Date >= Changed).ExecuteDeleteAsync();
                break;
            case "the closes show a consolidation":
                await Bars(old)
                    .ExecuteUpdateAsync(bars =>
                        bars.SetProperty(bar => bar.Close, bar => bar.Close / 10)
                    );
                break;
            case "the register proves nothing":
                var row = await DbContext
                    .Set<FirdsInstrumentRecord>()
                    .SingleAsync(filed => filed.Isin == Old);
                row.TerminationDate = Utc("2026-09-14T21:59:59Z");
                break;
        }
        await DbContext.SaveChangesAsync();

        (await Record(services)).Should().Be(0, because);
        (await Successions()).Should().BeEmpty(because);
    }

    // Pfisterer's change is Alzchem's kind: the class turned from bearer to registered and no split is stored.
    [Theory]
    [InlineData("ESVUFR", false, true)]
    [InlineData("ESVUFB", false, false)]
    [InlineData("ESVUFR", true, false)]
    public async Task AnotherRecordedChange_IsWrittenOnlyForTheShareThatStayedAsItWas(
        string cfi,
        bool split,
        bool written
    )
    {
        await using var services = Services();
        await Alzchem();
        var issuer = await Pfisterer(cfi);
        if (split)
            Split(issuer, new DateOnly(2026, 10, 8));
        await DbContext.SaveChangesAsync();

        (await Record(services)).Should().Be(written ? 2 : 1);
        (await Named("XETR:PFSE")).Should().Be(written ? "XETR:PFS0" : null);
        (await Named("XETR:ACT")).Should().Be("XETR:ACT0");
    }

    // Refused by its class first, since it stayed a bearer share. Were it filed as turned, its split would refuse it, and
    // its closes while the split has not reached us.
    [Theory]
    [InlineData("medondo", "ESVUFB", true)]
    [InlineData("medondo", "ESVUFR", true)]
    [InlineData("medondo", "ESVUFR", false)]
    [InlineData("nakiki", "ESVUFB", true)]
    [InlineData("nakiki", "ESVUFR", true)]
    [InlineData("nakiki", "ESVUFR", false)]
    public async Task AConsolidation_IsNeverWritten(string company, string cfi, bool split)
    {
        await using var services = Services();
        await Alzchem();
        var issuer = company == "medondo" ? await Medondo(cfi) : await Nakiki(cfi);
        if (split)
            Split(issuer, company == "medondo" ? new(2026, 10, 26) : new(2026, 11, 12));
        await DbContext.SaveChangesAsync();

        (await Record(services)).Should().Be(1, "only Alzchem's is proven");
        (await Successions()).Should().ContainSingle().Which.Ticker.Should().Be("ACT");
    }

    // Splits reach us days or weeks after the change, dated by the register's day or by the first trade.
    [Theory]
    [InlineData("2026-09-17")]
    [InlineData("2026-09-18")]
    public async Task ASplitOfTheChangeStoredLater_TakesTheClaimBack(string effective)
    {
        await using var services = Services();
        var (issuer, _, _) = await Alzchem();
        (await Record(services)).Should().Be(1);
        (await Named("XETR:ACT")).Should().Be("XETR:ACT0");
        Split(issuer, DateOnly.Parse(effective, CultureInfo.InvariantCulture));
        await DbContext.SaveChangesAsync();

        (await Record(services)).Should().Be(0);

        (await Successions()).Should().BeEmpty();
        (await Named("XETR:ACT")).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosesThatNoLongerRunOn_TakeTheClaimBack(bool gone)
    {
        await using var services = Services();
        var (_, old, _) = await Alzchem();
        (await Record(services)).Should().Be(1);
        if (gone)
            await Bars(old).ExecuteDeleteAsync();
        else
            await Bars(old)
                .ExecuteUpdateAsync(bars =>
                    bars.SetProperty(bar => bar.Close, bar => bar.Close / 5)
                );

        (await Record(services)).Should().Be(0);

        (await Successions()).Should().BeEmpty();
    }

    // A later split restates the line that trades on and not always the one that ended, so the closes stop telling: what
    // they proved before stands, and they prove nothing new.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALaterSplitOfTheCompany_NeitherTakesAClaimBackNorProvesOne(bool recorded)
    {
        await using var services = Services();
        var (issuer, _, now) = await Alzchem();
        if (recorded)
            (await Record(services)).Should().Be(1);
        Split(issuer, new DateOnly(2026, 12, 1));
        await DbContext.SaveChangesAsync();
        await Bars(now)
            .ExecuteUpdateAsync(bars => bars.SetProperty(bar => bar.Close, bar => bar.Close / 2));

        (await Record(services)).Should().Be(0);

        (await Named("XETR:ACT")).Should().Be(recorded ? "XETR:ACT0" : null);
    }

    // One dated before the change is already in both lines' closes, and one announced for later has not happened.
    [Theory]
    [InlineData("2026-09-10")]
    [InlineData("2027-01-20")]
    public async Task ASplitOfAnotherTime_LeavesTheProof(string effective)
    {
        await using var services = Services();
        var (issuer, _, _) = await Alzchem();
        Split(issuer, DateOnly.Parse(effective, CultureInfo.InvariantCulture));
        await DbContext.SaveChangesAsync();

        (await Record(services)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANoticeOfASecondLine_WritesNothing(bool replaced)
    {
        await using var services = Services();
        var (_, old, now) = await Alzchem();
        var second = replaced ? old : now;
        (second.IsSecondLine, second.SecondLineIsin) = (true, second.Security.Isin);
        await DbContext.SaveChangesAsync();

        (await Write(services, Notice())).Should().BeFalse();
        (await Successions()).Should().BeEmpty();
    }

    [Fact]
    public async Task ANotice_GovernsWhatTheRegisterSaysOfTheSameLine()
    {
        await using var services = Services();
        var (issuer, _, _) = await Alzchem();
        await Record(services);
        // The notice names another line of the company than the one the register was read to name.
        var stated = AddLine(issuer, "DE000CBK1001", "ACT3", active: true);
        await DbContext.SaveChangesAsync();

        var notice = Notice() with { SuccessorIsin = "DE000CBK1001" };
        (await Write(services, notice)).Should().BeTrue();
        (await Write(services, notice)).Should().BeFalse("it is recorded");
        (await Write(services, Register())).Should().BeFalse("the notice stands");

        var kept = (await Successions()).Should().ContainSingle().Subject;
        (kept.Evidence, kept.EquityListingId)
            .Should()
            .Be((EquityListingSuccessionEvidence.ExchangeNotice, stated.Id));
    }

    // A market's candidates are read together, so what another company lists must not weigh on this one's proof.
    [Fact]
    public async Task TwoCompaniesInOnePass_AreEachProvenFromTheirOwnLinesAlone()
    {
        await using var services = Services();
        await Alzchem();
        await Pfisterer();

        (await Record(services)).Should().Be(2);

        (await Successions())
            .Select(row => (row.Ticker, row.ReplacedIsin, row.EffectiveOn))
            .Should()
            .BeEquivalentTo([
                ("ACT", Old, new DateOnly(2026, 9, 17)),
                ("PFSE", "DE000PFSE212", new DateOnly(2026, 10, 8)),
            ]);
    }

    // Two companies' lines had the symbol one after the other: each claim stands on its own evidence, whichever came first,
    // so the symbol names neither.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANoticeOfAnotherCompanysLineUnderTheSameSymbol_LeavesBothClaimsAndNoAnswer(
        bool registerFirst
    )
    {
        await using var services = Services();
        await Alzchem();
        if (registerFirst)
            (await Record(services)).Should().Be(1);
        var issuer = Issuer("Another company", "DE0008131350", "ACT", active: false);
        AddLine(issuer, "DE000A41YGH1", "ACT9", active: true);
        await DbContext.SaveChangesAsync();
        var notice = Notice() with
        {
            ReplacedIsin = "DE0008131350",
            SuccessorIsin = "DE000A41YGH1",
        };

        (await Write(services, notice)).Should().BeTrue();
        (await Record(services)).Should().Be(registerFirst ? 0 : 1);

        (await Successions())
            .Select(row => row.ReplacedIsin)
            .Should()
            .BeEquivalentTo(Old, "DE0008131350");
        (await Named("XETR:ACT")).Should().BeNull();
    }

    // The register is corrected: the company had a second class on the market when the lines changed.
    [Fact]
    public async Task ARegisterClaimWhoseProofNoLongerHolds_IsTakenBackByTheNextPass()
    {
        await using var services = Services();
        await Alzchem();
        await Pfisterer();
        (await Record(services)).Should().Be(2);
        (await Named("XETR:ACT")).Should().Be("XETR:ACT0");
        var second = Row("DE000CBK1001", "EPVUFB", "2020-01-02T06:00:00Z", null);
        DbContext.Add(second);
        await DbContext.SaveChangesAsync();

        (await Record(services)).Should().Be(0);

        (await Successions()).Should().ContainSingle().Which.Ticker.Should().Be("PFSE");
        (await Named("XETR:ACT")).Should().BeNull();
    }

    [Theory]
    [InlineData("the listing is bound to another security")]
    [InlineData("its security states another ISIN")]
    [InlineData("its security is another company's")]
    public async Task ASuccessorThatIsNoLongerTheLineProven_AnswersNothing(string because)
    {
        await using var services = Services();
        var (issuer, _, now) = await Alzchem();
        (await Record(services)).Should().Be(1);
        // Another line presents the company, so the successor can be moved.
        issuer.Presentation.Listing = AddLine(issuer, "DE000CBK1001", "ACT3", active: true);
        issuer.Presentation.EquityListingId = issuer.Presentation.Listing.Id;
        await DbContext.SaveChangesAsync();
        (await Named("XETR:ACT")).Should().Be("XETR:ACT0");
        switch (because)
        {
            case "the listing is bound to another security":
                now.Security = issuer.Presentation.Listing.Security;
                now.EquitySecurityId = now.Security.Id;
                break;
            case "its security states another ISIN":
                now.Security.Isin = "DE000A41YGH1";
                break;
            case "its security is another company's":
                var other = new EquityIssuer { Name = "Another company" };
                DbContext.Add(other);
                now.Security.Issuer = other;
                now.Security.EquityIssuerId = other.Id;
                break;
        }
        await DbContext.SaveChangesAsync();

        (await Named("XETR:ACT")).Should().BeNull(because);
    }

    [Fact]
    public async Task TwoNoticesUnderOneSymbol_AreBothKeptAndAnswerNothing()
    {
        await using var services = Services();
        await Alzchem();
        var issuer = Issuer("Another company", "DE0008131350", "ACT", active: false);
        AddLine(issuer, "DE000A41YGH1", "ACT9", active: true);
        await DbContext.SaveChangesAsync();
        var another = Notice() with
        {
            ReplacedIsin = "DE0008131350",
            SuccessorIsin = "DE000A41YGH1",
        };

        (await Write(services, Notice())).Should().BeTrue();
        (await Write(services, another)).Should().BeTrue();

        (await Successions()).Should().HaveCount(2);
        (await Named("XETR:ACT")).Should().BeNull();
    }

    [Fact]
    public async Task ANoticeThatNamesAnotherSymbolThanTheLineHad_WritesNothing()
    {
        await using var services = Services();
        await Alzchem();

        var notice = Notice() with { StatedTicker = "ALZ" };
        (await Write(services, notice)).Should().BeFalse();
        (await Successions()).Should().BeEmpty();
    }

    private static EquityListingSuccessionInput Notice() =>
        new()
        {
            MarketIdentifierCode = "XETR",
            ReplacedIsin = Old,
            SuccessorIsin = New,
            Evidence = EquityListingSuccessionEvidence.ExchangeNotice,
            EvidenceSource = "https://example.org/notice",
            EffectiveOn = new DateOnly(2026, 9, 17),
        };

    private static EquityListingSuccessionInput Register() =>
        Notice() with
        {
            Evidence = EquityListingSuccessionEvidence.InstrumentRegister,
        };

    private static async Task<int> Record(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<RegisterSuccessionRecorder>()
            .Record(Xetra, Now);
    }

    private static async Task<bool> Write(
        ServiceProvider services,
        EquityListingSuccessionInput input
    )
    {
        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<EquityListingSuccessionManager>()
            .Record(input);
    }

    private async Task<(EquityIssuer Issuer, EquityListing Old, EquityListing New)> Alzchem(
        bool full = true,
        string successor = "ACT0"
    )
    {
        var issuer = Issuer("Alzchem Group AG", New, successor, active: true);
        var old = AddLine(issuer, Old, "ACT", active: false);
        AddBars(old, "09-14 159.5|09-15 160.4|09-16 159.8");
        AddBars(
            issuer.Presentation.Listing,
            "09-14 159.5|09-15 160.4|09-16 159.8|09-18 165.64|09-21 162.66"
        );
        DbContext.Add(Row(Old, "ESVUFB", "2019-07-01T05:00:00Z", "2026-09-16T21:59:59Z"));
        DbContext.Add(Row(New, "ESVUFR", "2026-09-17T05:00:00Z", null));
        if (full)
            DbContext.Add(
                new FirdsImportRun
                {
                    Authority = "ESMA",
                    Kind = FirdsFileKind.Full,
                    FileName = "FULINS_E_20261219_01of01.zip",
                    PublishedOn = new DateOnly(2026, 12, 19),
                    ImportedAt = Now,
                }
            );
        await DbContext.SaveChangesAsync();
        return (issuer, old, issuer.Presentation.Listing);
    }

    // Pfisterer's two lines, on the market's other register venue. The feed repeats the last close on the 8th.
    private async Task<EquityIssuer> Pfisterer(string cfi = "ESVUFR") =>
        await Swapped(
            "PFISTERER Holding SE",
            "529900APPYG9TGZYS639",
            "XETS",
            cfi,
            ("DE000PFSE212", "PFSE", "2025-05-14T05:00:00Z", "2026-10-07T21:59:59Z"),
            ("DE000PFSE253", "PFS0", "2026-10-08T05:00:00Z"),
            "10-02 63.45|10-05 65.25|10-06 68.75",
            "10-02 63.45|10-05 65.25|10-06 68.75|10-07 66.6|10-08 66.6 -|10-09 64.51"
        );

    // Ten old shares became one, and the feed restated the old line's last close alone.
    private async Task<EquityIssuer> Medondo(string cfi) =>
        await Swapped(
            "medondo holding AG",
            "529900NZYUC5IBOIDC88",
            "XETB",
            cfi,
            ("DE0008131350", "AMI", "2021-02-01T06:00:00Z", "2026-10-23T21:59:59Z"),
            ("DE000A41YGH1", "AMI0", "2026-10-26T06:00:00Z"),
            "10-19 0.1615|10-20 0.135|10-21 0.163|10-22 1.745",
            "10-19 1.615|10-20 1.35|10-21 1.63|10-22 1.745|10-23 1.635|10-26 1.595"
        );

    // Five old shares became one.
    private async Task<EquityIssuer> Nakiki(string cfi) =>
        await Swapped(
            "NAKIKI SE",
            "391200QX3JB9AM3VJG21",
            "XETA",
            cfi,
            ("DE000WNDL300", "WDL1", "2024-04-19T05:00:00Z", "2026-11-11T22:59:59Z"),
            ("DE000A41YG13", "WDL", "2026-11-12T06:00:00Z"),
            "11-05 0.1445|11-06 0.1695|11-09 0.111",
            "11-05 0.7225|11-06 0.8475 -|11-09 0.555|11-10 0.85|11-12 1.5"
        );

    private async Task<EquityIssuer> Swapped(
        string name,
        string lei,
        string mic,
        string cfi,
        (string Isin, string Ticker, string First, string Ended) old,
        (string Isin, string Ticker, string First) now,
        string oldCloses,
        string newCloses
    )
    {
        var issuer = Issuer(name, now.Isin, now.Ticker, active: true);
        AddBars(AddLine(issuer, old.Isin, old.Ticker, active: false), oldCloses);
        AddBars(issuer.Presentation.Listing, newCloses);
        DbContext.Add(Row(old.Isin, "ESVUFB", old.First, old.Ended, lei, mic));
        DbContext.Add(Row(now.Isin, cfi, now.First, null, lei, mic));
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    // Closes of 2026 as "MM-dd close"; a "-" after one marks a day without a trade.
    private void AddBars(EquityListing line, string closes)
    {
        foreach (var close in closes.Split('|'))
        {
            var parts = close.Split(' ');
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = line.Id,
                    Listing = line,
                    SourceTicker = line.Ticker,
                    Date = DateOnly.Parse($"2026-{parts[0]}", CultureInfo.InvariantCulture),
                    Close = decimal.Parse(parts[1], CultureInfo.InvariantCulture),
                    Volume = parts.Length == 2 ? 100 : 0,
                }
            );
        }
    }

    private IQueryable<EquityDailyStockPrice> Bars(EquityListing line) =>
        DbContext.Set<EquityDailyStockPrice>().Where(bar => bar.EquityListingId == line.Id);

    // As the feed's splits are stored: on the company, with no line named.
    private void Split(EquityIssuer issuer, DateOnly effectiveOn) =>
        DbContext.Add(
            new StockSplit
            {
                Issuer = issuer,
                EquityIssuerId = issuer.Id,
                EffectiveDate = effectiveOn,
                Numerator = 1,
                Denominator = 10,
            }
        );

    // The line a caller of the symbol is told took over.
    private async Task<string> Named(string symbol)
    {
        await using var db = Fixture.CreateDbContext();
        return (await new EquityIssuerRepository(db).FindReplacedListing(symbol))?.Successor;
    }

    private EquityIssuer Issuer(string name, string isin, string ticker, bool active)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            Active: active,
            Isin: isin,
            MarketCountryCode: "DE",
            MarketIdentifierCode: "XETR",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        issuer.Presentation.Listing.IdentitySourceUrl = $"https://example.org/{isin}";
        DbContext.Add(issuer);
        return issuer;
    }

    private EquityListing AddLine(EquityIssuer issuer, string isin, string ticker, bool active)
    {
        var security = new EquitySecurity
        {
            Issuer = issuer,
            EquityIssuerId = issuer.Id,
            Isin = isin,
        };
        var listing = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = "DE",
            MarketIdentifierCode = "XETR",
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = $"https://example.org/{isin}",
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            Active = active,
        };
        DbContext.Add(listing);
        return listing;
    }

    private static FirdsInstrumentRecord Row(
        string isin,
        string cfi,
        string first,
        string ended,
        string lei = Lei,
        string mic = "XETA"
    ) =>
        new()
        {
            Authority = "ESMA",
            Isin = isin,
            Mic = mic,
            Lei = lei,
            Cfi = cfi,
            Currency = "EUR",
            FirstTradeDate = Utc(first),
            TerminationDate = ended == null ? null : Utc(ended),
            ObservedAt = Now,
        };

    private async Task<List<EquityListingSuccession>> Successions()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<EquityListingSuccession>().AsNoTracking().ToListAsync();
    }

    private async Task<List<object>> Lines()
    {
        await using var db = Fixture.CreateDbContext();
        var lines = await db.Set<EquityListing>()
            .OrderBy(line => line.Id)
            .Select(line => new
            {
                line.Id,
                line.Ticker,
                line.Active,
                line.IdentityState,
                line.EquitySecurityId,
                line.Security.Isin,
                line.Security.EquityIssuerId,
                Presented = line.Security.Issuer.Presentation.EquityListingId,
            })
            .ToListAsync();
        return [.. lines];
    }

    private static DateTime Utc(string time) => DateTimeOffset.Parse(time).UtcDateTime;
}
