using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;

namespace Equibles.UnitTests.Sec;

public class XbrlEnvelopeExtractionTests
{
    private const string InlinePrimaryBody =
        "<html xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\"><body><ix:nonFraction>1</ix:nonFraction></body></html>";

    private const string PlainPrimaryBody = "<html><body>no inline xbrl here</body></html>";

    private const string InstanceBody = "<xbrl>standalone instance</xbrl>";

    private static string Submission(
        string primaryFileName,
        string primaryBody,
        bool withInstance,
        string instanceBody = InstanceBody
    )
    {
        var instanceBlock = withInstance
            ? $"""
                <DOCUMENT>
                <TYPE>EX-101.INS
                <SEQUENCE>7
                <FILENAME>acme-20201231.xml
                <TEXT>
                {instanceBody}
                </TEXT>
                </DOCUMENT>
                """
            : string.Empty;

        return $"""
            <SEC-DOCUMENT>
            <DOCUMENT>
            <TYPE>10-K
            <SEQUENCE>1
            <FILENAME>{primaryFileName}
            <TEXT>
            {primaryBody}
            </TEXT>
            </DOCUMENT>
            {instanceBlock}
            </SEC-DOCUMENT>
            """;
    }

    [Fact]
    public void TryExtractXbrlEnvelope_PrimaryHasInlineXbrl_ReturnsInlineIxbrl()
    {
        var envelope = Submission("acme-10k.htm", InlinePrimaryBody, withInstance: false);

        var found = SecDocumentEnvelopeParser.TryExtractXbrlEnvelope(
            envelope,
            "acme-10k.htm",
            out var type,
            out var sourceFileName,
            out var content
        );

        found.Should().BeTrue();
        type.Should().Be(XbrlType.InlineIxbrl);
        sourceFileName.Should().Be("acme-10k.htm");
        content.Should().Be(InlinePrimaryBody);
    }

    [Fact]
    public void TryExtractXbrlEnvelope_PrimaryHasInlineAndInstancePresent_PrefersInline()
    {
        var envelope = Submission("acme-10k.htm", InlinePrimaryBody, withInstance: true);

        var found = SecDocumentEnvelopeParser.TryExtractXbrlEnvelope(
            envelope,
            "acme-10k.htm",
            out var type,
            out _,
            out var content
        );

        found.Should().BeTrue();
        type.Should().Be(XbrlType.InlineIxbrl);
        content.Should().Be(InlinePrimaryBody);
    }

    [Fact]
    public void TryExtractXbrlEnvelope_PlainPrimaryButInstancePresent_ReturnsStandaloneXbrl()
    {
        var envelope = Submission("acme-10k.htm", PlainPrimaryBody, withInstance: true);

        var found = SecDocumentEnvelopeParser.TryExtractXbrlEnvelope(
            envelope,
            "acme-10k.htm",
            out var type,
            out var sourceFileName,
            out var content
        );

        found.Should().BeTrue();
        type.Should().Be(XbrlType.StandaloneXbrl);
        sourceFileName.Should().Be("acme-20201231.xml");
        content.Should().Be(InstanceBody);
    }

    [Theory]
    [InlineData(false, XbrlType.StandaloneXbrl, "acme-20201231.xml")]
    [InlineData(true, XbrlType.InlineIxbrl, "acme-10k.htm")]
    public void TryExtractXbrlEnvelope_InstanceWithIssuerIxPrefix_DistinguishesInlineMarkup(
        bool inline,
        XbrlType expectedType,
        string expectedFile
    )
    {
        const string primaryName = "acme-10k.htm";
        var fixture = Path.Combine(
            AppContext.BaseDirectory,
            "Sec",
            "Fixtures",
            "instance-orix-6k-0001193125-20-034043-issuer-ix.txt"
        );
        var instance = File.ReadAllText(fixture).Trim();
        var primary = inline ? InlinePrimaryBody : PlainPrimaryBody;
        var envelope = Submission(primaryName, primary, withInstance: true, instanceBody: instance);

        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(envelope, primaryName, out var type, out var file, out var body)
            .Should()
            .BeTrue();
        type.Should().Be(expectedType);
        file.Should().Be(expectedFile);
        body.Should().Be(inline ? primary : instance);
    }

