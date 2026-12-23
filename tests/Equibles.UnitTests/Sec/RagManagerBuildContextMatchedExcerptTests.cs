using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.UnitTests.Sec;

// Passages are shortened from public quarterly reports on EDGAR.
public class RagManagerBuildContextMatchedExcerptTests
{
    private const string EndNote =
        " […truncated — raise maxExcerptChars or use ReadDocumentLines for the full text]";

    private const string StartNote =
        " [start truncated — raise maxExcerptChars or use ReadDocumentLines for the full text]";

    private const string GrossProfit = """
        in 2019, a decrease of $402 million or (12.9)%. The decrease in net revenues was primarily attributable to the sale of two Industrial Services subsidiaries that accounted for $147 million in less revenue in the nine-month period ended September 30, 2020 compared to 2019.

        Gross profit

        The following table presents gross profit for APG for the nine months ended September 30, 2020 (Successor) and 2019 (Predecessor), respectively:

        | | 2020 | 2019 | Change |
        | --- | --- | --- | --- |
        | Gross profit | 558 | 604 | (46) |
        | Gross margin | 20.6% | 19.4% | |

        *All values are in dollars ($).*

        Our gross profit was $558 million, compared to $604 million for the same period in 2019. We recognized $51 million in cost of revenues from the amortization of backlog assets related to purchase accounting for the APi Acquisition. As a result of these factors, gross profit margin was 20.6% in 2020 versus 19.4% in 2019.

        Operating expenses

        The following table presents operating expenses and operating margin for APG, respectively:

        | | 2020 | 2019 | Change |
        | --- | --- | --- | --- |
        | Selling, general, and administrative expenses | 423 | 464 | (41) |
        | Amortization expense | 83 | 26 | 57 |
        | Impairment of goodwill, intangibles and long-lived assets | 197 | 12 | 185 |
        | Total operating expenses | 703 | 502 | 201 |

        *All values are in dollars ($).*
        """;

    private const string BelgianTerms = """
        (h)winding-up, administration or dissolution includes any vereffening/liquidation, ontbinding/dissolution, faillissement/faillite and sluiting van een onderneming/ fermeture d'une entreprise;

        (i)an attachment, sequestration, execution or analogous process includes any uitvoerend beslag/saisie exécutoire, sekwester/séquestre and bewarend beslag/saisie conservatoire;

        (j)an amalgamation, demerger, merger or consolidation includes a splitsing/scission and fusie/fusion and an assimilated transaction;
        """;

    [Fact]
    public async Task BuildContext_MatchInTheMiddle_StartsAtASentenceAndMarksBothCuts()
    {
        var excerpt = await Excerpt(GrossProfit, "amortization of backlog assets", 200);

        excerpt
            .Should()
            .Be(
                "[…] We recognized $51 million in cost of revenues from the amortization of backlog assets related to purchase accounting for the APi Acquisition. As a result of these factors, gross profit margin was"
                    + EndNote
            );
    }

    [Fact]
    public async Task BuildContext_MatchInTableRows_StartsAtTheTableHeader()
    {
        var excerpt = await Excerpt(GrossProfit, "impairment of goodwill intangibles", 270);

        excerpt
            .Should()
            .StartWith("[…] | | 2020 | 2019 | Change |")
            .And.Contain("| Impairment of goodwill, intangibles and long-lived assets | 197 |");
    }

    [Fact]
    public async Task BuildContext_ExcerptReachesThePassageEnd_SaysOnlyTheStartIsCut()
    {
        var excerpt = await Excerpt(GrossProfit, "total operating expenses dollars", 160);

        excerpt
            .Should()
            .StartWith("[…] ")
            .And.EndWith("*All values are in dollars ($).*" + StartNote);
    }

    [Fact]
    public async Task BuildContext_MatchInTheFirstLine_CutsAsWithoutAQuery()
    {
        var withQuery = await Render(GrossProfit, "decrease in net revenues", 200);

        withQuery.Should().Be(await Render(GrossProfit, null, 200)).And.Contain(EndNote);
    }

    [Fact]
    public async Task BuildContext_NoQueryWordInThePassage_CutsAsWithoutAQuery()
    {
        var withQuery = await Render(GrossProfit, "cybersecurity incident", 200);

        withQuery.Should().Be(await Render(GrossProfit, null, 200));
    }

    [Fact]
    public async Task BuildContext_AccentedWords_AreMatchedWhole()
    {
        var excerpt = await Excerpt(BelgianTerms, "SAISIE EXÉCUTOIRE séquestre", 190);

        excerpt
            .Should()
            .Be(
                "[…] (i)an attachment, sequestration, execution or analogous process includes any uitvoerend beslag/saisie exécutoire, sekwester/séquestre and bewarend beslag/saisie conservatoire;"
                    + EndNote
            );
    }

    [Fact]
    public async Task BuildContext_WordsStandTogetherFurtherDown_PrefersThemToTheSameWordsApart()
    {
        var excerpt = await Excerpt(
            "The margin on services fell while gross bookings rose. "
                + string.Concat(Enumerable.Repeat("Backlog grew in every region. ", 10))
                + "The gross margin on services was flat.",
            "gross margin",
            80
        );

        excerpt.Should().Contain("The gross margin on services was flat.");
    }

    [Fact]
    public async Task BuildContext_FullExcerpt_IsTheSameWithAndWithoutAQuery()
    {
        var withQuery = await Render(GrossProfit, "impairment of goodwill", 0);

        withQuery.Should().Be(await Render(GrossProfit, null, 0)).And.Contain(GrossProfit.Trim());
    }

    [Fact]
    public async Task BuildContext_ExcerptBeginsFurtherDown_HeaderNamesTheLineItBeginsOn()
    {
        var output = await Render(BelgianTerms, "saisie exécutoire", 190);

        output.Should().Contain("(line ~102):**");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(40)]
    [InlineData(333)]
    public async Task BuildContext_AnyBudget_NeverShowsMoreThanItAllows(int maxExcerptChars)
    {
        foreach (
            var query in new[] { "goodwill", "net revenues 2019", "gross margin change", "of" }
        )
        {
            var excerpt = await Excerpt(GrossProfit, query, maxExcerptChars);

            excerpt
                .Replace("[…] ", "")
                .Replace(EndNote, "")
                .Replace(StartNote, "")
                .Length.Should()
                .BeLessThanOrEqualTo(maxExcerptChars);
        }
    }

    private static async Task<string> Excerpt(string passage, string query, int maxExcerptChars)
    {
        var output = (await Render(passage, query, maxExcerptChars)).ReplaceLineEndings("\n");
        var start = output.IndexOf(":**\n", StringComparison.Ordinal) + 4;
        return output[start..output.LastIndexOf("\n\n---", StringComparison.Ordinal)];
    }

    private static Task<string> Render(string passage, string query, int maxExcerptChars)
    {
        var chunk = new Chunk
        {
            StartLineNumber = 100,
            Content = passage,
            Document = new Document
            {
                Issuer = new EquityIssuer { Name = "Example Corp" },
                DocumentType = DocumentType.TenQ,
                ReportingDate = new DateOnly(2020, 11, 12),
            },
        };
        return new RagManager(null, null, null).BuildContext(
            [chunk],
            maxExcerptChars: maxExcerptChars,
            query: query
        );
    }
}
