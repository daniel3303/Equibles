using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks;

public class EquityListingReferenceMarkTests
{
    [Fact]
    public void AProductTheReferenceDirectoryReleases_StaysMarkedAsOnceListedThere()
    {
        EquityIssuer bank = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "BANK");

        UsEquityDirectory.ReplaceReferenceSymbols(bank, ["NOTE"]);
        UsEquityDirectory.ReplaceReferenceSymbols(bank, []);

        var note = bank
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "NOTE");
        note.IsReferenceListed.Should().BeFalse();
        note.WasReferenceListed.Should().BeTrue();
        bank.Presentation.Listing.WasReferenceListed.Should().BeFalse();
    }

    // Every US directory writer names its main line through SelectPrimary, so this is what keeps them all off a company its
    // home listing presents; once that listing is withdrawn, the US line presents the company again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplaceDirectorySymbols_HomeListingStandsIn_KeepsItWhileItIsListed(bool homeListed)
    {
        EquityIssuer company = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "ABCDF");
        var us = company.Presentation.Listing;
        var home = new EquityListing
        {
            Ticker = "ABCD",
            MarketCountryCode = "CA",
            IdentityState = EquityIdentityState.Verified,
            Active = homeListed,
            IsDirectoryListed = homeListed,
        };
        company.Securities.Add(new EquitySecurity { Issuer = company, Listings = [home] });
        company.Presentation.PreviousListing = us;
        company.Presentation.PreviousEquityListingId = us.Id;
        company.Presentation.Listing = home;
        company.Presentation.EquityListingId = home.Id;

        UsEquityDirectory.ReplaceDirectorySymbols(company, "ABCXF", ["ABCDF"], activate: true);

        var renamed = UsEquityDirectory.MainLine(company);
        renamed.Ticker.Should().Be("ABCXF");
        renamed.Active.Should().BeTrue();
        company.Presentation.Listing.Should().BeSameAs(homeListed ? home : renamed);
        UsEquityDirectory.StoodInFor(company).Should().BeSameAs(homeListed ? renamed : null);
    }
}
