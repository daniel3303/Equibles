using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data.Statements;
using FluentAssertions;

namespace Equibles.UnitTests.Sec;

public class EsefIncomePresentationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"Version":1,"Rows":[null]}""")]
    [InlineData("""{"Version":1,"Rows":[{}]}""")]
    [InlineData("""{"Version":2,"Rows":[{"ConceptId":"1ba34213-0075-46e7-9310-14c047de2b71"}]}""")]
    public void Read_UnknownOrMissingEvidence_LeavesTheTemplateAlone(string json) =>
        EsefIncomePresentation.Read(json).Should().BeNull();

    [Fact]
    public void Read_DuplicateConceptOrOversizedLabel_RejectsThePresentation()
    {
        var row = new EsefIncomePresentation.Row(Guid.NewGuid(), "Operating costs");
        var repeated = new EsefIncomePresentation(1, [row, row]);
        var oversized = new EsefIncomePresentation(1, [row with { Label = new string('a', 513) }]);
        EsefIncomePresentation.Read(JsonSerializer.Serialize(repeated)).Should().BeNull();
        EsefIncomePresentation.Read(JsonSerializer.Serialize(oversized)).Should().BeNull();
    }
}
