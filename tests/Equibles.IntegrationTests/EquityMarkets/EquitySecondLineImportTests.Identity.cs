using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

// Contract: a second line is the quotation of the one ISIN it was admitted under. Its row, id and prices never pass to a
// line of another ISIN, and it ends with the next pass once anything that admitted it no longer holds.
public partial class EquitySecondLineImportTests
{
    // Alphabet's two classes: one company, two ISINs, each with its own line on Xetra.
    private const string AlphabetA = "US02079K3059";
    private const string AlphabetC = "US02079K1079";

    private static readonly DateOnly TradedOn = new(2026, 12, 21);

    // A US security that held one class's ISIN is bound to the other's, as a US binding pass corrects a wrong pair.
    [Theory]
    [InlineData("ABEC", false, false)]
    [InlineData("ABEC", true, false)]
    [InlineData("ABEC", false, true)]
    [InlineData("ABEA", false, false)]
    [InlineData("ABEA", true, false)]
    [InlineData("ABEA", false, true)]
    public async Task AShareReboundToAnotherIsin_LeavesTheFormerIsinsLineItsRowAndPrices(
        string symbol,
        bool requested,
        bool clearedFirst
    )
    {
        await using var services = Services();
        var security = await SeedAlphabet();
        var former = await ImportPriced(services);
        await DbContext
            .Set<FirdsInstrumentRecord>()
            .Where(line => line.Isin == AlphabetC)
            .ExecuteUpdateAsync(set => set.SetProperty(line => line.IssuerRequested, requested));
        if (clearedFirst)
        {
            await Rebind(security, null);
            await Import(services, Xetra, FormerLine());
        }

        await Rebind(security, AlphabetC);
        await Import(services, Xetra, Row(AlphabetC, symbol, "ALPHABET INC.CL C DL-,001", "XNAS"));

        await AssertApart(former, symbol, isSecondLine: !requested);
    }

    // The line qualified as the company's own request before the ISIN moved, so it carries no marker any more.
    [Theory]
    [InlineData("ABEC")]
    [InlineData("ABEA")]
    public async Task ASecondLineTheCompanyRequestedLater_StillNeverServesAnotherIsin(string symbol)
    {
        await using var services = Services();
        var security = await SeedAlphabet();
        var former = await ImportPriced(services);
        await DbContext
            .Set<FirdsInstrumentRecord>()
            .Where(line => line.Isin == AlphabetA)
            .ExecuteUpdateAsync(set => set.SetProperty(line => line.IssuerRequested, true));
        await Import(services, Xetra, FormerLine());
        var requested = (await XetraLines()).Should().ContainSingle().Subject;
        (requested.Id, requested.Active, requested.IsSecondLine).Should().Be((former, true, false));

        await Rebind(security, AlphabetC);
        await Import(services, Xetra, Row(AlphabetC, symbol, "ALPHABET INC.CL C DL-,001", "XNAS"));

        await AssertApart(former, symbol, isSecondLine: true);
    }

    [Fact]
    public async Task AShareThatTakesItsFormerIsinBack_GetsTheSameLineBack()
    {
        await using var services = Services();
        var security = await SeedAlphabet();
        var former = await ImportPriced(services);
        await Rebind(security, AlphabetC);
        await Import(services, Xetra, Row(AlphabetC, "ABEA", "ALPHABET INC.CL C DL-,001", "XNAS"));

        await Rebind(security, AlphabetA);
        await Import(services, Xetra, FormerLine());

        var active = (await XetraLines())
            .Where(line => line.Active)
            .Should()
            .ContainSingle()
            .Subject;
        (active.Id, active.IsSecondLine).Should().Be((former, true));
    }

    // SEC's own classification can reach a US security of unknown kind after its line was admitted.
    [Theory]
    [InlineData(EquitySecurityKind.DepositaryReceipt)]
    [InlineData(EquitySecurityKind.ExchangeTradedFund)]
    [InlineData(EquitySecurityKind.ExchangeTradedNote)]
    [InlineData(EquitySecurityKind.ClosedEndFund)]
    public async Task AShareLaterClassifiedAsAKindTheGateRefuses_LosesItsSecondLine(
        EquitySecurityKind kind
    )
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await Import(services, Xetra);
        await DbContext
            .Set<EquitySecurity>()
            .Where(security => security.Isin == Amazon)
            .ExecuteUpdateAsync(set => set.SetProperty(security => security.SecurityType, kind));

        await Import(services, Xetra);

