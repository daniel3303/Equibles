using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Equibles.Sec.FinancialFacts.Data;

public class FinancialFactsModuleConfiguration : Equibles.Data.IFinancialModule
{
    public void ConfigureEntities(ModelBuilder builder)
    {
        // Same DocumentType <-> string conversion the SEC module uses, so
        // FinancialFact.Form persists identically to Document.DocumentType.
        var docTypeConversion = new ValueConverter<DocumentType, string>(
            v => v.Value,
            v => DocumentType.FromValue(v) ?? new DocumentType(v)
        );

        builder.Entity<FinancialConcept>();

        builder.Entity<FinancialFact>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.Property(e => e.Form)
                .HasConversion(v => v.Value, v => StatementTableForms.FromStored(v));
            // Issuer-and-concept fact reads (valuation universe, statements, ratio inputs) select
            // these columns, so carrying them serves those reads index-only instead of fetching a
            // heap page of a table far larger than memory for every fact.
            b.HasIndex(f => new
                {
                    f.EquityIssuerId,
                    f.FinancialConceptId,
                    f.PeriodEnd,
                })
                .HasDatabaseName("IX_FinancialFact_IssuerConceptPeriod")
                .IncludeProperties(f => new
                {
                    f.PeriodStart,
                    f.PeriodType,
                    f.FiscalYear,
                    f.FiscalPeriod,
                    f.Value,
                    f.Unit,
                    f.FiledDate,
                    f.Form,
                    f.DimensionsKey,
                    f.Id,
                })
                .IsCreatedConcurrently();
            // The consolidated filing-XBRL rows the Company Facts import supersedes; the import's
            // nothing-new check probes it for every issuer every cycle.
            b.HasIndex(f => new { f.EquityIssuerId, f.AccessionNumber })
                .HasDatabaseName("IX_FinancialFact_FilingXbrlFill")
                .HasFilter("\"Source\" = 1 AND \"DimensionsKey\" = ''");
        });

        builder.Entity<FinancialDimensionSet>();
        builder.Entity<FinancialDimensionSetMember>();

        // Anchors belong to the report that states them; the concepts they join outlive any one report.
        builder.Entity<FinancialConceptAnchor>(b =>
        {
            b.HasOne(anchor => anchor.Document)
                .WithMany()
                .HasForeignKey(anchor => anchor.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(anchor => anchor.FinancialConcept)
                .WithMany()
                .HasForeignKey(anchor => anchor.FinancialConceptId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(anchor => anchor.IfrsConcept)
                .WithMany()
                .HasForeignKey(anchor => anchor.IfrsConceptId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FinancialConceptCalculation>(b =>
        {
            b.HasOne(calculation => calculation.Document)
                .WithMany()
                .HasForeignKey(calculation => calculation.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(calculation => calculation.ParentConcept)
                .WithMany()
                .HasForeignKey(calculation => calculation.ParentConceptId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(calculation => calculation.ChildConcept)
                .WithMany()
                .HasForeignKey(calculation => calculation.ChildConceptId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        builder
            .Entity<EsefTaxonomyRead>()
            .HasOne(read => read.Document)
            .WithMany()
            .HasForeignKey(read => read.DocumentId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<FilingPresentationCheck>(b =>
        {
            b.Property(check => check.Verdict).HasConversion<string>().HasMaxLength(16);
            b.Property(check => check.Reason).HasConversion<string>().HasMaxLength(20);
            b.HasOne(check => check.Document)
                .WithOne()
                .HasForeignKey<FilingPresentationCheck>(check => check.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<FactPresentationConflict>(b =>
        {
            b.Property(conflict => conflict.Kind).HasConversion<string>().HasMaxLength(32);
            b.Property(conflict => conflict.Status).HasConversion<string>().HasMaxLength(16);
            b.Property(conflict => conflict.Reason).HasConversion<string>().HasMaxLength(32);
            b.HasOne(conflict => conflict.Document)
                .WithMany()
                .HasForeignKey(conflict => conflict.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(conflict => conflict.Issuer)
                .WithMany()
                .HasForeignKey(conflict => conflict.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(conflict => conflict.Concept)
                .WithMany()
                .HasForeignKey(conflict => conflict.FinancialConceptId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<PrintedMoneyScaleCheck>(b =>
        {
            b.Property(check => check.Verdict).HasConversion<string>().HasMaxLength(16);
            b.Property(check => check.Reason).HasConversion<string>().HasMaxLength(16);
            b.Property(check => check.PerShareAttempts).HasDefaultValue(0);
            b.HasOne(check => check.Document)
                .WithOne()
                .HasForeignKey<PrintedMoneyScaleCheck>(check => check.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ReportedFinancialStatement>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.Property(e => e.Form).HasConversion(docTypeConversion);
            b.HasIndex(row => row.DocumentId, "IX_ReportedFinancialStatement_LegacyEntityHeading")
                .HasFilter(ReportedFinancialStatement.LegacyEntityHeadingPredicate)
                .IsCreatedConcurrently();
        });

        builder
            .Entity<ReleaseStatementRead>()
            .HasOne(read => read.Issuer)
            .WithMany()
            .HasForeignKey(read => read.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<ReleaseStatementFigure>()
            .HasOne(figure => figure.Read)
            .WithMany(read => read.Figures)
            .HasForeignKey(figure => figure.ReleaseStatementReadId)
            .OnDelete(DeleteBehavior.Cascade);
        // The key the issuer merge follows: a figure moves with its reading when two issuers fold.
        builder
            .Entity<ReleaseStatementFigure>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(figure => figure.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<ReleaseStatedQuarter>()
            .HasOne(quarter => quarter.Read)
            .WithOne(read => read.StatedQuarter)
            .HasForeignKey<ReleaseStatedQuarter>(quarter => quarter.ReleaseStatementReadId)
            .OnDelete(DeleteBehavior.Cascade);
        builder
            .Entity<ReleaseStatedQuarter>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(quarter => quarter.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<ReleaseStatedRevenue>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(revenue => revenue.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<RestatedRevenueCheck>()
            .HasOne<EquityIssuer>()
            .WithOne()
            .HasForeignKey<RestatedRevenueCheck>(check => check.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder
            .Entity<FinancialFactsSyncStatus>()
            .HasOne(state => state.Issuer)
            .WithMany()
            .HasForeignKey(state => state.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<FinancialFactRefusal>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(row => row.FinancialConcept)
                .WithMany()
                .HasForeignKey(row => row.FinancialConceptId)
                .OnDelete(DeleteBehavior.Restrict);
            b.Property(e => e.Form)
                .HasConversion(v => v.Value, v => StatementTableForms.FromStored(v));
        });
        builder
            .Entity<BalanceSheetJudgementState>()
            .HasOne(state => state.Issuer)
            .WithMany()
            .HasForeignKey(state => state.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder
            .Entity<IssuerSecurityRegistration>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<IssuerCoverStatement>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            // Derived from the filing alone, so it goes with the filing.
            b.HasOne(row => row.Document)
                .WithMany()
                .HasForeignKey(row => row.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(e => e.Form).HasConversion(docTypeConversion);
        });

        builder.Entity<IssuerCoverNameChange>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(row => row.Document)
                .WithMany()
                .HasForeignKey(row => row.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(e => e.Form).HasConversion(docTypeConversion);
        });

        builder.Entity<IssuerCoverEvidence>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            // Derived from the filing alone, so it goes with the filing.
            b.HasOne(row => row.Document)
                .WithMany()
                .HasForeignKey(row => row.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            // A recapture deletes the file it replaces in the save that replaces it.
            b.HasOne(row => row.XbrlContent)
                .WithMany()
                .HasForeignKey(row => row.XbrlContentId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasMany(row => row.Registrations)
                .WithOne(row => row.Evidence)
                .HasForeignKey(row => row.IssuerCoverEvidenceId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasMany(row => row.ShareCounts)
                .WithOne(row => row.Evidence)
                .HasForeignKey(row => row.IssuerCoverEvidenceId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(e => e.Form).HasConversion(docTypeConversion);
        });
    }
}
