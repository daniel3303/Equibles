using System.Text.RegularExpressions;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// docs/technical/mcp-tools.md is the catalog a contributor reads to find a tool, one bullet per tool
// under its module. Nothing tied it to the served tools, so GetHolderTypeFlows and
// GetLatest13FFilings shipped without a bullet. Both directions are asserted: a served tool the
// catalog leaves out, and a bullet naming a tool this build no longer serves.
public class ToolCatalogDocCoverageTests
{
    // A catalog entry is a bullet that opens with the tool name in backticks: "- `GetTopHolders` — ".
    private static readonly Regex CatalogBullet = new(
        @"^- `(?<name>[A-Za-z0-9]+)`",
        RegexOptions.Multiline
    );

    [Fact]
    public void Catalog_ListsEveryServedTool()
    {
        var catalog = CatalogToolNames();

        var missing = ServedToolNames().Where(name => !catalog.Contains(name)).ToList();

        missing
            .Should()
            .BeEmpty("docs/technical/mcp-tools.md needs a bullet for every tool this build serves");
    }

    [Fact]
    public void Catalog_NamesNoToolThisBuildDoesNotServe()
    {
        var served = ServedToolNames();

        var stale = CatalogToolNames().Where(name => !served.Contains(name)).ToList();

        stale
            .Should()
            .BeEmpty("a catalog bullet for a removed or renamed tool sends readers to nothing");
    }

    [Fact]
    public void Catalog_ListsEachToolOnce()
    {
        var duplicates = CatalogBulletNames()
            .GroupBy(name => name)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        duplicates.Should().BeEmpty("each tool has one bullet, under the module that serves it");
    }

    private static HashSet<string> ServedToolNames() =>
        McpToolAnnotationsTests
            .EnumerateTools()
            .Select(t => t.Attribute.Name ?? t.Method.Name)
            .ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> CatalogToolNames() =>
        CatalogBulletNames().ToHashSet(StringComparer.Ordinal);

    private static List<string> CatalogBulletNames()
    {
        var doc = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "docs", "technical", "mcp-tools.md")
        );

        // Only the catalog section: the sections after it show tool names in examples, not entries.
        var start = doc.IndexOf("## Tool catalog", StringComparison.Ordinal);
        var end = doc.IndexOf("## Tool implementation conventions", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "the catalog opens with a Tool catalog heading");
        end.Should().BeGreaterThan(start, "the conventions section closes the catalog");

        return CatalogBullet
            .Matches(doc[start..end])
            .Select(match => match.Groups["name"].Value)
            .ToList();
    }

    private static string RepositoryRoot()
    {
        // Anchored on the solution file, like PublishedToolCountTests: tests/README.md sits between
        // the test binaries and the root.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Equibles.sln")))
        {
            dir = dir.Parent;
        }

        dir.Should()
            .NotBeNull("the test must run from inside the repository so it can read the docs");
        return dir!.FullName;
    }
}
