using Equibles.Holdings.HostedService.Services;

namespace Equibles.UnitTests.Holdings;

public class Filing13DGXmlParserSharesOutstandingTests
{
    private readonly Filing13DGXmlParser _sut = new();

    private static string Asset(string name) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Holdings13DG", name)
        );

    [Fact]
    public void ParseFiling_RealTwoSeas13DA_ExtractsVerifiedIssuerSuppliedPostClosingCount()
    {
        var result = _sut.ParseFiling(
            Asset("sc13da-twoseas-aomc.xml"),
            accessionNumber: "0000902664-26-004833",
            cik: "0001823138",
            filingDate: new DateOnly(2026, 12, 11)
        );

        result.XmlParserVersion.Should().Be(Filing13DGXmlParser.CurrentVersion);
        result.SecuritiesClassTitle.Should().Be("Common Stock, par value $0.0001 per share");
        result.IssuerSuppliedSharesOutstanding.Should().Be(32_162_338);
        result.IssuerSuppliedSharesOutstandingAsOf.Should().Be(new DateOnly(2026, 12, 9));
    }

    // Why a stored count always has its title: the title replay and SharesOutstandingProvider rely on it.
    [Fact]
    public void ParseFiling_CountWithoutAClassTitle_StoresNoCount()
    {
        var untitled = Asset("sc13da-twoseas-aomc.xml")
            .Replace("Common Stock, par value $0.0001 per share</sec", "</sec");

        var result = _sut.ParseFiling(
            untitled,
            accessionNumber: "0000902664-26-004833",
            cik: "0001823138",
            filingDate: new DateOnly(2026, 12, 11)
        );

        result.SecuritiesClassTitle.Should().BeNullOrEmpty();
        result.IssuerSuppliedSharesOutstanding.Should().BeNull();
    }

    [Fact]
    public void ParseFiling_RealGreywolf13GA_RejectsApproximatedStaleCount()
    {
        var result = _sut.ParseFiling(
            Asset("sc13ga-greywolf-aomc.xml"),
            accessionNumber: "0000908834-26-000604",
            cik: "0002067489",
            filingDate: new DateOnly(2026, 12, 11)
        );

        result.XmlParserVersion.Should().Be(Filing13DGXmlParser.CurrentVersion);
        result.IssuerSuppliedSharesOutstanding.Should().BeNull();
        result.IssuerSuppliedSharesOutstandingAsOf.Should().BeNull();
    }

    [Theory]
    [InlineData("sc13da-adia.xml")]
    [InlineData("sc13da-pimco-municipal-preferred.xml")]
    [InlineData("sc13da-vnet-class-a-ordinary-shares.xml")]
    [InlineData("sc13ga-morgan-stanley-x0202.xml")]
    [InlineData("sc13ga-fmr-iperionx-ordinary-shares.xml")]
    [InlineData("sc13ga-vanguard-nvidia.xml")]
    [InlineData("sc13g-allspring-innospec.xml")]
    public void ParseFiling_ExistingNonPostClosingCassettes_DoNotEmitIssuerSuppliedCount(
        string file
    )
    {
        var result = _sut.ParseFiling(
            Asset(file),
            accessionNumber: "0000000000-26-000001",
            cik: "0000000001",
            filingDate: new DateOnly(2026, 12, 11)
        );

        result.IssuerSuppliedSharesOutstanding.Should().BeNull();
    }

    [Theory]
    // Ambiguous: two different outstanding share counts in Item 5(a).
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding following the Closing, as provided by the Issuer. Prior to Closing there were 2,347,568 shares of Common Stock outstanding."
    )]
    // Warrant-inclusive denominator.
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding following the Closing, including 5,678,719 shares issuable upon exercise of warrants, as provided by the Issuer."
    )]
    // Fully diluted denominator.
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding following the Closing on a fully diluted basis, as provided by the Issuer."
    )]
    // Approximated count.
    [InlineData(
        "The percentage is based upon approximately 32,162,338 shares of Common Stock outstanding following the Closing, as provided by the Issuer."
    )]
    // Cites periodic Form 10-Q instead of post-closing issuer supply.
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding as of December 9, 2026, as reported by the Issuer in its Form 10-Q."
    )]
    // No issuer attribution (arbitrary integer matching prohibited).
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding following the Closing."
    )]
    // A holder's event date can coincide with a share count taken just before closing.
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding as of December 9, 2026 before the Closing, as provided by the Issuer."
    )]
    // No closing anchor and no explicit as-of date.
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding, as provided by the Issuer."
    )]
    // Explicit as-of date BEFORE the event date (pre-event count must fail closed).
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding as of December 8, 2026, as provided by the Issuer."
    )]
    // Explicit as-of date older than the event date.
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding as of October 29, 2026, as provided by the Issuer."
    )]
    // Explicit as-of date AFTER filing date (future count).
    [InlineData(
        "The percentage is based upon 32,162,338 shares of Common Stock outstanding as of December 15, 2026, as provided by the Issuer."
    )]
    // Undated count without post-closing proof in the basis clause (closing mentioned only outside basis clause).
    [InlineData(
        "Following the Closing, the Reporting Persons beneficially own shares based upon 32,162,338 shares of Common Stock outstanding, as provided by the Issuer."
    )]
    // Ownership percentages only, no printed denominator (never infer total from percentages).
    [InlineData(
        "The Reporting Persons beneficially own 633,711 shares of Common Stock, representing 2.0% of the outstanding shares following the Closing, as provided by the Issuer."
    )]
    public void ParseFiling_DisallowedItem5Text_IsRejected(string item5Text)
    {
        var xml = Build13DXml(
            "Common Stock, par value $0.0001 per share",
            "12/09/2026",
            633_711,
            "2.0",
            item5Text
        );

        var result = _sut.ParseFiling(
            xml,
            "0000902664-26-004833",
            "0001823138",
            new DateOnly(2026, 12, 11)
        );

        result.IssuerSuppliedSharesOutstanding.Should().BeNull();
    }

    [Fact]
    public void ParseFiling_FutureEventDateAfterFilingDate_IsRejected()
    {
        var xml = Build13DXml(
            "Common Stock, par value $0.0001 per share",
            "12/15/2026",
            633_711,
            "2.0",
            "The percentage is based upon 32,162,338 shares of Common Stock outstanding following the Closing, as provided by the Issuer."
        );

        var result = _sut.ParseFiling(
            xml,
            "0000902664-26-004833",
            "0001823138",
            new DateOnly(2026, 12, 11)
        );

        result.IssuerSuppliedSharesOutstanding.Should().BeNull();
    }

    [Fact]
    public void ParseFiling_CoverPercentDisagreesWithPrintedDenominator_IsRejected()
    {
        var xml = Build13DXml(
            "Common Stock, par value $0.0001 per share",
            "12/09/2026",
            633_711,
            "5.0",
            "The percentage is based upon 32,162,338 shares of Common Stock outstanding following the Closing, as provided by the Issuer."
        );

        var result = _sut.ParseFiling(
            xml,
            "0000902664-26-004833",
            "0001823138",
            new DateOnly(2026, 12, 11)
        );

        result.IssuerSuppliedSharesOutstanding.Should().BeNull();
    }

    [Theory]
    [InlineData("Class A Common Stock, par value $0.0001 per share")]
    [InlineData("American Depositary Shares, each representing 10 Ordinary Shares")]
    [InlineData("Series A Convertible Preferred Stock")]
    [InlineData("Warrants to purchase Common Stock")]
    public void ParseFiling_MultiClassAdrOrNonEquityTitle_IsRejected(string classTitle)
    {
        var xml = Build13DXml(
            classTitle,
            "12/09/2026",
            633_711,
            "2.0",
            "The percentage is based upon 32,162,338 shares of Common Stock outstanding following the Closing, as provided by the Issuer."
        );

        var result = _sut.ParseFiling(
            xml,
            "0000902664-26-004833",
            "0001823138",
            new DateOnly(2026, 12, 11)
        );

        result.IssuerSuppliedSharesOutstanding.Should().BeNull();
    }

    [Fact]
    public void ParseFiling_Schedule13GWithExplicitIssuerSuppliedPostClosingCount_IsAccepted()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <edgarSubmission xmlns="http://www.sec.gov/edgar/schedule13g">
              <headerData><submissionType>SCHEDULE 13G/A</submissionType></headerData>
              <formData>
                <coverPageHeader>
                  <securitiesClassTitle>Common Stock, par value $0.0001 per share (the "Shares")</securitiesClassTitle>
                  <eventDateRequiresFilingThisStatement>12/09/2026</eventDateRequiresFilingThisStatement>
                  <issuerInfo>
                    <issuerCik>0000798528</issuerCik>
                    <issuerCusips><issuerCusipNumber>028710101</issuerCusipNumber></issuerCusips>
                  </issuerInfo>
                </coverPageHeader>
                <coverPageHeaderReportingPersonDetails>
                  <reportingPersonName>Example Fund LP</reportingPersonName>
                  <reportingPersonBeneficiallyOwnedAggregateNumberOfShares>3216234</reportingPersonBeneficiallyOwnedAggregateNumberOfShares>
                  <classPercent>10.0</classPercent>
                </coverPageHeaderReportingPersonDetails>
                <items>
                  <item4>
                    <classPercent>The percentage reported on the cover page is calculated based upon 32,162,338 Shares outstanding as of December 9, 2026 following the Closing, as provided by the Issuer.</classPercent>
                  </item4>
                </items>
              </formData>
            </edgarSubmission>
            """;

        var result = _sut.ParseFiling(
            xml,
            "0000908834-26-000605",
            "0002067489",
            new DateOnly(2026, 12, 11)
        );

        result.IssuerSuppliedSharesOutstanding.Should().Be(32_162_338);
        result.IssuerSuppliedSharesOutstandingAsOf.Should().Be(new DateOnly(2026, 12, 9));
    }

    private static string Build13DXml(
        string classTitle,
        string eventDate,
        long aggregateAmount,
        string percentOfClass,
        string item5Text
    ) =>
        $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <edgarSubmission xmlns="http://www.sec.gov/edgar/schedule13D">
              <headerData><submissionType>SCHEDULE 13D/A</submissionType></headerData>
              <formData>
                <coverPageHeader>
                  <securitiesClassTitle>{classTitle}</securitiesClassTitle>
                  <dateOfEvent>{eventDate}</dateOfEvent>
                  <issuerInfo>
                    <issuerCIK>0000798528</issuerCIK>
                    <issuerCusips><issuerCusipNumber>028710101</issuerCusipNumber></issuerCusips>
                  </issuerInfo>
                </coverPageHeader>
                <reportingPersons>
                  <reportingPersonInfo>
                    <reportingPersonName>Example Holder LP</reportingPersonName>
                    <aggregateAmountOwned>{aggregateAmount}.00</aggregateAmountOwned>
                    <percentOfClass>{percentOfClass}</percentOfClass>
                  </reportingPersonInfo>
                </reportingPersons>
                <items1To7>
                  <item5>
                    <percentageOfClassSecurities>{item5Text}</percentageOfClassSecurities>
                  </item5>
                </items1To7>
              </formData>
            </edgarSubmission>
            """;
}
