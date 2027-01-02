using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Data.Models;

[Index(nameof(EquityIssuerId), nameof(TransactionDate))]
[Index(nameof(InsiderOwnerId), nameof(TransactionDate))]
[Index(nameof(AccessionNumber), nameof(TransactionOrder), IsUnique = true)]
// Late-original amendment resolution probes SupersededAccessionNumber for each
// accession; without its own index that lookup scans the table on every replay.
[Index(nameof(SupersededAccessionNumber))]
[Index(nameof(FilingDate))]
[Index(nameof(TransactionDate))]
[Index(nameof(IsPriceValid), nameof(TransactionDate))]
[Index(nameof(SecurityKind), nameof(TransactionDate))]
[Index(nameof(ParserVersion))]
public class InsiderTransaction
{
    /// <summary>
    /// Version of the parsing algorithm that produced this row. Bumped whenever
    /// the parser starts extracting something new from the filing XML (a new
    /// field, a corrected classification). Rows below this value can be
    /// re-parsed from the cached <see cref="InsiderFiling"/> XML rather than
    /// re-fetched from EDGAR. Rows ingested before versioning default to 0.
    ///
    /// History: v1 added SecurityKind; v2 added <see cref="Notes"/> (footnotes);
    /// v3 restates per-ADS prices on ADS/ADR rows to per-ordinary so Shares ×
    /// PricePerShare is a real value (re-evaluated from the footnotes — see
    /// <see cref="ReportedPricePerShare"/>); v4 captures the Rule 10b5-1
    /// affirmative-defense checkbox into <see cref="IsRule10b5One"/>; v5 tags
    /// holding-only rows (parsed from a <c>nonDerivativeHolding</c>/
    /// <c>derivativeHolding</c> element) as <see cref="TransactionCode.Holding"/>
    /// instead of <see cref="TransactionCode.Other"/>, so the reprocess re-tags
    /// every historical holding row and transaction lists can exclude them; v6
    /// re-derives transaction dates after implausible-date validation was added,
    /// anchoring source typos to the filing's period of report; v7 re-copies the
    /// Rule 10b5-1 checkbox during reprocess — the v4 capture parsed it but the
    /// reprocess copy-loop never wrote it, so pre-capture rows (1.4M checkbox-era
    /// rows) stayed null (#7164, EquiblesCommercial); v8 stamps the authoritative
    /// Form 3/4/5 family so amendments cannot supersede a different ownership form;
    /// v9 tags the no-securities-owned sentinel as a holding so it participates only
    /// in holding-section supersession; v10 restores source-row identity through rejected dates;
    /// v11 re-reads spelled-out ADS ratios above twenty ("sixty", "thirty-five") so per-ADS
    /// prices on ordinary-share rows are restated to per-ordinary; v12 records the reporting
    /// owner's relationship boxes on each row; v13 records each row's filed nature of ownership
    /// and its footnote ids, so an insider's indirect vehicles keep separate balances; v14 adds the
    /// footnote ids on the row's reported balance, where some filers name the vehicle; v15 moves
    /// rows a company took from a filing where it is the reporting owner to the issuer that
    /// filing names; v16 re-reads ADS ratios whose share noun is followed by a comma
    /// ("represents 20 ordinary shares, par value ..."); v17 stores every reporting owner and the
    /// notes on a holding by id on the filing (<see cref="InsiderFiling.ReportingOwners"/>,
    /// <see cref="InsiderFiling.HoldingNotes"/>), which prove that two owners report one holding; v18
    /// reads dates written with a time zone, whose trades were dropped, and reconciles every original
    /// with its amendments trade by trade, so the re-read restores what an amendment of one trade had
    /// deleted; v19 keeps beside the notes on a holding the ones that define a short name they use.
    /// </summary>
    public const int CurrentParserVersion = 19;

    /// <summary>The first parser version that stores who signed a filing and its notes by id.</summary>
    public const int HoldingAttributionParserVersion = 17;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid InsiderOwnerId { get; set; }
    public virtual InsiderOwner InsiderOwner { get; set; }

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public DateOnly FilingDate { get; set; }
    public DateOnly TransactionDate { get; set; }

    public TransactionCode TransactionCode { get; set; }

    public long Shares { get; set; }

    /// <summary>
    /// Effective per-share price used by dashboards and sorts. Equals
    /// <see cref="ReportedPricePerShare"/> for normal rows; diverges only
    /// when a fat-fingered filing was repaired — see <see cref="IsPriceValid"/>.
    /// </summary>
    public decimal PricePerShare { get; set; }

    /// <summary>
    /// The per-share price exactly as filed, before any repair. Always
    /// populated, so the raw filing value is never lost. When a filer types
    /// the total transaction value into the per-share field, the repair
    /// recovers the unit price as <c>ReportedPricePerShare / Shares</c> and
    /// stores it in <see cref="PricePerShare"/>, leaving this column holding
    /// the original (bad) value for audit and reversibility.
    /// </summary>
    public decimal ReportedPricePerShare { get; set; }

