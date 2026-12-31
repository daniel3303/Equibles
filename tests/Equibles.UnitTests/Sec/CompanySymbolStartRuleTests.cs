using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;

namespace Equibles.UnitTests.Sec;

public class CompanySymbolStartRuleTests
{
    private const string Ticker = "NEWC";
    private const string ActiveCusip = "900000109";

    private static readonly Guid Active = Guid.NewGuid();
    private static readonly Guid Closed = Guid.NewGuid();
    private static readonly Guid OtherClosed = Guid.NewGuid();
    private static readonly Guid ClosedListing = Guid.NewGuid();
    private static readonly Guid OtherClosedListing = Guid.NewGuid();
    private static readonly EquityListingReference Listing = new(Guid.NewGuid(), Active, Ticker);

    private static readonly CompanySymbolNumber Old = Proven(
        "100000108",
        new(2019, 3, 1),
        new(2020, 6, 30)
    );

    private static CompanySymbolNumber Proven(string cusip, DateOnly first, DateOnly last) =>
        new(cusip, first, last, SymbolNumberHolder.Closed, ClosedListing, Closed);

    private static CompanySymbolNumber Number(
        SymbolNumberHolder holder,
        string cusip,
        DateOnly first,
        DateOnly last
    ) => new(cusip, first, last, holder);

    private static ReusedCompanySymbol Derive(params CompanySymbolNumber[] numbers) =>
        CompanySymbolStartRule.Derive(Listing, numbers, [ActiveCusip]);

    private static ILookup<Guid, SpelledListing> Spelled(
        params (Guid Issuer, Guid Listing, bool Delisted)[] listings
    ) => listings.ToLookup(row => row.Issuer, row => new SpelledListing(row.Listing, row.Delisted));

    [Fact]
    public void HolderOf_OneOtherCompanyWithOneDelistedListing_IsItsClosedListing()
    {
        var (holder, listing, issuer) = CompanySymbolStartRule.HolderOf(
            Active,
            [Closed, Closed],
            Spelled((Closed, ClosedListing, true))
        );

        holder.Should().Be(SymbolNumberHolder.Closed);
        listing.Should().Be(ClosedListing);
        issuer.Should().Be(Closed);
    }

    [Fact]
    public void HolderOf_AnythingElse_ProvesNoClosedListing()
    {
        SymbolNumberHolder Of(
            Guid[] issuers,
            params (Guid Issuer, Guid Listing, bool Delisted)[] listings
        )
        {
            var (holder, listing, issuer) = CompanySymbolStartRule.HolderOf(
                Active,
                issuers,
                Spelled(listings)
            );
            listing.Should().BeNull();
            issuer.Should().BeNull();
            return holder;
        }

        Of([]).Should().Be(SymbolNumberHolder.Nobody);
        Of([Active]).Should().Be(SymbolNumberHolder.Own);
        Of([Active, Closed], (Closed, ClosedListing, true)).Should().Be(SymbolNumberHolder.Shared);
        Of([Closed, OtherClosed], (Closed, ClosedListing, true))
            .Should()
            .Be(SymbolNumberHolder.Others);
        Of([Closed], (Closed, ClosedListing, false)).Should().Be(SymbolNumberHolder.Others);
        Of([Closed]).Should().Be(SymbolNumberHolder.Others);
        Of([Closed], (Closed, ClosedListing, true), (Closed, OtherClosedListing, true))
            .Should()
            .Be(SymbolNumberHolder.SeveralListings);
    }

    [Fact]
    public void Derive_ProvenNumber_StartsTheDayAfterItLastSettled()
    {
        var symbol = Derive(
            Proven("100000207", new(2018, 1, 10), new(2018, 6, 20)),
            Old,
            Number(SymbolNumberHolder.Own, ActiveCusip, new(2022, 2, 1), new(2024, 5, 1))
        );

        symbol.StartsOn.Should().Be(new DateOnly(2020, 7, 1));
        symbol.Unresolved.Should().BeNull();
        symbol.ClosedListingId.Should().Be(ClosedListing);
        symbol.HeldFrom.Should().Be(new DateOnly(2022, 2, 1));
        symbol.QuestionedBefore.Should().Be(new DateOnly(2022, 2, 1));
    }

    [Fact]
    public void Derive_NoLaterNumber_LeavesEveryDayInQuestion()
    {
        var symbol = Derive(Old);

        symbol.StartsOn.Should().Be(new DateOnly(2020, 7, 1));
        symbol.HeldFrom.Should().BeNull();
        symbol.QuestionedBefore.Should().BeNull();
    }

    [Fact]
    public void Derive_NoNumber_HasNoStartAndNoRowInQuestion()
    {
        var symbol = Derive();

        symbol.StartsOn.Should().BeNull();
        symbol.Unresolved.Should().Be(CompanySymbolUnresolvedReason.NoNumber);
        symbol.QuestionedBefore.Should().Be(DateOnly.MinValue);
    }

    [Theory]
    [InlineData(SymbolNumberHolder.Nobody, CompanySymbolUnresolvedReason.NoProvenNumber)]
    [InlineData(SymbolNumberHolder.Others, CompanySymbolUnresolvedReason.NoProvenNumber)]
    [InlineData(SymbolNumberHolder.Shared, CompanySymbolUnresolvedReason.NoProvenNumber)]
    [InlineData(
        SymbolNumberHolder.SeveralListings,
        CompanySymbolUnresolvedReason.SeveralClosedListings
    )]
    public void Derive_NoNumberProven_HasNoStart(
        SymbolNumberHolder holder,
        CompanySymbolUnresolvedReason reason
    )
    {
        var symbol = Derive(
            Number(holder, "100000108", new(2019, 3, 1), new(2020, 6, 30)),
            Number(SymbolNumberHolder.Own, ActiveCusip, new(2022, 2, 1), new(2024, 5, 1))
        );

        symbol.StartsOn.Should().BeNull();
        symbol.Unresolved.Should().Be(reason);
        symbol.QuestionedBefore.Should().Be(new DateOnly(2020, 7, 1));
    }

