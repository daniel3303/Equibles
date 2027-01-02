using System.Text;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

public partial class CoRegistrantFiguresTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Presentation_CombinedFiling_KeepsEachRegistrantsOwnSwap(bool replay)
    {
        var (parent, subsidiary) = await SeedCompanies();
        var parentCopy = await SeedCopy(parent, adjustEnvelope: AddPresentationTables);
        var subsidiaryCopy = await SeedCopy(subsidiary, adjustEnvelope: AddPresentationTables);
        await Extract(parentCopy);
        await Extract(subsidiaryCopy);

        await using var db = fixture.CreateDbContext();
        if (replay)
        {
            var files = Substitute.For<IFileManager>();
            files
                .OpenRead(Arg.Any<File>())
                .Returns(call => new MemoryStream(
                    call.Arg<File>().FileContent.Bytes,
                    writable: false
                ));
            var service = new FilingPresentationReplay(
                db,
                files,
                new InlineXbrlParser(),
                TimeProvider.System,
                NullLogger<FilingPresentationReplay>.Instance
            );
            (await service.Run(2, CancellationToken.None, FilingPresentationWriter.RuleVersion + 1))
                .Should()
                .Be((2, 2));
        }

        var rows = await db.Set<FactPresentationConflict>()
            .AsNoTracking()
            .Where(row =>
                row.FiledMember == "cms:GasProductMember"
                || row.FiledMember == "cms:PowerProductMember"
            )
            .ToListAsync();
        rows.Should()
            .HaveCount(4)
            .And.OnlyContain(row => row.Status == FactPresentationConflictStatus.Presented);
        rows.Where(row => row.EquityIssuerId == parent)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(row =>
                row.DocumentId == parentCopy
                && row.ContextId.StartsWith("parent-")
                && row.FiledValue >= 400
            );
        rows.Where(row => row.EquityIssuerId == subsidiary)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(row =>
                row.DocumentId == subsidiaryCopy
                && row.ContextId.StartsWith("subsidiary-")
                && row.FiledValue < 400
            );

        foreach (var row in rows)
        {
            var members = await db.Set<FinancialDimensionSetMember>()
                .Where(member => member.DimensionSetKey == row.DimensionsKey)
                .ToListAsync();
            members.Should().ContainSingle().Which.Member.Should().Be(row.FiledMember);
        }
    }

    private static byte[] AddPresentationTables(byte[] compressed)
    {
        const string product = "srt:ProductOrServiceAxis";
        const string subsidiary =
            """<xbrldi:explicitMember dimension="dei:LegalEntityAxis">cms:ConsumersEnergyCompanyMember</xbrldi:explicitMember>""";
        static string Context(string id, string member, string owner = "") =>
            $"""
                <xbrli:context id="{id}"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0000811156</xbrli:identifier>
                <xbrli:segment>{owner}<xbrldi:explicitMember dimension="{product}">cms:{member}</xbrldi:explicitMember></xbrli:segment></xbrli:entity>
                <xbrli:period><xbrli:startDate>2026-01-01</xbrli:startDate><xbrli:endDate>2026-09-30</xbrli:endDate></xbrli:period></xbrli:context>
                """;

        static string Row(string label, string context, int value) =>
            $"""<tr><td>{label}</td><td><ix:nonFraction name="us-gaap:Revenues" contextRef="{context}" unitRef="presentation-usd" decimals="0">{value}</ix:nonFraction></td></tr>""";

        var contexts =
            Context("parent-gas", "GasProductMember")
            + Context("parent-power", "PowerProductMember")
            + Context("subsidiary-gas", "GasProductMember", subsidiary)
            + Context("subsidiary-power", "PowerProductMember", subsidiary)
            + """<xbrli:unit id="presentation-usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>""";
        var tables =
            "<table>"
            + Row("Power Product", "parent-gas", 401)
            + Row("Gas Product", "parent-power", 402)
            + "</table>"
            + "<table>"
            + Row("Power Product", "subsidiary-gas", 201)
            + Row("Gas Product", "subsidiary-power", 202)
            + "</table>";
        var html = Encoding
            .UTF8.GetString(GzipCompressor.Decompress(compressed))
            .Replace("</ix:resources>", contexts + "</ix:resources>")
            .Replace("</body>", tables + "</body>");
        return GzipCompressor.Compress(Encoding.UTF8.GetBytes(html));
    }
}
