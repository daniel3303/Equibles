using Equibles.Data;
using Equibles.EquiblesApi.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquiblesApi.Data;

public class EquiblesApiModuleConfiguration : IFinancialModule
{
    public void ConfigureEntities(ModelBuilder builder)
    {
        builder.Entity<EquiblesAccountConnection>();
        builder.Entity<EquiblesMarketSync>();
        builder.Entity<EquiblesMarketCursor>();
        builder
            .Entity<EquiblesPriceSeries>()
            .HasOne(series => series.Listing)
            .WithMany()
            .HasForeignKey(series => series.EquityListingId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
