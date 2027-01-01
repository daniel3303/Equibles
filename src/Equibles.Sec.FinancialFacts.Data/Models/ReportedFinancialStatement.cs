using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// One financial statement reconstructed as-reported from a filing — the issuer's own line
/// items, labels, indentation, subtotals and comparative period columns. Built by parsing
/// SEC's pre-rendered R-files (the FilingSummary.xml report index + the per-statement
/// <c>R#.htm</c> tables it lists), which SEC renders from the filing's own
/// presentation/calculation/label linkbases. Distinct from <see cref="FinancialFact"/>: a
/// <see cref="FinancialFact"/> is one normalized concept value for cross-company screening,
/// whereas this is a whole statement laid out exactly as the company filed it.
///
/// <para>
/// The line-item tree and its period columns live in <see cref="Payload"/> (JSON) rather than
/// as relational rows: a statement is always read whole, the shape is presentation-oriented
/// (depth, totals, per-column values), and a column-per-row model would explode into millions
/// of tiny rows for no query benefit. Restatements are retained as separate rows discriminated
/// by their source <see cref="Document"/>; the currently-reported statement for a period is the
/// one from the latest-filed document.
/// </para>
/// </summary>
[Index(nameof(EquityIssuerId), nameof(Kind), nameof(FiscalYear), nameof(FiscalPeriod))]
[Index(nameof(DocumentId))]
[Index(nameof(DocumentId), nameof(RoleUri), IsUnique = true)]
public class ReportedFinancialStatement
{
    // Keep the query and partial index predicates identical so PostgreSQL can use the index.
    public const string LegacyEntityHeadingPredicate =
        "\"OwnershipKey\" IS NULL AND \"Payload\" @? "
        + "'strict $ ? (@.type() == \"object\" && exists(@.Rows) && @.Rows.type() == \"array\")"
        + ".Rows[*] ? (@.type() == \"object\" && exists(@.PresentationContext))"
        + ".PresentationContext ? (@.type() == \"string\" && @ starts with \""
        + ReportedStatementRow.LegalEntityReferencePrefix
        + "\")'::jsonpath";

    // Client-generated Guid key, matching FinancialFact: without
    // DatabaseGeneratedOption.None EF marks it store-generated and the upsert
    // omits it from the INSERT, which Postgres (no column default) rejects.
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    /// <summary>The filing this statement was reconstructed from.</summary>
    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>Accession number of the source filing, denormalized for filtering.</summary>
    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    /// <summary>
    /// Which statement this is, classified from its lines and then its title (drives the type tabs).
    /// </summary>
    public ReportedStatementKind Kind { get; set; }

    /// <summary>The classifier version that decided <see cref="Kind"/>; 0 before versions were kept.</summary>
    public int KindVersion { get; set; }

    /// <summary>
    /// The kind the filing's titles name, long title included, which is not stored; null until a
    /// classifier version read the row, when <see cref="Kind"/> still is that kind.
    /// </summary>
    public ReportedStatementKind? TitleKind { get; set; }

    /// <summary>
    /// A statement of part of the company (its parent alone, guarantors, a variable interest
    /// entity) or a supplement to one. Readers take it only where no statement of the whole company
    /// has its kind and date (<c>ReportedStatementQueries.OfTheCompany</c>).
    /// </summary>
    public bool IsLimitedScope { get; set; }

    /// <summary>
    /// The issuer's role URI for the statement (FilingSummary <c>Role</c>), e.g.
    /// <c>http://www.acme.com/role/ConsolidatedStatementsOfOperations</c>. Stable within a
    /// filing, so it forms the upsert natural key together with <see cref="DocumentId"/>.
    /// </summary>
    [Required]
    [MaxLength(512)]
    public string RoleUri { get; set; }

    /// <summary>The human title SEC renders for the statement (FilingSummary <c>ShortName</c>).</summary>
    [MaxLength(512)]
    public string RoleShortName { get; set; }

    /// <summary>The R-file the statement was parsed from, e.g. <c>R2.htm</c> (traceability / re-parse).</summary>
    [MaxLength(64)]
    public string ReportFileName { get; set; }

    /// <summary>
    /// A parenthetical companion statement (e.g. "Balance Sheet (Parenthetical)" carrying
    /// per-share and shares-authorized detail) rather than the primary statement.
    /// </summary>
    public bool IsParenthetical { get; set; }

    public int FiscalYear { get; set; }

    public SecFiscalPeriod FiscalPeriod { get; set; }

    /// <summary>Period end of the statement's primary (newest) column — the period it represents.</summary>
    public DateOnly PrimaryPeriodEnd { get; set; }

    /// <summary>Source form (10-K, 10-Q, 20-F, …). Reuses the SEC module's DocumentType.</summary>
    [Required]
    public DocumentType Form { get; set; }

    public DateOnly FiledDate { get; set; }

    /// <summary>The report's position within the filing (FilingSummary order), preserved for display ordering.</summary>
    public int Position { get; set; }

    /// <summary>Reporting currency of the statement, e.g. <c>USD</c>; null when not stated.</summary>
    [MaxLength(16)]
    public string Currency { get; set; }

    /// <summary>
    /// The MONEY multiplier from SEC's scale note ("$ in Thousands/Millions" → 1000 / 1000000;
    /// 1 when money is presented unscaled). Values in <see cref="Payload"/> stay exactly as
    /// filed, so a consumer needing whole-unit figures multiplies money cells by this. Share
    /// counts and per-share amounts scale independently and are NOT covered by it.
    /// </summary>
    public long Scale { get; set; } = 1;

    /// <summary>
    /// The reconstructed statement as JSON: <c>{ columns: [...], rows: [...] }</c>, where each
    /// row carries the issuer label, indent depth, abstract/total flags and a per-column value
    /// list aligned to <c>columns</c>. Stored as <c>jsonb</c> — read whole by the render
    /// surfaces, queryable if needed. Empty string until the parse step fills it.
    /// </summary>
    [Required(AllowEmptyStrings = true)]
    [Column(TypeName = "jsonb")]
    public string Payload { get; set; } = string.Empty;

    /// <summary>
    /// The cover and XBRL basis verified for this payload. A legacy writer leaves it null
    /// even if the document has already had an ownership-aware parse.
    /// </summary>
    [MaxLength(320)]
    public string OwnershipKey { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