        await AssertOnlyEnded("AMZ");
    }

    [Fact]
    public async Task ACompanyThatLaterNamesAnotherLei_LosesItsSecondLine()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await Import(services, Xetra);
        await DbContext
            .Set<EquityIssuer>()
            .Where(issuer => issuer.Cik == "1018724")
            .ExecuteUpdateAsync(set =>
                set.SetProperty(issuer => issuer.LegalEntityIdentifier, Register[Bawag].Lei)
            );

        await Import(services, Xetra);

        await AssertOnlyEnded("AMZ");
    }

    [Fact]
    public async Task AShareTheRegisterNoLongerHoldsLive_LosesItsSecondLine()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await Import(services, Xetra);
        await DbContext
            .Set<FirdsInstrumentRecord>()
            .Where(line => line.Isin == Rio)
            .ExecuteDeleteAsync();

        await Import(services, Xetra);

        await AssertOnlyEnded("RIO1");
    }

    [Fact]
    public async Task AWriteOnAVenueThatAdmitsNoSecondLines_IsRefused()
    {
        await using var services = Services();
        await SeedHeld();
        var rio = await DbContext.Set<EquitySecurity>().SingleAsync(row => row.Isin == Rio);
        var paris = Input(Rio, "RIO1", rio.Id);
        paris.MarketIdentifierCode = "XPAR";
        paris.MarketCountryCode = "FR";

        var write = () =>
            new EquityDirectoryIdentityImporter(
                services.GetRequiredService<IServiceScopeFactory>()
            ).ImportListing(paris);

        await write.Should().ThrowAsync<InvalidDataException>();
        await using var db = Fixture.CreateDbContext();
        (await db.Set<EquityListing>().AnyAsync(line => line.MarketIdentifierCode == "XPAR"))
            .Should()
            .BeFalse();
    }

    private static EquityMarketDirectoryRow FormerLine() =>
        Row(AlphabetA, "ABEA", "ALPHABET INC.CL.A DL-,001", "XNAS");

    // The one US security of the company holds class A's numbers first.
    private async Task<Guid> SeedAlphabet()
    {
        var alphabet = Company("Alphabet Inc.", "1652044", null, (AlphabetA, "02079K305"));
        AddLine(alphabet, "US", null, "GOOGL", "USD");
        DbContext.Add(alphabet);
        await SeedRegister();
        return alphabet.Securities.Single().Id;
    }

    private async Task<Guid> ImportPriced(ServiceProvider services)
    {
        await Import(services, Xetra, FormerLine());
        var line = (await XetraLines()).Should().ContainSingle().Subject;
        (line.Ticker, line.Active, line.IsSecondLine).Should().Be(("ABEA", true, true));
        DbContext.Add(
            new EquityDailyStockPrice
            {
                EquityListingId = line.Id,
                SourceTicker = "ABEA.DE",
                Date = TradedOn,
                Open = 260m,
                High = 260m,
                Low = 260m,
                Close = 260m,
                AdjustedClose = 260m,
                Volume = 1000,
            }
        );
        await DbContext.SaveChangesAsync();
        return line.Id;
    }

    private Task Rebind(Guid securityId, string isin)
    {
        var cusip = isin?.Substring(2, 9);
        return DbContext
            .Set<EquitySecurity>()
            .Where(security => security.Id == securityId)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(security => security.Isin, isin)
                    .SetProperty(security => security.Cusip, cusip)
            );
    }

    private async Task AssertApart(Guid former, string symbol, bool isSecondLine)
    {
        var lines = await XetraLines();
        lines.Should().HaveCount(2);
        var ended = lines.Single(line => line.Id == former);
        (ended.Ticker, ended.Active, ended.IsDirectoryListed).Should().Be(("ABEA", false, false));
        var admitted = lines.Single(line => line.Id != former);
        (admitted.Ticker, admitted.Active, admitted.IsSecondLine)
            .Should()
            .Be((symbol, true, isSecondLine));
        await using var db = Fixture.CreateDbContext();
        (await db.Set<EquityDailyStockPrice>().SingleAsync()).EquityListingId.Should().Be(former);
    }

    private async Task AssertOnlyEnded(string symbol)
    {
        var lines = await XetraLines();
        lines.Select(line => line.Ticker).Should().Equal(Admitted);
        lines
            .Where(line => !line.Active && !line.IsDirectoryListed)
            .Select(line => line.Ticker)
            .Should()
            .Equal(symbol);
    }
}
