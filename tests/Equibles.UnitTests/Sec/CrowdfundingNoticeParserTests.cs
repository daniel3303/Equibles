using System.Xml.Linq;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;

namespace Equibles.UnitTests.Sec;

// Record-replay: each fixture is a real EDGAR primary_doc.xml with its .hdr.sgml, as served.
public class CrowdfundingNoticeParserTests
{
    private const string Assets = "TestAssets/Sec/OfferingNotices";

    private static CrowdfundingOffering Parse(
        string accessionNumber,
        DocumentType formType,
        string cik,
        bool readHeader = true
    )
    {
        var root = XElement.Parse(File.ReadAllText($"{Assets}/{accessionNumber}.primary_doc.xml"));
        var header = readHeader
            ? SecSubmissionHeader.FileNumber(
                File.ReadAllText($"{Assets}/{accessionNumber}.hdr.sgml")
            )
            : null;
        var filing = new FilingData
        {
            Cik = cik,
            AccessionNumber = accessionNumber,
            Form = formType.DisplayName,
            FilingDate = new DateOnly(2026, 11, 30),
        };
        return CrowdfundingNoticeParser.Parse(root, formType, filing, header);
    }

    [Fact]
    public void Parse_OfferingStatement_ReadsTermsIssuerPortalAndFinancials()
    {
        var notice = Parse("0001446275-26-000005", DocumentType.FormC, "1446275");

        notice.FileNumber.Should().Be("020-36993");
        notice.FilerCik.Should().Be("1446275");
        notice.IssuerName.Should().Be("LiquidPiston, Inc.");
        notice.LegalForm.Should().Be("Corporation");
        notice.Jurisdiction.Should().Be("DE");
        notice.DateOrganized.Should().Be(new DateOnly(2004, 6, 21));
        notice.City.Should().Be("Bloomfield");
        notice.StateOrCountry.Should().Be("CT");
        notice.Website.Should().Be("https://liquidpiston.com/");
        notice.IntermediaryName.Should().Be("StartEngine Primary, LLC");
        notice.IntermediaryCik.Should().Be("1725012");
        notice.SecurityType.Should().Be("Common Stock");
        notice.SecuritiesOffered.Should().Be(74073m);
        notice.Price.Should().Be(13.5m);
        notice.TargetAmount.Should().Be(999985.50m);
        notice.MaximumAmount.Should().Be(4999981.50m);
        notice.OversubscriptionAccepted.Should().BeTrue();
        notice
            .OversubscriptionAllocation.Should()
            .Be("At issuer's discretion, with priority given to StartEngine Owners");
        notice.Deadline.Should().Be(new DateOnly(2026, 6, 15));
        notice.EmployeeCount.Should().Be(50);
        notice.MostRecentFiscalYear.Revenue.Should().Be(10688298m);
        notice.MostRecentFiscalYear.NetIncome.Should().Be(-1292081m);
        notice.PriorFiscalYear.TotalAssets.Should().Be(33298412m);
        notice.ReportPeriodEnd.Should().BeNull();
    }

    // The chain decides which notice of a numbered offering is the latest, never the parser.
    [Fact]
    public void Parse_NumberedOffering_LeavesTheLatestFlagToTheChain()
    {
        Parse("0001446275-26-000005", DocumentType.FormC, "1446275")
            .IsLatestNotice.Should()
            .BeFalse();
    }

    // An original Form C states its file number only in the SEC header.
    [Fact]
    public void Parse_OriginalWithoutHeader_StandsAloneAsItsOwnLatestNotice()
    {
        var notice = Parse(
            "0001446275-26-000005",
            DocumentType.FormC,
            "1446275",
            readHeader: false
        );

        notice.FileNumber.Should().BeNull();
        notice.IsLatestNotice.Should().BeTrue();
    }

    [Fact]
    public void Parse_AmendmentWithoutHeader_ReadsTheFileNumberItsXmlStates()
    {
        var notice = Parse(
            "0001446275-26-000008",
            DocumentType.FormCa,
            "1446275",
            readHeader: false
        );

        notice.FileNumber.Should().Be("020-36993");
        notice.Deadline.Should().Be(new DateOnly(2026, 8, 27));
    }

    [Fact]
    public void Parse_ProgressUpdate_ReadsTheUpdateText()
    {
        var notice = Parse("0001446275-26-000014", DocumentType.FormCu, "1446275");

        notice
            .ProgressUpdate.Should()
            .Be(
                "After fund settlement and final disbursement, the issuer closed on $3,818,034.83 and 295,230 securities."
            );
        notice.TargetAmount.Should().Be(999985.50m);
    }

    [Fact]
    public void Parse_AnnualReport_ReadsPeriodAndFinancialsWithoutOfferingTerms()
    {
        var notice = Parse("0001683168-26-000581", DocumentType.FormCar, "1446275");

        notice.FileNumber.Should().Be("020-23032");
        notice.ReportPeriodEnd.Should().Be(new DateOnly(2025, 9, 30));
        notice.EmployeeCount.Should().Be(53);
        notice.MostRecentFiscalYear.Revenue.Should().Be(10688298m);
        notice.TargetAmount.Should().BeNull();
        notice.MaximumAmount.Should().BeNull();
        notice.Price.Should().BeNull();
        notice.SecurityType.Should().BeNull();
        notice.IntermediaryName.Should().BeNull();
        notice.IsLatestNotice.Should().BeFalse();
    }

    [Fact]
    public void Parse_AnnualReportAmendment_ReadsItsOwnPeriod()
    {
        var notice = Parse("0001683168-26-004687", DocumentType.FormCarA, "1446275");

        notice.ReportPeriodEnd.Should().Be(new DateOnly(2024, 9, 30));
        notice.MostRecentFiscalYear.Revenue.Should().Be(9182407m);
        notice.MostRecentFiscalYear.NetIncome.Should().Be(-1524066m);
        notice.PriorFiscalYear.TotalAssets.Should().Be(20728900m);
    }

    [Fact]
    public void Parse_TerminationOfReporting_HasNoAmountsOrFinancials()
    {
        var notice = Parse("0001769595-26-000003", DocumentType.FormCtr, "1769595");

        notice.IssuerName.Should().Be("CREX Agent, Inc.");
        notice.FileNumber.Should().Be("020-36668");
        notice.StateOrCountry.Should().Be("MN");
        notice.TargetAmount.Should().BeNull();
        notice.MostRecentFiscalYear.Revenue.Should().BeNull();
        notice.EmployeeCount.Should().BeNull();
    }

    [Fact]
    public void Parse_Withdrawal_ReadsTheIssuerAndFileNumberOnly()
    {
        var notice = Parse("0002134309-26-000007", DocumentType.FormCw, "2134309");

        notice.IssuerName.Should().Be("Stoke Factory, Inc");
        notice.FileNumber.Should().Be("020-37105");
        notice.FilerCik.Should().Be("2134309");
        notice.TargetAmount.Should().BeNull();
        notice.IntermediaryName.Should().BeNull();
        notice.IsLatestNotice.Should().BeFalse();
    }
}
