using Equibles.Sec.BusinessLogic.Search;

namespace Equibles.UnitTests.Sec;

public class PassageWordCountsTests
{
    [Fact]
    public void Shipped_RarerWord_WeighsMore()
    {
        var counts = PassageWordCounts.Shipped.Value;

        Assert.True(counts.Lists("franchisee"));
        Assert.False(counts.Lists("supercalifragilistic"));
        Assert.True(counts.WeightOf("the") < counts.WeightOf("revenue"));
        Assert.True(counts.WeightOf("revenue") < counts.WeightOf("franchisee"));
        Assert.True(counts.WeightOf("franchisee") <= counts.WeightOf("supercalifragilistic"));
    }

    // Words weighed by a damaged list would only rank passages worse, and no search would say so.
    [Theory]
    [InlineData("// Counted\npassages 1000\nunlisted 10\n800 a the\n", "\"words\"")]
    [InlineData("// Counted\npassages 1000\nwords 5\nunlisted 10\n800 a  the\n", "\"\"")]
    [InlineData("// Counted\npassages 1000\nwords 5\nunlisted 10\n800 a the\n7 the\n", "\"the\"")]
    public void Read_DamagedList_IsRefused(string list, string named)
    {
        var refusal = Assert.Throws<InvalidDataException>(() =>
            PassageWordCounts.Read(new StringReader(list))
        );

        Assert.Contains(named, refusal.Message);
    }
}
