using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.UnitTests.Esef;

public class EsefAnnualPeriodTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private static readonly DateOnly End = new(2025, 12, 31);

    [Fact]
    public void IsProvenInline_RecordedAnnualReport_ProvesItsPeriod()
    {
        var html = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                "ennogie-2025-annual-excerpt.xhtml"
            )
        );

        EsefAnnualPeriod.IsProvenInline(html, Lei, End).Should().BeTrue();
    }

    [Fact]
    public void IsProven_RecordedInterimWithAnnualComparatives_DoesNotProveAnnualCurrentPeriod()
    {
        var facts = new InlineXbrlParser().Parse(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "Esef",
                    "ennogie-2026-interim-excerpt.xhtml"
                )
            )
        );

        facts.Should().HaveCount(4);
        EsefAnnualPeriod.IsProven(facts, Lei, new DateOnly(2026, 6, 30)).Should().BeFalse();
        EsefAnnualPeriod.IsProven(facts, Lei, End).Should().BeFalse();
    }

    // The report binds a second prefix (xbrl) to the instance namespace and uses it only in
    // measure text, which resolves through declared namespaces.
    [Fact]
    public void Parse_RecordedReportDeclaringAnInstanceAlias_ReadsItsFacts()
    {
        var html = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                "airtel-africa-2026-annual-excerpt.xhtml"
            )
        );

        var facts = EsefInlineXbrlParser.Parse(html);

        facts.Should().HaveCount(4);
        facts.Single(f => f.Tag == "Revenue").Value.Should().Be(6_415_000_000m);
        facts.Single(f => f.Tag == "NumberOfSharesOutstanding").Unit.Should().Be("shares");
        facts.Single(f => f.Tag == "BasicEarningsLossPerShare").Unit.Should().Be("USD/shares");
        EsefAnnualPeriod
            .IsProvenInline(html, "254900ZNZDQL6OWQH623", new DateOnly(2026, 3, 31))
            .Should()
            .BeTrue();
    }

    [Theory]
    [InlineData(349, false)]
    [InlineData(350, true)]
    [InlineData(364, true)]
    [InlineData(365, true)]
    [InlineData(370, true)]
    [InlineData(380, true)]
    [InlineData(381, false)]
    [InlineData(180, false)]
    [InlineData(90, false)]
    public void IsProven_RequiresAnnualDurationAndMatchingBalanceSheet(int days, bool expected)
    {
        EsefAnnualPeriod.IsProven([Fact(false, days), Fact(true)], Lei, End).Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsProven_OnePeriodKindAloneIsInsufficient(bool instant)
    {
        EsefAnnualPeriod.IsProven([Fact(instant)], Lei, End).Should().BeFalse();
    }

    [Theory]
    [InlineData("other", "http://xbrl.ifrs.org/taxonomy/2025/ifrs-full")]
    [InlineData(Lei, "http://example.org/taxonomy/2025/ifrs-full")]
    [InlineData(Lei, "http://xbrl.ifrs.org/taxonomy/2025/custom")]
    public void IsProven_RejectsWrongIdentityOrTaxonomy(string issuer, string taxonomy)
    {
        EsefAnnualPeriod
            .IsProven([Fact(false, issuer: issuer, taxonomy: taxonomy), Fact(true)], Lei, End)
            .Should()
            .BeFalse();
    }

    [Fact]
    public void IsProven_ConflictingAnnualValuesDoNotSupplyEvidence()
    {
        EsefAnnualPeriod
            .IsProven([Fact(false), Fact(false, value: 2), Fact(true)], Lei, End)
            .Should()
            .BeFalse();
    }

    [Fact]
    public void IsProven_IdenticalDuplicatesKeepEvidence()
    {
        EsefAnnualPeriod
            .IsProven([Fact(false), Fact(false), Fact(true)], Lei, End)
            .Should()
            .BeTrue();
    }

    [Fact]
    public void IsProven_QualifiedAnnualFactsDoNotSupplyEvidence()
    {
        var annual = Fact(false);
        annual.Dimensions.Add(new ParsedXbrlDimension { Axis = "axis", Member = "member" });

        EsefAnnualPeriod.IsProven([annual, Fact(true)], Lei, End).Should().BeFalse();
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("utf8-bom", true)]
    [InlineData("unbound-unit", false)]
    [InlineData("spoofed-unit", false)]
    [InlineData("instance", false)]
    [InlineData("inline", false)]
    [InlineData("rebound", false)]
    [InlineData("uppercase-instance", false)]
    [InlineData("unbound-qname", false)]
    [InlineData("case-collision", false)]
    [InlineData("aliased-scenario", false)]
    [InlineData("aliased-segment", false)]
    [InlineData("root-alias-unused", true)]
    [InlineData("root-alias-segment", false)]
    [InlineData("root-alias-unit", true)]
    [InlineData("default-scenario", false)]
    [InlineData("unrelated-default", true)]
    [InlineData("default-inline-text", true)]
    [InlineData("default-inline-number", false)]
    [InlineData("aliased-inline-number", false)]
    [InlineData("empty-unit-prefix", false)]
    [InlineData("malformed", false)]
    public void IsProvenInline_RequiresFaithfulXmlNamespaceResolution(string shape, bool expected)
    {
        var html = AnnualInline();
        html = shape switch
        {
            "utf8-bom" => "\uFEFF" + html,
            "unbound-unit" => html.Replace("iso4217:DKK", "undeclared:DKK"),
            "spoofed-unit" => html.Replace("iso4217:DKK", "ifrs-full:DKK"),
            "instance" => html.Replace(
                "http://www.xbrl.org/2003/instance",
                "https://example.org/instance"
            ),
            "inline" => html.Replace(
                "http://www.xbrl.org/2013/inlineXBRL",
                "https://example.org/inline"
            ),
            "rebound" => html.Replace(
                "<div>",
                "<div xmlns:ifrs-full=\"https://example.org/ifrs-full\">"
            ),
            "uppercase-instance" => html.Replace("xbrli", "XBRLI")
                .Replace("http://www.xbrl.org/2003/instance", "https://example.org/instance"),
            "unbound-qname" => html.Replace("name=\"ifrs-full:", "name=\"IFRS-FULL:"),
            "case-collision" => html.Replace(
                "<div>",
                "<div xmlns:IFRS-FULL=\"https://example.org/ifrs-full\">"
            ),
            "aliased-scenario" => html.Replace(
                "</xbrli:context>",
                "<q:scenario xmlns:q=\"http://www.xbrl.org/2003/instance\"><qualifier xmlns=\"https://example.org/qualifier\">segment</qualifier></q:scenario></xbrli:context>"
            ),
            "aliased-segment" => html.Replace(
                "</xbrli:entity>",
                "<q:segment xmlns:q=\"http://www.xbrl.org/2003/instance\"><qualifier xmlns=\"https://example.org/qualifier\">segment</qualifier></q:segment></xbrli:entity>"
            ),
            "root-alias-unused" => WithRootAliases(html),
            "root-alias-segment" => WithRootAliases(html)
                .Replace(
                    "</xbrli:entity>",
                    "<xbrl:segment><qualifier xmlns=\"https://example.org/qualifier\">segment</qualifier></xbrl:segment></xbrli:entity>"
                ),
            "root-alias-unit" => WithRootAliases(html).Replace("iso4217:DKK", "cur:DKK"),
            "default-scenario" => html.Replace(
                "</xbrli:context>",
                "<scenario xmlns=\"http://www.xbrl.org/2003/instance\"><qualifier xmlns=\"https://example.org/qualifier\">segment</qualifier></scenario></xbrli:context>"
            ),
            "unrelated-default" => html.Replace(
                "<div>",
                "<div><svg xmlns=\"http://www.w3.org/2000/svg\"/>"
            ),
            // Danish OAM reports wrap explanatory text blocks in a default inline binding.
            "default-inline-text" => html.Replace(
                "<div>",
                "<div><nonNumeric xmlns=\"http://www.xbrl.org/2013/inlineXBRL\" name=\"ifrs-full:DisclosureOfMaterialAccountingPolicyInformationExplanatory\" contextRef=\"year\" escape=\"true\"><p xmlns=\"http://www.w3.org/1999/xhtml\">Policies</p></nonNumeric>"
            ),
            "default-inline-number" => html.Replace(
                "<div>",
                "<div><nonFraction xmlns=\"http://www.xbrl.org/2013/inlineXBRL\" name=\"ifrs-full:Revenue\" contextRef=\"year\" unitRef=\"dkk\" decimals=\"0\">300</nonFraction>"
            ),
            "aliased-inline-number" => html.Replace(
                "<div>",
                "<div><inl:nonFraction xmlns:inl=\"http://www.xbrl.org/2013/inlineXBRL\" name=\"ifrs-full:Revenue\" contextRef=\"year\" unitRef=\"dkk\" decimals=\"0\">300</inl:nonFraction>"
            ),
            "empty-unit-prefix" => html.Replace("iso4217:DKK", ":DKK"),
            "malformed" => html.Replace("</html>", ""),
            _ => html,
        };

        EsefAnnualPeriod.IsProvenInline(html, Lei, End).Should().Be(expected);
    }

    [Fact]
    public void IsProvenInline_AcceptsLargeReportsWithinTheExtractionBudget()
    {
        var html = AnnualInline()
            .Replace("<body>", "<body><!--" + new string(' ', 51 * 1024 * 1024) + "-->");

        EsefAnnualPeriod.IsProvenInline(html, Lei, End).Should().BeTrue();
    }

    [Theory]
    [InlineData("xbrli:pure", "pure")]
    [InlineData("xbrli:shares", "shares")]
    [InlineData("iso4217:EUR", "EUR")]
    public void Parse_ResolvesSupportedMeasureNamespaces(string measure, string unit)
    {
        var facts = EsefInlineXbrlParser.Parse(AnnualInline().Replace("iso4217:DKK", measure));

        facts.Should().HaveCount(2);
        facts.Should().OnlyContain(fact => fact.Unit == unit);
    }

    [Theory]
    [InlineData("xbrli:shares", true)]
    [InlineData("undeclared:shares", false)]
    [InlineData("ifrs-full:shares", false)]
    public void TryParse_ValidatesDividedUnitDenominator(string denominator, bool expected)
    {
        var html = AnnualInline()
            .Replace(
                "<xbrli:measure>iso4217:DKK</xbrli:measure>",
                $"""
                <xbrli:divide>
                  <xbrli:unitNumerator><xbrli:measure>iso4217:DKK</xbrli:measure></xbrli:unitNumerator>
                  <xbrli:unitDenominator><xbrli:measure>{denominator}</xbrli:measure></xbrli:unitDenominator>
                </xbrli:divide>
                """
            );

        EsefInlineXbrlParser.TryParse(html, out var facts).Should().Be(expected);
        if (expected)
            facts.Should().OnlyContain(fact => fact.Unit == "DKK/shares");
        else
            facts.Should().BeEmpty();
    }

    // An emissions, energy or headcount disclosure tagged in a registry or issuer unit must not
    // refuse the whole report.
    [Theory]
    [InlineData("http://www.xbrl.org/2009/utr", "tCO2e", true)]
    [InlineData("http://www.xbrl.org/2009/utr", "MWh", true)]
    [InlineData("http://www.xbrl.org/2009/utr", "MVA", false)]
    [InlineData("http://www.xbrl.org/2009/utr", "eur", false)]
    [InlineData("http://www.xbrl.org/2009/utr", "Usd", false)]
    [InlineData("http://www.xbrl.org/2009/utr", "shares", false)]
    [InlineData("http://www.xbrl.org/2009/utr", "Pure", false)]
    [InlineData("https://example.org/units", "tCO2e", true)]
    [InlineData("http://xbrl.example.dk/2025-12-31", "employee", true)]
    [InlineData("http://xbrl.example.dk/2025-12-31", "DKK", false)]
    [InlineData("http://xbrl.example.dk/2025-12-31", "shares", false)]
    public void TryParse_AcceptsUnitsThatCannotReadAsReservedUnits(
        string unitNamespace,
        string unit,
        bool expected
    )
    {
        var html = AnnualInline()
            .Replace(
                "</ix:resources>",
                $"""
                <xbrli:unit id="emissions"><xbrli:measure xmlns:utr="{unitNamespace}">utr:{unit}</xbrli:measure></xbrli:unit>
                </ix:resources>
                """
            )
            .Replace(
                "</div>",
                """
                <ix:nonFraction xmlns:esg="https://example.org/esg" name="esg:GrossEmissions" contextRef="year" unitRef="emissions" decimals="0">1500</ix:nonFraction></div>
                """
            );

        EsefInlineXbrlParser.TryParse(html, out var facts).Should().Be(expected);
        EsefAnnualPeriod.IsProvenInline(html, Lei, End).Should().Be(expected);
        if (expected)
        {
            facts.Should().HaveCount(3);
            facts.Should().ContainSingle(fact => fact.Unit == unit).Which.Value.Should().Be(1500);
        }
        else
        {
            facts.Should().BeEmpty();
        }
    }

    // The parser drops unit prefixes, so one bare name from two namespaces would merge two units.
    [Theory]
    [InlineData("http://www.xbrl.org/2009/utr", "measure", true)]
    [InlineData("https://example.org/units", "measure", false)]
    [InlineData("https://example.org/units", "MEASURE", false)]
    public void TryParse_AcceptsOneBareUnitNameOnlyFromOneNamespace(
        string secondNamespace,
        string measureElement,
        bool expected
    )
    {
        var html = AnnualInline()
            .Replace(
                "</ix:resources>",
                $"""
                <xbrli:unit id="first"><xbrli:measure xmlns:utr="http://www.xbrl.org/2009/utr">utr:tCO2e</xbrli:measure></xbrli:unit>
                <xbrli:unit id="second"><xbrli:{measureElement} xmlns:other="{secondNamespace}">other:TCO2E</xbrli:{measureElement}></xbrli:unit>
                </ix:resources>
                """
            );

        EsefInlineXbrlParser.TryParse(html, out _).Should().Be(expected);
    }

    private static string AnnualInline() =>
        $"""
            <html xmlns="http://www.w3.org/1999/xhtml"
              xmlns:ix="http://www.xbrl.org/2013/inlineXBRL"
              xmlns:xbrli="http://www.xbrl.org/2003/instance"
              xmlns:ifrs-full="http://xbrl.ifrs.org/taxonomy/2025/ifrs-full"
              xmlns:iso4217="http://www.xbrl.org/2003/iso4217">
            <head><title>Annual report</title></head><body>
            <ix:header><ix:resources>
              <xbrli:context id="year"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-12-31</xbrli:endDate></xbrli:period></xbrli:context>
              <xbrli:context id="point"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:instant>2025-12-31</xbrli:instant></xbrli:period></xbrli:context>
              <xbrli:unit id="dkk"><xbrli:measure>iso4217:DKK</xbrli:measure></xbrli:unit>
            </ix:resources></ix:header>
            <div><ix:nonFraction name="ifrs-full:ProfitLoss" contextRef="year" unitRef="dkk" decimals="0">100</ix:nonFraction>
            <ix:nonFraction name="ifrs-full:Assets" contextRef="point" unitRef="dkk" decimals="0">200</ix:nonFraction></div>
            </body></html>
            """;

    // A prefix declared once at the root but never used on an element changes nothing the parser
    // reads; an element reached through it would be invisible to the parser's literal names.
    [Theory]
    [InlineData("", true)]
    [InlineData(
        "<xbrli:segment><xbrldi:explicitMember dimension=\"ifrs-full:SegmentsAxis\">ifrs-full:ReportableSegmentsMember</xbrldi:explicitMember></xbrli:segment>",
        true
    )]
    [InlineData(
        "<xbrli:segment><dim:explicitMember dimension=\"ifrs-full:SegmentsAxis\">ifrs-full:ReportableSegmentsMember</dim:explicitMember></xbrli:segment>",
        false
    )]
    [InlineData(
        "<xbrl:scenario><qualifier xmlns=\"https://example.org/qualifier\">segment</qualifier></xbrl:scenario>",
        false
    )]
    public void TryParse_RefusesOnlyElementsReachedThroughAnAlias(string qualifier, bool expected)
    {
        var html = WithRootAliases(AnnualInline())
            .Replace("xmlns:ix=", "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" xmlns:ix=")
            .Replace(
                "</ix:resources>",
                $"""
                <xbrli:context id="qualified"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier>{qualifier}</xbrli:entity>
                  <xbrli:period><xbrli:instant>2025-12-31</xbrli:instant></xbrli:period></xbrli:context>
                </ix:resources>
                """
            );

        EsefInlineXbrlParser.TryParse(html, out _).Should().Be(expected);
    }

    // Some ESEF authoring tools bind the dimension namespace as the member's default namespace
    // instead of through the xbrldi prefix; the member keeps its exact axis and member. An
    // unprefixed member outside that namespace is no dimension, and an aliased or typed member
    // the parser cannot read still refuses the report.
    [Theory]
    [InlineData(
        "<explicitMember xmlns=\"http://xbrl.org/2006/xbrldi\" dimension=\"ifrs-full:ComponentsOfEquityAxis\">ifrs-full:IssuedCapitalMember</explicitMember>",
        true,
        "ifrs-full:ComponentsOfEquityAxis"
    )]
    [InlineData(
        "<inherited><explicitMember dimension=\"ifrs-full:ComponentsOfEquityAxis\">ifrs-full:IssuedCapitalMember</explicitMember></inherited>",
        true,
        "ifrs-full:ComponentsOfEquityAxis"
    )]
    [InlineData(
        "<explicitMember dimension=\"ifrs-full:ComponentsOfEquityAxis\">ifrs-full:IssuedCapitalMember</explicitMember>",
        true,
        null
    )]
    [InlineData(
        "<inherited><explicitMember xmlns=\"https://example.org/other\" dimension=\"ifrs-full:ComponentsOfEquityAxis\">ifrs-full:IssuedCapitalMember</explicitMember></inherited>",
        true,
        null
    )]
    [InlineData(
        "<d:explicitMember xmlns:d=\"http://xbrl.org/2006/xbrldi\" dimension=\"ifrs-full:ComponentsOfEquityAxis\">ifrs-full:IssuedCapitalMember</d:explicitMember>",
        false,
        null
    )]
    [InlineData(
        "<typedMember xmlns=\"http://xbrl.org/2006/xbrldi\" dimension=\"ifrs-full:ComponentsOfEquityAxis\"><value xmlns=\"https://example.org/typed\">1</value></typedMember>",
        false,
        null
    )]
    public void TryParse_ReadsADimensionMemberThroughItsDefaultNamespace(
        string member,
        bool expected,
        string axis
    )
    {
        // "inherited" marks a scenario that binds the default namespace for its members.
        var scenario = member.StartsWith("<inherited>")
            ? member
                .Replace("<inherited>", "<xbrli:scenario xmlns=\"http://xbrl.org/2006/xbrldi\">")
                .Replace("</inherited>", "</xbrli:scenario>")
            : $"<xbrli:scenario>{member}</xbrli:scenario>";
        var html = AnnualInline()
            .Replace(
                "</ix:resources>",
                $"""
                <xbrli:context id="qualified"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier></xbrli:entity>
                  <xbrli:period><xbrli:instant>2025-12-31</xbrli:instant></xbrli:period>{scenario}</xbrli:context>
                </ix:resources>
                """
            )
            .Replace(
                "</div>",
                "<ix:nonFraction name=\"ifrs-full:IssuedCapital\" contextRef=\"qualified\" unitRef=\"dkk\" decimals=\"0\">50</ix:nonFraction></div>"
            );

        EsefInlineXbrlParser.TryParse(html, out var facts).Should().Be(expected);
        if (!expected)
            return;
        var qualified = facts.Single(fact => fact.Tag == "IssuedCapital");
        qualified.ConsolidatedLei.Should().BeNull();
        if (axis == null)
            qualified.Dimensions.Should().BeEmpty();
        else
            qualified
                .Dimensions.Should()
                .ContainSingle()
                .Which.Should()
                .BeEquivalentTo(
                    new ParsedXbrlDimension
                    {
                        Axis = axis,
                        Member = "ifrs-full:IssuedCapitalMember",
                    }
                );
        EsefAnnualPeriod.IsProvenInline(html, Lei, End).Should().BeTrue();
    }

    private static string WithRootAliases(string html) =>
        html.Replace(
            "xmlns:ix=",
            "xmlns:xbrl=\"http://www.xbrl.org/2003/instance\" xmlns:dim=\"http://xbrl.org/2006/xbrldi\" xmlns:cur=\"http://www.xbrl.org/2003/iso4217\" xmlns:ix="
        );

    private static ParsedXbrlFact Fact(
        bool instant,
        int days = 364,
        string issuer = Lei,
        string taxonomy = "http://xbrl.ifrs.org/taxonomy/2025/ifrs-full",
        decimal value = 1
    ) =>
        new()
        {
            ConsolidatedLei = issuer,
            Namespace = taxonomy,
            Tag = instant ? "Assets" : "ProfitLoss",
            Unit = "DKK",
            PeriodStart = instant ? End : End.AddDays(-days),
            PeriodEnd = End,
            IsInstant = instant,
            Value = value,
        };
}
