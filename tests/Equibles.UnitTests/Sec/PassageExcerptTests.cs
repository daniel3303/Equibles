using Equibles.Sec.BusinessLogic.Search;

namespace Equibles.UnitTests.Sec;

public class PassageExcerptTests
{
    [Fact]
    public void Around_MatchInTheMiddle_ReturnsItsTextLinesAboveAndBothCuts()
    {
        const string passage = """

            Net sales rose in every region during the quarter.

            Gross margin fell on higher freight costs.

            Capital spending was in line with the plan for the year.
            """;

        var excerpt = PassageExcerpt.Around(passage, "freight costs", 50);

        excerpt
            .Should()
            .Be(
                new PassageExcerpt(
                    "Gross margin fell on higher freight costs.",
                    LinesAbove: 3,
                    CutAbove: true,
                    CutBelow: true
                )
                {
                    TextAbove = "Net sales rose in every region during the quarter.\n\n",
                }
            );
    }
}
