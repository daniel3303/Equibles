using Equibles.Sec.BusinessLogic;

namespace Equibles.UnitTests.Sec;

public class SecDocumentHtmlNormalizerAsciiDocumentTests
{
    // Shortened from the EX-21 of AOL Time Warner's 2002 annual report (0000950144-03-004064):
    // an EDGAR ASCII table whose <CAPTION> is never closed, as the filer manual's layout allowed.
    private const string SubsidiariesExhibit = """
        <DOCUMENT>
        <TYPE>EX-21
        <SEQUENCE>12
        <FILENAME>g81332exv21.txt
        <TEXT>
        Certain subsidiaries have been omitted. None
        of the omitted subsidiaries constitutes a significant
        subsidiary.

        <TABLE>
        <CAPTION>
                                                         STATE OR OTHER
                                                         JURISDICTION OF
        NAME                                             OR ORGANIZATION
        - ----                                           ---------------

        <S>                                              <C>
        AOL Time Warner Inc. (Registrant) .........      Delaware
             America Online, Inc. .................      Delaware
                 AOL Canada Inc. ..................      Canada
                 AOL Deutschland GmbH & Co. KG ....      Germany
        </TABLE>
        </TEXT>
        </DOCUMENT>
        """;

    [Fact]
    public void NormalizeAndConvert_AsciiTableWithUnclosedCaption_KeepsEveryRowInItsColumns()
    {
        var markdown = new SecDocumentHtmlToMarkdownConverter().Convert(
            new SecDocumentHtmlNormalizer().Normalize(SubsidiariesExhibit)
        );

        markdown
            .Should()
            .Contain("NAME                                             OR ORGANIZATION")
            .And.Contain("AOL Time Warner Inc. (Registrant) .........      Delaware")
            .And.Contain("         AOL Canada Inc. ..................      Canada")
            .And.Contain("AOL Deutschland GmbH & Co. KG ....      Germany")
            .And.NotContain("<S>")
            .And.NotContain("<C>")
            .And.NotContain("CAPTION");
    }

    [Fact]
    public void NormalizeAndConvert_AsciiDocumentAfterOneLeavingATagOpen_IsKeptInOrder()
    {
        var submission = """
            <DOCUMENT>
            <TYPE>10-K
            <FILENAME>d10k.htm
            <TEXT>
            <html><body><p>Annual report</p><b>Signatures</body></html>
            </TEXT>
            </DOCUMENT>
            <DOCUMENT>
            <TYPE>EX-21
            <FILENAME>dex21.txt
            <TEXT>
            Acme Corp ...... Delaware
            </TEXT>
            </DOCUMENT>
            <DOCUMENT>
            <TYPE>EX-23
            <FILENAME>dex23.htm
            <TEXT>
            <html><body><p>Consent of auditors</p></body></html>
            </TEXT>
            </DOCUMENT>
            """;

        var markdown = new SecDocumentHtmlToMarkdownConverter().Convert(
            new SecDocumentHtmlNormalizer().Normalize(submission)
        );

        var exhibit = markdown.IndexOf("Acme Corp ...... Delaware", StringComparison.Ordinal);
        exhibit.Should().BeGreaterThan(markdown.IndexOf("Signatures", StringComparison.Ordinal));
        markdown
            .IndexOf("Consent of auditors", StringComparison.Ordinal)
            .Should()
            .BeGreaterThan(exhibit);
    }

    [Fact]
    public void NormalizeAndConvert_TxtDocumentHoldingHtml_IsReadAsHtml()
    {
        var submission = """
            <DOCUMENT>
            <TYPE>EX-21
            <FILENAME>ex21.txt
            <TEXT>
            <PRE><B>EXHIBIT 21</B> <A HREF="x.htm">Index</A></PRE>
            </TEXT>
            </DOCUMENT>
            """;

        var markdown = new SecDocumentHtmlToMarkdownConverter().Convert(
            new SecDocumentHtmlNormalizer().Normalize(submission)
        );

        markdown.Should().Contain("EXHIBIT 21 Index").And.NotContain("<B>");
    }

    [Fact]
    public void NormalizeAndConvert_AsciiProse_KeepsItsLines()
    {
        var markdown = new SecDocumentHtmlToMarkdownConverter().Convert(
            new SecDocumentHtmlNormalizer().Normalize(SubsidiariesExhibit)
        );

        markdown
            .Should()
            .Contain("Certain subsidiaries have been omitted. None\nof the omitted subsidiaries");
    }
}
