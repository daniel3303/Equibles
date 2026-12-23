using System.Xml.Linq;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Replays recorded EDGAR Form C family notices (TestAssets/Sec/Crowdfunding: each submission's
/// primary_doc.xml and .hdr.sgml) through the parser, one per form the lane reads.
/// </summary>
public class CrowdfundingNoticeParserTests
{
    private static readonly DateOnly IndexDay = new(2026, 12, 4);

    private static CrowdfundingOffering Replay(
        string fixture,
        string indexForm,
        bool withHeader = true,
        DateOnly? indexDay = null
    )
    {
        var directory = Path.Combine("TestAssets", "Sec", "Crowdfunding");
        var xml = File.ReadAllText(Path.Combine(directory, fixture + ".xml"));
        var header = withHeader
            ? SecSubmissionFilers.Parse(
                File.ReadAllText(Path.Combine(directory, fixture + ".hdr.sgml"))
            )
            : null;
        var root = XDocument.Parse(EdgarXmlSubmissionParser.SanitizeXml(xml)).Root;
        var accession = fixture[^20..];
        return CrowdfundingNoticeParser.Parse(
            root,
            header,
            accession,
            "1",
            indexForm,
            indexDay ?? IndexDay
        );
    }

    [Fact]
    public void Parse_OfferingStatement_ReadsTermsAndTheHeaderFileNumber()
    {
        var notice = Replay("c-violet-marlowe-0002165143-26-000001", "C");

        notice.FormType.Should().Be(DocumentType.FormC);
        notice.IsAmendment.Should().BeFalse();
        notice.AccessionNumber.Should().Be("0002165143-26-000001");
        notice.FilingDate.Should().Be(new DateOnly(2026, 12, 4));
        notice.FilerCik.Should().Be("0002165143");
        notice.FileNumber.Should().Be("020-37566");
        notice.IssuerName.Should().Be("Violet & Marlowe LLC");
        notice.LegalForm.Should().Be("Limited Liability Company");
        notice.Jurisdiction.Should().Be("DE");
        notice.DateOrganized.Should().Be(new DateOnly(2026, 8, 31));
        notice.City.Should().Be("NEW YORK");
        notice.StateOrCountry.Should().Be("NY");
        notice.Website.Should().Be("www.wesleywangmedia.com/investors");
        notice.IntermediaryName.Should().Be("OpenDeal Portal LLC");
        notice.IntermediaryCik.Should().Be("0001751525");
        notice.SecurityType.Should().Be("Other");
        notice.SecurityDescription.Should().Be("Revenue Participation Interest");
        notice.SecurityCount.Should().Be(75000m);
        notice.Price.Should().Be(1m);
        notice.TargetAmount.Should().Be(75000m);
        notice.MaximumAmount.Should().Be(500000m);
        notice.OversubscriptionAccepted.Should().BeTrue();
        notice.OversubscriptionAllocation.Should().Be("First-come, first-served basis");
        notice.Deadline.Should().Be(new DateOnly(2027, 1, 31));
        notice.ReportPeriod.Should().BeNull();
        // A newly formed issuer reports zeros, which stay zeros rather than unknowns.
        notice.EmployeeCount.Should().Be(0);
        notice.TotalAssets.Should().Be(0m);
        notice.Revenue.Should().Be(0m);
        notice.NetIncome.Should().Be(0m);
    }

    [Fact]
    public void Parse_Amendment_ReadsTheIssuerNotItsCoIssuerAndTheAmendmentNature()
    {
        var notice = Replay("ca-eliaz-0001872856-26-000381", "C/A");

        notice.FormType.Should().Be(DocumentType.FormCa);
        notice.IsAmendment.Should().BeTrue();
        notice.FilerCik.Should().Be("0002042609");
        notice.FileNumber.Should().Be("020-37169");
        notice.AmendmentDescription.Should().StartWith("This material amendment is filed to");
        notice.IssuerName.Should().Be("Eliaz Therapeutics Inc.");
        notice.LegalForm.Should().Be("Corporation");
        notice.DateOrganized.Should().Be(new DateOnly(2015, 9, 17));
        notice.City.Should().Be("SANTA ROSA");
        notice.IntermediaryName.Should().Be("DEALMAKER SECURITIES LLC");
        notice.IntermediaryCik.Should().Be("0001872856");
        notice.SecurityDescription.Should().Be("Class B Common Stock");
        notice.Price.Should().Be(5.56m);
        notice.TargetAmount.Should().Be(10004.72m);
        notice.MaximumAmount.Should().Be(2999995.63m);
        notice.Deadline.Should().Be(new DateOnly(2027, 4, 15));
        notice.EmployeeCount.Should().Be(2);
        notice.TotalAssets.Should().Be(2589276m);
        notice.TotalAssetsPriorYear.Should().Be(738015m);
        notice.Cash.Should().Be(1799510m);
        notice.Revenue.Should().Be(332235m);
        notice.RevenuePriorYear.Should().Be(302481m);
        notice.NetIncome.Should().Be(-1745041m);
        notice.NetIncomePriorYear.Should().Be(-954869m);
    }

    [Fact]
    public void Parse_ProgressUpdate_KeepsTheUpdateText()
    {
        var notice = Replay("cu-fisher-wallace-0001787792-26-000018", "C-U");

        notice.FormType.Should().Be(DocumentType.FormCu);
        notice.IsAmendment.Should().BeFalse();
        notice.FileNumber.Should().Be("020-37443");
        notice
            .ProgressUpdate.Should()
            .Be(
                "The Offering ended on November 19, 2026 and the final raise amount is $165,979.88."
            );
        notice.SecurityType.Should().Be("Common Stock");
        notice.Price.Should().Be(11.38m);
        notice.TargetAmount.Should().Be(10600.47m);
        notice.MaximumAmount.Should().Be(3945730.50m);
        notice.NetIncome.Should().Be(-1447538m);
    }

    [Fact]
    public void Parse_AnnualReport_KeepsTheReportPeriodAndAnOtherLegalFormsDescription()
    {
        var notice = Replay("car-toak-0002032046-26-000005", "C-AR");

        notice.FormType.Should().Be(DocumentType.FormCar);
        notice.FileNumber.Should().Be("020-34689");
        notice.ReportPeriod.Should().Be(new DateOnly(2025, 12, 31));
        notice.IssuerName.Should().Be("To'ak International, Inc.");
        notice.LegalForm.Should().Be("Public Benefit Corporation");
        notice.City.Should().Be("Winnetka");
        notice.StateOrCountry.Should().Be("IL");
        // An annual report states no offering terms; they are unknown, not zero.
        notice.IntermediaryName.Should().BeNull();
        notice.TargetAmount.Should().BeNull();
        notice.Deadline.Should().BeNull();
        notice.EmployeeCount.Should().Be(2);
        notice.Revenue.Should().Be(818022m);
        notice.RevenuePriorYear.Should().Be(684635m);
        notice.TotalAssetsPriorYear.Should().Be(1372265m);
    }

    [Fact]
    public void Parse_AnnualReportAmendment_IsAnAmendmentOfTheAnnualReport()
    {
        var notice = Replay("cara-fisher-wallace-0001787792-26-000007", "C-AR/A");

        notice.FormType.Should().Be(DocumentType.FormCarA);
        notice.IsAmendment.Should().BeTrue();
        notice.FileNumber.Should().Be("020-25712");
        notice.FilingDate.Should().Be(new DateOnly(2026, 4, 30));
        notice.ReportPeriod.Should().Be(new DateOnly(2025, 12, 31));
        notice.EmployeeCount.Should().Be(3);
        notice.NetIncomePriorYear.Should().Be(-1579900m);
    }

    [Fact]
    public void Parse_TerminationOfReporting_LeavesEveryAmountUnknown()
    {
        var notice = Replay("ctr-filmland-0001859901-26-000003", "C-TR");

        notice.FormType.Should().Be(DocumentType.FormCtr);
        notice.FileNumber.Should().Be("020-35913");
        notice.IssuerName.Should().Be("Filmland Spirits, Inc.");
        notice.TargetAmount.Should().BeNull();
        notice.MaximumAmount.Should().BeNull();
        notice.Price.Should().BeNull();
        notice.EmployeeCount.Should().BeNull();
        notice.TotalAssets.Should().BeNull();
        notice.Revenue.Should().BeNull();
        notice.NetIncome.Should().BeNull();
    }

    [Fact]
    public void Parse_Withdrawal_ReadsTheIssuerAndFileNumberOnly()
    {
        var notice = Replay("cw-stoke-factory-0002134309-26-000007", "C-W");

        notice.FormType.Should().Be(DocumentType.FormCw);
        notice.FilerCik.Should().Be("0002134309");
        notice.FileNumber.Should().Be("020-37105");
        notice.IssuerName.Should().Be("Stoke Factory, Inc");
        notice.LegalForm.Should().BeNull();
        notice.TargetAmount.Should().BeNull();
    }

    [Fact]
    public void Parse_FirstWeekNotice_TakesTheHeaderFilingDateOverTheIndexDay()
    {
        // Accepted after hours on 17 May 2016, the regime's second day; EDGAR dated it the 18th.
        var notice = Replay(
            "c-my-trail-0001670254-16-000043",
            "C",
            indexDay: new DateOnly(2016, 5, 17)
        );

        notice.FilingDate.Should().Be(new DateOnly(2016, 5, 18));
        notice.FileNumber.Should().Be("020-22853");
        notice.IntermediaryName.Should().Be("Wefunder Portal LLC");
        notice.SecurityType.Should().Be("Preferred Stock");
        notice.SecurityDescription.Should().BeNull();
        notice.Deadline.Should().Be(new DateOnly(2016, 11, 14));
        notice.EmployeeCount.Should().Be(4);
        notice.TotalAssetsPriorYear.Should().Be(0m);
    }

    [Fact]
    public void Parse_WithoutHeader_UsesTheStatedFileNumberAndTheIndexDay()
    {
        var update = Replay("cu-eliaz-0001872856-26-000237", "C-U", withHeader: false);
        var original = Replay("c-eliaz-0001872856-26-000220", "C", withHeader: false);

        update.FileNumber.Should().Be("020-37169");
        update.FilingDate.Should().Be(IndexDay);
        // An original C states no file number of its own; only its header does.
        original.FileNumber.Should().BeNull();
    }

    [Fact]
    public void Parse_FormDDocument_IsNoCrowdfundingNotice()
    {
        var content = File.ReadAllText(
            Path.Combine(
                "TestAssets",
                "Sec",
                "FormD",
                "da-ecp-liquid-fund-0001161148-26-000001.txt"
            )
        );
        var root = XDocument.Parse(EdgarXmlSubmissionParser.SanitizeXml(content)).Root;

        CrowdfundingNoticeParser
            .Parse(root, null, "0001161148-26-000001", "1161148", "D/A", IndexDay)
            .Should()
            .BeNull();
    }
}