    // EDGAR wraps the inline primary and the schema alike, so the wrapper cannot tell them apart.
    [Theory]
    [InlineData("guru_i10q-103126.htm")]
    [InlineData(null)]
    public void TryExtractXbrlEnvelope_WrappedInlinePrimary_CapturesTheInlineSetPrimaryFirst(
        string primaryName
    )
    {
        var envelope = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "Sec",
                "Fixtures",
                "submission-guru-app-factory-10q-0001683168-26-009701-wrapped-inline.txt"
            )
        );
        const string exhibit =
            "<XBRL>\n<html xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\"><ix:nonFraction>1</ix:nonFraction></html>\n</XBRL>";
        var withExhibit = envelope.Replace(
            "</SEC-DOCUMENT>",
            $"<DOCUMENT>\n<TYPE>EX-99.1\n<FILENAME>statements.htm\n<TEXT>\n{exhibit}\n</TEXT>\n</DOCUMENT>\n</SEC-DOCUMENT>"
        );

        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(envelope, primaryName, out var type, out var file, out var body)
            .Should()
            .BeTrue();
        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(withExhibit, primaryName, out _, out var setFile, out var set)
            .Should()
            .BeTrue();

        type.Should().Be(XbrlType.InlineIxbrl);
        file.Should().Be("guru_i10q-103126.htm");
        body.Should().StartWith("<XBRL>").And.Contain("us-gaap:NumberOfReportableSegments");
        body.Should().NotContain("<schema");
        setFile.Should().Be(file);
        set.Should().StartWith("<XBRL>").And.EndWith(exhibit);
    }

    // A companion file filed under its own type can declare the issuer's ix prefix too.
    [Fact]
    public void TryExtractXbrlEnvelope_WrappedSchemaWithIssuerIxPrefix_FindsNoXbrl()
    {
        const string schema =
            "<XBRL>\n<?xml version=\"1.0\"?>\n<!-- <html> --><xsd:schema xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:ix=\"urn:issuer\"/>\n</XBRL>";

        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(
                Submission("issuer.xsd", schema, withInstance: false),
                "issuer.xsd",
                out _,
                out _,
                out _
            )
            .Should()
            .BeFalse();
    }

    [Fact]
    public void TryExtractXbrlEnvelope_InlinePresentButPrimaryNameBlank_StillReturnsInline()
    {
        // PrimaryDocument can be missing/blank for some filings; a block carrying inline
        // markers must still be captured rather than wrongly recorded as not-present.
        var envelope = Submission("acme-10k.htm", InlinePrimaryBody, withInstance: false);

        var found = SecDocumentEnvelopeParser.TryExtractXbrlEnvelope(
            envelope,
            primaryDocumentFileName: "",
            out var type,
            out var sourceFileName,
            out var content
        );

        found.Should().BeTrue();
        type.Should().Be(XbrlType.InlineIxbrl);
        sourceFileName.Should().Be("acme-10k.htm");
        content.Should().Be(InlinePrimaryBody);
    }

    [Fact]
    public void TryExtractXbrlEnvelope_NoInlineAndNoInstance_ReturnsFalse()
    {
        var envelope = Submission("acme-10k.htm", PlainPrimaryBody, withInstance: false);

        var found = SecDocumentEnvelopeParser.TryExtractXbrlEnvelope(
            envelope,
            "acme-10k.htm",
            out _,
            out _,
            out _
        );

        found.Should().BeFalse();
    }

    [Fact]
    public void TryExtractXbrlEnvelope_EmptyEnvelope_ReturnsFalse()
    {
        SecDocumentEnvelopeParser
            .TryExtractXbrlEnvelope(string.Empty, "acme-10k.htm", out _, out _, out _)
            .Should()
            .BeFalse();
    }
}
