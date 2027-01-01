using System.Text.RegularExpressions;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// Tool descriptions and answers steer the assistant to other tools by name ("use GetTopHolders").
// A name this build does not serve sends it to a call that fails: GetLatestClosingPrices once told
// it to ask GetStockSplits, which only Equibles Cloud serves. Every tool-shaped name inside a string
// literal of an *.Mcp project must be a tool this build serves.
public class ToolReferenceConventionTests
{
    private static readonly Regex StringLiteral = new(@"""(?<text>(?:[^""\\\r\n]|\\.)*)""");

    // Interpolation holes hold code, not text the assistant reads.
    private static readonly Regex InterpolationHole = new(@"\{[^{}]*\}");

    // A name followed by "(" is a method call inside an interpolation, not a tool.
    private static readonly Regex ToolShapedName = new(
        @"\b(?:Get|Search|List|Show|Compare|Analyze|Screen)[A-Z][A-Za-z0-9]+\b(?!\s*\()"
    );

    [Fact]
    public void McpStrings_NameOnlyServedTools()
    {
        var served = McpToolAnnotationsTests
            .EnumerateTools()
            .Select(t => t.Attribute.Name ?? t.Method.Name)
            .ToHashSet(StringComparer.Ordinal);

        var references = McpProjectStrings()
            .SelectMany(item =>
                ToolShapedName
                    .Matches(InterpolationHole.Replace(item.Text, ""))
                    .Select(match => (item.Location, Name: match.Value))
            )
            .ToList();

        // An empty scan would pass on nothing: the tools do name one another.
        references.Should().Contain(reference => served.Contains(reference.Name));
        references
            .Where(reference => !served.Contains(reference.Name))
            .Select(reference => $"{reference.Location}: {reference.Name}")
            .Should()
            .BeEmpty("an MCP string may only point the assistant at a tool this build serves");
    }

    private static IEnumerable<(string Location, string Text)> McpProjectStrings()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "src");
        var separator = Path.DirectorySeparatorChar;
        return Directory
            .EnumerateDirectories(sourceRoot, "*.Mcp")
            .SelectMany(project =>
                Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories)
            )
            .Where(path =>
                !path.Contains($"{separator}obj{separator}")
                && !path.Contains($"{separator}bin{separator}")
            )
            .SelectMany(path =>
                File.ReadAllLines(path)
                    .Select(
                        (line, index) =>
                            (
                                Location: $"{Path.GetRelativePath(sourceRoot, path)}:{index + 1}",
                                Code: line.Trim().StartsWith("//") ? "" : line
                            )
                    )
            )
            .SelectMany(line =>
                StringLiteral
                    .Matches(line.Code)
                    .Select(match => (line.Location, Text: match.Groups["text"].Value))
            );
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Equibles.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
