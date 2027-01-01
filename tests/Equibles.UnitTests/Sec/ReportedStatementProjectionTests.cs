using System.IO.Compression;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

public class ReportedStatementProjectionTests
{
    // Byte-for-byte SEC artifacts from accession 0000827052-26-000059.
    private static string Load(string name)
    {
        using var file = File.OpenRead(
            Path.Combine("TestAssets", "ReportedStatements", "combined", name + ".gz")
        );
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var text = new StreamReader(gzip);
        return text.ReadToEnd();
    }

    [Fact]
    public void Keep_CombinedFiling_ProjectsEachRegistrantBeforeChoosingTheFace()
    {
        var filing = new InlineXbrlParser().ParseEnvelope(Load("cover.htm"));
        var reports = FilingSummaryParser.StatementReports(Load("FilingSummary.xml"));
        string StatementFile(string file) =>
            Load(reports.Single(report => report.HtmlFileName == file).HtmlFileName);
        var parentTable = StatementFile("R4.htm");
        var mixedTable = StatementFile("R10.htm");

        var child = RegistrantOwnership.Resolve(filing.Registrants, ["92103"], null, true);
        child.Role.Should().Be(FilingRegistrantRole.CoRegistrant);
        var project = new ReportedStatementProjection(
            child,
            filing.Registrants.FilerCik,
            filing.Facts
        );

        var mixed = RFileStatementParser.Parse(mixedTable);
        mixed.Payload.Rows.First(row => row.Concept == "Assets").Values[0].Should().Be(96_171m);
        project.Keep(RFileStatementParser.Parse(parentTable)).Should().BeFalse();
        project.Keep(mixed).Should().BeTrue();
        mixed.Payload.Rows.Single(row => row.Concept == "Assets").Values[0].Should().Be(96_018m);
        mixed
            .Payload.Rows.Single(row => row.Concept == "LiabilitiesAndStockholdersEquity")
            .Values[0]
            .Should()
            .Be(96_018m);
        var detail = mixed.Payload.Rows.Where(row =>
            row.Concept == "InsuranceSettlementsReceivableNoncurrent"
        );
        detail.Select(row => row.Values[0]).Should().Equal(697m, 118m);
        detail
            .Select(row => row.PresentationContext)
            .Should()
            .OnlyHaveUniqueItems()
            .And.OnlyContain(context => context != null);

        var parent = RegistrantOwnership.Resolve(filing.Registrants, ["827052"], null, true);
        var parentProjection = new ReportedStatementProjection(
            parent,
            filing.Registrants.FilerCik,
            filing.Facts
        );
        var ownTable = RFileStatementParser.Parse(parentTable);
        parentProjection.Keep(ownTable).Should().BeTrue();
        ownTable.Payload.Rows.Single(row => row.Concept == "Assets").Values[0].Should().Be(96_171m);
        var repeatedParentRows = RFileStatementParser.Parse(mixedTable);
        parentProjection.Keep(repeatedParentRows).Should().BeTrue();
        ReportedStatementProjection.IsCoveredBy(repeatedParentRows, ownTable).Should().BeTrue();
    }

    [Fact]
    public void Keep_EntityInColumnLabel_DoesNotMergeItIntoTheCompany()
    {
        const string html = """
            <table class="report">
              <tr><th class="tl">Balance Sheets - USD ($)</th>
                <th class="th">Jun. 30, 2026</th>
                <th class="th">Dec. 31, 2025 | Segment</th></tr>
              <tr class="rh"><td class="pl">
                <a onclick="Show.showAR( this, 'defref_dei_LegalEntityAxis=filer_OwnMember', window );">Registrant</a>
              </td></tr>
              <tr class="re"><td class="pl">
                <a onclick="Show.showAR( this, 'defref_us-gaap_Assets', window );">Assets</a>
              </td><td class="num">500</td><td class="num">250</td></tr>
            </table>
            """;
        var statement = RFileStatementParser.Parse(html);
        var claim = new RegistrantClaim(FilingRegistrantRole.CoRegistrant, "filer:OwnMember", true);
        var end = new DateOnly(2026, 6, 30);
        var fact = new ParsedXbrlFact
        {
            Taxonomy = "us-gaap",
            Tag = "Assets",
            PeriodStart = end,
            PeriodEnd = end,
            IsInstant = true,
            Unit = "USD",
            Value = 500m,
            Dimensions =
            [
                new ParsedXbrlDimension { Axis = "dei:LegalEntityAxis", Member = claim.Member },
            ],
        };
        var projection = new ReportedStatementProjection(claim, "1234", [fact]);

        projection.Keep(statement).Should().BeTrue();
        statement.Payload.Columns.Should().ContainSingle().Which.PeriodEnd.Should().Be(end);
        statement.Payload.Rows.Should().ContainSingle().Which.Values.Should().Equal(500m);
    }

