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

    // A kind that outlived the proof of its "Common" goes, whatever became of the row. One that still has a ground stays:
    // a proven row under a symbol no other security shares, or a row naming the shares in full.
    [Theory]
    [InlineData("no row", false)]
    [InlineData("no proof", false)]
    [InlineData("unread again", false)]
    [InlineData("new capture", false)]
    [InlineData("other security's row", false)]
    [InlineData("units", false)]
    [InlineData("proven", true)]
    [InlineData("proven, shared symbol", false)]
    [InlineData("whole title beside it", true)]
    [InlineData("own whole title", true)]
    public async Task Apply_CommonSharesFromABareTitle_StayOnlyWithAGround(string state, bool stays)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "7",
            Ticker: "STALE",
            SecondaryTickers: ["SIB"],
            ListedSecurityType: ListedSecurityType.CommonShares,
            ListedSecurityTitle: state == "own whole title" ? "Common Stock" : " COMMON"
        );
        var security = issuer.Presentation.Listing.Security;
        var sibling = issuer.Securities.Single(other => other.Id != security.Id);
        DbContext.Add(issuer);
        if (state is not ("no row" or "own whole title"))
        {
            var row = SeedCommonCover(
                issuer,
                state == "other security's row" ? "SIB" : "STALE",
                state == "unread again" ? 7 : BareCommonTitle.ReadInFullVersion
            );
            if (state is "no proof" or "whole title beside it")
                row.FullTitleDocumentId = row.FullTitleXbrlContentId = null;
            if (state == "new capture")
                row.FullTitleXbrlContentId = Guid.NewGuid();
            if (state == "units")
                row.Title = "Common Units";
            if (state == "whole title beside it")
                row.Title = "Common Stock, no par value";
            if (state == "proven, shared symbol")
                sibling.Listings.Single().Ticker = "STA-LE";
        }
        await DbContext.SaveChangesAsync();

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(stays ? 0 : 1);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        var stored = await DbContext
            .Set<EquitySecurity>()
            .AsNoTracking()
            .SingleAsync(row => row.Id == security.Id);
        stored
            .RegistrationType.Should()
            .Be(stays ? ListedSecurityType.CommonShares : ListedSecurityType.Other);
        stored.RegistrationTitle.Should().Be(security.RegistrationTitle);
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

    // The database records a listing's earlier symbols. A title proven under one of them stays proven after the change, as
    // long as it was read in full and no other security of the issuer had that symbol.
    [Theory]
    [InlineData("proven", true)]
    [InlineData("proven, kind not set yet", true)]
    [InlineData("proven, then retired", true)]
    [InlineData("proven two symbols ago", true)]
    [InlineData("never read in full", false)]
    [InlineData("symbol now on a sibling", false)]
    [InlineData("symbol once on a sibling", false)]
    public async Task Apply_SymbolChangedOnTheSameListing_KeepsTheProofOfTheEarlierOne(
        string state,
        bool proven
    )
    {
        var unset = state == "proven, kind not set yet";
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "8",
            Ticker: "BEFORE",
            SecondaryTickers: ["SIB"],
            ListedSecurityType: unset ? ListedSecurityType.Other : ListedSecurityType.CommonShares,
            ListedSecurityTitle: "Common"
        );
        var listing = issuer.Presentation.Listing;
        var sibling = issuer.Securities.Single(other => other.Id != listing.EquitySecurityId);
        DbContext.Add(issuer);
        var row = SeedCommonCover(issuer, "BEFORE", BareCommonTitle.ReadInFullVersion);
        if (state == "never read in full")
            row.FullTitleDocumentId = row.FullTitleXbrlContentId = null;
        await DbContext.SaveChangesAsync();

        listing.Ticker = "AFTER";
        listing.Active = state != "proven, then retired";
        await DbContext.SaveChangesAsync();
        if (state == "proven two symbols ago")
            listing.Ticker = "LATEST";
        if (state.EndsWith("on a sibling"))
            sibling.Listings.Single().Ticker = "BEFORE";
        await DbContext.SaveChangesAsync();
        if (state == "symbol once on a sibling")
            sibling.Listings.Single().Ticker = "SIB";
        await DbContext.SaveChangesAsync();

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(proven && !unset ? 0 : 1);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        var stored = await DbContext
            .Set<EquitySecurity>()
            .AsNoTracking()
            .SingleAsync(security => security.Id == listing.EquitySecurityId);
        stored
            .RegistrationType.Should()
            .Be(proven ? ListedSecurityType.CommonShares : ListedSecurityType.Other);
        // A new match still needs the proven symbol itself to trade.
        var matches = await BareCommonTitle.MatchSecurities(DbContext, [issuer.Id], default);
        matches
            .GetValueOrDefault((issuer.Id, listing.EquitySecurityId))
            .Should()
            .Be(
                proven ? BareCommonTitleMatch.NoActiveMatch
                : state == "never read in full" ? BareCommonTitleMatch.MissingProof
                : BareCommonTitleMatch.SiblingVeto
            );
    }

    // A registration names a symbol, not a security, so a symbol two securities of the issuer have or had proves neither,
    // whichever had it first and whether it still trades. Another issuer's line, a foreign one and a security's own return
    // to a symbol share nothing.
    [Theory]
    [InlineData("taken over", false, false, BareCommonTitleMatch.SiblingVeto)]
    [InlineData("taken over, both moved on", false, false, BareCommonTitleMatch.SiblingVeto)]
    [InlineData("taken over, own second symbol", true, false, BareCommonTitleMatch.Active)]
    [InlineData("also on a retired line", false, false, BareCommonTitleMatch.SiblingVeto)]
    [InlineData("other spelling", false, false, BareCommonTitleMatch.SiblingVeto)]
    [InlineData("left and taken again", true, false, BareCommonTitleMatch.NoActiveMatch)]
    [InlineData("another issuer's", true, false, BareCommonTitleMatch.Active)]
    [InlineData("foreign", true, false, BareCommonTitleMatch.Active)]
    public async Task Apply_SymbolOfTwoSecurities_ProvesNeither(
        string state,
        bool firstIsCommon,
        bool secondIsCommon,
        BareCommonTitleMatch firstMatch
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "9",
            Ticker: "SHARED",
            SecondaryTickers: ["SECOND"]
        );
        foreach (var security in issuer.Securities)
        {
            security.RegistrationType = ListedSecurityType.CommonShares;
            security.RegistrationTitle = "Common";
        }
        var first = issuer.Presentation.Listing;
        var second = issuer
            .Securities.Single(security => security.Id != first.EquitySecurityId)
            .Listings.Single();
        DbContext.Add(issuer);
        SeedCommonCover(issuer, "SHARED", BareCommonTitle.ReadInFullVersion);
        await DbContext.SaveChangesAsync();
        async Task Rename(EquityListing listing, string ticker)
        {
            listing.Ticker = ticker;
            await DbContext.SaveChangesAsync();
        }

        if (state.StartsWith("taken over"))
        {
            await Rename(first, "FIRST");
            await Rename(second, "SHARED");
        }
        if (state == "taken over, both moved on")
            await Rename(second, "SECOND");
        if (state == "taken over, own second symbol")
            SeedCommonCover(issuer, "FIRST", BareCommonTitle.ReadInFullVersion);
        if (state == "also on a retired line")
        {
            second.Active = false;
            await Rename(second, "SHA-RED");
        }
        if (state == "other spelling")
            await Rename(second, "SHA.RED");
        if (state == "left and taken again")
            foreach (var ticker in new[] { "FIRST", "SHARED", "FIRST", "SHARED", "FIRST" })
                await Rename(first, ticker);
        if (state == "another issuer's")
        {
            var other = Equibles.TestSupport.EquityIssuerSeed.Create(Cik: "10", Ticker: "OTHER");
            DbContext.Add(other);
            await DbContext.SaveChangesAsync();
            await Rename(other.Presentation.Listing, "SHA-RED");
        }
        if (state == "foreign")
        {
            second.MarketCountryCode = "CA";
            second.MarketIdentifierCode = "XTSE";
            await Rename(second, "SHARED");
        }
        await DbContext.SaveChangesAsync();

        await RegistrationTypeRestamp.Apply(DbContext);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        var kinds = await DbContext
            .Set<EquitySecurity>()
            .AsNoTracking()
            .Where(security => security.EquityIssuerId == issuer.Id)
            .ToDictionaryAsync(
                security => security.Id,
                security => security.RegistrationType == ListedSecurityType.CommonShares
            );
        kinds[first.EquitySecurityId].Should().Be(firstIsCommon);
        kinds[second.EquitySecurityId].Should().Be(secondIsCommon);
        var matches = await BareCommonTitle.MatchSecurities(DbContext, [issuer.Id], default);
        matches[(issuer.Id, first.EquitySecurityId)].Should().Be(firstMatch);
        matches
            .GetValueOrDefault((issuer.Id, second.EquitySecurityId))
            .Should()
            .Be(
                firstIsCommon && state != "taken over, own second symbol"
                    ? BareCommonTitleMatch.MissingProof
                    : BareCommonTitleMatch.SiblingVeto
            );
    }

    // The security holds a proof under a symbol its line left, or through another trading line. The row under the symbol its
    // main line has now is the newer statement all the same: its own full read decides, and gives the kind back.
    [Theory]
    [InlineData("former symbol", "Common", false)]
    [InlineData("former symbol", "Common Units", false)]
    [InlineData("former symbol", "Common Stock", true)]
    [InlineData("second line", "Common", false)]
    public async Task Apply_CurrentRowBesideAProofElsewhere_DecidesAlone(
        string proof,
        string title,
        bool common
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "14",
            Ticker: "PROVEN",
            ListedSecurityType: ListedSecurityType.CommonShares,
            ListedSecurityTitle: "Common"
        );
        var main = issuer.Presentation.Listing;
        DbContext.Add(issuer);
        SeedCommonCover(issuer, "PROVEN", BareCommonTitle.ReadInFullVersion);
        await DbContext.SaveChangesAsync();
        main.Ticker = "NOW";
        if (proof == "second line")
            DbContext.Add(
                new EquityListing
                {
                    EquitySecurityId = main.EquitySecurityId,
                    MarketCountryCode = "US",
                    Ticker = "PROVEN",
                    Active = true,
                }
            );
        var row = SeedCommonCover(issuer, "NOW", BareCommonTitle.ReadInFullVersion - 1);
        row.Title = title;
        await DbContext.SaveChangesAsync();

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(common ? 0 : 1);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        (await Kind())
            .Should()
            .Be(common ? ListedSecurityType.CommonShares : ListedSecurityType.Other);

        if (title != "Common")
            return;
        await DbContext
            .Set<Equibles.Sec.Data.Models.Document>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(
                    filing => filing.XbrlFactsVersion,
                    BareCommonTitle.ReadInFullVersion
                )
            );
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(1);
        (await Kind()).Should().Be(ListedSecurityType.CommonShares);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        Task<ListedSecurityType> Kind() =>
            DbContext
                .Set<EquitySecurity>()
                .Select(security => security.RegistrationType)
                .SingleAsync();
    }

    // The line keeps its symbol when its shares are reclassified, so a newer "Common" under it may be cut from another
    // title than the whole one stored before. It takes that kind until its cover is read in full or its row goes.
    [Theory]
    [InlineData("Common Stock, no par value", ListedSecurityType.CommonShares, false)]
    [InlineData("Common Stock, no par value", ListedSecurityType.CommonShares, true)]
    [InlineData("Common Units", ListedSecurityType.Units, true)]
    [InlineData("Common Units", ListedSecurityType.Units, false)]
    public async Task Apply_WholeStoredTitle_YieldsToANewerUnprovenCommon(
        string stored,
        ListedSecurityType kind,
        bool rowGoes
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "16",
            Ticker: "KEPT",
            ListedSecurityType: kind,
            ListedSecurityTitle: stored
        );
        DbContext.Add(issuer);
        var row = SeedCommonCover(issuer, "KEPT", BareCommonTitle.ReadInFullVersion - 1);
        await DbContext.SaveChangesAsync();
        var securities = DbContext.Set<EquitySecurity>().AsNoTracking();

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(1);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        (await securities.SingleAsync()).RegistrationType.Should().Be(ListedSecurityType.Other);

        if (rowGoes)
            DbContext.Remove(row);
        await DbContext.SaveChangesAsync();
        await DbContext
            .Set<Equibles.Sec.Data.Models.Document>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(
                    filing => filing.XbrlFactsVersion,
                    BareCommonTitle.ReadInFullVersion
                )
            );
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(1);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        var security = await securities.SingleAsync();
        security.RegistrationType.Should().Be(rowGoes ? kind : ListedSecurityType.CommonShares);
        security.RegistrationTitle.Should().Be(stored);
    }

    // A company's second security is titled by no cover of its own. With one line, that line gave it its title; with two,
    // nothing says which, so a proof under one of them is none for the security's kind.
    [Theory]
    [InlineData(false, ListedSecurityType.CommonShares)]
    [InlineData(true, ListedSecurityType.Other)]
    public async Task Apply_SecondSecurity_KeepsItsKindOnlyFromItsOneLine(
        bool hasAnotherLine,
        ListedSecurityType kind
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "15",
            Ticker: "MAIN",
            SecondaryTickers: ["CLASSB"]
        );
        var second = issuer.Securities.Single(security =>
            security.Id != issuer.Presentation.Listing.EquitySecurityId
        );
        second.RegistrationType = ListedSecurityType.CommonShares;
        second.RegistrationTitle = "Common";
        DbContext.Add(issuer);
        if (hasAnotherLine)
            DbContext.Add(
                new EquityListing
                {
                    EquitySecurityId = second.Id,
                    MarketCountryCode = "US",
                    Ticker = "CLASSBOLD",
                }
            );
        SeedCommonCover(issuer, "CLASSB", BareCommonTitle.ReadInFullVersion);
        await DbContext.SaveChangesAsync();

        await RegistrationTypeRestamp.Apply(DbContext);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        (
            await DbContext
                .Set<EquitySecurity>()
                .AsNoTracking()
                .SingleAsync(security => security.Id == second.Id)
        )
            .RegistrationType.Should()
            .Be(kind);
    }

    // Swap which alias is shared, so the result must be independent of listing order.
    [Theory]
    [InlineData("FIRST", "SECOND", true)]
    [InlineData("SECOND", "FIRST", true)]
    [InlineData("FIRST", "SECOND", false)]
    [InlineData("SECOND", "FIRST", false)]
    public async Task MatchSecurities_ProvenAliases_KeepTheStrongestMatch(
        string unique,
        string shared,
        bool active
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "6",
            Ticker: "FIRST",
            SecondaryTickers: ["SIB", "UNREAD"]
        );
        var primary = issuer.Presentation.Listing;
        var listings = issuer.Securities.SelectMany(s => s.Listings).ToList();
        var sibling = listings.Single(l => l.Ticker == "SIB");
        var unread = listings.Single(l => l.Ticker == "UNREAD");
        primary.Active = primary.Ticker == shared || active;
        sibling.Active = false;
        sibling.Ticker = shared.Insert(1, "-");
        DbContext.Add(issuer);
        DbContext.AddRange(
            new EquityListing
            {
                EquitySecurityId = primary.EquitySecurityId,
                MarketCountryCode = "US",
                Ticker = "SECOND",
                Active = shared == "SECOND" || active,
            },
            new EquityListing
            {
                EquitySecurityId = primary.EquitySecurityId,
                MarketCountryCode = "US",
                Ticker = unique.Insert(1, "."),
                Active = false,
            }
        );
        SeedCommonCover(issuer, "FIRST", 29);
        SeedCommonCover(issuer, "SECOND", 29);
        SeedCommonCover(issuer, "UNREAD", 28);
        await DbContext.SaveChangesAsync();

        var matches = await BareCommonTitle.MatchSecurities(DbContext, [issuer.Id], default);

        matches.Should().NotContainKey((issuer.Id, unread.EquitySecurityId));
        matches[(issuer.Id, primary.EquitySecurityId)]
            .Should()
            .Be(active ? BareCommonTitleMatch.Active : BareCommonTitleMatch.NoActiveMatch);
        matches[(issuer.Id, sibling.EquitySecurityId)]
            .Should()
            .Be(BareCommonTitleMatch.SiblingVeto);
    }

    // A captured copy below the title threshold still blocks proof from the identified document.
    [Theory]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(28)]
    public async Task Apply_AnotherCopyOfTheFilingNotReadInFull_KeepsTheStoredKind(int version)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "5",
            Ticker: "TWICE",
            ListedSecurityType: ListedSecurityType.Other,
            ListedSecurityTitle: "Common"
        );
        DbContext.Add(issuer);
        SeedCommonCover(issuer, "TWICE", 29);
        DbContext.Add(CoverFilingSeed.Create(issuer.Id, "5-TWICE", version));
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
            FullTitleXbrlContentId = filing.XbrlContentId,
            FiledDate = filing.ReportingDate,
        };
        DbContext.Add(row);
        return row;
    }
}
