using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Which registered title a US line is classified by and what proves a bare "Common". Runs on PostgreSQL because a
/// trigger there records the symbols a listing had before.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class UsLineTitleTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const int InFull = BareCommonTitle.ReadInFullVersion;

    private readonly EquityIssuer _issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
        Cik: "11",
        Ticker: "NOW",
        SecondaryTickers: ["SIB"],
        ListedSecurityType: ListedSecurityType.CommonShares,
        ListedSecurityTitle: "Common"
    );

    private EquityListing Line => _issuer.Presentation.Listing;

    private EquityListing Sibling =>
        _issuer
            .Securities.Single(security => security.Id != Line.EquitySecurityId)
            .Listings.Single();

    // The row under the line's own symbol, proven by its own reading or not at all.
    [Theory]
    [InlineData("trading", true, BareCommonTitleMatch.Active)]
    [InlineData("retired", true, BareCommonTitleMatch.NoActiveMatch)]
    [InlineData("other spelling", true, BareCommonTitleMatch.Active)]
    [InlineData("not read in full", false, BareCommonTitleMatch.MissingProof)]
    [InlineData("recaptured", false, BareCommonTitleMatch.MissingProof)]
    [InlineData("shared now", false, BareCommonTitleMatch.SiblingVeto)]
    [InlineData("shared before", false, BareCommonTitleMatch.SiblingVeto)]
    public async Task GetLineTitles_CommonFiledUnderTheCurrentSymbol_GoesByItsOwnProof(
        string state,
        bool proven,
        BareCommonTitleMatch match
    )
    {
        DbContext.Add(_issuer);
        var row = Seed("NOW", "Common", state == "not read in full" ? 28 : InFull);
        if (state == "recaptured")
            row.FullTitleXbrlContentId = Guid.NewGuid();
        Line.Active = state != "retired";
        if (state == "other spelling")
            Line.Ticker = "N.OW";
        if (state.StartsWith("shared"))
            Sibling.Ticker = "NO-W";
        await DbContext.SaveChangesAsync();
        if (state == "shared before")
            Sibling.Ticker = "SIB";
        await DbContext.SaveChangesAsync();

        var line = (await Read())[Line.Id];
        line.Should()
            .Be(
                new UsLineTitle(
                    _issuer.Id,
                    Line.EquitySecurityId,
                    Line.Id,
                    "Common",
                    proven,
                    row.Id,
                    match
                )
            );
        await AssertStoredKindAgrees(line);
    }

    // The line changed its symbol after "Common" was proven under the old one. What the new symbol's row says decides;
    // the old proof only holds up the title stored with the security, and only while that is still "Common".
    [Theory]
    [InlineData("no row", "Common", true, BareCommonTitleMatch.NoActiveMatch)]
    [InlineData("no row, old symbol reused", "Common", false, BareCommonTitleMatch.SiblingVeto)]
    [InlineData("no row, old row withdrawn", "Common", false, BareCommonTitleMatch.MissingProof)]
    [InlineData("no row, other stored title", "Units", false, BareCommonTitleMatch.NoActiveMatch)]
    [InlineData("no row, no stored title", null, false, BareCommonTitleMatch.NoActiveMatch)]
    [InlineData("units", "Common Units", false, BareCommonTitleMatch.NoActiveMatch)]
    [InlineData("common, not read in full", "Common", false, BareCommonTitleMatch.NoActiveMatch)]
    [InlineData("common, read in full", "Common", true, BareCommonTitleMatch.Active)]
    public async Task GetLineTitles_ProvenUnderAnEarlierSymbol_YieldsToTheCurrentRow(
        string state,
        string title,
        bool proven,
        BareCommonTitleMatch match
    )
    {
        DbContext.Add(_issuer);
        var old = Seed("NOW", "Common", InFull);
        await DbContext.SaveChangesAsync();
        Line.Ticker = "NEXT";
        await DbContext.SaveChangesAsync();
        if (state == "no row, old symbol reused")
            Sibling.Ticker = "NOW";
        if (state == "no row, old row withdrawn")
            DbContext.Remove(old);
        if (state is "no row, other stored title" or "no row, no stored title")
            Line.Security.RegistrationTitle = title;
        var row = state.StartsWith("no row")
            ? null
            : Seed(
                "NEXT",
                title,
                state == "common, read in full" ? InFull : 28,
                old.FiledDate.AddDays(30)
            );
        await DbContext.SaveChangesAsync();

        var line = (await Read())[Line.Id];
        line.Title.Should().Be(title);
        line.IsReadInFull.Should().Be(proven);
        line.RegistrationId.Should().Be(row?.Id);
        line.Match.Should().Be(match);
        if (title != null)
            await AssertStoredKindAgrees(line);
    }

    // Two trading lines of one security: the proof under one answers for the security, yet not for the other line's own row.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GetLineTitles_AnotherLineOfTheSecurityIsProven_LeavesAnUnprovenRowUnproven(
        bool ownRow,
        bool proven
    )
    {
        DbContext.Add(_issuer);
        var second = new EquityListing
        {
            EquitySecurityId = Line.EquitySecurityId,
            MarketCountryCode = "US",
            Ticker = "SECOND",
            Active = true,
        };
        DbContext.Add(second);
        Seed("SECOND", "Common", InFull);
        if (ownRow)
            Seed("NOW", "Common", 28);
        await DbContext.SaveChangesAsync();

        var lines = await Read();

        lines[Line.Id].Match.Should().Be(BareCommonTitleMatch.Active);
        lines[Line.Id].IsReadInFull.Should().Be(proven);
        lines[second.Id].IsReadInFull.Should().BeTrue();
        await AssertStoredKindAgrees(lines[Line.Id]);
    }

    // One batch over many issuers reads proofs only where a bare "Common" is filed.
    [Theory]
    [InlineData("Common Stock", 2)]
    [InlineData("Common", 5)]
    public async Task GetLineTitles_SeveralIssuers_IsOneBatchOverTheirUsLinesOnly(
        string title,
        int commands
    )
    {
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(Cik: "12", Ticker: "OTHER");
        var unasked = Equibles.TestSupport.EquityIssuerSeed.Create(Cik: "13", Ticker: "ELSE");
        DbContext.AddRange(_issuer, other, unasked);
        Sibling.MarketCountryCode = "CA";
        Sibling.MarketIdentifierCode = "XTSE";
        Sibling.Ticker = "NOW";
        Seed("NOW", title, InFull);
        await DbContext.SaveChangesAsync();
        var counter = new CommandCounter();
        await using var read = Fixture.CreateDbContext(options => options.AddInterceptors(counter));

        var lines = await new IssuerSecurityRegistrationRepository(read).GetLineTitles(
            [_issuer.Id, other.Id],
            default
        );

        lines.Keys.Should().BeEquivalentTo([Line.Id, other.Presentation.EquityListingId]);
        lines[Line.Id].IsReadInFull.Should().Be(title == "Common");
        counter.Count.Should().Be(commands);
    }

    // A reader that goes by the kind stored with the security is told the same as one that classifies its line.
    private async Task AssertStoredKindAgrees(UsLineTitle line)
    {
        await RegistrationTypeRestamp.Apply(DbContext);
        var kind = await DbContext
            .Set<EquitySecurity>()
            .Where(security => security.Id == line.EquitySecurityId)
            .Select(security => security.RegistrationType)
            .SingleAsync();
        (kind == ListedSecurityType.CommonShares)
            .Should()
            .Be(StoredRegistrationTitle.Classify(line) == ListedSecurityType.CommonShares);
    }

    private Task<Dictionary<Guid, UsLineTitle>> Read() =>
        new IssuerSecurityRegistrationRepository(DbContext).GetLineTitles([_issuer.Id], default);

    private IssuerSecurityRegistration Seed(
        string symbol,
        string title,
        int version,
        DateOnly? filed = null
    )
    {
        var cover = CoverFilingSeed.Create(_issuer.Id, $"11-{symbol}", version);
        var row = new IssuerSecurityRegistration
        {
            EquityIssuerId = _issuer.Id,
            TradingSymbol = symbol,
            Title = title,
            AccessionNumber = cover.AccessionNumber,
            FullTitleDocumentId = BareCommonTitle.Is(title) ? cover.Id : null,
            FullTitleXbrlContentId = BareCommonTitle.Is(title) ? cover.XbrlContentId : null,
            FiledDate = filed ?? cover.ReportingDate,
        };
        DbContext.AddRange(cover, row);
        return row;
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<
            InterceptionResult<System.Data.Common.DbDataReader>
        > ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