    /// <summary>
    /// True when <see cref="PricePerShare"/> is a repaired value (the mis-entered total divided
    /// by the share count) rather than the filed figure. Makes repairs auditable and lets the
    /// misrepair sweep skip rows the current band-guarded validator repaired — rows repaired
    /// before this column existed carry <c>false</c> and are exactly the sweep's candidates.
    /// </summary>
    public bool PriceWasRepaired { get; set; }

    public AcquiredDisposed AcquiredDisposed { get; set; }
    public long SharesOwnedAfter { get; set; }
    public OwnershipNature OwnershipNature { get; set; }

    /// <summary>
    /// The row's filed <c>natureOfOwnership</c> text (e.g. "By Trust"), whitespace collapsed; null
    /// when the filing states none or the row predates parser version 13.
    /// </summary>
    [MaxLength(256)]
    public string NatureOfOwnership { get; set; }

    /// <summary>
    /// The footnote ids the filing attaches to the row's ownership nature, in document order. Filers
    /// also footnote single trades here, so they only tell apart balances whose stated nature
    /// reads the same; ids are only comparable within one accession.
    /// </summary>
    public List<string> OwnershipNatureFootnoteIds { get; set; } = [];

    /// <summary>
    /// The footnote ids on the balance the row reports (sharesOwnedFollowingTransaction). Some
    /// filers name a holding line's vehicle there; others explain a jump in the balance, so a
    /// trade never splits from its vehicle on these.
    /// </summary>
    public List<string> BalanceFootnoteIds { get; set; } = [];

    [MaxLength(128)]
    public string SecurityTitle { get; set; }

    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    /// <summary>
    /// Ordinal position of this row within its Form 3/4/5 filing (0-based). Ownership XML
    /// has no per-transaction identifier — uniqueness is by (AccessionNumber, position).
    /// </summary>
    public int TransactionOrder { get; set; }

    public bool IsAmendment { get; set; }

    /// <summary>
    /// SEC ownership-report family that produced this row. Amendments retain the
    /// base family (for example, Form 5/A stores <see cref="InsiderOwnershipForm.Form5"/>).
    /// <see cref="InsiderOwnershipForm.Unknown"/> marks legacy rows awaiting the
    /// parser-version reprocess.
    /// </summary>
    public InsiderOwnershipForm FilingForm { get; set; } = InsiderOwnershipForm.Unknown;

    /// <summary>
    /// For rows from a Form 3/A, 4/A, or 5/A: the filing date of the ORIGINAL report the
    /// amendment restates (the XML's <c>dateOfOriginalSubmission</c>). Drives the
    /// pairing: a trade replaces the trade it restates, and a holdings table
    /// replaces the earlier holdings of that table. A late-arriving original or older
    /// chained amendment retains every trade the amendment did not restate. Null
    /// on non-amendment rows and on amendments whose XML omits the element.
    /// </summary>
    public DateOnly? OriginalFilingDate { get; set; }

    /// <summary>
    /// For amendment rows: the accession number of the original filing this
    /// amendment replaced — or claimed, when the original arrived after the
    /// amendment (EDGAR lists newest-first). Resolved at ingest rather than
    /// parsed: the XML only names the original's submission DATE, which can trail
    /// the feed's filing date (an after-17:30 submission indexes the next
    /// business day), so the accession is the durable link. It never makes the
    /// original known by itself: only the original's own parsed row or current
    /// ingest marker may stop replay, so legacy wholesale deletion can heal.
    /// Null until resolved.
    /// </summary>
    [MaxLength(32)]
    public string SupersededAccessionNumber { get; set; }

    /// <summary>
    /// The accession of an earlier filing by the same reporting owner that already reported this
    /// trade; null on a trade's first report. Filers submit one Form 4 twice, re-list trades they
    /// reported before, and split a joint report across accessions under one lead owner, so the
    /// same trade can arrive under several accessions. Every filing is real and kept; trade
    /// lists and sums read only rows with no repeat (<c>ExcludeRepeatedReports</c>), while
    /// position readers keep them, since a repeated row's balance is still that filing's balance.
    /// Set by <c>InsiderRepeatedReports</c>. An amended trade that no original trade could be told
    /// for names another filing of its own family here (<c>InsiderFamilyReconciliation</c>); position
    /// readers leave that kind out as well (<c>InsiderFamilyBalances</c>).
    /// </summary>
    [MaxLength(32)]
    public string RepeatOfAccessionNumber { get; set; }

