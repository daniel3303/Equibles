using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;

namespace Equibles.IntegrationTests.CommonStocks;

// The ID of a US listing names exactly that listing, whoever has its ticker now and whatever is known of its end.
public class UsListingIdResolutionTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly EquityIssuerRepository _repository;

    public UsListingIdResolutionTests()
    {
        _dbContext = TestDbContextFactory.Create(new CommonStocksModuleConfiguration());
        _repository = new EquityIssuerRepository(_dbContext);
    }

    public void Dispose() => _dbContext.Dispose();

    // LO was Lorillard's until 2015-06-15 and is an exchange-traded fund's now.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Id_ReachesTheDepartedCompanyBehindAReusedTicker(bool dated)
    {
        var departed = Departed(
            "LO",
            "Lorillard, Inc.",
            "1424847",
            dated ? new DateOnly(2015, 6, 15) : null
        );
        await Seed(departed, Trading("LO", "Fund trust", "1722388"));
        var id = Id(departed);

        var (company, error) = await _repository.ResolveByTickerIncludingDelisted(id);
        var (history, readTicker, _) = await _repository.ResolveByTickerForHistory(id);
        var (issuer, _) = await _repository.ResolveIssuerIncludingDelisted(
            $" {id.ToUpperInvariant()} "
        );

        error.Should().BeNull();
        company!.Name.Should().Be("Lorillard, Inc.");
        history.Should().BeSameAs(company);
        readTicker.Should().Be("LO");
        issuer.Should().BeSameAs(company);
    }

    [Fact]
    public async Task BareTicker_KeepsItsCurrentOwner()
    {
        await Seed(
            Departed("LO", "Lorillard, Inc.", "1424847", new DateOnly(2015, 6, 15)),
            Trading("LO", "Fund trust", "1722388"),
            Departed("GONE", "Gone Corp", "9", new DateOnly(2019, 4, 1))
        );

        (await _repository.ResolveByTicker("LO")).Stock!.Name.Should().Be("Fund trust");
        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted("LO");
        stock!.Name.Should().Be("Fund trust");
        error.Should().BeNull();
        (await _repository.ResolveByTickerForHistory("LO")).ReadTicker.Should().Be("LO");
        (await _repository.ResolveByTickerIncludingDelisted("GONE"))
            .Stock!.Name.Should()
            .Be("Gone Corp");
    }

    // Both lines are offered, the one with no recorded end included, since its ID reads it all the same.
    [Fact]
    public async Task TwoFormerOwners_BareTickerFailsClosedNamingEachListing()
    {
        var first = Departed("TWICE", "First owner", "4201", new DateOnly(2004, 5, 6));
        var second = Departed("TWICE", "Second owner", "4202", null);
        await Seed(first, second);

        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted("TWICE");
        var described = await _repository.DescribeRetiredUsTicker("TWICE");

        stock.Should().BeNull();
        error
            .Should()
            .StartWith("Listed security 'TWICE' is ambiguous. Name the listing by its ID: ");
        foreach (var text in new[] { error, described.Note })
            text.Should()
                .Contain($"First owner (TWICE), delisted on 2004-05-06, listing ID {Id(first)}")
                .And.Contain(
                    $"Second owner (TWICE), delisted, no date on record, listing ID {Id(second)}"
                );
        (await _repository.ResolveByTickerIncludingDelisted(Id(second)))
            .Stock!.Name.Should()
            .Be("Second owner");
    }

    // A former owner that trades on is named by its ticker of today, not as a company that ended.
    [Fact]
    public async Task TwoFormerOwners_OneRenamed_IsNamedByItsCurrentTicker()
    {
        var departed = Departed("TWICE", "Departed Corp", "4211", new DateOnly(2004, 5, 6));
        var renamed = Trading("NEWT", "Renamed Co", "4212");
        var former = UsEquityDirectory.GetOrAddListing(renamed, "TWICE");
        former.Active = false;
        former.DelistedOn = new DateOnly(2020, 6, 1);
        await Seed(departed, renamed);

        var (_, error) = await _repository.ResolveByTickerIncludingDelisted("TWICE");

        error
            .Should()
            .Be(
                "Listed security 'TWICE' is ambiguous. Name the listing by its ID: "
                    + $"Departed Corp (TWICE), delisted on 2004-05-06, listing ID {Id(departed)}; "
                    + $"Renamed Co (TWICE), now listed as NEWT, listing ID {former.Id}."
            );
    }

    // The funds of one registrant are different securities: a closed one never became the registrant's main fund.
    [Theory]
    [InlineData("investment", 1)]
    [InlineData("Investment", 0)]
    [InlineData("other", 2)]
    [InlineData(null, 2)]
    public async Task ClosedFund_IsNeverNamedAsItsRegistrantsMainFund(
        string entityType,
        int referenceCount
    )
    {
        string[] references = ["ZQMAIN", "ZQNEXT"];
        var trust = EquityIssuerSeed.Create(
            Ticker: "ZQMAIN",
            Name: "Example Fund Trust",
            Cik: "4301",
            EntityType: entityType,
            SecondaryTickers: ["ZQNEXT"],
            ReferenceTickers: [.. references[..referenceCount]]
        );
        var contested = Retire(trust, "ZQSHUT", new DateOnly(2020, 6, 9));
        var alone = Retire(trust, "ZQLONE", new DateOnly(2021, 3, 4));
        var departed = Departed("ZQSHUT", "Departed Corp", "4302", new DateOnly(2004, 5, 6));
        await Seed(trust, departed);
        var claimants =
            $"Departed Corp (ZQSHUT), delisted on 2004-05-06, listing ID {Id(departed)}; "
            + $"Example Fund Trust (ZQSHUT), delisted on 2020-06-09, listing ID {contested.Id}.";

        (await _repository.ResolveByTickerIncludingDelisted("ZQSHUT"))
            .Error.Should()
            .Be($"Listed security 'ZQSHUT' is ambiguous. Name the listing by its ID: {claimants}");
        (await _repository.DescribeRetiredUsTicker("ZQSHUT")).Note.Should().EndWith(claimants);
        (await _repository.DescribeRetiredUsTicker($"{contested.Id}"))
            .Note.Should()
            .Be("US listing 'ZQSHUT' (Example Fund Trust) was delisted on 2020-06-09.");
        foreach (var name in new[] { "ZQLONE", $"{alone.Id}" })
            (await _repository.DescribeRetiredUsTicker(name))
                .Note.Should()
                .Be("US listing 'ZQLONE' (Example Fund Trust) was delisted on 2021-03-04.");
        (await _repository.ResolveByTicker("ZQMAIN")).Stock!.Id.Should().Be(trust.Id);
    }

    // Two listings of one security are one fund, so its new ticker is proven, unless a sibling fund had the old one too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenamedFund_IsNamedByItsNewTickerWhereTheSecurityProvesIt(
        bool siblingHadTheTicker
    )
    {
        var trust = EquityIssuerSeed.Create(
            Ticker: "ZQNEW",
            Name: "Example Fund Trust",
            Cik: "4311",
            EntityType: "investment"
        );
        var former = AddLine(trust.Presentation.Listing.Security, "ZQOLD");
        if (siblingHadTheTicker)
        {
            var sibling = new EquitySecurity { Issuer = trust, EquityIssuerId = trust.Id };
            trust.Securities.Add(sibling);
            AddLine(sibling, "ZQOLD").DelistedOn = new DateOnly(2012, 2, 3);
        }
        await Seed(trust);
        const string Renamed = "US listing 'ZQOLD' is now listed as 'ZQNEW' (Example Fund Trust).";

        (await _repository.DescribeRetiredUsTicker($"{former.Id}")).Note.Should().Be(Renamed);
        (await _repository.DescribeRetiredUsTicker("ZQOLD"))
            .Note.Should()
            .Be(
                siblingHadTheTicker
                    ? "US listing 'ZQOLD' (Example Fund Trust) was delisted on 2012-02-03."
                    : Renamed
            );

        await Seed(Departed("ZQOLD", "Departed Corp", "4312", new DateOnly(2004, 5, 6)));
        (await _repository.DescribeRetiredUsTicker("ZQOLD"))
            .Note.Should()
            .Contain($"Example Fund Trust (ZQOLD), now listed as ZQNEW, listing ID {former.Id}");
    }

    // One exchange-traded product does not make a registrant a fund, and a company's new line can be a new security.
    [Theory]
    [InlineData(null)]
    [InlineData("operating")]
    public async Task RenamedCompany_IsNamedByItsNewTicker(string entityType)
    {
        var company = EquityIssuerSeed.Create(
            Ticker: "ZQNEW",
            Name: "Renamed Co",
            Cik: "4321",
            EntityType: entityType,
            SecondaryTickers: ["ZQNOTE"],
            ReferenceTickers: ["ZQNOTE"]
        );
        var former = Retire(company, "ZQOLD", new DateOnly(2020, 6, 1));
        await Seed(company);

        foreach (var name in new[] { "ZQOLD", $"{former.Id}" })
            (await _repository.DescribeRetiredUsTicker(name))
                .Note.Should()
                .Be("US listing 'ZQOLD' is now listed as 'ZQNEW' (Renamed Co).");
    }

    [Fact]
    public async Task MoreThanFiveFormerOwners_NamesTheFirstFiveAndSaysThereAreMore()
    {
        var owners = Enumerable
            .Range(1, 6)
            .Select(index =>
                Departed("OFTEN", $"Owner {index}", $"422{index}", new DateOnly(2000 + index, 1, 2))
            )
            .ToArray();
        await Seed([.. owners.Reverse()]);

        var (_, error) = await _repository.ResolveByTickerIncludingDelisted("OFTEN");

        error
            .Should()
            .Be(
                "Listed security 'OFTEN' is ambiguous. Name the listing by its ID: "
                    + string.Join(
                        "; ",
                        owners
                            .Take(5)
                            .Select(owner =>
                                $"{owner.Name} (OFTEN), delisted on {owner.Presentation.Listing.DelistedOn:yyyy-MM-dd}, listing ID {Id(owner)}"
                            )
                    )
                    + ", among others."
            );
    }

    [Fact]
    public async Task UnknownOrForeignId_IsRefusedAsNoUsListing()
    {
        var paris = EquityIssuerSeed.Create(
            Ticker: "AIR",
            Name: "Paris Corp",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: EquityIdentityState.Verified
        );
        await Seed(paris);

        foreach (var id in new[] { Id(paris), Guid.NewGuid().ToString() })
        {
            var (stock, error) = await _repository.ResolveByTickerIncludingDelisted(id);
            var (history, _, historyError) = await _repository.ResolveByTickerForHistory(id);

            stock.Should().BeNull();
            history.Should().BeNull();
            error.Should().Be($"No US listing has the listing ID '{id}'.");
            historyError.Should().Be(error);
        }
    }

    [Theory]
    [InlineData("2941c5b6-02bc-4810-a9ee-bba26eb5b3dz")]
    [InlineData("2941c5b602bc4810a9eebba26eb5b3dd")]
    public async Task MalformedId_IsAnOrdinaryTickerMiss(string text)
    {
        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted(text);

        stock.Should().BeNull();
        error.Should().Be($"Stock '{text}' not found.");
    }

    // A read of a current state resolves tickers alone. An ended line says what became of it.
    [Fact]
    public async Task CurrentReads_ResolveNoIdAndDescribeAnEndedLine()
    {
        var departed = Departed("LO", "Lorillard, Inc.", "1424847", new DateOnly(2015, 6, 15));
        var fund = Trading("LO", "Fund trust", "1722388");
        var renamed = Trading("NEWT", "Renamed Co", "4601");
        var former = UsEquityDirectory.GetOrAddListing(renamed, "OLDT");
        former.Active = false;
        former.DelistedOn = new DateOnly(2020, 6, 1);
        await Seed(departed, fund, renamed);

        (await _repository.ResolveByTicker(Id(departed)))
            .Error.Should()
            .Be($"Stock '{Id(departed)}' not found.");
        (await _repository.DescribeRetiredUsTicker(Id(departed)))
            .Note.Should()
            .Be("US listing 'LO' (Lorillard, Inc.) was delisted on 2015-06-15.");
        (await _repository.DescribeRetiredUsTicker(former.Id.ToString()))
            .Note.Should()
            .Be("US listing 'OLDT' is now listed as 'NEWT' (Renamed Co).");
        (await _repository.DescribeRetiredUsTicker(Id(fund))).AnyRetired.Should().BeFalse();
    }

    // Ownership data is the company's. A line that trades keeps its own scope, a former ticker reads its company, and a
    // closed fund never answers with a sibling fund's holders.
    [Fact]
    public async Task ResolveByTickerForHistory_ById_ReadsTheListingsCompany()
    {
        var company = Trading("NEWT", "Renamed Co", "4701");
        var former = UsEquityDirectory.GetOrAddListing(company, "OLDT");
        former.Active = false;
        var classes = EquityIssuerSeed.Create(
            Ticker: "GOOGL",
            Name: "Two classes",
            Cik: "4702",
            SecondaryTickers: ["GOOG"]
        );
        var trust = EquityIssuerSeed.Create(
            Ticker: "ALIVE",
            Name: "Fund trust",
            Cik: "4703",
            ReferenceTickers: ["ALIVE"]
        );
        var closed = UsEquityDirectory.GetOrAddListing(trust, "SHUT");
        closed.Active = false;
        closed.WasReferenceListed = true;
        await Seed(company, classes, trust);
        var goog = Line(classes, "GOOG");

        (await _repository.ResolveByTickerForHistory(former.Id.ToString()))
            .ReadTicker.Should()
            .Be("NEWT");
        (await _repository.ResolveByTickerForHistory(goog.Id.ToString()))
            .ReadTicker.Should()
            .Be("GOOG");
        var (stock, _, error) = await _repository.ResolveByTickerForHistory(closed.Id.ToString());
        stock.Should().BeNull();
        error.Should().StartWith("Fund trust (SHUT), delisted, no date on record, listing ID ");
        (await _repository.ResolveByTickerIncludingDelisted(closed.Id.ToString()))
            .Stock!.Name.Should()
            .Be("Fund trust");
    }

    [Theory]
    [InlineData(null, 2, true)]
    [InlineData("investment", 0, true)]
    [InlineData("Investment", 1, true)]
    [InlineData(null, 1, false)]
    [InlineData(null, 0, false)]
    public async Task DepartedLine_OnlyFallsBackToCompanyHistoryWhenTheIssuerCanStandForIt(
        string entityType,
        int referenceCount,
        bool refused
    )
    {
        string[] references = ["REFONE", "REFTWO"];
        references = references[..referenceCount];
        var issuer = EquityIssuerSeed.Create(
            Ticker: "MAINF",
            Name: "Registrant",
            Cik: "4711",
            SecondaryTickers: [.. references],
            ReferenceTickers: [.. references]
        );
        issuer.EntityType = entityType;
        var departed = UsEquityDirectory.GetOrAddListing(issuer, "ENDED");
        departed.Active = false;
        departed.DelistedOn = new DateOnly(2020, 6, 9);
        await Seed(issuer);

        var (stock, ticker, error) = await _repository.ResolveByTickerForHistory($"{departed.Id}");
        if (refused)
        {
            stock.Should().BeNull();
            ticker.Should().BeNull();
            error
                .Should()
                .Be(
                    $"{UsListingId.Describe(issuer.Name, departed)}: this data is kept for the company as a whole, so it cannot be read for this one listing."
                );
        }
        else
        {
            stock!.Id.Should().Be(issuer.Id);
            ticker.Should().Be("MAINF");
            error.Should().BeNull();
        }

        foreach (var reference in references)
        {
            var active = Line(issuer, reference);
            var (owner, readTicker, activeError) = await _repository.ResolveByTickerForHistory(
                $"{active.Id}"
            );
            owner!.Id.Should().Be(issuer.Id);
            readTicker.Should().Be(reference);
            activeError.Should().BeNull();
        }
    }

    // Recorded dates come first. A missing one is taken from another holder of the ticker, since two never hold it at once.
    [Fact]
    public async Task OwnDays_ComeFromTheListingsDatesThenFromTheTickersOtherHolders()
    {
        var first = Departed("BACK", "First", "4801", new DateOnly(2004, 5, 6));
        var second = Departed("BACK", "Second", "4802", new DateOnly(2009, 3, 2));
        var undated = Departed("BACK", "Undated", "4803", null);
        var today = Trading("BACK", "Today", "4804");
        today.Presentation.Listing.ListedOn = new DateOnly(2020, 1, 2);
        var alone = Trading("ALONE", "Alone", "4805");
        await Seed(first, second, undated, today, alone);

        (await OwnDays(first)).Should().Be(Span(null, new DateOnly(2004, 5, 6)));
        (await OwnDays(second))
            .Should()
            .Be(Span(new DateOnly(2004, 5, 7), new DateOnly(2009, 3, 2)));
        (await OwnDays(undated)).Should().Be(Span(null, new DateOnly(2020, 1, 1)));
        (await OwnDays(today)).Should().Be(Span(new DateOnly(2020, 1, 2), null));

        today.Presentation.Listing.ListedOn = null;
        await _dbContext.SaveChangesAsync();
        (await OwnDays(today)).Should().Be(Span(new DateOnly(2009, 3, 3), null));
        (await OwnDays(undated)).Should().Be(Span(null, null), "no date places its end");
        (await OwnDays(alone)).Should().Be(Span(null, null));
    }

    // Its history is older than its hold on the ticker, so an earlier holder's end says nothing of where it starts.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnDays_OfALineThatHadAnotherTicker_KeepAnOpenStart(bool aliasOfTheListing)
    {
        var renamed = Trading("BACK", "Renamed", "4901");
        if (aliasOfTheListing)
            renamed.Presentation.Listing.TickerAliases.Add(
                new EquityListingTickerAlias { Ticker = "PRIOR", EvidenceSource = "test" }
            );
        else
            _dbContext.Add(
                new EquityIssuerTickerAlias { EquityIssuerId = renamed.Id, Ticker = "PRIOR" }
            );
        await Seed(Departed("BACK", "Earlier", "4902", new DateOnly(2009, 3, 2)), renamed);

        (await OwnDays(renamed)).Should().Be(Span(null, null));
    }

    private async Task<(DateOnly? From, DateOnly? Through)> OwnDays(EquityIssuer issuer)
    {
        var days = await _repository.GetOwnDays(issuer.Presentation.Listing);
        return (days.From, days.Through);
    }

    private static (DateOnly? From, DateOnly? Through) Span(DateOnly? from, DateOnly? through) =>
        (from, through);

    private static EquityIssuer Departed(string ticker, string name, string cik, DateOnly? on) =>
        EquityIssuerSeed.Create(
            Ticker: ticker,
            Active: false,
            DelistedOn: on,
            Name: name,
            Cik: cik
        );

    private static EquityIssuer Trading(string ticker, string name, string cik) =>
        EquityIssuerSeed.Create(Ticker: ticker, Name: name, Cik: cik);

    // A line of its own security, as the directory sync stores each symbol.
    private static EquityListing Retire(EquityIssuer issuer, string ticker, DateOnly on)
    {
        var line = UsEquityDirectory.GetOrAddListing(issuer, ticker);
        line.Active = false;
        line.DelistedOn = on;
        return line;
    }

    private static EquityListing AddLine(EquitySecurity security, string ticker)
    {
        var line = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = "US",
            Active = false,
        };
        security.Listings.Add(line);
        return line;
    }

    private static string Id(EquityIssuer issuer) => issuer.Presentation.Listing.Id.ToString();

    private static EquityListing Line(EquityIssuer issuer, string ticker) =>
        issuer
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == ticker);

    private async Task Seed(params EquityIssuer[] issuers)
    {
        _dbContext.AddRange(issuers);
        await _dbContext.SaveChangesAsync();
    }
}
