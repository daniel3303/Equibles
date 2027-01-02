using System.Text.Json;
using Equibles.Prices.Repositories.Technicals;

namespace Equibles.UnitTests.Web;

// Each indicator against values an established library computed over a seeded synthetic series, never against our
// own output. The fixture states where a case maps the library onto our convention and from which bar it compares.
public class TechnicalIndicatorReferenceTests
{
    private static readonly Lazy<List<Case>> Cases = new(Load);

    public static TheoryData<string> Indicators =>
        new(Cases.Value.Select(reference => reference.Indicator));

    [Theory]
    [MemberData(nameof(Indicators))]
    public void Compute_MatchesTheReferenceLibrary(string indicator)
    {
        var reference = Cases.Value.Single(entry => entry.Indicator == indicator);
        var (requests, error) = TechnicalIndicatorParser.Parse(indicator);
        error.Should().BeNull();
        var request = requests.Single();

        var values = request.Definition.Compute(reference.Bars, request.Arguments);

        values.Should().HaveCount(request.Definition.Outputs.Count);
        for (var line = 0; line < values.Count; line++)
        {
            var output = request.Definition.Outputs[line];
            var expected = reference.Outputs[output.Key];
            var first = expected.FindIndex(value => value != null);
            for (var i = reference.From; i < expected.Count; i++)
            {
                var actual = values[line][i];
                if (i < first)
                {
                    actual.Should().BeNull($"{indicator} {output.Key} has no value yet on bar {i}");
                    continue;
                }
                if (expected[i] is not { } want)
                    continue;
                actual.Should().NotBeNull($"{indicator} {output.Key} has a value on bar {i}");
                actual
                    .Value.Should()
                    .BeApproximately(
                        want,
                        reference.Tolerance,
                        $"{indicator} {output.Key} on bar {i}"
                    );
            }
        }
    }

    // Every fixture in the folder; each carries its own bars.
    private static List<Case> Load() =>
        Directory
            .GetFiles(
                Path.Combine(AppContext.BaseDirectory, "TestAssets", "TechnicalIndicators"),
                "*.json"
            )
            .Order()
            .SelectMany(LoadFixture)
            .ToList();

    private static IEnumerable<Case> LoadFixture(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var bars = document.RootElement.GetProperty("bars").EnumerateArray().ToList();
        var input = new TechnicalIndicatorInput(
            bars.Select(bar => (decimal?)bar.GetProperty("open").GetDecimal()).ToList(),
            bars.Select(bar => bar.GetProperty("high").GetDecimal()).ToList(),
            bars.Select(bar => bar.GetProperty("low").GetDecimal()).ToList(),
            bars.Select(bar => bar.GetProperty("close").GetDecimal()).ToList(),
            bars.Select(bar => bar.GetProperty("volume").GetInt64()).ToList()
        );
        return document
            .RootElement.GetProperty("cases")
            .EnumerateArray()
            .Select(entry => new Case(
                entry.GetProperty("indicator").GetString(),
                input,
                entry.GetProperty("from").GetInt32(),
                entry.GetProperty("tolerance").GetDecimal(),
                entry
                    .GetProperty("outputs")
                    .EnumerateObject()
                    .ToDictionary(
                        output => output.Name,
                        output =>
                            output
                                .Value.EnumerateArray()
                                .Select(value =>
                                    value.ValueKind == JsonValueKind.Null
                                        ? (decimal?)null
                                        : value.GetDecimal()
                                )
                                .ToList()
                    )
            ))
            .ToList();
    }

    private sealed record Case(
        string Indicator,
        TechnicalIndicatorInput Bars,
        int From,
        decimal Tolerance,
        Dictionary<string, List<decimal?>> Outputs
    );
}