    [Theory]
    [InlineData("shares in Thousands, $ in Millions", 125_000, true)]
    [InlineData("$ in Millions", 125, true)]
    [InlineData("$ / shares in Thousands, $ in Millions", 125_000, false)]
    public void Keep_FilersShares_UsesShareCountScaleWithoutBorrowingOtherUnits(
        string note,
        long shares,
        bool expected
    )
    {
        var (statement, kept) = ProjectFilerShareStatement(note, shares);

        kept.Should().Be(expected);
        if (kept)
            statement.Payload.Rows.Single().Values.Should().Equal(125m);
    }

    [Theory]
    [InlineData("$ in Millions", 125, true)]
    [InlineData("shares in Thousands, $ in Millions", 125_000, false)]
    public void IsCoveredBy_SameDisplayedShares_DistinguishesDifferentShareScales(
        string note,
        long shares,
        bool expected
    )
    {
        var (first, firstKept) = ProjectFilerShareStatement("$ in Millions", 125);
        var (second, secondKept) = ProjectFilerShareStatement(note, shares);

        firstKept.Should().BeTrue();
        secondKept.Should().BeTrue();
        second.Payload.Rows.Single().Values.Should().Equal(first.Payload.Rows.Single().Values);
        ReportedStatementProjection.IsCoveredBy(second, first).Should().Be(expected);
    }

    [Fact]
    public void Keep_MixedStartsCannotShareOneColumnAndDeduplicationUsesTheProvenStart()
    {
        const string html = """
            <table class="report">
              <tr><th class="tl">Statements of Income - USD ($)</th>
                <th class="th">3 Months Ended</th></tr>
              <tr><th class="th">Jun. 30, 2026</th></tr>
              <tr class="re"><td class="pl">
                <a onclick="Show.showAR( this, 'defref_us-gaap_Revenues', window );">Revenue</a>
              </td><td class="num">500</td></tr>
              <tr class="ro"><td class="pl">
                <a onclick="Show.showAR( this, 'defref_us-gaap_NetIncomeLoss', window );">Net income</a>
              </td><td class="num">125</td></tr>
            </table>
            """;
        ParsedXbrlFact Fact(string tag, int start, decimal value) =>
            new()
            {
                Taxonomy = "us-gaap",
                Tag = tag,
                PeriodStart = new DateOnly(2026, 4, start),
                PeriodEnd = new DateOnly(2026, 6, 30),
                Unit = "USD",
                Value = value,
                ConsolidatedCik = "1234",
            };
        var claim = new RegistrantClaim(FilingRegistrantRole.Filer, null, true);
        ReportedStatementProjection Projection(int revenueStart, int incomeStart) =>
            new(
                claim,
                "1234",
                [Fact("Revenues", revenueStart, 500m), Fact("NetIncomeLoss", incomeStart, 125m)]
            );

        Projection(1, 4).Keep(RFileStatementParser.Parse(html)).Should().BeFalse();
        var first = RFileStatementParser.Parse(html);
        var second = RFileStatementParser.Parse(html);
        Projection(1, 1).Keep(first).Should().BeTrue();
        Projection(4, 4).Keep(second).Should().BeTrue();
        second.PrimaryPeriodStart.Should().Be(new DateOnly(2026, 4, 4));
        ReportedStatementProjection.IsCoveredBy(second, first).Should().BeFalse();
    }

    private static (RFileStatement Statement, bool Kept) ProjectFilerShareStatement(
        string note,
        long shares
    )
    {
        var statement = RFileStatementParser.Parse(
            $$"""
            <table class="report">
              <tr><th class="tl">Statements of Income - USD ($) {{note}}</th>
                <th class="th">3 Months Ended</th></tr>
              <tr><th class="th">Jun. 30, 2026</th></tr>
              <tr class="re"><td class="pl">
                <a onclick="Show.showAR( this, 'defref_us-gaap_WeightedAverageNumberOfSharesOutstandingBasic', window );">
                  Weighted average shares
                </a>
              </td><td class="num">125</td></tr>
            </table>
            """
        );
        var fact = new ParsedXbrlFact
        {
            Taxonomy = "us-gaap",
            Tag = "WeightedAverageNumberOfSharesOutstandingBasic",
            PeriodStart = new DateOnly(2026, 4, 1),
            PeriodEnd = new DateOnly(2026, 6, 30),
            Unit = "shares",
            Value = shares,
            ConsolidatedCik = "0000001234",
        };
        var claim = new RegistrantClaim(FilingRegistrantRole.Filer, null, true);

        return (statement, new ReportedStatementProjection(claim, "1234", [fact]).Keep(statement));
    }
}
