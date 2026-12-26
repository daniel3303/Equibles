using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A stored filed type is written only when a new filing is extracted, so an issuer that stopped
/// filing keeps whatever the classifier said years ago. Pins that the re-stamp brings such rows to
/// the current classification (an exchange-traded note stored as Other becomes debt, a share filed
/// as "Common" becomes common shares once its filing was read in full) and leaves rows that already agree untouched.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class RegistrationTypeRestampTests : ParadeDbMcpTestBase
{
    public RegistrationTypeRestampTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Apply_StaleStoredClassification_RestampsOnlyTheRowsThatDisagree()
    {
        var note = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "1053092",
            Ticker: "GLDI",
            SharesOutStanding: 4_399_680_200,
            ListedSecurityType: ListedSecurityType.Other,
            ListedSecurityTitle: "Credit Suisse X-Links® Gold Shares Covered Call ETNs due February 2, 2033"
        );
        var common = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "1730168",
            Ticker: "AVGO",
            ListedSecurityType: ListedSecurityType.CommonShares,
            ListedSecurityTitle: "Common Stock, par value $0.001 per share"
        );
        var plainlyTitled = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "1178970",
            Ticker: "PFS",
            ListedSecurityType: ListedSecurityType.Other,
            ListedSecurityTitle: "Common"
        );
        var untitled = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "2",
            Ticker: "NOTE",
            ListedSecurityType: ListedSecurityType.Other
        );
        var notReadInFull = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "3",
            Ticker: "PART",
            ListedSecurityType: ListedSecurityType.Other,
            ListedSecurityTitle: "Common"
        );
        DbContext.AddRange(note, common, plainlyTitled, untitled, notReadInFull);
        SeedCommonCover(plainlyTitled, "PFS", BareCommonTitle.ReadInFullVersion);
        SeedCommonCover(notReadInFull, "PART", BareCommonTitle.ReadInFullVersion - 1);
        await DbContext.SaveChangesAsync();

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(2);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        await using var verify = Fixture.CreateDbContext();
        var types = await verify
            .Set<EquitySecurity>()
            .AsNoTracking()
            .ToDictionaryAsync(
                security => security.EquityIssuerId,
                security => security.RegistrationType
            );
        types[note.Id].Should().Be(ListedSecurityType.DebtSecurities);
        types[common.Id].Should().Be(ListedSecurityType.CommonShares);
        types[plainlyTitled.Id].Should().Be(ListedSecurityType.CommonShares);
        types[untitled.Id].Should().Be(ListedSecurityType.Other);
        types[notReadInFull.Id].Should().Be(ListedSecurityType.Other);
    }

    // One issuer's fully read "Common" proves the security that symbol is on, and no other: not a sibling
    // stamped by an older filing, one whose row was withdrawn, or one stamped under a symbol it left.
    [Fact]
    public async Task Apply_CommonReadInFullForOneSecurity_NeverStampsAnotherOfTheSameIssuer()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "4",
            Ticker: "FULL",
            SecondaryTickers: ["PART", "GONE", "NEWSYM", "UNREAD"]
        );
        foreach (var security in issuer.Securities)
        {
            security.RegistrationType = ListedSecurityType.Other;
            security.RegistrationTitle = "Common";
        }
        var full = issuer.Presentation.Listing.EquitySecurityId;
        DbContext.Add(issuer);
        var fullRow = SeedCommonCover(issuer, "FULL", BareCommonTitle.ReadInFullVersion);
        // Even a sibling named on this same filing must have its own proof.
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = "UNREAD",
                Title = "Common",
                AccessionNumber = fullRow.AccessionNumber,
                FiledDate = fullRow.FiledDate,
            }
        );
        SeedCommonCover(issuer, "PART", BareCommonTitle.ReadInFullVersion - 1);
        SeedCommonCover(issuer, "OLDSYM", BareCommonTitle.ReadInFullVersion);
        await DbContext.SaveChangesAsync();

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(1);

        await using var verify = Fixture.CreateDbContext();
        (
            await verify
                .Set<EquitySecurity>()
                .Where(security => security.RegistrationType == ListedSecurityType.CommonShares)
                .Select(security => security.Id)
                .ToListAsync()
        )
            .Should()
            .Equal(full);
    }

    // A captured copy below the title threshold still blocks proof from the identified document.
    [Fact]
    public async Task Apply_AnotherCopyOfTheFilingNotReadInFull_KeepsTheStoredKind()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "5",
            Ticker: "TWICE",
            ListedSecurityType: ListedSecurityType.Other,
            ListedSecurityTitle: "Common"
        );
        DbContext.Add(issuer);
        SeedCommonCover(issuer, "TWICE", 25);
        DbContext.Add(CoverFilingSeed.Create(issuer.Id, "5-TWICE", 24));
        await DbContext.SaveChangesAsync();

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
    }

    private IssuerSecurityRegistration SeedCommonCover(
        EquityIssuer issuer,
        string symbol,
        int version
    )
    {
        var filing = CoverFilingSeed.Create(issuer.Id, $"{issuer.Cik}-{symbol}", version);
        DbContext.Add(filing);
        var row = new IssuerSecurityRegistration
        {
            EquityIssuerId = issuer.Id,
            TradingSymbol = symbol,
            Title = "Common",
            AccessionNumber = filing.AccessionNumber,
            FullTitleDocumentId = filing.Id,
            FiledDate = filing.ReportingDate,
        };
        DbContext.Add(row);
        return row;
    }
}
