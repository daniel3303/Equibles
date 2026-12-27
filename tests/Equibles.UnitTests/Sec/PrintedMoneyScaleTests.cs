using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Whether a European report's pages print the scale its money tags carry. A wrong "contradicted" would one day hide a
/// right report, so whatever is not nearly unanimous has to read as silent.
/// </summary>
public class PrintedMoneyScaleTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const int Rows = 7;

    // A nine-month report in millions whose tags all say thousands: 4,529 read as 4.5 million.
    [Fact]
    public void Judge_MillionsTaggedAsThousands_IsContradicted()
    {
        var reading = Read(
            "DKK",
            report => report.Table("DKK million", 3).Table("Balance sheet|DKK|million|Note", 3)
        );

        reading.Verdict.Should().Be(PrintedMoneyScaleVerdict.Contradicted);
        reading.Factor.Should().Be(3);
        reading.Contradicting.Should().Be(reading.Figures);
        reading.ContradictingStatements.Should().Be(2);
        reading.Examples.Should().HaveCount(2);
        reading.Examples[0].Text.Should().Be("4.529");
        reading.Examples[0].Unit.Text.Should().Be("DKK million");
        reading.Examples[0].Fact.Value.Should().Be(4_529_000m);
    }

    [Theory]
    [InlineData("DKK million", 6, PrintedMoneyScaleVerdict.Agrees, 0)]
    [InlineData("DKK million", null, PrintedMoneyScaleVerdict.Contradicted, 6)]
    [InlineData("Amounts in DKK", 3, PrintedMoneyScaleVerdict.Contradicted, -3)]
    [InlineData("Amounts in DKK", null, PrintedMoneyScaleVerdict.Agrees, 0)]
    // A hundred is no factor a unit statement and a scale differ by.
    [InlineData("DKK million", 4, PrintedMoneyScaleVerdict.Mixed, 0)]
    [InlineData("DKK billion", null, PrintedMoneyScaleVerdict.Contradicted, 9)]
    [InlineData("DKK billion", 9, PrintedMoneyScaleVerdict.Agrees, 0)]
    [InlineData("Amounts in DKK", 6, PrintedMoneyScaleVerdict.Contradicted, -6)]
    [InlineData("Amounts in DKK", 9, PrintedMoneyScaleVerdict.Contradicted, -9)]
    public void Judge_HeadingAgainstScale_NamesTheFactor(
        string heading,
        int? scale,
        PrintedMoneyScaleVerdict expected,
        int factor
    )
    {
        var reading = Read("DKK", report => report.Table(heading, scale).Table(heading, scale));

        reading.Verdict.Should().Be(expected);
        reading.Factor.Should().Be(factor);
    }

    // Totals filed as the related parties' share: every tag still carries the scale the page prints.
    [Fact]
    public void Judge_FiguresUnderTheWrongMember_IsNotItsFault()
    {
        var html = Build(
                "EUR",
                report => report.Table("(In migliaia di Euro)", 3).Table("(In migliaia di Euro)", 3)
            )
            .Replace(
                "</xbrli:identifier></xbrli:entity>",
                "</xbrli:identifier><xbrli:segment><xbrldi:explicitMember "
                    + "dimension=\"ifrs-full:CategoriesOfRelatedPartiesAxis\">ifrs-full:EntitiesWithJointControlMember"
                    + "</xbrldi:explicitMember></xbrli:segment></xbrli:entity>"
            )
            .Replace("xmlns:iso4217", "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" xmlns:iso4217");

        var reading = Judge(html);

        reading.Verdict.Should().Be(PrintedMoneyScaleVerdict.Agrees);
        reading.Agreeing.Should().Be(reading.Figures);
    }

    // Per-share figures filed with the statement's scale belong to another check.
    [Fact]
    public void Judge_PerShareFiguresAtAWrongScale_AreNoneOfItsFigures()
    {
        var reading = Read(
            "EUR",
            report =>
                report
                    .Table("(In migliaia di Euro)", 3)
                    .Text("Utile base per azione (Euro)")
                    .PerShare(EsefPerShareReport.BasicEps, 2025, "1,98650", scale: 3)
                    .Table("(In migliaia di Euro)", 3)
        );

        reading.Verdict.Should().Be(PrintedMoneyScaleVerdict.Agrees);
        reading.Figures.Should().Be(4 * Rows);
    }

    [Theory]
    // No unit anywhere.
    [InlineData("Income statement", "Balance sheet", PrintedMoneyScaleReason.FewBound)]
    // Two units over one table.
    [InlineData("DKK million|DKK’000", "DKK million|DKK’000", PrintedMoneyScaleReason.FewBound)]
    // "in DKK" and "thousands" with a word between them may be halves of one heading or units of two columns.
    [InlineData("in DKK|Note|thousands", "in DKK|Note|thousands", PrintedMoneyScaleReason.FewBound)]
    // The unit of another currency's columns.
    [InlineData("EUR million", "EUR million", PrintedMoneyScaleReason.FewBound)]
    // One heading alone can be a misprint, whether it governs half the report or all of it.
    [InlineData("DKK million", "DKK’000", null)]
    [InlineData("DKK million", "", PrintedMoneyScaleReason.OneStatement)]
    public void Judge_UncertainUnit_IsSilent(
        string first,
        string second,
        PrintedMoneyScaleReason? expected
    )
    {
        var reading = Read("DKK", report => report.Table(first, 3).Table(second, 3));

        reading
            .Verdict.Should()
            .Be(
                expected == null ? PrintedMoneyScaleVerdict.Mixed : PrintedMoneyScaleVerdict.Silent
            );
        reading.Reason.Should().Be(expected);
        reading.Factor.Should().Be(0);
        reading.Examples.Should().BeEmpty();
    }

    [Fact]
    public void Judge_OneMisprintedHeadingInALongReport_StillAgrees()
    {
        var reading = Read(
            "DKK",
            report =>
            {
                for (var table = 0; table < 24; table++)
                    report.Table("DKK’000", 3);
                return report.Table("DKK million", 3);
            }
        );

        reading.Verdict.Should().Be(PrintedMoneyScaleVerdict.Agrees);
        reading.Contradicting.Should().Be(2 * Rows);
    }

    [Fact]
    public void Judge_FewFigures_IsSilent()
    {
        var reading = Read(
            "DKK",
            report =>
                report
                    .Text("DKK million")
                    .Money(EsefPerShareReport.OwnersProfit, 2026, "3.469", 3)
                    .Text("DKK million")
                    .Money(EsefPerShareReport.OwnersProfit, 2025, "5.100", 3)
        );

        reading.Reason.Should().Be(PrintedMoneyScaleReason.FewFigures);
        reading.Contradicting.Should().Be(2);
    }

    // The parent's statements in whole units follow the group's in thousands; each is read under its own heading.
    [Fact]
    public void Judge_ParentInWholeUnitsBesideAGroupInThousands_ReadsEachTableByItsOwnUnit()
    {
        var reading = Read(
            "EUR",
            report =>
                report
                    .Table("Bilancio consolidato|(In migliaia di Euro)", 3)
                    .Table("Bilancio d’esercizio|VALORI IN EURO|31-DIC-25", null)
        );

        reading.Verdict.Should().Be(PrintedMoneyScaleVerdict.Agrees);
        reading.Agreeing.Should().Be(4 * Rows);
    }

    [Theory]
    [InlineData("GBP", 3, "£’000|£’000")]
    [InlineData("GBP", 6, "2025|£m|2024|£m")]
    [InlineData("GBP", 0, "Note|£|£")]
    [InlineData("USD", 3, "(in thousands of U.S. dollars, except per share data)")]
    [InlineData("EUR", 6, "(Amounts|in|million|euros)|Notes|2025")]
    [InlineData("EUR", 3, "EUR in thou|sands")]
    [InlineData("DKK", 3, "in DKK|thousands")]
    [InlineData("EUR", 3, "31.12.2025|TEUR|31.12.2024|TEUR")]
    [InlineData("EUR", 3, "Angaben in Tausend Euro")]
    [InlineData("EUR", 6, "2025 Mio. €|2024 Mio. €")]
    [InlineData("EUR", 9, "in Mrd. EUR")]
    [InlineData("EUR", 3, "(en milliers d’euros)")]
    [InlineData("EUR", 6, "En mill|ions d'euros")]
    [InlineData("EUR", 6, "(en M€)")]
    [InlineData("EUR", 3, "SITUAZIONE P|A|TRIMONIALE|(In migliaia di Eur|o)|NOTE")]
    [InlineData("EUR", 6, "(importi in milioni di euro)")]
    [InlineData("EUR", 3, "VALORI IN EURO ‘000")]
    [InlineData("EUR", 0, "CONTO ECONOMICO IN EURO|31|-DIC-25")]
    [InlineData("EUR", 3, "(Miles de euros)")]
    [InlineData("EUR", 6, "Expresado en millones| de euros")]
    [InlineData("EUR", 9, "(en miles de millones de euros)")]
    [InlineData("EUR", 3, "(milhares de euros)")]
    [InlineData("EUR", 3, "(x € 1.000)")]
    [InlineData("EUR", 3, "in dui|zenden euro’s")]
    [InlineData("EUR", 6, "Bedragen in miljoenen euro")]
    [InlineData("DKK", 6, "DKK mio|.")]
    [InlineData("DKK", 6, "Resultatopgørelse|m|DKK|Note")]
    [InlineData("DKK", 3, "t.kr.")]
    [InlineData("DKK", 3, "Beløb i DKK 1.000")]
    [InlineData("SEK", 6, "MSEK")]
    [InlineData("SEK", 6, "Belopp i mil|joner kronor")]
    [InlineData("SEK", 3, "Tkr|2025|2024")]
    [InlineData("NOK", 6, "Beløp i mill. kroner")]
    [InlineData("EUR", 3, "1 000 euroa")]
    [InlineData("EUR", 6, "Milj. euroa")]
    [InlineData("PLN", 3, "w tys. zł")]
    [InlineData("PLN", 3, "(w tysi|ącach złotych)")]
    [InlineData("PLN", 6, "w mln PLN")]
    public void Judge_UnitStatement_IsReadInEachLanguage(string currency, int scale, string heading)
    {
        var right = Read(currency, report => report.Table(heading, scale).Table(heading, scale));
        var wrong = Read(
            currency,
            report => report.Table(heading, scale + 3).Table(heading, scale + 3)
        );

        right.Verdict.Should().Be(PrintedMoneyScaleVerdict.Agrees);
        wrong.Verdict.Should().Be(PrintedMoneyScaleVerdict.Contradicted);
        wrong.Factor.Should().Be(-3);
    }

    // The table states thousands; what stands between its heading and a figure is no second unit.
    [Theory]
    [InlineData("Revenue amounted to EUR 8 million")]
    [InlineData("oltre 4,3 milioni di euro")]
    [InlineData("Net sales in Europa")]
    [InlineData("Premio di risultato")]
    [InlineData("Loans in EUR and USD")]
    [InlineData("Profit for the year was €")]
    [InlineData("Diluted earnings per share (EUR)")]
    [InlineData("Risultato per azione in euro")]
    [InlineData("Average shares (in thousands of shares)")]
    public void Judge_WordsThatStateNoUnit_LeaveTheTablesOwn(string label)
    {
        var heading = $"(in thousands of euro)|{label}";

        var reading = Read("EUR", report => report.Table(heading, 3).Table(heading, 3));

        reading.Verdict.Should().Be(PrintedMoneyScaleVerdict.Agrees);
        reading.Agreeing.Should().Be(reading.Figures);
    }

    // A management table in millions stands before statements that print no unit of their own.
    [Fact]
    public void Judge_UnitOfAnUntaggedTableAbove_GovernsNothing()
    {
        const string Untagged =
            "(milioni di euro)|Proventi|1.234,5|1.198,2|Oneri|876,4|854,1|Risultato|358,1|344,1|Stato patrimoniale";

        var reading = Read("EUR", report => report.Table(Untagged, 3).Table(Untagged, 3));

        reading.Reason.Should().Be(PrintedMoneyScaleReason.FewBound);
        reading.Bound.Should().Be(0);
    }

    [Fact]
    public void Judge_LongTextAfterATable_EndsItsUnit()
    {
        var prose = string.Join(' ', Enumerable.Repeat("The accounting policies follow.", 40));

        var reading = Read("EUR", report => report.Table("EUR million", 6).Table(prose, 6));

        reading.Bound.Should().Be(2 * Rows);
        reading.Reason.Should().Be(PrintedMoneyScaleReason.FewBound);
    }

    // "8 million" beside a table in thousands is right as tagged and says nothing about the table.
    [Fact]
    public void Judge_FigureWithItsOwnScaleWord_IsNotReadByTheTable()
    {
        var reading = Read(
            "EUR",
            report =>
                report
                    .Table("EUR’000", 3)
                    .Text("Goodwill was")
                    .Money(EsefPerShareReport.OwnersProfit, 2024, "8", 6)
                    .Text("million euros.")
                    .Table("EUR’000", 3)
        );

        reading.Verdict.Should().Be(PrintedMoneyScaleVerdict.Agrees);
        reading.Agreeing.Should().Be(4 * Rows);
        reading.Bound.Should().Be(4 * Rows);
    }

    [Fact]
    public void Judge_HiddenText_StatesNoUnit()
    {
        var html = Build("EUR", report => report.Table("EUR million", 3).Table("EUR million", 3))
            .Replace("<p>EUR million</p>", "<p style=\"display: none\">EUR million</p>");

        Judge(html).Reason.Should().Be(PrintedMoneyScaleReason.FewBound);
    }

    // Balance sheet and income figures are counted apart: a report can be wrong in one of them only.
    [Fact]
    public void Judge_ContradictedFigures_AreCountedByDateAndByPeriod()
    {
        var html = Build("DKK", report => report.Table("DKK million", 3).Table("DKK million", 3))
            .Replace(
                "<xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-12-31</xbrli:endDate>",
                "<xbrli:instant>2025-12-31</xbrli:instant>"
            );

        var reading = Judge(html);

        reading.Contradicting.Should().Be(4 * Rows);
        reading.ContradictingInstants.Should().Be(2 * Rows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Judge_TiedFactors_CountsTheFirstOneInReadingOrder(bool instantsFirst)
    {
        var instants = new[] { Figure(1, -3, true), Figure(1, -3, true) };
        var periods = new[] { Figure(2, 6), Figure(3, 6) };
        var reading = PrintedMoneyScale.Judge(
            instantsFirst ? [.. instants, .. periods] : [.. periods, .. instants]
        );

        reading.Contradicting.Should().Be(2);
        reading.ContradictingInstants.Should().Be(instantsFirst ? 2 : 0);
        reading.ContradictingStatements.Should().Be(instantsFirst ? 1 : 2);
        reading.Factor.Should().Be(0);
        reading.Evidence.Totals.Factors[-3].Instants.Should().Be(2);
        reading.Evidence.Totals.Factors[6].Periods.Should().Be(2);
    }

    [Fact]
    public void Judge_SeveralScalesUnderOneUnit_RecordsEachSpanAndTheFirstDisagreement()
    {
        var reading = PrintedMoneyScale.Judge(
            [
                Figure(1, 0, true),
                Figure(1, 3),
                Figure(1, -6, true),
                Figure(1, 0),
                Figure(1, -6),
                Figure(1, 3, true),
                Figure(1, -6),
                Figure(1, 2),
            ]
        );

        reading.Contradicting.Should().Be(3);
        reading.ContradictingInstants.Should().Be(1);
        var occurrence = reading.Evidence.Occurrences.Should().ContainSingle().Which;
        occurrence.Example.FiledScale.Should().Be(3);
        occurrence.Totals.Bound.Should().Be(new PrintedMoneyTally(3, 5, 1, 8));
        occurrence.Totals.Agreeing.Should().Be(new PrintedMoneyTally(1, 1, 1, 4));
        occurrence.Totals.Factors.Count.Should().Be(2);
        occurrence.Totals.Factors[3].Should().Be(new PrintedMoneyTally(1, 1, 2, 6));
        occurrence.Totals.Factors[-6].Should().Be(new PrintedMoneyTally(1, 2, 3, 7));
    }

    [Fact]
    public void Judge_LateFactorsAndAgreement_SurviveTruncationInReadingOrder()
    {
        var figures = Enumerable.Range(1, 40).Select(index => Figure(index, 3)).ToList();
        figures.AddRange(
            [
                Figure(41, -9),
                Figure(42, -6),
                Figure(43, -3),
                Figure(44, 6),
                Figure(45, 9),
                Figure(46, 0),
            ]
        );

        var evidence = PrintedMoneyScale.Judge(figures).Evidence;

        evidence.OccurrenceCount.Should().Be(46);
        evidence.ConflictingOccurrenceCount.Should().Be(45);
        evidence.Totals.Factors.Keys.Should().BeEquivalentTo([-9, -6, -3, 3, 6, 9]);
        evidence.Totals.Factors[3].Periods.Should().Be(40);
        evidence.Totals.Agreeing.Periods.Should().Be(1);
        evidence.Truncated.Should().BeTrue();
        evidence
            .Occurrences.Select(unit => unit.Position)
            .Should()
            .Equal(1, 2, 3, 4, 5, 6, 41, 42, 43, 44, 45, 46);
    }

    [Fact]
    public void Judge_UnboundAndZeroFigures_DoNotContributeToTheEvidence()
    {
        var unbound = Figure(1, 3) with { Unit = null };
        var zero = Figure(2, 6) with { Fact = new ParsedXbrlFact { Value = 0 } };

        var reading = PrintedMoneyScale.Judge(
            [unbound, zero, Figure(3, 3), .. Enumerable.Repeat(unbound, 20)]
        );

        reading.Reason.Should().Be(PrintedMoneyScaleReason.FewBound);
        reading.Evidence.OccurrenceCount.Should().Be(1);
        reading.Evidence.Totals.Bound.Should().Be(new PrintedMoneyTally(0, 1, 2, 2));
        reading.Evidence.Totals.Factors[6].Periods.Should().Be(0);
        PrintedMoneyScale.Judge([unbound, zero, Figure(3, 2)]).Evidence.Should().BeNull();
    }

    [Fact]
    public void Judge_LongPrintedTextAndTag_BoundsEveryExampleWithoutSplittingACharacter()
    {
        var text = new string('x', 59) + "𝟙" + new string('y', 500);
        var figure = new PrintedMoneyFigure(
            new ParsedXbrlFact
            {
                Tag = text,
                Unit = text,
                FiledScale = 3,
                Value = 1,
            },
            text,
            new PrintedMoneyUnit(1, 6, text)
        );

        var occurrence = PrintedMoneyScale.Judge([figure]).Evidence.Occurrences.Single();

        var prefix = new string('x', 59);
        occurrence.PrintedUnit.Should().Be(prefix);
        occurrence.Example.PrintedUnit.Should().Be(prefix);
        occurrence.Example.Printed.Should().Be(prefix);
        occurrence.Example.Tag.Should().Be(prefix);
        occurrence.Example.Unit.Should().Be(prefix);
    }

    private static PrintedMoneyFigure Figure(int position, int factor, bool instant = false) =>
        new(
            new ParsedXbrlFact
            {
                Tag = "Revenue",
                Unit = "DKK",
                FiledScale = 6 - factor,
                Value = 1,
                IsInstant = instant,
            },
            "1",
            new PrintedMoneyUnit(position, 6, "DKK million")
        );

    [Fact]
    public void Judge_PastItsTime_StopsBeforeTheNextFigure()
    {
        var html = Build("DKK", report => report.Table("DKK million", 3));

        var act = () =>
            EsefInlineXbrlParser.JudgePrintedMoneyScale(html, new CancellationToken(true));

        act.Should().Throw<OperationCanceledException>();
    }

    // One pattern without a limit is enough to hold the worker on one report.
    [Fact]
    public void Patterns_AllHaveATimeLimit()
    {
        const BindingFlags Fields =
            BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var reader = typeof(PrintedMoneyUnitReader)
            .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single()
            .Invoke([new[] { "EUR" }]);

        var patterns = typeof(PrintedMoneyUnitReader)
            .GetFields(Fields)
            .Select(field => field.GetValue(reader))
            .SelectMany(value => value is Regex pattern ? [pattern] : value as Regex[] ?? [])
            .ToList();

        patterns.Should().HaveCountGreaterThan(6);
        patterns
            .Should()
            .OnlyContain(pattern => pattern.MatchTimeout == PrintedMoneyUnitReader.PatternTimeout);
    }

    private static PrintedMoneyScaleReading Read(
        string currency,
        Func<EsefPerShareReport, EsefPerShareReport> pages
    ) => Judge(Build(currency, pages));

    private static PrintedMoneyScaleReading Judge(string html) =>
        EsefInlineXbrlParser.JudgePrintedMoneyScale(html, CancellationToken.None);

    private static string Build(
        string currency,
        Func<EsefPerShareReport, EsefPerShareReport> pages
    ) => pages(new EsefPerShareReport()).Build(Lei, currency);
}

internal static class PrintedTables
{
    private static readonly string[] Lines =
    [
        "Revenue",
        "GrossProfit",
        "ProfitLossFromOperatingActivities",
        "FinanceIncome",
        "ProfitLossBeforeTax",
        "IncomeTaxExpenseContinuingOperations",
        "ProfitLoss",
    ];

    /// <summary>
    /// A statement of two years. The heading's cells are separated by a bar; print layouts cut one text over several.
    /// </summary>
    public static EsefPerShareReport Table(
        this EsefPerShareReport report,
        string heading,
        int? scale
    )
    {
        foreach (var cell in heading.Split('|', StringSplitOptions.RemoveEmptyEntries))
            report.Text(cell);
        foreach (var (line, index) in Lines.Select((line, index) => (line, index)))
        {
            report.Text($"Line {(char)('A' + index)}");
            report.Money(line, 2026, Printed(4529 - index), scale);
            report.Money(line, 2025, Printed(3469 - index), scale);
        }
        return report;
    }

    private static string Printed(int amount) =>
        amount.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', '.');
}
