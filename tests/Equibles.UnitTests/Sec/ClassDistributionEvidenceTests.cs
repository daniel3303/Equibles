using Equibles.Sec.BusinessLogic;

namespace Equibles.UnitTests.Sec;

public class ClassDistributionEvidenceTests
{
    private static readonly DateOnly ExDate = new(2007, 2, 6);

    // 10-K, Item 7. https://www.sec.gov/Archives/edgar/data/887733/000119312507254894/d10k.htm
    private const string Issued =
        "On February 5, 2007, we issued a stock dividend on our common stock and Class B common stock to stockholders of record as of January 14, 2007. The stock dividend was in the form of two shares of our Class A common stock for each outstanding share of our common stock and Class B common stock.";

    [Fact]
    public void Confirms_DatedIssuance_MatchesOnlyTheReportedClassRatioAndDay()
    {
        ClassDistributionEvidence.Confirms(Issued, ExDate, 2, "A").Should().BeTrue();
        ClassDistributionEvidence.Confirms(Issued, ExDate, 2, "C").Should().BeFalse();
        ClassDistributionEvidence.Confirms(Issued, ExDate, 1, "A").Should().BeFalse();
        ClassDistributionEvidence.Confirms(Issued, ExDate.AddDays(1), 2, "A").Should().BeFalse();
    }

    [Fact]
    public void Confirms_AnotherClassAndDate_UsesTheFiledTerms()
    {
        var filing =
            "The stock dividend was in the form of one share of Class C common stock for each share of common stock. Class C common stock was distributed to shareholders on July 2, 2019.";
        ClassDistributionEvidence
            .Confirms(filing, new DateOnly(2019, 7, 3), 1, "C")
            .Should()
            .BeTrue();
    }

    [Theory]
    [InlineData(
        "declining sales and margins in garden distribution; | | :--- | :--- | | • | seasonality and fluctuations in our operating results and cash flows;"
    )]
    [InlineData("Growth in distribution increased cash flow from operations.")]
    [InlineData("Our distribution network supports positive cash-flow trends.")]
    public void Confirms_BusinessDistributionAndCashFlows_DoNotContradictPayment(string operations)
    {
        ClassDistributionEvidence
            .Confirms(Issued + " " + operations, ExDate, 2, "")
            .Should()
            .BeTrue();
    }

    [Theory]
    [InlineData("We paid a cash dividend on the common stock.")]
    [InlineData("The distribution consisted of common shares and cash.")]
    [InlineData("Shareholders could elect to receive this distribution in cash instead of shares.")]
    [InlineData("The distribution was rescinded.")]
    [InlineData("Holders could elect cash instead of shares.")]
    [InlineData("We withdrew the offer and rescinded the distribution.")]
    [InlineData("The dividend was payable in cash.")]
    [InlineData("The dividend was paid in shares and $0.30 per share.")]
    public void Confirms_ConflictingTermsElsewhereInReport_Abstains(string terms)
    {
        var report = Issued + " " + new string('x', 240) + ". " + terms;
        ClassDistributionEvidence.Confirms(report, ExDate, 2, "").Should().BeFalse();
    }

    [Theory]
    [InlineData("we issued", "we did not issue")]
    [InlineData("we issued", "we proposed")]
    [InlineData("we issued", "we declared")]
    [InlineData("we issued", "we may issue")]
    [InlineData("two shares", "two shares plus cash")]
    [InlineData("two shares", "a choice of cash or two shares")]
    [InlineData("Class A", "Class B")]
    [InlineData("February 5, 2007", "February 5, 2006")]
    public void Confirms_UnsupportedTerms_Abstains(string original, string replacement)
    {
        ClassDistributionEvidence
            .Confirms(Issued.Replace(original, replacement), ExDate, 2, "")
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData("We have never paid cash dividends on either class of common stock.")]
    [InlineData("Dividends were paid in shares.")]
    [InlineData("On February 5, 2007, we distributed shares.")]
    [InlineData(Issued + " We also paid a dividend of $0.30 per share.")]
    [InlineData(Issued + " Each holder also received $0.30.")]
    [InlineData(Issued + " We also paid cash per share to the holders.")]
    [InlineData(Issued + " We later rescinded the stock dividend.")]
    [InlineData(Issued + " The transaction was withdrawn.")]
    [InlineData(Issued + " Some holders elected cash.")]
    public void Confirms_MissingOrConflictingEvidence_Abstains(string text)
    {
        ClassDistributionEvidence.Confirms(text, ExDate, 2, "A").Should().BeFalse();
    }
}
