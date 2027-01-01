using System.Xml.Linq;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Reads the debt section (Item C.9) of recorded Form NPORT-P reports. Each excerpt keeps the
/// report's header, its fund totals and the investment rows named in the test, unedited; the
/// malformed cases edit one recorded row.
/// </summary>
public class NportDebtSectionParserTests
{
    // PGIM Floating Rate Income ETF at 2026-05-29.
    private const string LoanFund = "nport-p-0000940400-26-028365-excerpt.txt";

    // A private-credit fund at 2026-03-31.
    private const string PrivateCreditFund = "nport-p-0001193125-26-237029-excerpt.txt";

    // First American Multi-Manager Fixed-Income Fund at 2026-09-30.
    private const string BondFund = "nport-p-0000894189-26-030695-excerpt.txt";

    private const string LoanTitle = "Davis-Standard Term Loan B 550 2030-11-26";

    [Fact]
    public void Loan_KeepsEveryTermAsFiled()
    {
        var loan = Single(Parse(LoanFund), LoanTitle);

        loan.AssetCategory.Should().Be("LON");
        loan.DebtSectionStated.Should().BeTrue();
        loan.DebtMaturityDate.Should()
            .Be(new DateOnly(2031, 1, 31), "the title's own date differs and is not the source");
        loan.DebtCouponKind.Should().Be("Floating");
        loan.DebtAnnualizedRate.Should().Be(10.88m);
        loan.DebtInDefault.Should().BeFalse();
        loan.DebtInterestInArrears.Should().BeFalse();
        loan.DebtInterestPaidInKind.Should().BeFalse();
    }

    [Fact]
    public void PerpetualBond_WithoutAMaturityDate_KeepsTheOtherTerms()
    {
        var bond = Single(Parse(LoanFund), "WFC V6.125 PERP GG");

        bond.DebtSectionStated.Should().BeTrue();
        bond.DebtMaturityDate.Should().BeNull("the report states N/A");
        bond.DebtAnnualizedRate.Should().Be(6.125m);
        bond.DebtInDefault.Should().BeFalse();
    }

    [Fact]
    public void PaidInKindBond_SetsOnlyThatFlag()
    {
        var bond = Single(Parse(LoanFund), "RADIAT 9.25 03/25/30 144A");

        bond.DebtInterestPaidInKind.Should().BeTrue();
        bond.DebtInDefault.Should().BeFalse();
        bond.DebtInterestInArrears.Should().BeFalse();
    }

    [Fact]
    public void DefaultedLoan_KeepsCouponNoneBesideItsRate()
    {
        var loan = Single(Parse(PrivateCreditFund), "FAT Whole Business Securitization Jr. 2024-1");

        loan.DebtCouponKind.Should().Be("None");
        loan.DebtAnnualizedRate.Should().Be(16.90m);
        loan.DebtInDefault.Should().BeTrue();
        loan.DebtInterestInArrears.Should().BeTrue();
        loan.DebtInterestPaidInKind.Should().BeFalse();
    }

    [Fact]
    public void Rate_WithoutALeadingZero_IsReadAndAFiledZeroStaysZero()
    {
        var filing = Parse(BondFund);

        filing.Holdings.Single(h => h.Name == "KFW").DebtAnnualizedRate.Should().Be(0.75m);
        filing.Holdings.Single(h => h.Name == "STRIPS").DebtAnnualizedRate.Should().Be(0m);
    }

    [Theory]
    [InlineData(LoanFund, "CDS CDX.NA.HY.46.V1")]
    [InlineData(PrivateCreditFund, "Fidelity Government Portfolio, Class III")]
    public void HoldingWithoutTheSection_IsReadAsStatingNone(string file, string title)
    {
        var holding = Single(Parse(file), title);

        holding.DebtSectionStated.Should().BeFalse();
        AssertNoTerm(holding);
    }

    // A debt section under another element describes something else, such as a derivative's reference.
    [Fact]
    public void NestedSection_IsNotTheHoldingsOwn()
    {
        var root = Root(LoanFund);
        var swap = Row(root, "CDS CDX.NA.HY.46.V1");
        Named(swap, "derivativeInfo").Add(new XElement(Named(Row(root, LoanTitle), "debtSec")));

        var holding = Single(Parse(root), "CDS CDX.NA.HY.46.V1");

        holding.DebtSectionStated.Should().BeFalse();
        AssertNoTerm(holding);
    }

    [Fact]
    public void FieldNestedInsideTheSection_IsNotRead()
    {
        var root = Root(LoanFund);
        var section = Named(Row(root, LoanTitle), "debtSec");
        var rate = Named(section, "annualizedRt");
        rate.Remove();
        section.Add(new XElement(rate.Name.Namespace + "currencyInfos", rate));

        var loan = Single(Parse(root), LoanTitle);

        loan.DebtAnnualizedRate.Should().BeNull();
        loan.DebtCouponKind.Should().Be("Floating");
    }

