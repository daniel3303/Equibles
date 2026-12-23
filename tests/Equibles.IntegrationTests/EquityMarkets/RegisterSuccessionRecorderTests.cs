using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Firds;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

// Contract: the register's reading is written only for lines the directory already withdrew, once, and never beside or
// over what an exchange notice says; no line, symbol record or identifier changes with it.
[Collection(ParadeDbCollection.Name)]
public class RegisterSuccessionRecorderTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Old = "DE000A2YNT30";
    private const string New = "DE000A41YHG1";
    private const string Lei = "8945004EL7WZK3ERG181";
    private const string MedondoLei = "529900NZYUC5IBOIDC88";
    private static readonly DateTime Now = Utc("2026-12-23T12:00:00Z");
    private static readonly EquityMarket Xetra = EquityMarketCatalog.TryGet("xetra");

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<FirdsImportRunRepository>()
            .AddScoped<FirdsInstrumentRecordRepository>()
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
        await Medondo();

        (await Record(services)).Should().Be(2);

        (await Successions())
            .Select(row => (row.Ticker, row.ReplacedIsin, row.EffectiveOn))
            .Should()
            .BeEquivalentTo([
                ("ACT", Old, new DateOnly(2026, 9, 17)),
                ("AMI", "DE0008131350", new DateOnly(2026, 10, 26)),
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
        await Medondo();
        (await Record(services)).Should().Be(2);
        (await Named("XETR:ACT")).Should().Be("XETR:ACT0");
        var second = Row("DE000CBK1001", "EPVUFB", "2020-01-02T06:00:00Z", null);
        DbContext.Add(second);
        await DbContext.SaveChangesAsync();

        (await Record(services)).Should().Be(0);

        (await Successions()).Should().ContainSingle().Which.Ticker.Should().Be("AMI");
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

    // medondo's two lines, on the market's other register venue.
    private async Task Medondo()
    {
        const string old = "DE0008131350";
        const string now = "DE000A41YGH1";
        AddLine(Issuer("medondo holding AG", now, "AMI0", active: true), old, "AMI", active: false);
        DbContext.Add(
            Row(old, "ESVUFB", "2021-02-01T06:00:00Z", "2026-10-23T21:59:59Z", MedondoLei, "XETB")
        );
        DbContext.Add(Row(now, "ESVUFB", "2026-10-26T06:00:00Z", null, MedondoLei, "XETB"));
        await DbContext.SaveChangesAsync();
    }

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
