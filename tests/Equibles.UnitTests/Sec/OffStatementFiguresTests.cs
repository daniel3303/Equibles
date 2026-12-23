using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The income statements of two 10-Ks as filed, with the consolidated figures the same filings tag
/// in their notes: Broadcom's year ended 2025-11-02 and Zoetis's ended 2025-12-31.
/// </summary>
public class OffStatementFiguresTests
{
    private const string Broadcom =
        "reported-income-statement-broadcom-10k-0001730168-25-000121.json";
    private const string Zoetis = "reported-income-statement-zoetis-10k-0001555280-26-000011.json";
    private const decimal Million = 1_000_000m;
    private const decimal ZoetisPretax = 3_360;

    private static readonly (DateOnly Start, DateOnly End) BroadcomYear = (
        new(2024, 11, 4),
        new(2025, 11, 2)
    );
    private static readonly (DateOnly Start, DateOnly End) ZoetisYear = (
        new(2025, 1, 1),
        new(2025, 12, 31)
    );

    private static readonly OffStatementFigures.Figure[] BroadcomFigures =
    [
        Usd("research-and-development", 10_977),
        Usd("selling-general-and-administrative", 4_211),
        Usd("amortization-of-intangibles", 8_062),
        Usd("interest-expense", 3_210),
        Usd("other-nonoperating-income", 455),
        Usd("operating-income", 25_484),
        Usd("pretax-income", 22_729),
    ];

    private static readonly OffStatementFigures.Figure[] ZoetisFigures =
    [
        Usd("research-and-development", 698),
        Usd("selling-general-and-administrative", 2_378),
        Usd("amortization-of-intangibles", 157),
        Usd("restructuring", 49),
        Usd("interest-expense", 222),
        Usd("pretax-income", ZoetisPretax),
    ];

    private static readonly IReadOnlyList<StatementLine> Template = FinancialStatementConcepts.For(
        FinancialStatementType.IncomeStatement
    );

    [Fact]
    public void Find_ATotalOverPartsTheStatementStates_IsOutsideIt()
    {
        Find(Statement(Broadcom), BroadcomYear, BroadcomFigures)
            .Should()
            .BeEquivalentTo("amortization-of-intangibles");
    }

    [Fact]
    public void Find_NoteFiguresBesideTheFilersOwnLines_AreOutsideAStatementWithNoOperatingIncome()
    {
        Find(Statement(Zoetis), ZoetisYear, ZoetisFigures)
            .Should()
            .BeEquivalentTo("amortization-of-intangibles", "restructuring");
    }

    [Theory]
    [InlineData("Amortizationofacquisitionrelatedintangibleassetsoperatingexpenses")]
    [InlineData("RestructuringChargesCostOfProductsSold")]
    [InlineData("OperatingIncomeLoss")]
    public void Find_AStatementReadInPart_KeepsEveryLine(string missingRow)
    {
        var partial = Statement(Broadcom);
        partial.Rows.RemoveAll(row => row.Concept == missingRow);

        Find(partial, BroadcomYear, BroadcomFigures).Should().BeEmpty();
    }

    // Envoy Medical, second quarter of 2023: the only statements stored for the period are the shell
    // company's before the merger, while the figures shown are the operating company's, so the shell's
    // statement adding up says nothing about them.
    [Theory]
    [InlineData(-4.48)]
    [InlineData(null)]
    public void Find_FiguresOfOtherAccountsThanTheStatement_ProvesNothing(double? shownIncome)
    {
        var figures = BroadcomFigures
            .Where(figure => figure.Alias is not ("operating-income" or "pretax-income"))
            .ToList();
        if (shownIncome is { } income)
        {
            figures.Add(Usd("operating-income", (decimal)income));
            figures.Add(Usd("pretax-income", (decimal)income));
        }

        Find(Statement(Broadcom), BroadcomYear, figures).Should().BeEmpty();
    }

    [Fact]
    public void Find_ALineTheStatementItselfStates_StaysInAStatementThatFoots()
    {
        // The same statement with the parts under the template's own concept.
        var statement = Statement(Zoetis);
        var amortization = Row(
            statement,
            "AmortizationOfIntangibleAssetsNotAssociatedWithSingleFunction"
        );
        (amortization.Taxonomy, amortization.Concept) = (
            "us-gaap",
            "AmortizationOfIntangibleAssets"
        );
        var restructuring = Row(
            statement,
            "RestructuringChargesAndAcquisitionAndDivestitureRelatedCosts"
        );
        (restructuring.Taxonomy, restructuring.Concept) = ("us-gaap", "RestructuringCharges");

        Find(
                statement,
                ZoetisYear,
                [
                    Usd("amortization-of-intangibles", 128),
                    Usd("restructuring", 51),
                    Usd("pretax-income", ZoetisPretax),
                ]
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void Find_AnAmountTheStatementStatesUnderTheFilersOwnConcept_Stays()
    {
        Find(
                Statement(Zoetis),
                ZoetisYear,
                [Usd("amortization-of-intangibles", 128), Usd("pretax-income", ZoetisPretax)]
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void Find_AnotherCurrency_ProvesNothing()
    {
        Find(
                Statement(Zoetis),
                ZoetisYear,
                [
                    new("amortization-of-intangibles", "EUR", 157 * Million),
                    Usd("pretax-income", ZoetisPretax),
                ]
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void ColumnFor_ReadsTheExactPeriod_AndAnUnstatedQuarterOnItsYearOnlyWhenAsked()
    {
        var statement = Statement(Broadcom);
        var quarterStart = new DateOnly(2025, 8, 4);

        OffStatementFigures
            .ColumnFor(statement, BroadcomYear.Start, BroadcomYear.End)
            .Should()
            .Be(0);
        OffStatementFigures
            .ColumnFor(statement, new DateOnly(2023, 10, 30), new DateOnly(2024, 11, 3))
            .Should()
            .Be(1);
        OffStatementFigures.ColumnFor(statement, quarterStart, BroadcomYear.End).Should().BeNull();
        OffStatementFigures
            .ColumnFor(statement, quarterStart, BroadcomYear.End, orLonger: true)
            .Should()
            .Be(0);
    }

    [Fact]
    public void MoveOut_ListsTheLineLastAndMarked_WithItsLabelAndEveryOtherLineInPlace()
    {
        var moved = OffStatementFigures.MoveOut(
            Template,
            new HashSet<string> { "amortization-of-intangibles" }
        );

        moved
            .SkipLast(1)
            .Should()
            .Equal(Template.Where(line => line.Alias != "amortization-of-intangibles"));
        moved[^1].IsOffStatement.Should().BeTrue();
        moved[^1].Label.Should().Be("Amortization of Intangibles");
    }

    private static HashSet<string> Find(
        ReportedStatementPayload statement,
        (DateOnly Start, DateOnly End) period,
        IReadOnlyCollection<OffStatementFigures.Figure> figures
    ) =>
        OffStatementFigures.Find(
            statement,
            OffStatementFigures.ColumnFor(statement, period.Start, period.End).Value,
            Template,
            figures
        );

    private static OffStatementFigures.Figure Usd(string alias, decimal millions) =>
        new(alias, "USD", millions * Million);

    private static ReportedStatementRow Row(ReportedStatementPayload statement, string concept) =>
        statement.Rows.Single(row => row.Concept == concept);

    private static ReportedStatementPayload Statement(string fixture) =>
        JsonSerializer.Deserialize<ReportedStatementPayload>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", fixture))
        );
}
