using System.Text;

namespace Equibles.IntegrationTests.Mcp;

internal static class RevenueBreakdownToolBaseline
{
    internal static string Read(string name) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Mcp", "Fixtures", "RevenueBreakdown", name)
        );

    internal static void AssertOutput(string name, string output)
    {
        var baseline = Read(name + ".txt").ReplaceLineEndings(Environment.NewLine);
        Assert.Equal(Encoding.UTF8.GetBytes(baseline), Encoding.UTF8.GetBytes(output));
    }
}
