using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;

namespace Equibles.UnitTests.Sec;

public class CompanySymbolStartRuleTests
{
    private const string Ticker = "NEWC";
    private const string ActiveCusip = "900000109";

    private static readonly Guid Active = Guid.NewGuid();
    private static readonly EquityListingReference Listing = new(Guid.NewGuid(), Active, Ticker);
    private static readonly ClosedSymbolHolder Closed = new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        new(2020, 6, 30)
    );
    private static readonly ClosedSymbolHolder OtherClosed = new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        new(2018, 2, 1)
    );

    private static readonly CompanySymbolNumber Old = Proven(
        "100000108",
        new(2019, 3, 1),
        new(2020, 6, 30)
    );

    private static CompanySymbolNumber Proven(
        string cusip,
        DateOnly first,
        DateOnly last,
        ClosedSymbolHolder closed = null
    ) => new(cusip, first, last, SymbolNumberHolder.Closed, closed ?? Closed);

    private static CompanySymbolNumber Number(
        SymbolNumberHolder holder,
        string cusip,
        DateOnly first,
        DateOnly last
    ) => new(cusip, first, last, holder);

    private static ReusedCompanySymbol Derive(params CompanySymbolNumber[] numbers) =>
        DeriveTraded(null, numbers);

    private static ReusedCompanySymbol DeriveTraded(
        DateOnly? firstTradedOn,
        params CompanySymbolNumber[] numbers
    ) =>
        CompanySymbolStartRule.Derive(
            Listing,
            numbers,
            [ActiveCusip],
            firstTradedOn,
            Closed.DelistedOn
        );

    private static SpelledListing Listed(ClosedSymbolHolder holder, bool delisted = true) =>
        new(holder.ListingId, holder.EquityIssuerId, delisted ? holder.DelistedOn : null);

    [Fact]
    public void HolderOf_OneOtherCompanyWithOneDelistedListing_IsItsClosedListing()
    {
        var (holder, closed) = CompanySymbolStartRule.HolderOf(
            Active,
            [Closed.EquityIssuerId, Closed.EquityIssuerId],
            [Listed(Closed), new(Listing.EquityListingId, Active, null)]
        );

        holder.Should().Be(SymbolNumberHolder.Closed);
        closed.Should().Be(Closed);
    }

    [Fact]
    public void HolderOf_AnythingElse_ProvesNoClosedListing()
    {
        SymbolNumberHolder Of(Guid[] issuers, params SpelledListing[] listings)
        {
            var (holder, closed) = CompanySymbolStartRule.HolderOf(Active, issuers, listings);
            closed.Should().BeNull();
            return holder;
        }

        var issuer = Closed.EquityIssuerId;
        Of([]).Should().Be(SymbolNumberHolder.Nobody);
        Of([Active]).Should().Be(SymbolNumberHolder.Own);
        Of([Active, issuer], Listed(Closed)).Should().Be(SymbolNumberHolder.Shared);
        Of([issuer, OtherClosed.EquityIssuerId], Listed(Closed))
            .Should()
            .Be(SymbolNumberHolder.Others);
        Of([issuer], Listed(Closed, delisted: false)).Should().Be(SymbolNumberHolder.Others);
        Of([issuer]).Should().Be(SymbolNumberHolder.Others);
        Of([issuer], Listed(Closed), new(Guid.NewGuid(), issuer, new DateOnly(2018, 1, 5)))
            .Should()
            .Be(SymbolNumberHolder.SeveralListings);
    }

    [Fact]
    public void Derive_NothingKnownOfTheActiveListing_StartsTheDayAfterTheLastSettlement()
    {
        var symbol = Derive(Proven("100000207", new(2018, 1, 10), new(2018, 6, 20)), Old);

        symbol.StartsOn.Should().Be(new DateOnly(2020, 7, 1));
        symbol.Unresolved.Should().BeNull();
        symbol.ClosedListingId.Should().Be(Closed.ListingId);
        symbol.FirstOwnDay.Should().BeNull("only the directory says the symbol changed hands");
        symbol.QuestionedBefore.Should().Be(new DateOnly(2020, 7, 1));
    }

    // The closed listing's last day is 30 June 2020 and its number fails on until 30 October.
    [Theory]
    [InlineData("2020-08-03", null, "2020-08-03")]
    [InlineData(null, "2020-08-03", "2020-08-03")]
    [InlineData("2020-08-03", "2020-09-01", "2020-08-03")]
    [InlineData("2020-09-01", "2020-08-03", "2020-08-03")]
    [InlineData("2021-01-04", "2021-02-01", "2020-10-31")]
    public void Derive_TheActiveListingsFirstOwnDay_StartsItWhenEarlier(
        string firstTradedOn,
        string firstSettledOn,
        string startsOn
    )
    {
        DateOnly? Day(string day) => day == null ? null : DateOnly.Parse(day);
        var late = Proven("100000108", new(2019, 3, 1), new(2020, 10, 30));
        var symbol = Day(firstSettledOn) is { } settled
            ? DeriveTraded(
                Day(firstTradedOn),
                late,
                Number(SymbolNumberHolder.Own, ActiveCusip, settled, new(2024, 5, 1))
            )
            : DeriveTraded(Day(firstTradedOn), late);

        symbol.StartsOn.Should().Be(DateOnly.Parse(startsOn));
        symbol.QuestionedBefore.Should().Be(DateOnly.Parse(startsOn));
    }

    [Theory]
    [InlineData("2020-06-30", true)]
    [InlineData("2019-01-02", true)]
    [InlineData("2020-07-01", false)]
    public void Derive_FirstOwnDayNotAfterTheDelisting_HasNoStart(string firstOwn, bool overlaps)
    {
        var symbol = DeriveTraded(DateOnly.Parse(firstOwn), Old);

        symbol.StartsOn.HasValue.Should().Be(!overlaps);
        symbol.Unresolved.Should().Be(overlaps ? CompanySymbolUnresolvedReason.Overlap : null);
        symbol.FirstOwnDay.Should().Be(DateOnly.Parse(firstOwn));
    }

    [Fact]
    public void Derive_NoNumber_QuestionsTheRowsUpToTheDelisting()
    {
        var symbol = Derive();

        symbol.StartsOn.Should().BeNull();
        symbol.Unresolved.Should().Be(CompanySymbolUnresolvedReason.NoNumber);
        symbol.QuestionedBefore.Should().Be(new DateOnly(2020, 7, 1));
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
            Number(holder, "100000108", new(2019, 3, 1), new(2020, 9, 30)),
            // First settled long after the delisting, so it puts no row in question.
            Number(SymbolNumberHolder.Nobody, "500000502", new(2022, 2, 1), new(2024, 5, 1))
        );

        symbol.StartsOn.Should().BeNull();
        symbol.Unresolved.Should().Be(reason);
        symbol.QuestionedBefore.Should().Be(new DateOnly(2020, 10, 1));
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

    private static void Goes(
        ReusedCompanySymbol symbol,
        ClosedSymbolHolder expected,
        params DateOnly[] days
    )
    {
        var (closed, unresolved) = CompanySymbolStartRule.Place(symbol, days, namesNumber: false);
        closed.Should().Be(expected);
        unresolved.Should().BeNull();
    }

    private static void Stays(
        ReusedCompanySymbol symbol,
        CompanySymbolRowOutcome? reason,
        params DateOnly[] days
    )
    {
        var (closed, unresolved) = CompanySymbolStartRule.Place(symbol, days, namesNumber: false);
        closed.Should().BeNull();
        unresolved.Should().Be(reason);
    }

    // The review's case: delisted in June, the number fails until October, the active one trades in August.
    [Fact]
    public void Place_ADayAfterTheDelisting_IsProvenOnlyForARowThatNamesItsNumber()
    {
        var symbol = DeriveTraded(
            new DateOnly(2020, 8, 3),
            Proven("100000108", new(2019, 3, 1), new(2020, 10, 30))
        );

        symbol.StartsOn.Should().Be(new DateOnly(2020, 8, 3));
        Goes(symbol, Closed, new DateOnly(2020, 6, 30));
        foreach (var day in new DateOnly[] { new(2020, 7, 1), new(2020, 7, 31), new(2020, 8, 3) })
        {
            Stays(symbol, CompanySymbolRowOutcome.AfterDelisting, day);
            CompanySymbolStartRule
                .Place(symbol, [day], namesNumber: true)
                .Closed.Should()
                .Be(Closed);
        }
        Stays(
            symbol,
            CompanySymbolRowOutcome.PartOfWeek,
            new DateOnly(2020, 6, 30),
            new DateOnly(2020, 7, 1)
        );
    }

    [Fact]
    public void Place_ByTheOneNumberThatCoversTheDay()
    {
        var symbol = Derive(
            Old,
            Number(SymbolNumberHolder.Nobody, "500000502", new(2019, 9, 2), new(2019, 9, 30)),
            Number(SymbolNumberHolder.Nobody, "600000601", new(2018, 3, 1), new(2018, 3, 30)),
            Number(SymbolNumberHolder.Others, "700000700", new(2018, 6, 1), new(2018, 6, 29))
        );

        Goes(symbol, Closed, Old.FirstSettledOn);
        Goes(symbol, Closed, Old.LastSettledOn);
        Stays(symbol, CompanySymbolRowOutcome.NoNumber, Old.FirstSettledOn.AddDays(-1));
        Stays(symbol, CompanySymbolRowOutcome.SeveralNumbers, new DateOnly(2019, 9, 2));
        Stays(symbol, CompanySymbolRowOutcome.UnknownNumber, new DateOnly(2018, 3, 1));
        Stays(symbol, CompanySymbolRowOutcome.UnprovenNumber, new DateOnly(2018, 6, 1));
    }

    [Fact]
    public void Place_AWeekPartlyInsideTheNumber_StaysUnresolved()
    {
        var symbol = Derive(Old);

        Goes(symbol, Closed, new DateOnly(2020, 6, 29), new DateOnly(2020, 6, 30));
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
        var earlier = Proven("300000306", new(2017, 7, 3), new(2018, 2, 1), OtherClosed);
        var symbol = Derive(earlier, Old);

        symbol.StartsOn.Should().Be(new DateOnly(2020, 7, 1));
        symbol.ClosedListingId.Should().Be(Closed.ListingId);
        Goes(symbol, OtherClosed, new DateOnly(2018, 1, 2));
        Goes(symbol, Closed, new DateOnly(2019, 6, 3));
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
