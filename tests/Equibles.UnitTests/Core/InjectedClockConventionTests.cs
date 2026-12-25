using System.Text.RegularExpressions;

namespace Equibles.UnitTests.Core;

// A class that holds a TimeProvider and also reads the wall clock runs on two clocks: a test that
// pins the held one still sees real time wherever the stray read sits.
public class InjectedClockConventionTests
{
    private static readonly Regex HeldClock = new(@"readonly\s+TimeProvider\s+_\w+");
    private static readonly Regex WallClock = new(@"\bDateTime(Offset)?\.(UtcNow|Now)\b");

    [Fact]
    public void ClassesHoldingAClockNeverReadTheWallClock()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "src");
        var holders = Directory
            .EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
                !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
            )
            .Select(path =>
                (Path: Path.GetRelativePath(sourceRoot, path), Lines: File.ReadAllLines(path))
            )
            .Where(file => file.Lines.Any(HeldClock.IsMatch))
            .ToList();

        // An empty scan would pass on nothing.
        holders.Should().NotBeEmpty();
        holders
            .SelectMany(file =>
                file.Lines.Select((line, index) => (file.Path, Line: line, Number: index + 1))
            )
            .Where(item => WallClock.IsMatch(item.Line.Split("//")[0]))
            .Select(item => $"{item.Path}:{item.Number}: {item.Line.Trim()}")
            .Should()
            .BeEmpty("a class reads the time from the TimeProvider it holds");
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
