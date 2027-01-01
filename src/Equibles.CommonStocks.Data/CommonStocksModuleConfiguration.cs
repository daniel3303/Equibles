using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Data.Models.Taxonomies;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data;

public class CommonStocksModuleConfiguration : Equibles.Data.IFinancialModule
{
    public void ConfigureEntities(ModelBuilder builder)
    {
        builder
            .Entity<EquityIssuerCusipAlias>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<EquityIssuerCusipAlias>(alias =>
        {
            alias.Property(row => row.ProofKind).HasConversion<string>().HasMaxLength(32);
            alias
                .HasOne(row => row.Security)
                .WithMany()
                .HasForeignKey(row => row.EquitySecurityId)
                .OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<LateCusipSeries>(series =>
        {
            series
                .HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            series.Property(row => row.ChainStatus).HasConversion<string>().HasMaxLength(16);
            // A number can be a candidate of two issuers, and an alias of one.
            series
                .HasIndex(row => row.Cusip)
                .IsUnique()
                .HasFilter("\"IsConverted\" AND \"IsActive\"");
        });
        builder
            .Entity<EquityListingRetirementEvidence>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<EquityListingCusipEvidence>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<EquityIssuerTickerAlias>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<EquityIssuerTickerEvidence>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<EquityIssuerSuccession>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<SecTickerDirectoryObservation>();
        builder.Entity<SecListingEvidenceCheck>();
        ConfigureIdentityEvidence(builder);
        ConfigureEquityIdentity(builder);
        builder.Entity<Industry>();
        builder.Entity<Sector>();
    }

    // Append-only: triggers in the migration refuse any update, delete or truncate of these tables.
    private static void ConfigureIdentityEvidence(ModelBuilder builder)
    {
        builder.Entity<IdentityObservation>();
        builder.Entity<IdentityObservationSet>();
        builder.Entity<IdentityCapture>(capture =>
        {
            capture.Property(row => row.Id).ValueGeneratedNever();
            capture
                .HasOne(row => row.ObservationSet)
                .WithMany()
                .HasForeignKey(row => row.ObservationSetId)
                .OnDelete(DeleteBehavior.Restrict);
            capture
                .HasOne(row => row.CorrectsCapture)
                .WithMany()
                .HasForeignKey(row => row.CorrectsCaptureId)
                .OnDelete(DeleteBehavior.Restrict);
            capture.ToTable(
                "IdentityCapture",
                table =>
                {
                    table.HasCheckConstraint(
                        "CK_IdentityCapture_Evidence",
                        "(\"Outcome\" = 1) = (\"ObservationSetId\" IS NOT NULL) AND (\"Outcome\" <> 1 OR \"Sha256\" IS NOT NULL)"
                    );
                    table.HasCheckConstraint(
                        "CK_IdentityCapture_Availability",
                        "(\"AvailabilityBasis\" = 2) = (\"SourceAvailableAt\" IS NOT NULL)"
                    );
                    table.HasCheckConstraint(
                        "CK_IdentityCapture_Correction",
                        "\"CorrectsCaptureId\" <> \"Id\""
                    );
                }
            );
        });
    }

    private static void ConfigureEquityIdentity(ModelBuilder builder)
    {
        builder.Entity<EquityDirectorySourceRecord>();
        builder
            .Entity<EquityIssuerMerge>()
            .HasOne(row => row.SurvivingIssuer)
            .WithMany()
            .HasForeignKey(row => row.SurvivingIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<IsinLegalEntityLookup>()
            .HasOne(row => row.SourceRecord)
            .WithMany()
            .HasForeignKey(row => row.SourceRecordId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<IsinShareClassLookup>()
            .HasOne(row => row.SourceRecord)
            .WithMany()
            .HasForeignKey(row => row.SourceRecordId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<EquityDirectorySnapshotState>()
            .HasOne(row => row.SourceRecord)
            .WithMany()
            .HasForeignKey(row => row.SourceRecordId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<EquityIssuerSourceIdentifier>(identifier =>
        {
            identifier
                .HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            identifier
                .HasOne(row => row.SourceRecord)
                .WithMany()
                .HasForeignKey(row => row.SourceRecordId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<EquitySecuritySourceIdentifier>(identifier =>
        {
            identifier
                .HasOne(row => row.Security)
                .WithMany(row => row.SourceIdentifiers)
                .HasForeignKey(row => row.EquitySecurityId)
                .OnDelete(DeleteBehavior.Restrict);
            identifier
                .HasOne(row => row.SourceRecord)
                .WithMany()
                .HasForeignKey(row => row.SourceRecordId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<EquityListingSourceIdentifier>(identifier =>
        {
            identifier
                .HasOne(row => row.Listing)
                .WithMany(row => row.SourceIdentifiers)
                .HasForeignKey(row => row.EquityListingId)
                .OnDelete(DeleteBehavior.Restrict);
            identifier
                .HasOne(row => row.SourceRecord)
                .WithMany()
                .HasForeignKey(row => row.SourceRecordId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<EquityIssuer>().Property(issuer => issuer.Id).ValueGeneratedNever();
        // Old hosts omit this column during rolling deployment.
        builder
            .Entity<EquityIssuer>()
            .Property(issuer => issuer.NameAliases)
            .HasDefaultValueSql("ARRAY[]::text[]");
        builder.Entity<EquitySecurity>().Property(security => security.Id).ValueGeneratedNever();
        builder.Entity<EquityListing>().Property(listing => listing.Id).ValueGeneratedNever();
        builder
            .Entity<EquitySecurity>()
            .HasOne(row => row.Issuer)
            .WithMany(row => row.Securities)
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<EquityIssuer>().HasIndex(row => row.Cik).IsUnique();
        builder.Entity<EquityIssuerPresentation>(presentation =>
        {
            presentation
                .HasOne(row => row.Issuer)
                .WithOne(row => row.Presentation)
                .HasForeignKey<EquityIssuerPresentation>(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Cascade);
            presentation
                .HasOne(row => row.Listing)
                .WithOne(row => row.Presentation)
                .HasForeignKey<EquityIssuerPresentation>(row => row.EquityListingId)
                .OnDelete(DeleteBehavior.Restrict);
            presentation
                .HasOne(row => row.PreviousListing)
                .WithMany()
                .HasForeignKey(row => row.PreviousEquityListingId)
                .OnDelete(DeleteBehavior.SetNull);
        });
        builder
            .Entity<EquityListingTickerAlias>()
            .HasOne(alias => alias.Listing)
            .WithMany(listing => listing.TickerAliases)
            .HasForeignKey(alias => alias.EquityListingId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<EquityListingSymbolStart>()
            .HasOne(start => start.Listing)
            .WithMany()
            .HasForeignKey(start => start.EquityListingId)
            .OnDelete(DeleteBehavior.Restrict);
        // Thousands of listings hold a start. It says nothing without its listing, and a release that does
        // not know the table must still be able to remove one.
        builder
            .Entity<EquityListingFundSymbolStart>()
            .HasOne(start => start.Listing)
            .WithMany()
            .HasForeignKey(start => start.EquityListingId)
            .OnDelete(DeleteBehavior.Cascade);
        // The same holds for a company's start and its preview. A closed listing that goes takes neither along.
        builder.Entity<EquityListingCompanySymbolStart>(start =>
        {
            start.Property(row => row.Unresolved).HasConversion<string>().HasMaxLength(32);
            start
                .HasOne(row => row.Listing)
                .WithMany()
                .HasForeignKey(row => row.EquityListingId)
                .OnDelete(DeleteBehavior.Cascade);
            start
                .HasOne(row => row.ClosedListing)
                .WithMany()
                .HasForeignKey(row => row.ClosedEquityListingId)
                .OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<EquityListingCompanySymbolRows>(rows =>
        {
            rows.Property(row => row.Dataset).HasConversion<string>().HasMaxLength(32);
            rows.Property(row => row.Outcome).HasConversion<string>().HasMaxLength(32);
            rows.HasOne(row => row.Listing)
                .WithMany()
                .HasForeignKey(row => row.EquityListingId)
                .OnDelete(DeleteBehavior.Cascade);
            rows.HasOne(row => row.ClosedListing)
                .WithMany()
                .HasForeignKey(row => row.ClosedEquityListingId)
                .OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<CompanySymbolCheck>();
        builder
            .Entity<EquityListingFormerSymbol>()
            .HasOne(former => former.Listing)
            .WithMany()
            .HasForeignKey(former => former.EquityListingId)
            .OnDelete(DeleteBehavior.Restrict);
        // A succession says nothing without its listing, and a release that does not know the table must still be able to
        // remove one.
        builder
            .Entity<EquityListingSuccession>()
            .HasOne(succession => succession.Listing)
            .WithMany()
            .HasForeignKey(succession => succession.EquityListingId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Entity<EquityListing>(listing =>
        {
            listing.HasIndex(row => new { row.MarketCountryCode, row.Ticker });
            listing
                .HasOne(row => row.Security)
                .WithMany(row => row.Listings)
                .HasForeignKey(row => row.EquitySecurityId)
                .OnDelete(DeleteBehavior.Restrict);
            listing
                .HasIndex(row => new { row.MarketIdentifierCode, row.Ticker })
                .IsUnique()
                .HasFilter("\"Active\"");
            listing.ToTable(
                "EquityListing",
                table =>
                {
                    table.HasCheckConstraint(
                        "CK_EquityListing_Verified",
                        "\"IdentityState\" IN (0, 1) AND (\"IdentityState\" = 0 OR (\"MarketIdentifierCode\" IS NOT NULL AND \"TradingCurrency\" IS NOT NULL AND \"QuoteUnitMultiplier\" IS NOT NULL AND nullif(btrim(\"IdentitySourceUrl\"), '') IS NOT NULL))"
                    );
                    table.HasCheckConstraint(
                        "CK_EquityListing_Mic",
                        "\"MarketIdentifierCode\" ~ '^[A-Z0-9]{4}$'"
                    );
                    table.HasCheckConstraint(
                        "CK_EquityListing_MarketCountryCode",
                        "\"MarketCountryCode\" ~ '^[A-Z]{2}$'"
                    );
                    table.HasCheckConstraint(
                        "CK_EquityListing_Currency",
                        "\"TradingCurrency\" ~ '^[A-Z]{3}$'"
                    );
                    table.HasCheckConstraint(
                        "CK_EquityListing_Ticker",
                        "\"IdentityState\" = 0 OR (length(btrim(\"Ticker\")) > 0 AND \"Ticker\" = btrim(\"Ticker\"))"
                    );
                    table.HasCheckConstraint(
                        "CK_EquityListing_QuoteUnitMultiplier",
                        "\"QuoteUnitMultiplier\" > 0"
                    );
                    table.HasCheckConstraint(
                        "CK_EquityListing_Lifecycle",
                        "(NOT \"Active\" OR \"DelistedOn\" IS NULL) AND (\"ListedOn\" IS NULL OR \"DelistedOn\" IS NULL OR \"ListedOn\" <= \"DelistedOn\")"
                    );
                }
            );
        });
    }
}
