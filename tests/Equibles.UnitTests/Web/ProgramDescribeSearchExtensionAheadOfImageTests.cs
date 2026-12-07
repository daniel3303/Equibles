using Equibles.Web;
using FluentAssertions;

namespace Equibles.UnitTests.Web;

public class ProgramDescribeSearchExtensionAheadOfImageTests
{
    [Fact]
    public void ExtensionNewerThanTheImage_NamesTheImageToRun()
    {
        var problem = Program.DescribeSearchExtensionAheadOfImage("0.27.1", "0.26.3", 18);

        problem.Should().Contain("PARADEDB_IMAGE=paradedb/paradedb:0.27.1-pg18");
        problem.Should().Contain("pg_search 0.27.1").And.Contain("0.26.3");
    }

    [Fact]
    public void VersionsCompareByNumber_NotByText()
    {
        Program
            .DescribeSearchExtensionAheadOfImage("0.26.10", "0.26.3", 18)
            .Should()
            .Contain("paradedb/paradedb:0.26.10-pg18");
        Program.DescribeSearchExtensionAheadOfImage("0.26.3", "0.26.10", 18).Should().BeNull();
    }

    [Theory]
    [InlineData("0.26.3", "0.26.3")]
    [InlineData("0.25.2", "0.26.3")]
    public void ExtensionTheImageCanServeOrUpdate_IsNoProblem(string installed, string imageDefault)
    {
        Program.DescribeSearchExtensionAheadOfImage(installed, imageDefault, 18).Should().BeNull();
    }

    [Theory]
    [InlineData("0.27.1", null)]
    [InlineData("0.27.1", "main")]
    [InlineData("nightly", "0.26.3")]
    public void VersionThatDoesNotParse_NeverBlocksStartup(string installed, string imageDefault)
    {
        Program.DescribeSearchExtensionAheadOfImage(installed, imageDefault, 18).Should().BeNull();
    }
}
