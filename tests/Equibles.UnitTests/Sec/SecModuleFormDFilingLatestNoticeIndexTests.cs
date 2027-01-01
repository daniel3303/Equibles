using Equibles.CommonStocks.Data;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Equibles.UnitTests.Sec;

public class SecModuleFormDFilingLatestNoticeIndexTests
{
    [Fact]
    public void FormDFiling_RegistersPartialLatestNoticeIndexAndPreservesExistingIndexes()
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

        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(FormDFiling));
        entity.Should().NotBeNull();

        var indexes = entity.GetIndexes().ToList();

        var latestNoticeIndex = indexes.Single(i =>
            i.GetDatabaseName() == "IX_FormDFiling_LatestNotice_FilingDate_Id"
        );
        latestNoticeIndex
            .Properties.Select(p => p.Name)
            .Should()
            .Equal(nameof(FormDFiling.FilingDate), nameof(FormDFiling.Id));
        latestNoticeIndex.IsUnique.Should().BeFalse();
        latestNoticeIndex.GetFilter().Should().Be("\"IsLatestNotice\"");
        latestNoticeIndex
            .IsCreatedConcurrently()
            .Should()
            .BeTrue("the Form D table must stay writable while the partial index builds");

        var existingLatestNoticeIndex = indexes.Single(i =>
            i.GetDatabaseName() == "IX_FormDFiling_IsLatestNotice_FilingDate"
        );
        existingLatestNoticeIndex
            .Properties.Select(p => p.Name)
            .Should()
            .Equal(nameof(FormDFiling.IsLatestNotice), nameof(FormDFiling.FilingDate));
        existingLatestNoticeIndex.IsUnique.Should().BeFalse();
        existingLatestNoticeIndex
            .GetFilter()
            .Should()
            .BeNull("existing readers share the unfiltered index during rollout");

        var filingDateIndex = indexes.Single(i =>
            i.GetDatabaseName() == "IX_FormDFiling_FilingDate"
        );
        filingDateIndex
            .Properties.Select(p => p.Name)
            .Should()
            .Equal(nameof(FormDFiling.FilingDate));
        filingDateIndex.GetFilter().Should().BeNull();
    }
}
