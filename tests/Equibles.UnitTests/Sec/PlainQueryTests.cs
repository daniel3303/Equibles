using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Repositories;

namespace Equibles.UnitTests.Sec;

// Which queries the in-memory search reads itself, and how. That the index reads the same words the
// same way is shown against a real one by OneDocumentSearchIndexParityTests.
public class PlainQueryTests
{
    [Theory]
    [InlineData("revenue growth", "revenue|growth")]
    [InlineData("  revenue   growth ", "revenue|growth")]
    [InlineData("10-K risk factors?", "10-K|risk|factors?")]
    [InlineData("R&D SG&A", "R&D|SG&A")]
    [InlineData("Revenue revenue Revenue", "Revenue|revenue")]
    [InlineData("Item 1A: Risk Factors", "Item|1A|Risk|Factors")]
    [InlineData("growth revenue:", "growth|revenue")]
    [InlineData("revenue - growth", "revenue|growth")]
    [InlineData("R & D", "R|D")]
    public void Read_PlainWords_ReturnsEachSpellingOnce(string query, string words)
    {
        var read = PlainQuery.Read(query);

        Assert.Equal(words, string.Join('|', read.Select(word => word.Text)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("&")]
    [InlineData("revenue ?")]
    [InlineData("\"net revenue\"")]
    [InlineData("(revenue)")]
    [InlineData("'revenue'")]
    [InlineData("revenue AND margin")]
    [InlineData("revenue NOT: margin")]
    [InlineData("revenue -margin")]
    [InlineData("revenue +margin")]
    [InlineData("revenue*")]
    [InlineData("revenue^2")]
    [InlineData("revenue~1")]
    [InlineData("revenue\tmargin")]
    [InlineData("segment:cloud")]
    [InlineData("Ticker: AAPL")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    public void Read_NoWordsOrSyntaxOfTheIndex_LeavesTheQueryToTheIndex(string query)
    {
        Assert.Null(PlainQuery.Read(query));
    }

    // The index's query is cut at this length, which can leave half a word as its last.
    [Fact]
    public void Read_QueryTheIndexWouldCut_LeavesItToTheIndex()
    {
        var longest = new string('a', ChunkRepository.MaxSearchTextLength);

        Assert.Single(PlainQuery.Read(longest));
        Assert.Null(PlainQuery.Read(longest + "a"));
    }
}
