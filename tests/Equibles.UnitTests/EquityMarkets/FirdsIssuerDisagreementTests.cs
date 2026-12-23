using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Gleif.Models;

namespace Equibles.UnitTests.EquityMarkets;

public class FirdsIssuerDisagreementTests
{
    private const string Aktor = "213800SNEJL2ZM642D98";
    private const string Intracom = "213800LNWF1WPJ3CH702";
    private const string Trastor = "213800U7SBKWW79CBG88";
    private const string Reporter = "213800D1EI4B9WTWWD28";

    [Fact]
    public void AgreedIssuerBypassesTheDecisionEvenWhenItsMetadataWouldExcludeIt()
    {
        var line = Share("GRS432003028", Intracom);
        var agency = Agency(line, Intracom, "GB", "FUND");
        agency.RegistrationStatus = "DUPLICATE";

        Assert.False(FirdsIssuerDisagreement.Applies(line, agency));
        Assert.Null(FirdsIssuerDisagreement.Resolve(line, Register(line), agency));
    }

    [Fact]
    public void HomeCountryBeatsAnotherCandidateWithASiblingShare()
    {
        var line = Share("GRS487003006", Reporter);
        var decision = FirdsIssuerDisagreement.Resolve(
            line,
            Register(line, "GB"),
            Agency(line, Trastor),
            new Dictionary<string, string> { [Trastor] = "GRS432003028" }
        );
        Assert.Equal(Trastor, decision.Winner.LegalEntityIdentifier);
        Assert.Equal("legal-address-country", decision.Reason);
    }

    [Fact]
    public void AktorWaitsUntilTheOtherCompanyHasAShareNamedByBoth()
    {
        var line = Share("GRS432003028", Intracom);
        var register = Register(line);
        var agency = Agency(line, Aktor);
        Assert.Null(FirdsIssuerDisagreement.Resolve(line, register, agency));
        var decision = FirdsIssuerDisagreement.Resolve(
            line,
            register,
            agency,
            new Dictionary<string, string> { [Intracom] = "GRS087003000" }
        );
        Assert.Equal(Aktor, decision.Winner.LegalEntityIdentifier);
        Assert.Equal("other-share-named-by-both", decision.Reason);
        Assert.Equal("GRS087003000", decision.OtherIsin);
        Assert.Same(register, decision.RegisterIssuer);
        Assert.Null(
            FirdsIssuerDisagreement.Resolve(
                line,
                register,
                agency,
                new Dictionary<string, string>
                {
                    [Intracom] = "GRS087003000",
                    [Aktor] = "GRS487003006",
                }
            )
        );
    }

    [Theory]
    [InlineData("ESVUFR", "DUPLICATE", "GENERAL", "inactive-or-duplicate")]
    [InlineData("ESVUFR", "ISSUED", "FUND", "fund-for-ordinary-share")]
    [InlineData("EPVUFR", "ISSUED", "FUND", "legal-address-country")]
    public void InactiveAndFundTestsRunBeforeAddress(
        string cfi,
        string registration,
        string category,
        string reason
    )
    {
        var line = Share("GRS487003006", Reporter);
        line.Cfi = cfi;
        var register = Register(line, "GB");
        register.RegistrationStatus = registration;
        register.Category = category;
        var agency = Agency(line, Trastor);

        Assert.Equal(reason, FirdsIssuerDisagreement.Resolve(line, register, agency).Reason);
    }

    [Theory]
    [InlineData("ISSUED")]
    [InlineData("DUPLICATE")]
    public void TwoFundsCannotWinAnOrdinaryShare(string registerStatus)
    {
        var line = Share("GRS487003006", Reporter);
        var register = Register(line, "GB");
        register.Category = "FUND";
        register.RegistrationStatus = registerStatus;
        var agency = Agency(line, Trastor, category: "FUND");
        Assert.Null(FirdsIssuerDisagreement.Resolve(line, register, agency));
    }

    [Theory]
    [InlineData("GB", "B6ES", "H0PO", true)]
    [InlineData("NL", "B5PM", "54M6", true)]
    [InlineData("HU", "8UEG", "BKUX", true)]
    [InlineData("HU", "8UEG", "BMYJ", false)]
    [InlineData("NO", "IQGE", "YI42", true)]
    [InlineData("SE", "XJHM", "XJHM", false)]
    [InlineData("NO", "IQGE", "BJ65", false)]
    public void PublicAndPrivateFormsMustBeAnExplicitPair(
        string jurisdiction,
        string publicForm,
        string privateForm,
        bool decides
    )
    {
        var line = Share("GRS487003006", Reporter);
        var register = Register(line, jurisdiction);
        var agency = Agency(line, Trastor, jurisdiction);
        register.LegalForm = publicForm;
        agency.LegalForm = privateForm;
        var decision = FirdsIssuerDisagreement.Resolve(line, register, agency);
        if (decides)
            Assert.Equal(Reporter, decision.Winner.LegalEntityIdentifier);
        else
            Assert.Null(decision);
    }

    private static FirdsInstrumentRecord Share(string isin, string lei) =>
        new()
        {
            Isin = isin,
            Cfi = "ESVUFR",
            Lei = lei,
        };

    private static GleifIssuerIdentity Register(
        FirdsInstrumentRecord line,
        string country = "GR"
    ) =>
        new()
        {
            RequestedLei = line.Lei,
            LegalEntityIdentifier = line.Lei,
            Country = country,
            Jurisdiction = country,
            Category = "GENERAL",
            EntityStatus = "ACTIVE",
            RegistrationStatus = "ISSUED",
        };

    private static GleifIssuerIdentity Agency(
        FirdsInstrumentRecord line,
        string lei,
        string country = "GR",
        string category = "GENERAL"
    ) =>
        new()
        {
            RequestedIsin = line.Isin,
            LegalEntityIdentifier = lei,
            Country = country,
            Jurisdiction = country,
            Category = category,
            EntityStatus = "ACTIVE",
            RegistrationStatus = "ISSUED",
        };
}
