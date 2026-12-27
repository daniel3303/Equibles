using System.Text;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Esef;

public class EsefRefusalTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Declaration = " xmlns:REF=\"https://issuer.example\"";
    private static readonly DateOnly End = new(2025, 12, 31);

    [Theory]
    [InlineData("empty", "empty-report", null)]
    [InlineData("truncated", "not-xml", null)]
    [InlineData("other-root", "wrong-root", null)]
    [InlineData("rebound", "rebound-prefix", "REF")]
    [InlineData("rebound-with-clash", "rebound-prefix", "REF")]
    [InlineData("never-declared", "undeclared-prefix", "REF")]
    [InlineData("unit-prefix", "undeclared-prefix", "iso")]
    [InlineData("unit", "unsupported-unit", "ifrs-full")]
    [InlineData("unit-name", "unsupported-unit", null)]
    [InlineData("unnamed", "invalid-name", null)]
    [InlineData("alias", "aliased-element", "q")]
    [InlineData("reserved", "reserved-prefix", "XBRLI")]
    [InlineData("no-inline", "missing-binding", "ix")]
    public void Refusal_NamesTheRuleAndThePrefix(string shape, string rule, string prefix)
    {
        var html = Broken(shape);

        var refusal = EsefInlineXbrlParser.Refusal(html);

        refusal.Rule.Should().Be(rule);
        refusal.Prefix.Should().Be(prefix);
        EsefInlineXbrlParser.TryParse(html, out var facts).Should().BeFalse();
        facts.Should().BeEmpty();
        var exception = FluentActions
            .Invoking(() => EsefInlineXbrlParser.Parse(html))
            .Should()
            .Throw<InvalidDataException>()
            .Which;
        exception.Message.Should().Be(refusal.Message).And.Contain(rule);
        if (prefix != null)
            exception.Message.Should().Contain($"'{prefix}'");
        EsefRefusal.IsRefusal(exception).Should().BeTrue();
    }

    [Theory]
    [InlineData("rebound", "rebound-prefix")]
    [InlineData("rebound-with-clash", "rebound-prefix")]
    [InlineData("never-declared", "undeclared-prefix")]
    [InlineData("unit", "unsupported-unit")]
    public void Import_StillRefusesWhatXmlCannotTellApart_WithItsReason(string shape, string rule)
    {
        var source = Encoding.UTF8.GetBytes(Broken(shape));

        FluentActions
            .Invoking(() => EsefReportEnvelope.Discover(source, new(2026, 3, 1)))
            .Should()
            .Throw<InvalidDataException>()
            .Which.Message.Should()
            .Contain(rule);
        FluentActions
            .Invoking(() => EsefReportEnvelope.Build(source, Lei, End))
            .Should()
            .Throw<InvalidDataException>()
            .Which.Message.Should()
            .Contain(rule);
    }

    [Fact]
    public void Import_ReadableReportWithoutProof_KeepsItsOwnReason()
    {
        var source = Encoding.UTF8.GetBytes(Plain());

        var exception = FluentActions
            .Invoking(() => EsefReportEnvelope.Build(source, Lei, new(2024, 12, 31)))
            .Should()
            .Throw<InvalidDataException>()
            .Which;

        exception.Message.Should().Contain("does not prove the registered issuer");
        EsefRefusal.IsRefusal(exception).Should().BeFalse();
    }

    // Only a report with such a clash is copied: the parser gets the very instance it was handed otherwise.
    [Fact]
    public void Readable_WithoutACaseOnlyClash_IsTheReportItself()
    {
        var html = Plain();
        EsefInlineXbrlParser.Readable(html, out var refusal).Should().BeSameAs(html);
        refusal.Should().BeNull();

        var sameNamespace = html.Replace(
            Declaration,
            Declaration + Declaration.Replace("REF", "ref")
        );
        EsefInlineXbrlParser.Readable(sameNamespace, out refusal).Should().BeSameAs(sameNamespace);
        refusal.Should().BeNull();

        var rebound = Broken("rebound");
        EsefInlineXbrlParser.Readable(rebound, out _).Should().BeSameAs(rebound);

        var clash = EsefCaseOnlyPrefixTests.Report();
        EsefInlineXbrlParser.Readable(clash, out refusal).Should().NotBeSameAs(clash);
        refusal.Should().BeNull();
    }

    [Fact]
    public void Separate_WithoutACaseOnlyClash_ReturnsNothing()
    {
        EsefCaseOnlyPrefixes.Separate(Plain(), out var refusal).Should().BeNull();
        refusal.Should().BeNull();
        EsefCaseOnlyPrefixes
            .Separate(Encoding.UTF8.GetBytes(Plain()), out refusal)
            .Should()
            .BeNull();
        refusal.Should().BeNull();
        EsefCaseOnlyPrefixes.Separate(Broken("truncated"), out refusal).Should().BeNull();
        refusal.Should().BeNull();
    }

    [Fact]
    public void Import_WithoutACaseOnlyClash_WritesTheEnvelopeOfTheReportAsFiled()
    {
        var source = Encoding.UTF8.GetBytes(Plain());

        EsefReportEnvelope
            .Discover(source, new(2026, 3, 1))
            .Envelope.Should()
            .Equal(EsefEnvelopeWriter.Compact(source, requireEsef: true));
    }

    [Fact]
    public void Import_CaseOnlyClash_KeepsTheTextOfTheReport()
    {
        var clash = EsefCaseOnlyPrefixTests
            .Report()
            .Replace(
                "<div>",
                "<div><p>5 &lt; 6 &amp; “caf&#233;”&#13;</p><br/><p title=\"a &quot;b&quot;\"/>"
            );

        var copy = Encoding.UTF8.GetString(
            EsefCaseOnlyPrefixes.Separate(Encoding.UTF8.GetBytes(clash), out _)
        );

        copy.Should().Be(EsefCaseOnlyPrefixes.Separate(clash, out _));
        copy.Should()
            .Contain("5 &lt; 6 &amp; “café”&#xD;</p><br /><p title=\"a &quot;b&quot;\" />");
        copy.Should().Contain("name=\"REF:NetRevenue\"").And.Contain("xmlns:ref2=");
    }

    [Theory]
    [InlineData(true, Document.MaxXbrlFactsAttempts)]
    [InlineData(false, 2)]
    public void FailAttempt_OnlyARefusalSpendsEveryTry(bool refused, int attempts)
    {
        var document = new Document { XbrlFactsAttempts = 1 };
        var exception = refused
            ? EsefRefusal.ReboundPrefix("ref").ToException()
            : new InvalidDataException("European report has no usable date bound.");

        XbrlFactExtractionService.FailAttempt(document, exception).Should().Be(refused);

        document.XbrlFactsAttempts.Should().Be(attempts);
    }

    private static string Plain() =>
        EsefCaseOnlyPrefixTests.Report().Replace(" xmlns:ref=\"http://www.xbrl.org/2006/ref\"", "");

    private static string Broken(string shape) =>
        shape switch
        {
            "empty" => " ",
            "truncated" => Plain().Replace("</html>", ""),
            "other-root" => "<report/>",
            "rebound" => Plain().Replace("<div>", "<div xmlns:REF=\"https://other.example\">"),
            "rebound-with-clash" => EsefCaseOnlyPrefixTests
                .Report()
                .Replace("<div>", "<div xmlns:REF=\"https://other.example\">"),
            "never-declared" => Plain().Replace(Declaration, ""),
            "unit-prefix" => Plain().Replace(">iso4217:EUR", ">iso:EUR"),
            "unit" => Plain().Replace(">iso4217:EUR", ">ifrs-full:EUR"),
            "unit-name" => Plain().Replace(">iso4217:EUR", ">EUR"),
            "unnamed" => Plain().Replace("name=\"REF:NetRevenue\"", ""),
            "alias" => Plain()
                .Replace(
                    "</xbrli:context>",
                    "<q:scenario xmlns:q=\"http://www.xbrl.org/2003/instance\"/></xbrli:context>"
                ),
            "reserved" => Plain()
                .Replace("xbrli", "XBRLI")
                .Replace("http://www.xbrl.org/2003/instance", "https://example.org/instance"),
            "no-inline" => "<html xmlns=\"http://www.w3.org/1999/xhtml\"><body/></html>",
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
}
