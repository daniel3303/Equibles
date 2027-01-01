using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins which 12(b) title names a line when a cover registers a right under the symbol of the share it is
/// attached to, read from recorded EDGAR covers (TestAssets/Sec/AttachedRights), and that a security trading
/// under its own symbol keeps its own title.
/// </summary>
public class AttachedRightCoverTests
{
    [Fact]
    public void RowsBySymbol_BothRowsTaggedUnderOneSymbol_TheShareNamesTheLine()
    {
        var row = Rows(Fixture("descartes-40f-2024-01-31.htm.gz")).Should().ContainSingle().Subject;

        row.Should().Be(("DSGX", "Common Shares, no par value", ListedSecurityType.CommonShares));
    }

    [Fact]
    public void RowsBySymbol_OnlyTheRightIsTagged_TheShareIsReadFromItsUntaggedRow()
    {
        var row = Rows(Fixture("regis-8k-2026-12-07.htm.gz")).Should().ContainSingle().Subject;

        row.Should().Be(("RGS", "Common Stock, $0.05 par value", ListedSecurityType.CommonShares));
    }

    [Fact]
    public void RowsBySymbol_SecuritiesWithTheirOwnSymbols_KeepTheirTypes()
    {
        // The share's row is untagged here too: its symbol is not the right's, so the right keeps its line.
        var html = Cover(
            Tagged("Units", "Units, each consisting of one share and one right", "ACMEU"),
            Untagged("Class A ordinary shares, par value $0.0001 per share", "ACME"),
            Tagged("Warrants", "Warrants to purchase one Class A ordinary share", "ACMEW"),
            Tagged("Rights", "Rights to receive one-tenth of one Class A ordinary share", "ACMER")
        );

        Rows(html)
            .Select(row => (row.Symbol, row.Type))
            .Should()
            .Equal(
                ("ACMEU", ListedSecurityType.Units),
                ("ACMEW", ListedSecurityType.Warrants),
                ("ACMER", ListedSecurityType.Rights)
            );
    }

    [Theory]
    [InlineData("Common", ListedSecurityType.CommonShares)]
    [InlineData("6.50% Series A Preferred Stock", ListedSecurityType.PreferredShares)]
    [InlineData("Units, each consisting of one share and one warrant", ListedSecurityType.Units)]
    public void RowsBySymbol_ARightUnderAnotherSecuritysSymbol_ThatSecurityNamesTheLine(
        string title,
        ListedSecurityType type
    )
    {
        var html = Cover(
            Tagged("Rights", "Preferred Stock Purchase Rights", "ACME-P"),
            Tagged("Line", title, "ACME-P")
        );

        Rows(html).Should().ContainSingle().Which.Should().Be(("ACMEP", title, type));
    }

    [Fact]
    public void RowsBySymbol_AWarrantAndARightShareASymbol_TheFirstRowStands()
    {
        // Neither is a share the right could be attached to, so nothing on the cover ranks them.
        var html = Cover(
            Tagged("Rights", "Rights to receive one-tenth of one ordinary share", "ACMER"),
            Tagged("Warrants", "Warrants to purchase one ordinary share", "ACMER")
        );

        Rows(html).Should().ContainSingle().Which.Type.Should().Be(ListedSecurityType.Rights);
    }

    private static List<(string Symbol, string Title, ListedSecurityType Type)> Rows(string html) =>
        XbrlFactExtractionService
            .RowsBySymbol(new InlineXbrlParser().ParseEnvelope(html).CoverListings)
            .Select(row =>
                (row.Key, row.Value.Title, ListedSecurityClassifier.Classify(row.Value.Title))
            )
            .ToList();

    private static string Fixture(string name) =>
        Encoding.UTF8.GetString(
            GzipCompressor.Decompress(
                File.ReadAllBytes(Path.Combine("TestAssets", "Sec", "AttachedRights", name))
            )
        );

    private static string Cover(params string[] rows) =>
        "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:dei=\"http://xbrl.sec.gov/dei/2025\"><body><table>"
        + string.Concat(rows)
        + "</table></body></html>";

    private static string Tagged(string context, string title, string symbol) =>
        $"<tr><td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"{context}\">{title}</ix:nonNumeric></td>"
        + $"<td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"{context}\">{symbol}</ix:nonNumeric></td></tr>";

    private static string Untagged(string title, string symbol) =>
        $"<tr><td>{title}</td><td>{symbol}</td></tr>";
}
