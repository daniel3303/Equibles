using System.Text;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Esef;

/// <summary>
/// XML tells the prefixes ref and REF apart; an HTML parser does not. A Dutch annual report for 2023 declares both on its
/// root: ref for an XBRL standards namespace nothing uses, REF for the filer's own concepts.
/// </summary>
public class EsefCaseOnlyPrefixTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Issuer = "https://issuer.example";
    private const string Standards = "http://www.xbrl.org/2006/ref";
    private const string UnusedDeclaration = $" xmlns:ref=\"{Standards}\"";
    private const string Declarations = $"{UnusedDeclaration} xmlns:REF=\"{Issuer}\"";
    private static readonly DateOnly End = new(2025, 12, 31);

    [Fact]
    public void TryParse_PrefixesThatDifferOnlyByCase_ReadsTheFilersFactsUnderItsOwnNamespace()
    {
        EsefInlineXbrlParser.TryParse(Report(), out var facts).Should().BeTrue();

        var own = facts.Should().ContainSingle(fact => fact.Tag == "NetRevenue").Which;
        own.Namespace.Should().Be(Issuer);
        own.Taxonomy.Should().Be("REF");
        own.Value.Should().Be(3_759_000m);
        own.Decimals.Should().Be(-3);
        facts.Should().HaveCount(4);
        facts.Should().OnlyContain(fact => fact.Decimals != null);
        // The same report without the unused declaration has no clash, and reads the same.
        var plain = Report().Replace(UnusedDeclaration, "");
        facts
            .Should()
            .BeEquivalentTo(
                EsefInlineXbrlParser.Parse(plain),
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public void TryParse_BothPrefixesInUse_KeepsTheirFactsApart()
    {
        var html = Report()
            .Replace("</div>", Fact("ref:NetRevenue", 5) + Fact("REF:Backlog", 6) + "</div>");

        EsefInlineXbrlParser.TryParse(html, out var facts).Should().BeTrue();

        facts
            .Where(fact => fact.Tag == "NetRevenue")
            .Select(fact => (fact.Namespace, fact.Value))
            .Should()
            .Equal((Issuer, 3_759_000m), (Standards, 5_000m));
        // A stored tag lowercases its prefix, so the two must differ by more than case.
        facts
            .Where(fact => fact.Namespace != null && fact.Taxonomy != "ifrs-full")
            .GroupBy(fact => fact.Taxonomy.ToLowerInvariant())
            .Should()
            .OnlyContain(prefix => prefix.Select(fact => fact.Namespace).Distinct().Count() == 1);
    }

    [Fact]
    public void TryParse_FilerPrefixSpellingTheStandardTaxonomy_NeverTakesItsName()
    {
        // Three filer figures against two standard ones: use alone would hand the filer the standard name.
        var html = Report()
            .Replace("REF", "IFRS-FULL")
            .Replace(
                "</div>",
                Fact("IFRS-FULL:Backlog", 6) + Fact("IFRS-FULL:Orders", 7) + "</div>"
            );

        EsefInlineXbrlParser.TryParse(html, out var facts).Should().BeTrue();

        facts
            .Where(fact => fact.Taxonomy == "ifrs-full")
            .Select(fact => fact.Tag)
            .Should()
            .Equal("Revenue", "ProfitLoss", "Assets");
        var own = facts.Where(fact => fact.Namespace == Issuer).ToList();
        own.Should().HaveCount(3);
        own.Should().OnlyContain(fact => fact.Taxonomy.ToLower() != "ifrs-full");
    }

    [Fact]
    public void TryParse_ClashOnUnitDimensionAndFormatPrefixes_ResolvesEachAtItsOwnNamespace()
    {
        var html = Report()
            .Replace(
                "</ix:resources>",
                $"""
                <xbrli:unit id="staff"><xbrli:measure xmlns:UTR="{Issuer}/units" xmlns:utr="http://www.xbrl.org/2009/utr">UTR:employee</xbrli:measure></xbrli:unit>
                <xbrli:context id="cut"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier></xbrli:entity>
                  <xbrli:period><xbrli:instant>2025-12-31</xbrli:instant></xbrli:period>
                  <xbrli:scenario><xbrldi:explicitMember dimension="ref:Axis"> REF:Member </xbrldi:explicitMember></xbrli:scenario></xbrli:context>
                </ix:resources>
                """
            )
            .Replace(
                "</div>",
                """
                <ix:nonFraction xmlns:IXT="https://issuer.example/formats" xmlns:ixt="http://www.xbrl.org/inlineXBRL/transformation/2020-02-12" name="REF:Staff" contextRef="cut" unitRef="staff" decimals="0" format="ixt:num-dot-decimal">1,234</ix:nonFraction></div>
                """
            );

        EsefInlineXbrlParser.TryParse(html, out var facts).Should().BeTrue();

        var staff = facts.Should().ContainSingle(fact => fact.Tag == "Staff").Which;
        staff.Value.Should().Be(1234m);
        staff.Unit.Should().Be("employee");
        staff.FiledFormatIsRegistered.Should().BeTrue();
        var dimension = staff.Dimensions.Should().ContainSingle().Which;
        dimension.Member.Should().Be("REF:Member");
        dimension.Axis.Should().NotBe("REF:Axis").And.EndWith(":Axis");
    }

    [Fact]
    public void Discover_PrefixesThatDifferOnlyByCase_ImportsTheReport()
    {
        var report = EsefReportEnvelope.Discover(Encoding.UTF8.GetBytes(Report()), new(2026, 3, 1));

        report.LegalEntityIdentifier.Should().Be(Lei);
        report.PeriodEnd.Should().Be(End);
        EsefInlineXbrlParser
            .TryParse(Encoding.UTF8.GetString(report.Envelope), out var facts)
            .Should()
            .BeTrue();
        facts
            .Select(Identity)
            .Should()
            .Equal(EsefInlineXbrlParser.Parse(Report()).Select(Identity));
        facts.Should().ContainSingle(fact => fact.Namespace == Issuer);
    }

    internal static string Report() =>
        $"""
            <html xmlns="http://www.w3.org/1999/xhtml"
              xmlns:ix="http://www.xbrl.org/2013/inlineXBRL"
              xmlns:xbrli="http://www.xbrl.org/2003/instance"
              xmlns:xbrldi="http://xbrl.org/2006/xbrldi"
              xmlns:ifrs-full="http://xbrl.ifrs.org/taxonomy/2025/ifrs-full"
              xmlns:iso4217="http://www.xbrl.org/2003/iso4217"{Declarations}>
            <head><title>Annual report</title></head><body>
            <ix:header><ix:resources>
              <xbrli:context id="year"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-12-31</xbrli:endDate></xbrli:period></xbrli:context>
              <xbrli:context id="point"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:instant>2025-12-31</xbrli:instant></xbrli:period></xbrli:context>
              <xbrli:unit id="eur"><xbrli:measure>iso4217:EUR</xbrli:measure></xbrli:unit>
            </ix:resources></ix:header>
            <div>{Fact("ifrs-full:Revenue", 5003)}{Fact("REF:NetRevenue", 3759)}{Fact(
                "ifrs-full:ProfitLoss",
                160
            )}
            <ix:nonFraction name="ifrs-full:Assets" contextRef="point" unitRef="eur" decimals="-3" scale="3">3779</ix:nonFraction></div>
            </body></html>
            """;

    private static string Fact(string name, int thousands) =>
        $"""<ix:nonFraction name="{name}" contextRef="year" unitRef="eur" decimals="-3" scale="3">{thousands}</ix:nonFraction>""";

    private static object Identity(ParsedXbrlFact fact) =>
        (
            fact.Namespace,
            fact.Taxonomy,
            fact.Tag,
            fact.Unit,
            fact.Value,
            fact.Decimals,
            fact.PeriodEnd
        );
}
