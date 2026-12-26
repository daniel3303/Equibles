using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.UnitTests.Esef;

public class EsefDeclaredReportingPeriodTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private static readonly DateOnly End = new(2025, 12, 31);

    [Fact]
    public void RecordedDfdsInterimReport_AnnualRollingFactsDoNotOverrideDeclaredSixMonthPeriod()
    {
        var html = File.ReadAllText(Asset("dfds-2026-interim-excerpt.xhtml"));
        var end = new DateOnly(2026, 6, 30);
        var facts = EsefInlineXbrlParser.Parse(html);

        EsefAnnualPeriod.IsProven(facts, "549300JZVW1Y1UZ5UK38", end).Should().BeTrue();
        EsefAnnualPeriod.IsProvenInline(html, "549300JZVW1Y1UZ5UK38", end).Should().BeFalse();
    }

    [Theory]
    [InlineData("annual", true)]
    [InlineData("interim", false)]
    [InlineData("different-end", false)]
    [InlineData("missing-start", false)]
    [InlineData("missing-end", false)]
    [InlineData("bad-date", false)]
    [InlineData("conflicting-start", false)]
    [InlineData("identical-duplicates", true)]
    [InlineData("unknown-context", false)]
    [InlineData("duplicate-context", false)]
    [InlineData("other-issuer", true)]
    [InlineData("untrusted-taxonomy", true)]
    [InlineData("aliased-taxonomy", true)]
    [InlineData("continued-date", false)]
    [InlineData("transformed-date", false)]
    [InlineData("nil-date", false)]
    [InlineData("nested-date", true)]
    [InlineData("bom", true)]
    public void DeclaredPeriod_RequiresConsistentOwnedDatesWithoutChangingFinancialProof(
        string shape,
        bool expected
    )
    {
        var html = File.ReadAllText(Asset("ennogie-2025-annual-excerpt.xhtml"));
        var start = Declaration("ReportingPeriodStartDate", "2025-01-01");
        var end = Declaration("ReportingPeriodEndDate", "2025-12-31");
        var declarations = start + end;
        switch (shape)
        {
            case "interim":
                declarations = declarations.Replace("2025-01-01", "2025-07-01");
                break;
            case "different-end":
                declarations = declarations.Replace("2025-12-31", "2025-06-30");
                break;
            case "missing-start":
                declarations = end;
                break;
            case "missing-end":
                declarations = start;
                break;
            case "bad-date":
                declarations = declarations.Replace("2025-01-01", "unknown");
                break;
            case "conflicting-start":
                declarations += Declaration("ReportingPeriodStartDate", "2025-07-01");
                break;
            case "identical-duplicates":
                declarations += declarations;
                break;
            case "unknown-context":
                declarations = declarations.Replace("ctx-2", "missing");
                break;
            case "duplicate-context":
                html = html.Replace(
                    "</ix:resources>",
                    Context("metadata", Lei) + Context("metadata", Lei) + "</ix:resources>"
                );
                declarations = declarations.Replace("ctx-2", "metadata");
                break;
            case "other-issuer":
                html = html.Replace(
                    "</ix:resources>",
                    Context("foreign", "549300JZVW1Y1UZ5UK38") + "</ix:resources>"
                );
                declarations = declarations
                    .Replace("ctx-2", "foreign")
                    .Replace("2025-01-01", "2025-07-01");
                break;
            case "untrusted-taxonomy":
                html = html.Replace("http://xbrl.dcca.dk/gsd", "https://example.org/gsd");
                break;
            case "aliased-taxonomy":
                html = html.Replace("xmlns:gsd=", "xmlns:report=");
                declarations = declarations.Replace("gsd:", "report:");
                break;
            case "continued-date":
                declarations = declarations.Replace(
                    "contextRef=",
                    "continuedAt=\"more\" contextRef="
                );
                break;
            case "transformed-date":
                declarations = declarations.Replace(
                    "contextRef=",
                    "format=\"ixt:date-day-month-year\" contextRef="
                );
                break;
            case "nil-date":
                declarations = declarations.Replace(
                    "contextRef=",
                    "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:nil=\"true\" contextRef="
                );
                break;
            case "nested-date":
                declarations = declarations.Replace("2025-01-01", "<span>2025-01-01</span>");
                break;
            case "bom":
                html = "\uFEFF" + html;
                break;
        }
        html = html.Replace("</body>", declarations + "</body>");

        EsefAnnualPeriod.IsProvenInline(html, Lei, End).Should().Be(expected);
    }

    [Theory]
    [InlineData("2024-12-16", true)]
    [InlineData("2025-01-15", true)]
    [InlineData("2024-12-15", false)]
    [InlineData("2025-01-16", false)]
    public void DeclaredAnnualDates_KeepTheExistingDurationBounds(string start, bool expected)
    {
        var html = File.ReadAllText(Asset("ennogie-2025-annual-excerpt.xhtml"));
        html = html.Replace(
            "</body>",
            Declaration("ReportingPeriodStartDate", start)
                + Declaration("ReportingPeriodEndDate", "2025-12-31")
                + "</body>"
        );
        EsefAnnualPeriod.IsProvenInline(html, Lei, End).Should().Be(expected);
    }

    [Theory]
    [InlineData("cadeler-2025", "2025-12-31", true)]
    [InlineData("dantax-2025", "2025-06-30", true)]
    [InlineData("tivoli-2025", "2025-12-31", true)]
    [InlineData("pharma-equity-group-2025", "2025-12-31", true)]
    // Typed one day short, and typed the year before.
    [InlineData("bioporto-2025", "2025-12-31", false)]
    [InlineData("agf-2023", "2023-06-30", false)]
    // A declared quarter whose flows are stated for twelve months.
    [InlineData("pandora-2021", "2021-12-31", false)]
    [InlineData("tcm-group-2025", "2025-12-31", false)]
    public void RecordedDanishReport_IsAnnualOnlyWhenItsFieldsStateTheYear(
        string report,
        string periodEnd,
        bool annual
    )
    {
        var html = File.ReadAllText(Asset(report + "-reporting-period-excerpt.xhtml"));
        var end = DateOnly.Parse(periodEnd);
        var facts = EsefInlineXbrlParser.Parse(html);
        var lei = facts[0].ConsolidatedLei;

        EsefAnnualPeriod.IsProven(facts, lei, end).Should().BeTrue();
        EsefAnnualPeriod.IsProvenInline(html, lei, end).Should().Be(annual);
    }

    [Theory]
    [InlineData("date-day-month-year", "1/1/2025", "31/12/2025", true)]
    [InlineData("date-month-day-year", "1/1/2025", "12/31/2025", true)]
    [InlineData("date-month-day-year", "1/1/2025", "31/12/2025", false)]
    [InlineData("date-day-month-year", "1/1/25", "31/12/25", false)]
    [InlineData("date-day-month-year", "30/2/2025", "31/12/2025", false)]
    [InlineData("date-day-monthname-year-da", "1. januar 2025", "31. DEC. 2025", true)]
    [InlineData("date-day-monthname-year-da", "1. january 2025", "31. december 2025", true)]
    [InlineData("date-day-monthname-year-da", "1. xyz 2025", "31. december 2025", false)]
    [InlineData("date-year-month-day", "2025-01-01", "2025-12-31", false)]
    public void DeclaredDates_AreReadByTheirRegisteredFormat(
        string format,
        string start,
        string end,
        bool expected
    )
    {
        var declarations =
            Declaration("ReportingPeriodStartDate", start, $"format=\"any:{format}\"")
            + Declaration("ReportingPeriodEndDate", end, $"format=\"any:{format}\"");

        Allows(declarations, "http://www.xbrl.org/inlineXBRL/transformation/2022-02-16")
            .Should()
            .Be(expected);
        Allows(declarations, "https://example.org/transformation").Should().BeFalse();
    }

    [Theory]
    [InlineData("<ix:continuation id=\"a\">-01-01</ix:continuation>", true)]
    // The parts may stand in any order.
    [InlineData(
        "<ix:continuation id=\"b\">-01</ix:continuation><ix:continuation id=\"a\" continuedAt=\"b\">-01</ix:continuation>",
        true
    )]
    [InlineData("<ix:continuation id=\"other\">-01-01</ix:continuation>", false)]
    [InlineData(
        "<ix:continuation id=\"a\">-01-01</ix:continuation><ix:continuation id=\"a\">-01-01</ix:continuation>",
        false
    )]
    [InlineData("<ix:continuation id=\"a\" continuedAt=\"a\">-01-01</ix:continuation>", false)]
    [InlineData(
        "<ix:continuation id=\"a\" continuedAt=\"b\">-01</ix:continuation><ix:continuation id=\"b\" continuedAt=\"a\">-01</ix:continuation>",
        false
    )]
    [InlineData(
        "<ix:continuation id=\"a\" continuedAt=\"b\">-</ix:continuation><ix:continuation id=\"b\" continuedAt=\"c\">0</ix:continuation><ix:continuation id=\"c\" continuedAt=\"d\">1</ix:continuation><ix:continuation id=\"d\" continuedAt=\"e\">-</ix:continuation><ix:continuation id=\"e\">01</ix:continuation>",
        false
    )]
    public void ContinuedDate_FollowsAShortChainOnly(string continuations, bool expected) =>
        Allows(
                Declaration("ReportingPeriodStartDate", "2025", "continuedAt=\"a\"")
                    + Declaration("ReportingPeriodEndDate", "2025-12-31")
                    + continuations
            )
            .Should()
            .Be(expected);

    [Fact]
    public void DateFieldHoldingALongText_IsNoDate() =>
        Allows(
                Declaration("ReportingPeriodStartDate", "2025-01-01" + new string(' ', 400))
                    + Declaration("ReportingPeriodEndDate", "2025-12-31")
            )
            .Should()
            .BeFalse();

    private static bool Allows(string declarations, string registry = null) =>
        EsefAnnualPeriod.IsProvenInline(
            File.ReadAllText(Asset("ennogie-2025-annual-excerpt.xhtml"))
                .Replace(
                    "</body>",
                    $"<div xmlns:any=\"{registry ?? "urn:none"}\">{declarations}</div></body>"
                ),
            Lei,
            End
        );

    private static string Declaration(string name, string value, string attributes = "") =>
        $"<ix:nonNumeric {attributes} name=\"gsd:{name}\" contextRef=\"ctx-2\">{value}</ix:nonNumeric>";

    private static string Context(string id, string owner) =>
        $"""
            <xbrli:context id="{id}"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{owner}</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-12-31</xbrli:endDate></xbrli:period></xbrli:context>
            """;

    private static string Asset(string name) =>
        Path.Combine(AppContext.BaseDirectory, "TestAssets", "Esef", name);
}
