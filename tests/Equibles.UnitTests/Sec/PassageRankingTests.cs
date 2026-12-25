using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.UnitTests.Sec;

// The rules behind the order. That matches and order are the index's is shown against a real one by
// OneDocumentSearchIndexParityTests.
public class PassageRankingTests
{
    private static readonly PassageWordCounts Counts = PassageWordCounts.Read(
        new StringReader("// Counted\npassages 1000\nwords 5\nunlisted 10\n800 a the\n")
    );

    [Fact]
    public void Rank_WordsTypedAsOne_StandInARow()
    {
        var ranked = Rank("10-K", "the 10-K report", "10 pages and a K", "K 10");

        Assert.Equal("the 10-K report", Assert.Single(ranked).Passage.Content);
    }

    [Fact]
    public void Rank_RarerWord_LeadsAndOnlyThePassageWithBothHoldsAll()
    {
        var ranked = Rank("the steakhouse", "the menu", "a steakhouse", "cash", "the steakhouse");

        Assert.Equal(
            [("the steakhouse", true), ("a steakhouse", false), ("the menu", false)],
            ranked.Select(passage => (passage.Passage.Content, passage.HoldsAll))
        );
    }

    // The index finds a word that is the document's ticker or kind in each of its passages.
    [Theory]
    [InlineData("blmn outlook")]
    [InlineData("TenK outlook")]
    public void Rank_WordNamingTheDocument_IsHeldByEveryPassage(string query)
    {
        var ranked = Rank(query, "cash", "the outlook");

        Assert.Equal(
            [("the outlook", true), ("cash", false)],
            ranked.Select(passage => (passage.Passage.Content, passage.HoldsAll))
        );
    }

    [Fact]
    public void Rank_EqualScores_KeepReadingOrder()
    {
        var ranked = PassageRanking.Rank(
            [Passage(2, "cash"), Passage(0, "cash"), Passage(1, "cash")],
            PlainQuery.Read("cash"),
            Counts
        );

        Assert.Equal([0, 1, 2], ranked.Select(passage => passage.Passage.Index));
    }

    private static List<RankedPassage> Rank(string query, params string[] passages) =>
        PassageRanking.Rank(
            passages.Select((text, index) => Passage(index, text)).ToList(),
            PlainQuery.Read(query),
            Counts
        );

    private static Chunk Passage(int index, string text) =>
        new()
        {
            Index = index,
            Content = text,
            Ticker = "BLMN",
            DocumentType = DocumentType.TenK,
        };
}