    [Fact]
    public void SeveralSections_AreStatedButNoneIsPicked()
    {
        var root = Root(LoanFund);
        var section = Named(Row(root, LoanTitle), "debtSec");
        section.AddAfterSelf(new XElement(section));

        var loan = Single(Parse(root), LoanTitle);

        loan.DebtSectionStated.Should().BeTrue();
        AssertNoTerm(loan);
        loan.ValueUsd.Should().Be(85231.88m, "the position itself is unaffected");
    }

    [Fact]
    public void EmptySection_IsStatedWithoutTerms()
    {
        var root = Root(LoanFund);
        Named(Row(root, LoanTitle), "debtSec").RemoveNodes();

        var loan = Single(Parse(root), LoanTitle);

        loan.DebtSectionStated.Should().BeTrue();
        AssertNoTerm(loan);
    }

    [Theory]
    [InlineData("maturityDt")]
    [InlineData("couponKind")]
    [InlineData("annualizedRt")]
    [InlineData("isDefault")]
    [InlineData("areIntrstPmntsInArrs")]
    [InlineData("isPaidKind")]
    public void RepeatedField_WithholdsThatFieldAlone(string field)
    {
        var root = Root(LoanFund);
        var element = Named(Named(Row(root, LoanTitle), "debtSec"), field);
        element.AddAfterSelf(new XElement(element));

        var loan = Single(Parse(root), LoanTitle);

        Terms(loan).Should().ContainSingle(term => term.Value == null).Which.Key.Should().Be(field);
    }

    [Theory]
    [InlineData("maturityDt", "")]
    [InlineData("maturityDt", "XXXX")]
    [InlineData("maturityDt", "2031-02-30")]
    [InlineData("maturityDt", "01/31/2031")]
    [InlineData("maturityDt", "2031-01-31T00:00:00")]
    [InlineData("maturityDt", "2031-1-31")]
    [InlineData("couponKind", "N/A")]
    [InlineData("couponKind", "XXXX")]
    [InlineData("couponKind", "Fixed or floating")]
    [InlineData("couponKind", "FixedFixedFixedFixed")]
    [InlineData("annualizedRt", " ")]
    [InlineData("annualizedRt", "N/A")]
    [InlineData("annualizedRt", ".")]
    [InlineData("annualizedRt", "5.25%")]
    [InlineData("annualizedRt", "1,000")]
    [InlineData("annualizedRt", "5,25")]
    [InlineData("annualizedRt", "1e1")]
    [InlineData("annualizedRt", "(5)")]
    [InlineData("annualizedRt", "NaN")]
    [InlineData("annualizedRt", "5.12345678901234567890123456789")]
    [InlineData("annualizedRt", "99999999999999999999999999999999")]
    [InlineData("isDefault", "")]
    [InlineData("isDefault", "X")]
    [InlineData("isDefault", "true")]
    [InlineData("areIntrstPmntsInArrs", "N/A")]
    [InlineData("isPaidKind", "Yes")]
    public void UnusableField_IsUnknownAndLeavesTheRestAlone(string field, string filed)
    {
        var root = Root(LoanFund);
        Named(Named(Row(root, LoanTitle), "debtSec"), field).Value = filed;

        var filing = Parse(root);

        filing.Holdings.Should().HaveCount(4, "a bad term never drops a position");
        Terms(Single(filing, LoanTitle))
            .Should()
            .ContainSingle(term => term.Value == null)
            .Which.Key.Should()
            .Be(field);
    }

