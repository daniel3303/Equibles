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
