using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

public class PrintedPerShareObservationTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Eps = EsefPerShareReport.BasicEps;

    [Fact]
    public void Observe_ThousandthsWithMatchingPrecision_ProtectsTheFiledScale()
    {
        var reading = Read(Excerpt("gvs-2021"), "81560013EACB40B52D17");

        reading.Figures.Should().Be(4);
        reading.Scales[ScaleEvidence.PrecisionConsistent].Should().Be(4);
        var basic = reading.Examples.Single(row => row.Tag == Eps && row.PeriodEnd.Year == 2020);
        basic.Printed.Should().Be("0,00057");
        basic.FiledScale.Should().Be(3);
        basic.Decimals.Should().Be(2);
        basic.Value.Should().Be(0.57m);
    }

    [Theory]
    [InlineData("en", 818, FormatEvidence.GroupAfterZero)]
    [InlineData("fi", 0.818, FormatEvidence.AsDeclared)]
    public void Observe_DifferentFormats_PreservesTheParsersActualValue(
        string language,
        double parsed,
        FormatEvidence format
    )
    {
        var reading = Read(Excerpt($"revenio-2022-{language}"), "743700I27E0FWSXLKK04");

        reading.Figures.Should().Be(4);
        var basic = reading.Examples.First();
        basic.Printed.Should().Be("0,818");
        basic.Value.Should().Be((decimal)parsed);
        basic.FormatEvidence.Should().Be(format);
        basic.ScaleEvidence.Should().Be(ScaleEvidence.Inconclusive);
    }

    [Fact]
    public void Observe_OutsideParenthesesAndNegativeAttribute_AreOneNegative()
    {
        var reading = Read(Excerpt("greenx-2026-pl"), "213800EHCGNYSCN9T108");

        reading.Figures.Should().Be(4);
        var basic = reading.Examples.First();
        basic.Sign.Should().Be("-");
        basic.Printed.Should().Be("4,10");
        basic.Before.Should().Be("(");
        basic.After.Should().Be(")");
        basic.Value.Should().Be(-4.10m);
        basic.SignEvidence.Should().Be(SignEvidence.Agrees);
        basic.MinorUnit.Should().Contain("centach");
        basic.ScaleEvidence.Should().Be(ScaleEvidence.Disagrees);
    }

    [Fact]
    public void Observe_PenceSuffix_SeparatesTheFiledAmountFromAScaledControl()
    {
        var html = Excerpt("dunelm-2022");
        const string Issuer = "213800WCOWEI3T5DUV19";
        var filed = Read(html, Issuer).Examples.First();
        filed.Printed.Should().Be("84.5");
        filed.FiledScale.Should().BeNull();
        filed.MinorUnit.Should().Be("p");
        filed.ScaleEvidence.Should().Be(ScaleEvidence.Disagrees);

        // Only the control has a negative scale.
        var control = html.Replace("decimals=\"2\"", "decimals=\"2\" scale=\"-2\"");
        var scaled = Read(control, Issuer).Examples.First();
        scaled.Value.Should().Be(0.845m);
        scaled.ScaleEvidence.Should().Be(ScaleEvidence.Agrees);
    }

    // The digits, precision and scale are filed. The placements of the surrounding text are synthetic.
    [Theory]
    [InlineData("-", "", SignEvidence.Disagrees)]
    [InlineData("−", "", SignEvidence.Disagrees)]
    [InlineData("(", ")", SignEvidence.Disagrees)]
    [InlineData("<span>-</span>", "", SignEvidence.Ambiguous)]
    [InlineData("1 -", "", SignEvidence.Ambiguous)]
    [InlineData("–", "", SignEvidence.Ambiguous)]
    [InlineData("(", "", SignEvidence.Ambiguous)]
    [InlineData("", "", SignEvidence.Unmarked)]
    public void Observe_UnsignedFraction_KeepsSignApartFromScale(
        string before,
        string after,
        SignEvidence sign
    )
    {
        var row = Read(Surround(Figure("0,0048", 2), before, after)).Examples.Single();

        row.SignEvidence.Should().Be(sign);
        row.Sign.Should().BeNull();
        row.FiledScale.Should().Be(2);
        row.Decimals.Should().Be(2);
        row.Value.Should().Be(0.48m);
        row.ScaleEvidence.Should().Be(ScaleEvidence.Candidate);
    }

    [Fact]
    public void Observe_BothUnits_RemainsAmbiguousWithoutChangingExtraction()
    {
        var html = Surround(Figure("1,23"), "", "cents")
            .Replace("<p><ix:nonFraction", "<p>Earnings per share (€)</p><p><ix:nonFraction");
        var row = Read(html).Examples.Single();

        row.MainUnit.Should().Contain("€");
        row.MinorUnit.Should().Be("cents");
        row.UnitEvidence.Should().Be(UnitEvidence.Conflicting);
        row.ScaleEvidence.Should().Be(ScaleEvidence.Inconclusive);
        var fact = EsefInlineXbrlParser.Parse(html).Single();
        fact.PrintedUnit.Should().Be(PrintedPerShareUnit.Main);
        fact.Value.Should().Be(1.23m);
    }

    [Theory]
    [InlineData("2", "")]
    [InlineData("", "5")]
    [InlineData("1,", "")]
    public void Observe_DigitsOutsideTheTag_AreInconclusive(string before, string after)
    {
        var reading = Read(Surround(Figure("1,23", 3), before, after));
        var row = reading.Examples.Single();

        row.FormatEvidence.Should().Be(FormatEvidence.SplitDigits);
        row.ScaleEvidence.Should().Be(ScaleEvidence.Inconclusive);
        row.SignEvidence.Should().Be(SignEvidence.Ambiguous);
    }

    [Fact]
    public void Observe_NilDashInAdjacentCell_IsNotASign()
    {
        var html = Figure("1,23")
            .Replace(
                "<p><ix:nonFraction",
                "<table><tr><td><ix:nonFraction nil=\"true\" name=\"ifrs-full:BasicEarningsLossPerShare\" "
                    + "contextRef=\"y2025\" unitRef=\"eps\">-</ix:nonFraction></td><td><ix:nonFraction"
            )
            .Replace("</ix:nonFraction></p>", "</ix:nonFraction></td></tr></table>");

        Read(html).Examples.Single().SignEvidence.Should().Be(SignEvidence.Unmarked);
    }

    [Fact]
    public void Observe_OnlyVisibleConsolidatedFactsOfTheIssuer_WithKnownPlainCurrencyEarnings()
    {
        var html = new EsefPerShareReport()
            .Money(Eps, 2025, "1,23")
            .Money(EsefPerShareReport.Dividend, 2025, "12")
            .PerShare(EsefPerShareReport.Dividend, 2024, "0,10")
            .Build(Lei);
        Read(html).Figures.Should().Be(2);
        Read(html, "81560013EACB40B52D17").Figures.Should().Be(0);
        Read(html.Replace("<p>", "<p hidden=\"hidden\">")).Figures.Should().Be(0);
        Read(html.Replace("xbrl.ifrs.org", "example.org")).Figures.Should().Be(0);
        Read(html.Replace("</xbrli:entity>", "<xbrli:segment/></xbrli:entity>"))
            .Figures.Should()
            .Be(0);
    }

    [Fact]
    public void Observe_RepeatedFigures_KeepsLateDiscrepanciesWithinTheBound()
    {
        var report = new EsefPerShareReport();
        for (var index = 0; index < 40; index++)
            report.PerShare(Eps, 2025, "1,23", scale: 3);
        report.PerShare(Eps, 2025, "0,34");
        var html = report.Build(Lei);
        var indexOfLast = html.LastIndexOf("<ix:nonFraction", StringComparison.Ordinal);
        var reading = Read(html.Insert(indexOfLast, "-"));

        reading.Figures.Should().Be(41);
        reading.Truncated.Should().BeTrue();
        reading.Examples.Should().HaveCount(8);
        reading.Examples.Last().Occurrence.Should().Be(41);
        reading.Signs[SignEvidence.Disagrees].Should().Be(1);
        reading.Scales[ScaleEvidence.Candidate].Should().Be(40);
    }

    [Theory]
    [InlineData("€", 0, ScaleEvidence.Agrees)]
    [InlineData("€", 3, ScaleEvidence.Disagrees)]
    [InlineData("£", 3, ScaleEvidence.Inconclusive)]
    [InlineData("p", 0, ScaleEvidence.Inconclusive)]
    [InlineData("", 0, ScaleEvidence.Inconclusive)]
    public void Observe_OnlyAMatchingUnitCanSettleTheScale(
        string suffix,
        int scale,
        ScaleEvidence expected
    )
    {
        var html = Surround(Figure("1,23", scale), "", suffix);

        Read(html).Examples.Single().ScaleEvidence.Should().Be(expected);
    }

    [Fact]
    public void Observe_HiddenSuffixAndRepeatedUnitId_CannotProveTheUnit()
    {
        var html = Surround(Figure("1,23"), "", "<span hidden='hidden'>€</span>");
        Read(html).Examples.Single().UnitEvidence.Should().Be(UnitEvidence.None);

        var duplicate = html.Replace("id=\"eur\"", "id=\"eps\"");
        Read(duplicate).Figures.Should().Be(0);
    }

    [Fact]
    public void Observe_LongDividendConcept_RetainsTheWholeCatalogKey()
    {
        const string Dividend =
            "DividendsProposedOrDeclaredBeforeFinancialStatementsAuthorisedForIssue"
            + "ButNotRecognisedAsDistributionToOwnersPerShare";
        var html = new EsefPerShareReport().PerShare(Dividend, 2025, "0,67").Build(Lei);

        Read(html).Examples.Single().Tag.Should().Be(Dividend);
    }

    [Fact]
    public void Observe_OverlongEvidence_IsBoundedWithoutSplittingSurrogatePairs()
    {
        var label = new string('a', 95) + "𝟙" + new string('b', 500);
        var reading = Read(Surround(Figure("1,23"), label, label));

        reading.Examples.Single().Before.Should().Be(new string('a', 95));
        reading.Examples.Single().After.Should().Be(new string('a', 95));
    }

    private static string Figure(string digits, int? scale = null) =>
        new EsefPerShareReport().PerShare(Eps, 2025, digits, scale).Build(Lei);

    private static string Surround(string html, string before, string after) =>
        html.Replace("<ix:nonFraction", before + "<ix:nonFraction")
            .Replace("</ix:nonFraction>", "</ix:nonFraction>" + after);

    private static string Excerpt(string name) =>
        File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                name + "-per-share-excerpt.xhtml"
            )
        );

    private static PrintedPerShareReading Read(string html, string lei = Lei) =>
        EsefInlineXbrlParser.ObservePerShare(html, lei, CancellationToken.None);
}