    [Theory]
    [InlineData("5.1234567890123456789012345678", "5.1234567890123456789012345678")]
    [InlineData("0005.2500000000000000000000000000000000", "5.25")]
    [InlineData("-0.15", "-0.15")]
    [InlineData("12", "12")]
    public void Rate_KeepsEveryDigitADecimalHolds(string filed, string expected)
    {
        var root = Root(LoanFund);
        Named(Named(Row(root, LoanTitle), "debtSec"), "annualizedRt").Value = filed;

        Single(Parse(root), LoanTitle)
            .DebtAnnualizedRate.Should()
            .Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    // XML Schema's own "this has no value" mark, whatever text or prefix comes with it.
    [Theory]
    [InlineData("isDefault", """<isDefault xsi:nil="true">N</isDefault>""")]
    [InlineData(
        "areIntrstPmntsInArrs",
        """<areIntrstPmntsInArrs xsi:nil=" 1 ">Y</areIntrstPmntsInArrs>"""
    )]
    [InlineData("isPaidKind", """<isPaidKind xsi:nil="">N</isPaidKind>""")]
    [InlineData("annualizedRt", """<annualizedRt xsi:nil="1">0</annualizedRt>""")]
    [InlineData("couponKind", """<couponKind xsi:nil="TRUE">Fixed</couponKind>""")]
    [InlineData(
        "maturityDt",
        """<maturityDt xmlns:i="http://www.w3.org/2001/XMLSchema-instance" i:nil="true">2031-01-31</maturityDt>"""
    )]
    public void FieldMarkedNil_IsUnknownAndLeavesTheRestAlone(string field, string filed)
    {
        var loan = Single(ParseWithLoanElement(field, filed), LoanTitle);

        loan.DebtSectionStated.Should().BeTrue();
        Terms(loan).Should().ContainSingle(term => term.Value == null).Which.Key.Should().Be(field);
    }

    [Theory]
    [InlineData("""<annualizedRt xsi:nil="false">0</annualizedRt>""")]
    [InlineData("""<annualizedRt xsi:nil=" 0 ">0</annualizedRt>""")]
    [InlineData("""<annualizedRt nil="true">0</annualizedRt>""")]
    [InlineData("""<annualizedRt xmlns:xsi="urn:other" xsi:nil="true">0</annualizedRt>""")]
    public void FieldNotMarkedNilBySchema_KeepsItsValue(string filed)
    {
        var loan = Single(ParseWithLoanElement("annualizedRt", filed), LoanTitle);

        loan.DebtAnnualizedRate.Should().Be(0m);
        Terms(loan).Values.Should().NotContainNulls();
    }

    [Theory]
    [InlineData("""xsi:nil="true" """, false)]
    [InlineData("""xsi:nil="1" """, false)]
    [InlineData("""xsi:nil="maybe" """, false)]
    [InlineData("""xmlns:i="http://www.w3.org/2001/XMLSchema-instance" i:nil="1" """, false)]
    [InlineData("""xsi:nil="false" """, true)]
    [InlineData("""xsi:nil="0" """, true)]
    [InlineData("""nil="true" """, true)]
    public void SectionMarkedNil_IsStatedWithoutTerms(string attribute, bool kept)
    {
        var text = Text(LoanFund);
        var loanAt = text.IndexOf(LoanTitle, StringComparison.Ordinal);
        var at = text.IndexOf("<debtSec>", loanAt, StringComparison.Ordinal);

        var filing = ParseText(text.Insert(at + "<debtSec".Length, " " + attribute.Trim()));

        filing.Holdings.Should().HaveCount(4);
        var loan = Single(filing, LoanTitle);
        loan.DebtSectionStated.Should().BeTrue();
        if (kept)
            Terms(loan).Values.Should().NotContainNulls();
        else
            AssertNoTerm(loan);
    }

    private static NportFiling ParseWithLoanElement(string field, string filed)
    {
        var text = Text(LoanFund);
        var start = text.IndexOf(
            $"<{field}>",
            text.IndexOf(LoanTitle, StringComparison.Ordinal),
            StringComparison.Ordinal
        );
        var close = $"</{field}>";
        var end = text.IndexOf(close, start, StringComparison.Ordinal) + close.Length;
        return ParseText(text[..start] + filed + text[end..]);
    }

    private static Dictionary<string, object> Terms(NportHolding holding) =>
        new()
        {
            ["maturityDt"] = holding.DebtMaturityDate,
            ["couponKind"] = holding.DebtCouponKind,
            ["annualizedRt"] = holding.DebtAnnualizedRate,
            ["isDefault"] = holding.DebtInDefault,
            ["areIntrstPmntsInArrs"] = holding.DebtInterestInArrears,
            ["isPaidKind"] = holding.DebtInterestPaidInKind,
        };

    private static void AssertNoTerm(NportHolding holding) =>
        Terms(holding).Values.Should().OnlyContain(value => value == null);

    private static NportHolding Single(NportFiling filing, string title) =>
        filing.Holdings.Single(h => h.Title == title);

    private static XElement Row(XElement root, string title) =>
        root.Descendants().Single(e => e.Name.LocalName == "title" && e.Value == title).Parent;

    private static XElement Named(XElement parent, string name) =>
        parent.Elements().Single(e => e.Name.LocalName == name);

    private static NportFiling Parse(string file) => Parse(Root(file));

    private static NportFiling Parse(XElement root) =>
        NportFilingProcessor.ParseEntity(
            root,
            companyId: null,
            new FilingData { AccessionNumber = "0000000000-26-000001", Form = "NPORT-P" }
        );

    private static NportFiling ParseText(string text) =>
        Parse(XDocument.Parse(NportFilingProcessor.SanitizeXml(text)).Root);

    private static XElement Root(string file) =>
        XDocument.Parse(NportFilingProcessor.SanitizeXml(Text(file))).Root;

    private static string Text(string file) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Sec", "Nport", file)
        );
}