    /// <summary>
    /// Whether this row concerns the issuer's actual shares or a derivative
    /// instrument, taken from the Form 4 table it was parsed from (not the
    /// title text). <see cref="InsiderSecurityKind.Unknown"/> for rows ingested
    /// before this was captured; those are reclassified by a reprocess pass.
    /// </summary>
    public InsiderSecurityKind SecurityKind { get; set; } = InsiderSecurityKind.Unknown;

    /// <summary>
    /// The relationship boxes ticked by this filing's reporting owners (the union across joint
    /// filers); null until derived at parser version 12 or when no owner states one.
    /// </summary>
    public InsiderRelationship? OwnerRelationship { get; set; }

    /// <summary>
    /// Parsing-algorithm version that produced this row. See
    /// <see cref="CurrentParserVersion"/>. Defaults to 0 for rows ingested
    /// before versioning, which marks them for reprocessing.
    /// </summary>
    public int ParserVersion { get; set; }

    /// <summary>
    /// Footnotes attached to this transaction in the Form 4 filing, resolved to
    /// their text. A Form 4 references footnotes by id (<c>footnoteId</c>) on the
    /// transaction itself or on individual fields; this collects every footnote
    /// referenced anywhere within the row, de-duplicated, in document order.
    /// Empty when the filing annotated nothing. Stored as a Postgres array.
    /// </summary>
    public List<string> Notes { get; set; } = [];

    /// <summary>
    /// Whether this transaction was made pursuant to a Rule 10b5-1(c) trading
    /// plan, from the affirmative-defense checkbox the SEC added to Form 4/5 in
    /// 2023 (the <c>aff10b5One</c> element). The checkbox is a single
    /// document-level flag — one Form 4 can report several transactions, and the
    /// box asserts the affirmative defense for the filing as a whole — so every
    /// row parsed from the same filing carries the same value; the per-trade
    /// detail lives in the footnotes, which are not machine-classified.
    /// <list type="bullet">
    /// <item><c>true</c> — the box is checked: a pre-planned, automatic trade.</item>
    /// <item><c>false</c> — the box is present and unchecked.</item>
    /// <item><c>null</c> — the filing predates the checkbox (schema older than
    /// EDGAR 23.1) or otherwise omits the element, so pre-planned status is
    /// unknown rather than negative.</item>
    /// </list>
    /// </summary>
    public bool? IsRule10b5One { get; set; }

    /// <summary>
    /// Tri-state price-plausibility flag, cross-checked against the stored
    /// unadjusted close on TransactionDate:
    /// <list type="bullet">
    /// <item><c>null</c> — not evaluated yet (no close available when the row
    /// was ingested); a later maintenance recompute re-checks it once the
    /// close exists.</item>
    /// <item><c>true</c> — plausible, or repaired (see
    /// <see cref="ReportedPricePerShare"/>).</item>
    /// <item><c>false</c> — implausible and not repairable (<see cref="Shares"/>
    /// is 0, so the mis-entered total can't be divided back to a unit price).</item>
    /// </list>
    /// Dashboards show a row unless this is positively <c>false</c>, so a
    /// single fat-fingered Form 4 doesn't drown out every other row when
    /// sorted by Shares × PricePerShare.
    /// </summary>
    public bool? IsPriceValid { get; set; }

    /// <summary>
    /// The derivative row's <c>underlyingSecurityShares</c>, read at parse time as evidence for
    /// price validation only; never stored, so it is null on rows loaded from the database.
    /// </summary>
    [NotMapped]
    public long? UnderlyingShares { get; set; }

    /// <summary>
    /// The derivative row's <c>conversionOrExercisePrice</c>, read at parse time as evidence for
    /// price validation only; never stored, so it is null on rows loaded from the database.
    /// </summary>
    [NotMapped]
    public decimal? ExercisePrice { get; set; }

    /// <summary>
    /// The trade's <c>transactionShares</c> exactly as filed. <see cref="Shares"/> cuts a fraction off
    /// and is 0 when the amount is missing or malformed, so only this tells a filed zero (an amendment
    /// cancelling a trade) from those. Null where none is stated, on holdings and markers, and on rows
    /// no document was read for since it was stored: never fill it from <see cref="Shares"/>.
    /// </summary>
    public decimal? FiledShares { get; set; }

    /// <summary>
    /// The balance after the trade, or of the holding, exactly as filed. Null where none is stated,
    /// which <see cref="SharesOwnedAfter"/> stores as 0, and wherever <see cref="FiledShares"/> is null
    /// for want of a document.
    /// </summary>
    public decimal? FiledSharesAfter { get; set; }

    /// <summary>
    /// Every other value that tells one filed trade from another and that no column holds: whether a
    /// price is stated, and a derivative's exercise and expiration dates and underlying security. Read
    /// at parse time to compare filings; null on rows loaded without their document, never stored.
    /// </summary>
    [NotMapped]
    public string FiledTerms { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
