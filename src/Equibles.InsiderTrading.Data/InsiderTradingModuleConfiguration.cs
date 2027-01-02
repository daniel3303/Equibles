using System.Text.Json;
using Equibles.InsiderTrading.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Equibles.InsiderTrading.Data;

public class InsiderTradingModuleConfiguration : Equibles.Data.IFinancialModule
{
    // Each insider's actual-share filings at an issuer; named here for the migration that builds
    // it and the plan test that proves the planner reads it.
    public const string IssuerOwnerFilingsIndex = "IX_InsiderTransaction_IssuerOwnerFilings";

    public void ConfigureEntities(ModelBuilder builder)
    {
        builder
            .Entity<Form144Filing>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<InsiderTransaction>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<InsiderTradingPlan>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<InsiderOwner>();
        builder.Entity<Form144Filing>();
        builder.Entity<Form144PriorSale>();
        builder.Entity<InsiderFiling>(filing =>
        {
            ConfigureJson(filing.Property(row => row.ReportingOwners));
            ConfigureJson(filing.Property(row => row.HoldingNotes));
        });
        // IsPriceValid is intentionally left with no SQL default: a freshly
        // inserted row is null ("not evaluated yet") until the parser (or a
        // maintenance recompute) cross-checks it against the market close.
        // Retain rejected source dates for audit, but never expose them as usable trades.
        // Replay explicitly opts into the raw rows to restore source identity.
        builder
            .Entity<InsiderTransaction>()
            .HasQueryFilter(t =>
                t.TransactionDate >= new DateOnly(1900, 1, 1) && t.TransactionDate <= t.FilingDate
            );
        // Notes is a NOT NULL text[]; default existing rows to an empty array so
        // the column can be added without a backfill (the reprocess pass fills it).
        // IsRequired is explicit because nullable reference types are off, so EF
        // would otherwise treat the collection as optional.
        builder
            .Entity<InsiderTransaction>()
            .Property(t => t.Notes)
            .IsRequired()
            .HasDefaultValueSql("'{}'");
        builder
            .Entity<InsiderTransaction>()
            .Property(t => t.OwnershipNatureFootnoteIds)
            .IsRequired()
            .HasDefaultValueSql("'{}'");
        builder
            .Entity<InsiderTransaction>()
            .Property(t => t.BalanceFootnoteIds)
            .IsRequired()
            .HasDefaultValueSql("'{}'");

        // The reprocess drain selects DISTINCT accessions from one exact stale parser
        // version at a time. This key order lets Postgres seek that version and stream
        // accession order into Unique + Limit without scanning current-version rows
        // (#4374). Build concurrently because the scraper continuously writes this table.
        builder
            .Entity<InsiderTransaction>()
            .HasIndex(t => new { t.ParserVersion, t.AccessionNumber })
            .IsCreatedConcurrently();

        // Covering index for every ~90-day TransactionDate window scan. Two
        // consumers share it:
        //   - the insider-trading dashboard's "top by dollar volume" boards (run
        //     three times per page: buys, sells, biggest), which drop invalid-price
        //     and derivative rows then order by Shares * PricePerShare;
        //   - the insider-sentiment scoring pass, which additionally groups by
        //     CommonStockId, counts distinct InsiderOwnerId per direction, and
        //     gates on TransactionCode / IsRule10b5One.
        // The date window is the only selective filter, but the planner was
        // choosing a full seq scan over the plain [Index(TransactionDate)] btree;
        // the INCLUDE columns let the window resolve as an index-only scan (no heap
        // fetch for the filter/sort/group fields). The sentiment gate's four
        // columns were missing from the original five, so that query fell back to
        // heap-fetching every candidate row: 124k fetches over a 90-day window,
        // 66,497 buffers, ~84ms warm but 17-30s cold — which timed out the 30s
        // CommandTimeout on a cold cache. With them included it is an index-only
        // scan: 2,511 buffers, zero heap fetches.
        // Postgres-specific INCLUDE isn't expressible via the [Index] attribute, so
        // it lives here; EF merges it with the entity's [Index(TransactionDate)]
        // attribute into a single btree with the INCLUDE list attached. The
        // explicit name keeps the widened index distinct from the five-column one
        // it supersedes, so the migration can build the replacement CONCURRENTLY
        // before dropping the old one instead of rebuilding in place under lock.
        // RepeatOfAccessionNumber joined both covering indexes when every trade sum began
        // dropping repeated reports: without it each window row costs a heap fetch again.
        builder
            .Entity<InsiderTransaction>()
            .HasIndex(t => t.TransactionDate)
            .HasDatabaseName("IX_InsiderTransaction_TransactionDate_Covering")
            .IncludeProperties(t => new
            {
                t.Shares,
                t.PricePerShare,
                t.IsPriceValid,
                t.SecurityKind,
                t.SecurityTitle,
                t.EquityIssuerId,
                t.InsiderOwnerId,
                t.TransactionCode,
                t.IsRule10b5One,
                t.RepeatOfAccessionNumber,
            });

        // The holder list's insider lane groups an issuer's actual-share rows by insider and
        // filing; with the accession and both dates inside, an issuer's whole history is read from
        // the index instead of a heap page per row.
        builder
            .Entity<InsiderTransaction>()
            .HasIndex(
                t => new
                {
                    t.EquityIssuerId,
                    t.InsiderOwnerId,
                    t.TransactionDate,
                },
                IssuerOwnerFilingsIndex
            )
            .HasDatabaseName(IssuerOwnerFilingsIndex)
            .IncludeProperties(t => new { t.FilingDate, t.AccessionNumber })
            .HasFilter("\"SecurityKind\" = 1")
            .IsCreatedConcurrently();

        // Carries every column a company's chart-marker read filters and returns (including the query
        // filter's FilingDate) for an index-only scan; named apart from the key-only index it replaces.
        builder
            .Entity<InsiderTransaction>()
            .HasIndex(t => new { t.EquityIssuerId, t.TransactionDate })
            .HasDatabaseName("IX_InsiderTransaction_EquityIssuerId_TransactionDate_Covering")
            .IncludeProperties(t => new
            {
                t.FilingDate,
                t.TransactionCode,
                t.Shares,
                t.PricePerShare,
                t.InsiderOwnerId,
                t.IsRule10b5One,
                t.IsPriceValid,
                t.SecurityKind,
                t.SecurityTitle,
                t.RepeatOfAccessionNumber,
            });
    }

    // Read and written whole with its filing and never filtered on, so one document per column.
    private static void ConfigureJson<T>(PropertyBuilder<T> property)
        where T : class
    {
        property
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
                json => JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Default),
                new ValueComparer<T>(
                    (left, right) =>
                        JsonSerializer.Serialize(left, JsonSerializerOptions.Default)
                        == JsonSerializer.Serialize(right, JsonSerializerOptions.Default),
                    value =>
                        JsonSerializer
                            .Serialize(value, JsonSerializerOptions.Default)
                            .GetHashCode(StringComparison.Ordinal),
                    value =>
                        JsonSerializer.Deserialize<T>(
                            JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
                            JsonSerializerOptions.Default
                        )
                )
            );
    }
}
