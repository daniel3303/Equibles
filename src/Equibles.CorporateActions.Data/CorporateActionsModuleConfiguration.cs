using Equibles.CorporateActions.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.Data;

public class CorporateActionsModuleConfiguration : Equibles.Data.IFinancialModule
{
    public void ConfigureEntities(ModelBuilder builder)
    {
        builder
            .Entity<StockSplit>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<CashDividend>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        var stockSplit = builder.Entity<StockSplit>();
        stockSplit
            .HasOne(row => row.Listing)
            .WithMany()
            .HasForeignKey(row => row.EquityListingId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<CashDividend>()
            .HasOne(row => row.Listing)
            .WithMany()
            .HasForeignKey(row => row.EquityListingId)
            .OnDelete(DeleteBehavior.Restrict);
        stockSplit
            .HasIndex(row => new { row.EquityListingId, row.EffectiveDate })
            .IsUnique()
            .HasFilter("\"EquityListingId\" IS NOT NULL");
        builder
            .Entity<CashDividend>()
            .HasIndex(row => new { row.EquityListingId, row.ExDate })
            .IsUnique()
            .HasFilter("\"EquityListingId\" IS NOT NULL");
        builder
            .Entity<CashDividend>()
            .HasIndex(row => new { row.EquityIssuerId, row.ExDate })
            .IsUnique()
            .HasFilter("\"EquityListingId\" IS NULL");
        // Both issuer-led indexes below are filtered, so neither serves a read of all of an issuer's splits, and
        // EF skips its own foreign-key index because of them.
        stockSplit.HasIndex(s => s.EquityIssuerId);
        stockSplit.Property(s => s.Source).HasConversion<string>();
        stockSplit.Property(s => s.ShareCountEvidence).HasConversion<string>().HasMaxLength(32);
        stockSplit.Property(s => s.PerShareEvidence).HasConversion<string>().HasMaxLength(32);
        stockSplit.Property(s => s.PriceHistoryEvidence).HasConversion<string>().HasMaxLength(32);
        stockSplit
            .HasIndex(s => new
            {
                s.EquityIssuerId,
                s.PriceSeriesTicker,
                s.EffectiveDate,
            })
            .IsUnique()
            .HasFilter("\"PriceSeriesTicker\" IS NOT NULL AND \"EquityListingId\" IS NULL");
        stockSplit
            .HasIndex(s => new { s.EquityIssuerId, s.EffectiveDate })
            .IsUnique()
            .HasFilter("\"PriceSeriesTicker\" IS NULL AND \"EquityListingId\" IS NULL");
        builder.Entity<CashDividend>().Property(d => d.Source).HasConversion<string>();
        var refusal = builder.Entity<CashDividendRefusal>();
        refusal
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        refusal
            .HasOne(row => row.Listing)
            .WithMany()
            .HasForeignKey(row => row.EquityListingId)
            .OnDelete(DeleteBehavior.Restrict);
        refusal
            .HasIndex(row => new
            {
                row.EquityListingId,
                row.ExDate,
                row.Source,
            })
            .IsUnique();
        refusal.Property(row => row.Source).HasConversion<string>().HasMaxLength(32);
        refusal.Property(row => row.Reason).HasConversion<string>().HasMaxLength(64);
        builder
            .Entity<CorporateActionPriceReconciliationCursor>()
            .HasData(
                new CorporateActionPriceReconciliationCursor
                {
                    Name = CorporateActionPriceReconciliationCursor.DefaultName,
                }
            );
    }
}
