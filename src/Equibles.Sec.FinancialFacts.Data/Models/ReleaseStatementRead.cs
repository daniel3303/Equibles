using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// One reading of an earnings release for statement figures: the processed marker, kept whether
/// or not the release yielded any, so the lane reads each release once per matcher version.
/// </summary>
[Index(nameof(DocumentId), IsUnique = true)]
public class ReleaseStatementRead
{
    /// <summary>
    /// Version of the figure matching rule a new reading records; a rule change that can place or
    /// withdraw a figure needs a new version.
    /// </summary>
    public const int CurrentMatcherVersion = 2;

    /// <summary>
    /// The oldest version whose readings stand as they are. Raising it re-reads every release of an
    /// older version still inside the lane's window, which can change the figures it already serves.
    /// </summary>
    public const int StandingMatcherVersion = 1;

    /// <summary>
    /// Version of the rule that reads the stated fourth quarter. Raising it reads that quarter again
    /// from every release in the lane's longer window and leaves the statement figures as they are.
    /// </summary>
    public const int CurrentStatedQuarterVersion = 1;

    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>Zero where only the stated quarter was read, so no figure was looked for.</summary>
    public int MatcherVersion { get; set; }

    /// <summary>Zero until the stated fourth quarter is read.</summary>
    public int StatedQuarterVersion { get; set; }

    public int FigureCount { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;

    public virtual List<ReleaseStatementFigure> Figures { get; set; } = [];

    /// <summary>The fourth quarter a year-end release states, or null.</summary>
    public virtual ReleaseStatedQuarter StatedQuarter { get; set; }
}
