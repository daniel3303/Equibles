using System.Xml.Linq;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.UnitTests.InsiderTrading;

public class InsiderFilingParserHoldingAttributionTests
{
    [Fact]
    public void StampHoldingAttribution_JointFiling_KeepsEverySignerAndOnlyTheNotesOnHoldings()
    {
        var root = XElement.Parse(
            """
            <ownershipDocument>
              <reportingOwner><reportingOwnerId><rptOwnerCik>0001512762</rptOwnerCik><rptOwnerName>Invus Global Management, LLC</rptOwnerName></reportingOwnerId></reportingOwner>
              <reportingOwner><reportingOwnerId><rptOwnerCik>0002048403</rptOwnerCik><rptOwnerName>Artal Participations S.a r.l.</rptOwnerName></reportingOwnerId></reportingOwner>
              <nonDerivativeTable>
                <nonDerivativeTransaction>
                  <transactionAmounts><transactionPricePerShare><value>1.3</value><footnoteId id="F1"/></transactionPricePerShare></transactionAmounts>
                  <postTransactionAmounts><sharesOwnedFollowingTransaction><value>154734327</value><footnoteId id="F3"/></sharesOwnedFollowingTransaction></postTransactionAmounts>
                  <ownershipNature><directOrIndirectOwnership><value>I</value></directOrIndirectOwnership><natureOfOwnership><value>See Footnotes</value><footnoteId id="F2"/></natureOfOwnership></ownershipNature>
                </nonDerivativeTransaction>
              </nonDerivativeTable>
              <footnotes>
                <footnote id="F1">Weighted average price.</footnote>
                <footnote id="F2">Directly held by Artal Participations S.a r.l.</footnote>
                <footnote id="F3">Includes shares bought in the offering.</footnote>
              </footnotes>
            </ownershipDocument>
            """
        );
        var filing = new InsiderFiling();

        InsiderFilingParser.StampHoldingAttribution(filing, root);

        filing.ReportingOwners.Select(owner => owner.Cik).Should().Equal("1512762", "2048403");
        filing
            .HoldingNotes.Should()
            .BeEquivalentTo(
                new Dictionary<string, string>
                {
                    ["F2"] = "Directly held by Artal Participations S.a r.l.",
                    ["F3"] = "Includes shares bought in the offering.",
                }
            );
    }

    [Fact]
    public void StampHoldingAttribution_AHoldingNoteUsesAShortName_KeepsTheNoteThatDefinesIt()
    {
        var root = XElement.Parse(
            """
            <ownershipDocument>
              <nonDerivativeTable>
                <nonDerivativeTransaction>
                  <transactionCoding><footnoteId id="F1"/></transactionCoding>
                  <ownershipNature><natureOfOwnership><value>See footnote</value><footnoteId id="F3"/></natureOfOwnership></ownershipNature>
                </nonDerivativeTransaction>
              </nonDerivativeTable>
              <footnotes>
                <footnote id="F1">Sold by ForDyne B.V. ("ForDyne") at several prices.</footnote>
                <footnote id="F2">Under a plan adopted by Doe Partners LP ("Doe Partners").</footnote>
                <footnote id="F3">The shares are held directly by ForDyne.</footnote>
              </footnotes>
            </ownershipDocument>
            """
        );
        var filing = new InsiderFiling();

        InsiderFilingParser.StampHoldingAttribution(filing, root);

        filing.HoldingNotes.Keys.Should().BeEquivalentTo("F1", "F3");
    }

    [Theory]
    // The uncited note gives "AC" to another fund, so both must be stored to leave it unresolved.
    [InlineData("Bought by Aspen Capital Fund, L.P. (\"AC\").", true)]
    [InlineData("Bought by Alder Capital Fund, L.P. (\"AC\").", false)]
    public void StampHoldingAttribution_ANoteRedefinesAShortName_IsKeptOnlyWhenItDisagrees(
        string uncited,
        bool isKept
    )
    {
        var root = XElement.Parse(
            $"""
            <ownershipDocument>
              <nonDerivativeTable>
                <nonDerivativeHolding>
                  <ownershipNature><natureOfOwnership><value>See footnote</value><footnoteId id="F2"/></natureOfOwnership></ownershipNature>
                </nonDerivativeHolding>
              </nonDerivativeTable>
              <footnotes>
                <footnote id="F1">{uncited}</footnote>
                <footnote id="F2">The manager of Alder Capital Fund, L.P. ("AC"). The shares are held by AC.</footnote>
              </footnotes>
            </ownershipDocument>
            """
        );
        var filing = new InsiderFiling();

        InsiderFilingParser.StampHoldingAttribution(filing, root);

        filing.HoldingNotes.ContainsKey("F1").Should().Be(isKept);
    }
}
