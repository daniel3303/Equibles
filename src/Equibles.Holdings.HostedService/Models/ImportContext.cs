using System.IO.Compression;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.HostedService.Services;

namespace Equibles.Holdings.HostedService.Models;

public class ImportContext
{
    // Immutable inputs
    public TsvParser TsvParser { get; init; }
    public ZipArchive Archive { get; init; }
    public DateOnly MinReportDate { get; init; }
    public TimeSpan BatchPause { get; init; }
    internal Parsed13FFiling ConfirmedZeroRestatement { get; init; }

    // Set only for a bulk data set import, which records each committed accession so a restart
    // resumes after it.
    internal DataSetCheckpoint Checkpoint { get; set; }

    internal Dictionary<string, LateWatch> Watches { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<Guid> WatchedIssuers { get; set; } = [];
    internal ILookup<(Guid, string), LateWatch> LiveNumbers { get; set; }
    internal bool RecordOnly { get; init; }
    internal bool IntentionalExclusion { get; set; }

    // Populated by phases
    public Dictionary<string, SubmissionRow> Submissions { get; set; }
    public Dictionary<string, CoverPageRow> CoverPages { get; set; }
    public HashSet<string> InfoTableAccessions { get; } = new(StringComparer.OrdinalIgnoreCase);

    // CUSIP → the exact security it identifies: the filer row plus the listed ticker when
    // the CUSIP belongs to one of the filer's SECONDARY listings (null = the primary or a
    // retired alias of it). The listing is part of the position's identity — GOOGL and
    // GOOG lines must never merge — so it rides the mapping from resolution to upsert.
    public Dictionary<string, CusipTarget> CusipMapping { get; set; } = [];
    public Dictionary<string, Guid> CikToHolderId { get; set; }

    // Summary-page other managers (the positions this filing reports on behalf of):
    // AccessionNumber → (SequenceNumber → manager identity). The sequence number is what a
    // position's OTHERMANAGER column points at.
    public Dictionary<string, Dictionary<int, OtherManagerIdentity>> OtherManagers { get; set; } =
    [];

    // Cover-page other managers (the managers who report FOR this filer — the opposite edge):
    // AccessionNumber → identities in filed order. The cover page carries no sequence numbers,
    // so nothing references these; they are stored for the relationship alone.
    public Dictionary<string, List<OtherManagerIdentity>> CoverPageOtherManagers { get; set; } = [];

    // For Schedule 13D/13G submissions only: AccessionNumber → tracked stock ids
    // of the issuer(s) the filing reports. A 13D/G covers a single issuer, so its
    // amendment delete must be scoped to that issuer rather than the holder's
    // whole (reportDate, filingType) slice.
    public Dictionary<string, HashSet<CusipTarget>> ScheduleAccessionTargets { get; set; } = [];

    // Stored stock prices: (CommonStockId, ListedTicker, ReportDate) → closing price. The
    // listing (null = primary series) is load-bearing: a sibling class trades at its own
    // price, and BRK-A priced at the BRK-B close is off by ~1500x with no guard firing.
    public Dictionary<(Guid, string, DateOnly), decimal> StockPrices { get; set; } = [];

    // CommonStockId → current primary ticker for every mapped stock. HoldingValueBasis needs it
    // to decide which splits belong to a position's own series: captured splits are attributed
    // to the primary's symbol, while legacy rows carry no attribution at all.
    public Dictionary<Guid, string> PrimaryTickers { get; set; } = [];

    // CommonStockId → current secondary tickers. HoldingValueBasis uses it to tell a split
    // attributed to a KNOWN sibling listing (moves nothing for the primary) from one carrying
    // a stale symbol after a primary rename (unknown basis — the row stays pending).
    public Dictionary<Guid, List<string>> SecondaryTickers { get; set; } = [];

    // CommonStockId → listed ticker → SEC fund series id. A split of another series of the same
    // trust cannot move a position's count (see RegisteredSeriesTickers).
    public Dictionary<
        Guid,
        IReadOnlyDictionary<string, string>
    > RegisteredSeriesByTicker { get; set; } = [];

    // Issuer size: CommonStockId → (shares outstanding, market capitalization). Used only to
    // reject a position larger than the company it is in (ImpossiblePositionGuard); a stock
    // missing here is simply not judged.
    public Dictionary<Guid, IssuerSize> IssuerSizes { get; set; } = [];

    // Splits per stock, needed to restate an as-filed share count onto the basis the stored price
    // series uses before the two are multiplied (see HoldingValueBasis). A stock missing here has
    // never split, so its count and price already share a basis.
    public Dictionary<Guid, List<StockSplit>> StockSplits { get; set; } = [];

    // (CommonStockId, ListedTicker, ReportDate) quarters whose other holders confirmed the price
    // basis the split-basis repair judges against, so a later filing of the quarter skips the query.
    public HashSet<(Guid, string, DateOnly)> CorroboratedSplitBasisQuarters { get; } = [];

    // Tally of derived-vs-filed value disagreements across this import. Advisory only — it changes
    // nothing that is stored, it just makes a units error loud instead of silent.
    public ValueBasisAudit ValueBasisAudit { get; } = new();

    // Positions the import had to leave out because their CUSIP matches no tracked stock,
    // accumulated per (CUSIP, quarter) so the whole data set is counted before anything is written.
    public Dictionary<
        (string Cusip, DateOnly ReportDate),
        UnmappedCusipTally
    > UnmappedCusips { get; } = [];

    // The filer's own declared totals per accession (summary-page tableEntryTotal /
    // tableValueTotal, value already era-normalised to dollars). Carried onto the filing rollup
    // so surfaces can state what the filing declares beside what this platform tracks.
    public Dictionary<string, (int? EntryTotal, long? ValueTotal)> SummaryPages { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    // Summary-page ISCONFIDENTIALOMITTED per accession, only where the cell is filled: true means the
    // filer left positions out under a confidential-treatment request.
    public Dictionary<string, bool> ConfidentialOmittedByAccession { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    // The filing whose unmapped CUSIPs are currently being collected, and the CUSIPs already
    // counted for it, so a position split across otherManager legs counts once (see
    // HoldingsImportService.RecordUnmappedCusip). Reset at each accession boundary.
    public string UnmappedCusipAccession { get; set; }

    public HashSet<string> UnmappedCusipsSeenInAccession { get; } = [];

    // Accessions whose rows outside their period of report were already swept this import.
    public HashSet<string> PeriodSweptAccessions { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Where a bulk data set import records committed accessions, and the ones an earlier,
/// interrupted import of the same archive committed. <see cref="Committed"/> is read once before
/// the walk, trimmed to each book's leading run of recorded filings, and never grows, so an
/// accession whose rows arrive in a second segment still flushes.
/// </summary>
internal sealed record DataSetCheckpoint(
    string FileName,
    int ParserVersion,
    string ArchiveFingerprint,
    IReadOnlySet<string> Committed
);
