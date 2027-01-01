using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A filer may tag only the start of a 12(b) title and print the rest beside it. The rest belongs to the title even
/// when the tagged words name a security by themselves.
/// </summary>
public class InlineXbrlParserUntaggedTitleTests
{
    // The 12(b) rows of Banco Bradesco's 20-F for 2025 (0001292814-26-001753). Only the untagged words tell its two
    // receipts apart, and they state how many shares one represents.
    [Fact]
    public void ParseEnvelope_TwoReceiptsTaggedAlike_KeepsTheShareBehindEach()
    {
        const string rest =
            ", or ADSs (evidenced by American Depositary Receipts, or ADRs), each representing 1 ";

        var listings = Listings(
            Row(
                "Pref",
                $"<p>{Title("Pref", "American Depositary Shares")}{rest}preferred share</p>",
                "BBD"
            )
                + Row(
                    "Common",
                    $"<p>{Title("Common", "American Depositary Shares")}{rest}common share</p>",
                    "BBDO"
                )
        );

        listings
            .Should()
            .Equal(
                ("BBD", $"American Depositary Shares{rest}preferred share"),
                ("BBDO", $"American Depositary Shares{rest}common share")
            );
        foreach (var (_, title) in listings)
        {
            ListedSecurityClassifier.Classify(title).Should().Be(ListedSecurityType.CommonShares);
            ListedSecurityClassifier.IsAmericanDepositary(title).Should().BeTrue();
            ListedSecurityClassifier
                .TryReadSharesPerReceipt(title, out var shares)
                .Should()
                .BeTrue();
            shares.Should().Be(1);
        }
    }

    [Theory]
    [InlineData("{0}, par value $0.01 per share", "Common Stock, par value $0.01 per share")]
    [InlineData("<p><span>{0}</span><span>, no par value</span></p>", "Common Stock, no par value")]
    [InlineData("<div>{0} (voting)</div>", "Common Stock (voting)")]
    // What stands before the tag, in another block, beside another fact or under a footnote mark is not its rest.
    [InlineData("Class A {0}, par value $0.01", "Common Stock")]
    [InlineData("<p>{0}</p><p>par value $0.01</p>", "Common Stock")]
    [InlineData("{0}<sup>(1)</sup>, par value $0.01", "Common Stock")]
    [InlineData(
        "{0}, listed on <ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"C\">NYSE</ix:nonNumeric>",
        "Common Stock"
    )]
    public void ParseEnvelope_UntaggedWordsBesideACompleteTitle_BelongToItInItsOwnBlockOnly(
        string cell,
        string title
    )
    {
        Listings(Row("C", string.Format(cell, Title("C", "Common Stock")), "ACME"))
            .Should()
            .Equal(("ACME", title));
    }

    private static List<(string Symbol, string Title)> Listings(string rows) =>
        new InlineXbrlParser()
            .ParseEnvelope(
                "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
                    + $"xmlns:dei=\"http://xbrl.sec.gov/dei/2025\"><body><table>{rows}</table></body></html>"
            )
            .CoverListings.Select(listing => (listing.TradingSymbol, listing.Title))
            .ToList();

    private static string Row(string context, string title, string symbol) =>
        $"<tr><td>{title}</td><td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"{context}\">{symbol}</ix:nonNumeric></td></tr>";

    private static string Title(string context, string text) =>
        $"<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"{context}\">{text}</ix:nonNumeric>";
}
