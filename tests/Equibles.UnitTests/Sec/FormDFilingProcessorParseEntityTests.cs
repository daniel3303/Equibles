using System.Xml.Linq;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Replays recorded Form D submissions (TestAssets/Sec/FormD) through the parser both the issuer
/// feed and the market-wide reader share.
/// </summary>
public class FormDFilingProcessorParseEntityTests
{
    private static FormDFiling Replay(string fixture, string form, Guid? issuerId = null)
    {
        var content = File.ReadAllText(Path.Combine("TestAssets", "Sec", "FormD", fixture));
        var root = XDocument.Parse(EdgarXmlSubmissionParser.SanitizeXml(content)).Root;
        var filing = new FilingData
        {
            Cik = "1",
            AccessionNumber = fixture[^24..^4],
            FilingDate = new DateOnly(2026, 12, 4),
            Form = form,
        };
        var notice = FormDFilingProcessor.ParseEntity(root, issuerId, filing);
        FormDFilingProcessor.ApplyHeader(notice, SecSubmissionFilers.Parse(content));
        return notice;
    }

    [Fact]
    public void ParseEntity_PrivateFundWithCoIssuer_TakesThePrimaryIssuersCikAndFileNumber()
    {
        var notice = Replay("d-berkshire-lending-0002166715-26-000001.txt", "D");

        notice.EquityIssuerId.Should().BeNull();
        notice.AccessionNumber.Should().Be("0002166715-26-000001");
        notice.FilerCik.Should().Be("0002166715");
        notice.FileNumber.Should().Be("021-606990");
        notice.EntityName.Should().Be("Berkshire Lending Fund IV, L.P.");
        notice.EntityType.Should().Be("Limited Partnership");
        notice.IndustryGroup.Should().Be("Pooled Investment Fund");
        notice.IsAmendment.Should().BeFalse();
        // "Indefinite" is no amount: it stays null and is flagged.
        notice.TotalOfferingAmount.Should().BeNull();
        notice.IsOfferingAmountIndefinite.Should().BeTrue();
        notice.TotalRemaining.Should().BeNull();
        notice.IsRemainingIndefinite.Should().BeTrue();
        notice.TotalAmountSold.Should().Be(0);
        notice.RelatedPersons.Should().HaveCount(5);
    }

    [Fact]
    public void ParseEntity_Amendment_ChainsOnTheOriginalsFileNumber()
    {
        var issuerId = Guid.NewGuid();

        var notice = Replay("da-ecp-liquid-fund-0001161148-26-000001.txt", "D/A", issuerId);

        notice.EquityIssuerId.Should().Be(issuerId);
        notice.IsAmendment.Should().BeTrue();
        notice.FilerCik.Should().Be("0001161148");
        notice.FileNumber.Should().Be("021-192113");
        notice.EntityName.Should().Be("ECP Liquid Fund 1 LLC");
        notice.DateOfFirstSale.Should().Be(new DateOnly(2001, 1, 18));
        notice.MinimumInvestmentAccepted.Should().Be(1000000);
        notice.TotalAmountSold.Should().Be(26411699);
        notice.IsOfferingAmountIndefinite.Should().BeTrue();
        notice.TotalNumberAlreadyInvested.Should().Be(16);
        notice.RelatedPersons.Should().HaveCount(2);
    }
}