    [Theory]
    [InlineData("2020-06-30", "2020-07-01", true)]
    [InlineData("2018-01-02", "2024-05-01", true)]
    [InlineData("2020-06-30", "2020-06-30", false)]
    [InlineData("2020-07-01", "2024-05-01", false)]
    public void Derive_AnyNumberOnBothSidesOfTheStart_IsNoChangeOfHolder(
        string first,
        string last,
        bool contradicted
    )
    {
        var symbol = Derive(
            Old,
            Number(
                SymbolNumberHolder.Nobody,
                "500000502",
                DateOnly.Parse(first),
                DateOnly.Parse(last)
            )
        );

        symbol
            .Unresolved.Should()
            .Be(contradicted ? CompanySymbolUnresolvedReason.NumberOnBothSides : null);
        symbol.StartsOn.HasValue.Should().Be(!contradicted);
    }

    [Theory]
    // The active company's stored number.
    [InlineData("900000208", null)]
    // A later number nobody is known to hold, so only the active company's.
    [InlineData("500000304", "500000502")]
    public void Derive_OldNumberSharesTheActiveIssuerPart_IsNoChangeOfHolder(
        string oldCusip,
        string laterCusip
    )
    {
        var old = Proven(oldCusip, new(2019, 3, 1), new(2020, 6, 30));
        var symbol =
            laterCusip == null
                ? Derive(old)
                : Derive(
                    old,
                    Number(SymbolNumberHolder.Nobody, laterCusip, new(2022, 2, 1), new(2024, 5, 1))
                );

        symbol.StartsOn.Should().BeNull();
        symbol.Unresolved.Should().Be(CompanySymbolUnresolvedReason.SameIssuer);
    }

    private static void Goes(ReusedCompanySymbol symbol, Guid closed, params DateOnly[] days)
    {
        var (closedListingId, unresolved) = CompanySymbolStartRule.Place(symbol, days);
        closedListingId.Should().Be(closed);
        unresolved.Should().BeNull();
    }

    private static void Stays(
        ReusedCompanySymbol symbol,
        CompanySymbolRowOutcome? reason,
        params DateOnly[] days
    )
    {
        var (closedListingId, unresolved) = CompanySymbolStartRule.Place(symbol, days);
        closedListingId.Should().BeNull();
        unresolved.Should().Be(reason);
    }

    [Fact]
    public void Place_ByTheOneNumberThatCoversTheDay()
    {
        var symbol = Derive(
            Old,
            Number(SymbolNumberHolder.Nobody, "500000502", new(2019, 9, 2), new(2019, 9, 30)),
            Number(SymbolNumberHolder.Nobody, "600000601", new(2018, 3, 1), new(2018, 3, 30)),
            Number(SymbolNumberHolder.Others, "700000700", new(2018, 6, 1), new(2018, 6, 29)),
            Number(SymbolNumberHolder.Own, ActiveCusip, new(2022, 2, 1), new(2024, 5, 1))
        );

        Goes(symbol, ClosedListing, Old.FirstSettledOn);
        Goes(symbol, ClosedListing, Old.LastSettledOn);
        Stays(symbol, CompanySymbolRowOutcome.NoNumber, Old.FirstSettledOn.AddDays(-1));
        Stays(symbol, CompanySymbolRowOutcome.BetweenHolders, Old.LastSettledOn.AddDays(1));
        Stays(symbol, CompanySymbolRowOutcome.SeveralNumbers, new DateOnly(2019, 9, 2));
        Stays(symbol, CompanySymbolRowOutcome.UnknownNumber, new DateOnly(2018, 3, 1));
        Stays(symbol, CompanySymbolRowOutcome.UnprovenNumber, new DateOnly(2018, 6, 1));
        Stays(symbol, null, new DateOnly(2022, 2, 1));
    }

    [Fact]
    public void Place_AWeekPartlyInsideTheNumber_StaysUnresolved()
    {
        var symbol = Derive(Old);

        Goes(symbol, ClosedListing, new DateOnly(2020, 6, 29), new DateOnly(2020, 6, 30));
        Stays(
            symbol,
            CompanySymbolRowOutcome.PartOfWeek,
            new DateOnly(2020, 6, 30),
            new DateOnly(2020, 7, 1)
        );
    }

    [Fact]
    public void Place_TwoClosedCompanies_GivesEachItsOwnDays()
    {
        var earlier = new CompanySymbolNumber(
            "300000306",
            new(2017, 7, 3),
            new(2018, 2, 1),
            SymbolNumberHolder.Closed,
            OtherClosedListing,
            OtherClosed
        );
        var symbol = Derive(earlier, Old);

        symbol.StartsOn.Should().Be(new DateOnly(2020, 7, 1));
        symbol.ClosedListingId.Should().Be(ClosedListing);
        Goes(symbol, OtherClosedListing, new DateOnly(2018, 1, 2));
        Goes(symbol, ClosedListing, new DateOnly(2019, 6, 3));
    }

    [Fact]
    public void Place_NoStart_NeverGivesARowAway()
    {
        var symbol = Derive(
            Old,
            Number(SymbolNumberHolder.Own, ActiveCusip, new(2020, 6, 1), new(2024, 5, 1))
        );

        symbol.StartsOn.Should().BeNull();
        Stays(symbol, CompanySymbolRowOutcome.NoStart, new DateOnly(2019, 6, 3));
    }
}
