using Equibles.CommonStocks.Data;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Equibles.UnitTests.Sec;

public class SecModuleFundSeriesLatestFilingPeriodIndexTests
{
    [Fact]
    public void FundSeries_RegistersLatestFilingPeriodIndexAndPreservesUniqueLatestFilingIndex()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=model-only", o => o.UseVector())
            .EnableServiceProviderCaching(false)
            .Options;
        using var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
            }
        );

        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(FundSeries));
        entity.Should().NotBeNull();

        var indexes = entity.GetIndexes().ToList();

        var uniqueLatestFilingIndex = indexes.Single(i =>
            i.Properties.Select(p => p.Name)
                .SequenceEqual(new[] { nameof(FundSeries.LatestNportFilingId) })
        );
        uniqueLatestFilingIndex.IsUnique.Should().BeTrue();
        uniqueLatestFilingIndex.GetDatabaseName().Should().Be("IX_FundSeries_LatestNportFilingId");

        var compositeIndex = indexes.Single(i =>
            i.GetDatabaseName() == "IX_FundSeries_LatestFilingPeriod"
        );
        compositeIndex
            .Properties.Select(p => p.Name)
            .Should()
            .Equal(
                nameof(FundSeries.LatestNportFilingId),
                nameof(FundSeries.LatestReportPeriodDate)
            );
        compositeIndex.IsUnique.Should().BeFalse();
        compositeIndex.GetFilter().Should().BeNull();
        compositeIndex.FindAnnotation("Npgsql:IndexInclude").Should().BeNull();
        compositeIndex.FindAnnotation("Npgsql:CreatedConcurrently").Should().BeNull();
    }
}
