using System.Text;
using System.Xml;
using System.Xml.Linq;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.HostedService.Services;
using Xunit;

namespace Equibles.UnitTests.Sec;

public class EsefSlimReportTests
{
    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";
    private static readonly DateOnly Published = new(2025, 3, 1);

    // The page a real report prints: every word placed by its own class, id and style.
    private static readonly Lazy<string> Large = new(() =>
        Page(EsefReportEnvelopeTests.Report(), Layout(first: "First paragraph."))
    );

    [Fact]
    public void LayoutPastTheLimitComesOffAndTheFiguresStay()
    {
        var source = Encoding.UTF8.GetBytes(Large.Value);
        Assert.True(
            EsefReportEnvelope.IsPastEnvelopeLimit(
                Assert.Throws<InvalidDataException>(() => EsefReportEnvelope.ForRetrieval(source))
            )
        );

        var report = EsefReportEnvelope.Discover(source, Published);

        Assert.Equal(
            ("529900G4A1IKOKC22K56", new DateOnly(2024, 12, 31)),
            (report.LegalEntityIdentifier, report.PeriodEnd)
        );
        Assert.True(report.Envelope.Length < EsefReportEnvelope.MaximumEnvelopeBytes);
        Assert.Equal(
            Figures(EsefReportEnvelopeTests.Report()),
            Figures(Encoding.UTF8.GetString(report.Envelope))
        );
        Assert.Equal(
            report.Envelope,
            EsefReportEnvelope.Build(source, report.LegalEntityIdentifier, report.PeriodEnd)
        );
    }

    [Fact]
    public void AReportWhoseTextAlonePassesTheLimitStaysRefused()
    {
        var source = Encoding.UTF8.GetBytes(
            Page(
                EsefReportEnvelopeTests.Report(),
                "<p>" + new string('x', EsefReportEnvelope.MaximumEnvelopeBytes) + "</p>"
            )
        );

        Assert.True(
            EsefReportEnvelope.IsPastEnvelopeLimit(
                Assert.Throws<InvalidDataException>(() =>
                    EsefReportEnvelope.Discover(source, Published)
                )
            )
        );
    }

    [Fact]
    public void OnlyPageElementsLoseTheirLayout()
    {
        var source = EsefReportEnvelopeTests
            .Report()
            .Replace(
                "<body>",
                """
                <body class="page" id="body" style="margin:0" xml:lang="it" title="kept"><div class="t" style="-esef-ix-hidden: f-53; left:1px">a&#13;&amp;b</div>
                <ix:continuation id="next" class="tagged"><span id="s">more</span></ix:continuation>
                """
            );

        var slim = XDocument.Parse(
            Encoding.UTF8.GetString(EsefSlimReport.Write(Encoding.UTF8.GetBytes(source))),
            LoadOptions.PreserveWhitespace
        );

        var body = slim.Descendants(Xhtml + "body").Single();
        Assert.Equal(
            ["lang", "title"],
            body.Attributes().Select(attribute => attribute.Name.LocalName)
        );
        // A style that names a hidden figure stays, whole.
        var hidden = slim.Descendants(Xhtml + "div").Single();
        Assert.Equal("-esef-ix-hidden: f-53; left:1px", Assert.Single(hidden.Attributes()).Value);
        Assert.Equal("a\r&b", hidden.Value);
        Assert.Empty(slim.Descendants(Xhtml + "span").Single().Attributes());
        Assert.Equal("", slim.Descendants(Xhtml + "style").Single().Value);
        var original = XDocument.Parse(source, LoadOptions.PreserveWhitespace);
        Assert.Equal(Tagged(original), Tagged(slim));

        static IEnumerable<string> Tagged(XDocument document) =>
            document
                .Descendants()
                .Where(element => element.Name.Namespace != Xhtml)
                .Select(element =>
                    element.Name
                    + "|"
                    + string.Join(
                        '|',
                        element
                            .Attributes()
                            .Select(attribute => attribute.Name + "=" + attribute.Value)
                    )
                    + "|"
                    + element.Value
                );
    }

    [Fact]
    public void FinancialMarkupInsideAStylesheetIsRefusedNotDropped() =>
        Assert.Throws<InvalidDataException>(() =>
            EsefSlimReport.Write(
                Encoding.UTF8.GetBytes(
                    EsefReportEnvelopeTests
                        .Report()
                        .Replace("<style>", "<style><span>financial data</span>")
                )
            )
        );

    [Fact]
    public void EntityReferencesAreRefusedNotExpanded() =>
        Assert.Throws<XmlException>(() =>
            EsefSlimReport.Write(
                Encoding.UTF8.GetBytes(
                    "<!DOCTYPE html [<!ENTITY injected '123'>]>"
                        + EsefReportEnvelopeTests.Report().Replace("</body>", "&injected;</body>")
                )
            )
        );

    [Theory]
    [InlineData("iso-8859-1", true)]
    [InlineData("utf-16", true)]
    [InlineData("utf-8", true)]
    [InlineData("utf-8", false)]
    public void TheOriginalIsDecodedAsItsOwnDeclarationOrMarkSays(string encoding, bool declared)
    {
        var page = Large.Value.Replace("First paragraph.", "Società à responsabilité");
        var text = declared ? $"<?xml version=\"1.0\" encoding=\"{encoding}\"?>" + page : page;
        var source =
            Encoding.GetEncoding(encoding) is var written && encoding == "iso-8859-1"
                ? written.GetBytes(text)
                : [.. written.GetPreamble(), .. written.GetBytes(text)];

        Assert.Equal(text, EsefReportEnvelope.RetrievalMarkup(source).TrimStart('\uFEFF'));
    }

    private static IEnumerable<string> Figures(string envelope) =>
        new InlineXbrlParser().Parse(envelope).Select(Figure);

    private static string Figure(ParsedXbrlFact fact) =>
        $"{fact.ConsolidatedLei}/{fact.Namespace}/{fact.Tag}/{fact.Value}/{fact.Unit}/{fact.PeriodStart}/{fact.PeriodEnd}/{fact.Decimals}";

    private static string Page(string report, string content) =>
        report.Replace("<body>", "<body>" + content);

    internal static string Layout(string first)
    {
        const string word =
            "<span class=\"t v0 s1 m0 x0 h1 y1 ff1 fs0 fc0 sc0 ls0 ws0\" id=\"id_aaaaaaaaaaaaaaaaaaaa\" style=\"left:87px;bottom:166px;transform:matrix(0.25,0,0,0.25,0,0)\"></span>";
        var page = new StringBuilder("<p>")
            .Append(first)
            .Append("</p><p style=\"display: none\">Not printed</p><div>");
        while (page.Length <= EsefReportEnvelope.MaximumEnvelopeBytes)
            page.Append(word);
        return page.Append("</div><p>").Append("Last paragraph.</p>").ToString();
    }
}
