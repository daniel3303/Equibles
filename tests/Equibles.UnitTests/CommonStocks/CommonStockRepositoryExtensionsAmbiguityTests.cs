using Equibles.CommonStocks.Repositories.Extensions;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.CommonStocks;

public class CommonStockRepositoryExtensionsAmbiguityTests
{
    [Theory]
    [InlineData("Listed security 'DUP' is ambiguous.", true)]
    [InlineData("Listed security 'DUP' is ambiguous. Name the listing by its ID: A; B.", true)]
    [InlineData("Listing 'XPAR:DUP' is ambiguous.", true)]
    [InlineData("Stock 'DUP' not found.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAmbiguousError_RecognizesTheReplyWithAndWithoutCandidates(
        string error,
        bool expected
    ) => CommonStockRepositoryExtensions.IsAmbiguousError(error).Should().Be(expected);

    [Theory]
    [InlineData(0, "Ambiguous.")]
    [InlineData(1, "Ambiguous. Pick one: C1.")]
    [InlineData(5, "Ambiguous. Pick one: C1; C2; C3; C4; C5.")]
    [InlineData(6, "Ambiguous. Pick one: C1; C2; C3; C4; C5, among others.")]
    public void NameCandidates_NamesFiveAndSaysWhenThereAreMore(int count, string expected) =>
        CommonStockRepositoryExtensions
            .NameCandidates(
                "Ambiguous.",
                "Pick one",
                [.. Enumerable.Range(1, count).Select(index => $"C{index}")]
            )
            .Should()
            .Be(expected);
}
