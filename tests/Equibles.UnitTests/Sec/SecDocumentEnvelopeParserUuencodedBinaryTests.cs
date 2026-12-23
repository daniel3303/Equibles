using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;

namespace Equibles.UnitTests.Sec;

public class SecDocumentEnvelopeParserUuencodedBinaryTests
{
    private const string PdfFixture = "submission-knop-6k-0001104659-26-136192-pdf-spells-ix.txt";
    private const string Cover = "<html><ix:nonNumeric>Cover</ix:nonNumeric></html>";
    private const string Exhibit = "<html><ix:nonFraction>1</ix:nonFraction></html>";

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", name));

    [Fact]
    public void TryExtractXbrlEnvelope_ImageSpellingIx_FindsNoXbrl()
    {
        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(
                Fixture("submission-asml-6k-0001628280-25-034992-image-spells-ix.txt"),
                "form6-kquarterlyfilings.htm",
                out _,
                out _,
                out _
            )
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData("knop-ex99d1.pdf")]
    [InlineData("form6-k.htm")]
    public void TryExtractXbrlEnvelope_WrappedPdfSpellingIx_FindsNoXbrl(string primary)
    {
        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(Fixture(PdfFixture), primary, out _, out _, out _)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cover.pdf")]
    public void TryExtractXbrlEnvelope_WrappedPdfWithTaggedMarkup_KeepsTheFullSet(string primary)
    {
        // The markup under the nonstandard filename has a PDF tag but no uuencode header.
        var cover = "<PDF>\n" + Cover + "\n</PDF>";
        var submission =
            $"<DOCUMENT>\n<TYPE>6-K\n<FILENAME>cover.pdf\n<TEXT>\n{cover}\n</TEXT>\n</DOCUMENT>\n"
            + Fixture(PdfFixture)
            + $"<DOCUMENT>\n<TYPE>EX-99.2\n<FILENAME>statements.htm\n<TEXT>\n{Exhibit}\n</TEXT>\n</DOCUMENT>\n";

        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(
                submission,
                primary,
                out var type,
                out var filename,
                out var body
            )
            .Should()
            .BeTrue();
        type.Should().Be(XbrlType.InlineIxbrl);
        filename.Should().Be("cover.pdf");
        body.Should().Be(cover + "\n" + Exhibit);
    }
}
