using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Congress.Data.Models;

/// <summary>
/// Marks one source filing as fully ingested so sync cycles never re-download
/// it. A row is written after its data is committed or its paper filing is
/// identified. Fetch and parse failures leave the filing eligible for retry.
/// A parser version bump can reopen recorded filings.
/// </summary>
[Index(nameof(Kind), nameof(SourceId), IsUnique = true)]
public class CongressionalFilingRecord
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public CongressionalFilingKind Kind { get; set; }

    // House: the DocID from the yearly FD index; Senate: the eFD report GUID.
    [Required]
    [MaxLength(128)]
    public string SourceId { get; set; }

    public DateOnly FilingDate { get; set; }

    // Number of transactions or schedule lines extracted. Interpret with Verdict:
    // a paper filing or older ledger row can have zero items without a known trade count.
    public int ItemCount { get; set; }

    public CongressionalFilingVerdict Verdict { get; set; }

    /// <summary>
    /// The parser generation that produced this row's data. A lane that starts
    /// extracting new fields raises its current version, which demotes every
    /// older row to "not yet ingested" so the filing is re-fetched and re-parsed
    /// — the same effect as deleting the row, without a manual sweep. Lanes that
    /// have never bumped it stay at 0 and are unaffected.
    /// </summary>
    public int ParserVersion { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
