using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks;

// Contract: on a market where a preferred share never presents its company, no withdrawal or day's trading makes one the
// company's main listing.
public class EquityPreferredSharePresentationTests
{
    private static readonly DateOnly Today = new(2026, 12, 25);

    [Theory]
    [InlineData(EquitySecurityKind.OrdinaryShare)]
    [InlineData(EquitySecurityKind.TrustUnit)]
    public void Busier_PreferredShare_NeverTakesTheCompany(EquitySecurityKind presentedKind)
    {
        var issuer = Company(presentedKind, out var presented, out var preferred);
        var activity = new Dictionary<Guid, EquityLineActivity>
        {
            [presented.Id] = new(Today, 10),
            [preferred.Id] = new(Today, 1_000_000),
        };

        EquityPresentationRule.Busier(issuer, activity, [], Today).Should().BeNull();
    }

    [Fact]
    public void Apply_WithdrawnOrdinaryShare_DoesNotGiveWayToThePreferredShare()
    {
        var issuer = Company(EquitySecurityKind.OrdinaryShare, out var ordinary, out _);
        ordinary.Active = false;

        EquityPresentationRule.Apply([issuer], []).Should().Be(0);

        issuer.Presentation.Listing.Should().BeSameAs(ordinary);
    }

    private static EquityIssuer Company(
        EquitySecurityKind kind,
        out EquityListing presented,
        out EquityListing preferred
    )
    {
        var issuer = new EquityIssuer { Name = "Abc Corp" };
        presented = Line(issuer, "ABC", kind);
        preferred = Line(issuer, "ABC-PR-A", EquitySecurityKind.PreferredShare);
        issuer.Presentation = new EquityIssuerPresentation
        {
            Issuer = issuer,
            Listing = presented,
            EquityListingId = presented.Id,
        };
        return issuer;
    }

    private static EquityListing Line(EquityIssuer issuer, string ticker, EquitySecurityKind kind)
    {
        var security = new EquitySecurity { Issuer = issuer, SecurityType = kind };
        issuer.Securities.Add(security);
        var listing = new EquityListing
        {
            Security = security,
            Ticker = ticker,
            MarketCountryCode = "CA",
            MarketIdentifierCode = "XTSE",
            TradingCurrency = "CAD",
            Active = true,
            IsDirectoryListed = true,
            IdentityState = EquityIdentityState.Verified,
        };
        security.Listings.Add(listing);
        return listing;
    }
}
