using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data;

public class SecModuleConfiguration : Equibles.Data.IFinancialModule
{
    // A security's share positions across fund reports; named here for the migration that builds it
    // and the plan test that proves the planner reads it.
    public const string ShareLinesByCusipIndex = "IX_NportHolding_ShareLinesByCusip";

    // A foreign security's positions across fund reports, keyed on (Isin, NportFilingId) and
    // carrying the columns fund-owner surfaces project so current-report lookups stay index-only.
    public const string PositionsByIsinIndex = "IX_NportHolding_PositionsByIsin";

    // The lines carrying an ISIN whose filer stated no real CUSIP, with the same keys and columns.
    public const string PositionsByIsinWithoutCusipIndex =
        "IX_NportHolding_PositionsByIsinWithoutCusip";

    public void ConfigureEntities(ModelBuilder builder)
    {
        var docTypeConversion =
            new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<
                DocumentType,
                string
            >(v => v.Value, v => DocumentType.FromValue(v) ?? new DocumentType(v));

        builder.Entity<Document>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.Property(e => e.DocumentType).HasConversion(docTypeConversion);
            // Stored here because every supported server can create it from the model; the migration
            // makes it virtual from PostgreSQL 18, which reads the same and rewrites no table.
            b.Property(e => e.StatedReportingForDate)
                .HasComputedColumnSql(Document.StatedPeriodSql, stored: true);
            b.HasIndex(e => new { e.CreationTime, e.Id })
                .HasDatabaseName("IX_Document_PendingChunking")
                .HasFilter("\"ChunkedAt\" IS NULL")
                .IsCreatedConcurrently();
            // The chunk replay seeks one form's documents of one chunker version, newest filing first.
            b.HasIndex(e => new
                {
                    e.DocumentType,
                    e.ChunkerVersion,
                    e.ReportingDate,
                    e.Id,
                })
                .IsDescending(false, false, true, false)
                .HasDatabaseName("IX_Document_ChunkReplay")
                .HasFilter("\"ChunkedAt\" IS NOT NULL")
                .IsCreatedConcurrently();
            // The few replaced documents whose new chunks still wait for embeddings, counted every cycle.
            b.HasIndex(e => e.Id)
                .HasDatabaseName("IX_Document_ChunkReplayAwaitingEmbedding")
                .HasFilter("\"ChunkReplayAwaitingEmbeddingAt\" IS NOT NULL")
                .IsCreatedConcurrently();
            // The trading-arrangement reader seeks one report form's unread documents, newest
            // first. Built concurrently because the scraper writes this table continuously.
            b.HasIndex(e => new
                {
                    e.DocumentType,
                    e.TradingPlansVersion,
                    e.ReportingDate,
                })
                .HasDatabaseName("IX_Document_TradingPlansRead")
                .IsCreatedConcurrently();
        });

        builder.Entity<SecArchiveDocument>(b =>
        {
            b.HasOne(e => e.Document)
                .WithOne()
                .HasForeignKey<SecArchiveDocument>(e => e.DocumentId);
            b.HasIndex(e => e.AccessionNumber, "IX_SecArchiveDocument_Pending")
                .HasFilter("\"SentAt\" IS NULL");
        });

        builder
            .Entity<SecArchiveProgress>()
            .Property(e => e.Phase)
            .HasConversion<string>()
            .HasMaxLength(32);
        builder
            .Entity<SecSubmissionParty>()
            .Property(e => e.Role)
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Entity<Models.Chunks.Chunk>(b =>
        {
            b.Property(e => e.DocumentType).HasConversion(docTypeConversion);
        });

        builder.Entity<DocumentImage>(b =>
        {
            // The link rows cascade with the document (the doc owns its image set). The File blob
            // is restrict — it's cleaned up on the same app delete path as the document's other
            // artifacts, after the link row is gone — so File can't be deleted while still referenced.
            b.HasOne(e => e.Document)
                .WithMany(d => d.Images)
                .HasForeignKey(e => e.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(e => e.File)
                .WithMany()
                .HasForeignKey(e => e.FileId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<SecFilingArtifact>(b =>
        {
            b.Property(e => e.CaptureStatus).HasConversion<string>().HasMaxLength(32);
            b.HasOne(e => e.Document)
                .WithMany(d => d.Artifacts)
                .HasForeignKey(e => e.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder
            .Entity<DocumentFundSeries>()
            .HasOne(row => row.Document)
            .WithMany(document => document.FundSeries)
            .HasForeignKey(row => row.DocumentId)
            .OnDelete(DeleteBehavior.Cascade);
        builder
            .Entity<DocumentFundSection>()
            .HasOne(row => row.Document)
            .WithMany(document => document.FundSections)
            .HasForeignKey(row => row.DocumentId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<FilingTableLossCheck>(b =>
        {
            b.Property(e => e.Outcome).HasConversion<string>().HasMaxLength(16);
            b.Property(e => e.Deferral).HasConversion<string>().HasMaxLength(32);
            b.HasOne(e => e.Document)
                .WithMany()
                .HasForeignKey(e => e.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<BackfillState>();
        builder
            .Entity<CompanyFilingSyncState>()
            .HasOne(state => state.Issuer)
            .WithMany()
            .HasForeignKey(state => state.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<FailToDeliver>()
            .HasOne(row => row.Listing)
            .WithMany()
            .HasForeignKey(row => row.EquityListingId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<FailToDeliverCusipSpan>();
        builder.Entity<CusipHandoverVerdict>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.Property(row => row.Verdict).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.Reason).HasConversion<string>().HasMaxLength(32);
            b.Property(row => row.ProofKind).HasConversion<string>().HasMaxLength(32);
            b.Property(row => row.WithdrawalProof).HasConversion<string>().HasMaxLength(32);
        });
        builder.Entity<CusipHandoverCandidate>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.Property(row => row.ClosedReason).HasConversion<string>().HasMaxLength(32);
        });
        builder.Entity<CusipHolderContinuity>(b =>
        {
            // The figures go with their candidate, also when an issuer merge drops it.
            b.HasOne(row => row.Candidate)
                .WithMany()
                .HasForeignKey(row => row.CandidateId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(row => row.CancelledShare).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.MovedCancelledShare).HasConversion<string>().HasMaxLength(16);
        });
        builder.Entity<LateCusipQuarter>(b =>
        {
            b.HasOne(row => row.Series)
                .WithMany()
                .HasForeignKey(row => row.SeriesId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(row => row.UntestedReason).HasConversion<string>().HasMaxLength(16);
        });
        builder.Entity<CusipCandidateVerdict>(b =>
        {
            b.HasOne(row => row.Candidate)
                .WithMany()
                .HasForeignKey(row => row.CandidateId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(row => row.Verdict).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.Reason).HasConversion<string>().HasMaxLength(32);
            b.Property(row => row.ProofKind).HasConversion<string>().HasMaxLength(32);
            b.Property(row => row.WaitsFor).HasConversion<string>().HasMaxLength(96);
            b.Property(row => row.Bar).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.ReasonIfShown).HasConversion<string>().HasMaxLength(32);
            b.Property(row => row.ReasonIfNotShown).HasConversion<string>().HasMaxLength(32);
            b.Property(row => row.RatioExplainedBy).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.Unread).HasConversion<string>().HasMaxLength(96);
        });
        builder.Entity<CusipReorgExchangeEvidence>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.Property(row => row.Status).HasConversion<string>().HasMaxLength(32);
        });
        builder.Entity<CusipOneForOneShadow>(b =>
        {
            b.HasOne(row => row.Candidate)
                .WithMany()
                .HasForeignKey(row => row.CandidateId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(row => row.BaselineVerdict).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.BaselineReason).HasConversion<string>().HasMaxLength(32);
            b.Property(row => row.Predecessor).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.MarketExit).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.OwnNumbers).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.Solvency).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.Holders).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.LatePositions).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.LateSequence).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.Exchange).HasConversion<string>().HasMaxLength(16);
            b.Property(row => row.Outcome).HasConversion<string>().HasMaxLength(16);
        });
        builder.Entity<RegistrantFilingListRead>();
        builder
            .Entity<CusipSubjectRead>()
            .Property(row => row.Status)
            .HasConversion<string>()
            .HasMaxLength(16);
        builder.Entity<CusipSubjectFiling>();
        builder.Entity<FailedFilingIngest>();
        builder.Entity<EsefOversizedReport>();
        builder.Entity<FormAdvAdviser>();
        builder.Entity<FormAdvAdviserClientType>();
        builder.Entity<FormAdvRosterImport>();
        builder.Entity<FormAdvAdviserVersion>();
        builder
            .Entity<FormAdvClientTypeAum>()
            .HasOne(row => row.FormAdvAdviserVersion)
            .WithMany(version => version.ClientTypes)
            .HasForeignKey(row => row.FormAdvAdviserVersionId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Entity<FormAdvPrivateFundFiling>();
        builder.Entity<FormAdvFilingArchiveImport>();
        builder.Entity<SecFilerProfile>();
        builder
            .Entity<FormDFiling>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        // Exempt-offerings pagination sorts latest notices by FilingDate and Id;
        // a partial index lets backward index-only scans serve pages and counts.
        builder
            .Entity<FormDFiling>()
            .HasIndex(row => new { row.FilingDate, row.Id })
            .HasDatabaseName("IX_FormDFiling_LatestNotice_FilingDate_Id")
            .HasFilter("\"IsLatestNotice\"")
            .IsCreatedConcurrently();
        builder.Entity<FormDRelatedPerson>();
        builder.Entity<CrowdfundingOffering>(b =>
        {
            b.Property(e => e.FormType).HasConversion(docTypeConversion);
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FundSeries>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(e => e.ClassTickers)
                .HasDatabaseName("IX_FundSeries_ClassTickers_Gin")
                .HasMethod("gin");
            // Fund-owner reads join NportHolding on LatestNportFilingId and filter LatestReportPeriodDate >= floor;
            // keeping both columns in a plain non-unique composite index lets those probes stay index-only
            // without altering the existing unique constraint.
            b.HasIndex(e => new { e.LatestNportFilingId, e.LatestReportPeriodDate })
                .HasDatabaseName("IX_FundSeries_LatestFilingPeriod");
        });
        builder
            .Entity<NCenFiling>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<NCenServiceProvider>();
        builder.Entity<NCenDataSetImport>();
        builder.Entity<NCenRegistrantReport>();
        builder.Entity<NCenFundReport>();
        builder.Entity<NCenFundAdviser>();
        builder.Entity<NCenFundShareClass>();
        builder.Entity<NCenFundExchangeListing>();
        builder.Entity<NportFiling>(b =>
        {
            b.HasOne(row => row.Issuer)
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            // A series' reports are read by its SEC series id from a period floor and the
            // latest-per-period check re-reads that range; the issuer- and registrant-wide indexes
            // made the planner start from every holding of the CUSIP instead.
            b.HasIndex(f => new { f.SeriesId, f.ReportPeriodDate })
                .IncludeProperties(f => new
                {
                    f.EquityIssuerId,
                    f.RegistrantCik,
                    f.FilingDate,
                    f.AccessionNumber,
                })
                .HasDatabaseName("IX_NportFiling_SeriesPeriod")
                .IsCreatedConcurrently();
        });
        builder.Entity<NportHolding>(b =>
        {
            // A fund's position in one security is read per filing of the series, so the filing is
            // a key column: as a payload, each join probe walked the CUSIP's whole entry range.
            b.HasIndex(h => new { h.Cusip, h.NportFilingId })
                .HasDatabaseName("IX_NportHolding_CusipFiling")
                .IsCreatedConcurrently();
            // The funds holding one security read its share lines across every report on record
            // and keep the few in each series' latest, so a heap visit per line cost seconds on a
            // widely held stock. It carries what that read selects, so the read stays inside the
            // index, and its filter is that read's own unit and CUSIP clauses, which the planner
            // must match to use it.
            b.HasIndex(h => new { h.Cusip, h.NportFilingId }, ShareLinesByCusipIndex)
                .HasDatabaseName(ShareLinesByCusipIndex)
                .IncludeProperties(h => new
                {
                    h.PayoffProfile,
                    h.Balance,
                    h.ValueUsd,
                    h.PercentValue,
                })
                .HasFilter("\"Units\" = 'NS' AND \"Cusip\" IS NOT NULL")
                .IsCreatedConcurrently();
            // Foreign securities carry no CUSIP, so their fund-owner reads filter by ISIN and narrow
            // to each series' latest filing. Keying on (Isin, NportFilingId) puts the filing filter
            // into the index condition instead of heap-filtering every historical line, and carrying
            // the projected columns keeps the read inside the index; GetHoldingsByIsin emits a
            // plain equality that proves the partial Isin IS NOT NULL predicate.
            b.HasIndex(h => new { h.Isin, h.NportFilingId }, PositionsByIsinIndex)
                .HasDatabaseName(PositionsByIsinIndex)
                .IncludeProperties(h => new
                {
                    h.Id,
                    h.Balance,
                    h.Units,
                    h.ValueUsd,
                    h.PercentValue,
                    h.PayoffProfile,
                })
                .HasFilter("\"Isin\" IS NOT NULL")
                .IsCreatedConcurrently();
            // Without it a listing's no-filed-CUSIP leg visits the heap once per ISIN line on record
            // to test a CUSIP the ISIN index lacks. Its filter must stay SQL's reading of
            // NportFilingRepository.WithoutFiledCusip, so the planner can prove it from that read.
            b.HasIndex(h => new { h.Isin, h.NportFilingId }, PositionsByIsinWithoutCusipIndex)
                .HasDatabaseName(PositionsByIsinWithoutCusipIndex)
                .IncludeProperties(h => new
                {
                    h.Id,
                    h.Balance,
                    h.Units,
                    h.ValueUsd,
                    h.PercentValue,
                    h.PayoffProfile,
                })
                .HasFilter(
                    "\"Isin\" IS NOT NULL AND (\"Cusip\" IS NULL OR \"Cusip\" = '000000000' "
                        + "OR length(\"Cusip\") <> 9)"
                )
                .IsCreatedConcurrently();
            // Identifier co-statements count distinct filings across history; cover their
            // grouping and count without fetching every matching holding from the heap.
            b.HasIndex(h => new
                {
                    h.Isin,
                    h.Cusip,
                    h.Lei,
                    h.NportFilingId,
                })
                .HasDatabaseName("IX_NportHolding_EquityIdentity")
                .HasFilter("\"AssetCategory\" = 'EC' AND \"Isin\" IS NOT NULL")
                .IsCreatedConcurrently();
        });
        builder.Entity<NportDerivative>(b =>
        {
            b.Property(row => row.Part).HasConversion<string>().HasMaxLength(16);
            // A schedule is replaced with a set-based delete of its holdings, which only a
            // database cascade follows.
            b.HasOne(row => row.NportHolding)
                .WithMany(holding => holding.Derivatives)
                .HasForeignKey(row => row.NportHoldingId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ProcessedNportFiling>();
        builder
            .Entity<TranscriptCheckStatus>()
            .HasOne(state => state.Issuer)
            .WithMany()
            .HasForeignKey(state => state.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
