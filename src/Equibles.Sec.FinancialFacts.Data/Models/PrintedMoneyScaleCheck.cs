using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// The latest comparison of the unit a European inline report prints over its tables with the scale of its money tags.
/// It is a record only: no figure is corrected or withheld on it. It speaks of the content named by
/// <see cref="XbrlContentId"/>, so a check whose content is no longer the document's says nothing about the report now.
/// </summary>
public class PrintedMoneyScaleCheck
{
    /// <summary>Retry ceiling for <see cref="Attempts"/>.</summary>
    public const int MaxAttempts = 5;

    [Key]
    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>The stored report judged (<see cref="Document.XbrlContentId"/> at that time).</summary>
    public Guid XbrlContentId { get; set; }

    /// <summary>The rule that judged it; a newer one judges the report again.</summary>
    public int RuleVersion { get; set; }

    public PrintedMoneyScaleVerdict Verdict { get; set; }

    /// <summary>Why the report is silent or not judged; null for the other verdicts.</summary>
    public PrintedMoneyScaleReason? Reason { get; set; }

    /// <summary>
    /// The power of ten by which the page states more than the tags, 3 for a page in millions tagged as thousands and
    /// -3 for a page in whole units tagged as thousands. Zero unless the tags are contradicted.
    /// </summary>
    public int Factor { get; set; }

    /// <summary>The money figures the page shows, zeros left out.</summary>
    public int Figures { get; set; }

    /// <summary>Those whose table states one unit in the figure's own currency.</summary>
    public int Bound { get; set; }

    /// <summary>Those whose digits times that unit are the tagged value.</summary>
    public int Agreeing { get; set; }

    /// <summary>Those off by the most common factor of a thousand, a million or a billion.</summary>
    public int Contradicting { get; set; }

    /// <summary>
    /// The unit statements above the contradicting figures. A heading printed again where a table continues counts again.
    /// </summary>
    public int ContradictingStatements { get; set; }

    /// <summary>The contradicting figures at a date, as a balance sheet states them.</summary>
    public int ContradictingInstants { get; set; }

    /// <summary>The contradicting figures over a period, as income and cash flows are stated.</summary>
    public int ContradictingPeriods { get; set; }

    /// <summary>Printed examples with the report and unit counts on the first, whenever a supported factor disagrees.</summary>
    [Column(TypeName = "jsonb")]
    public string Examples { get; set; }

    /// <summary>
    /// Tries at this content by this rule without an outcome. Each is counted before it starts, so one that ends the
    /// process is counted too.
    /// </summary>
    public int Attempts { get; set; }

    public DateTime JudgedAt { get; set; }

    /// <summary>Terminal per-share observation for its own content and version. Null while pending.</summary>
    [Column(TypeName = "jsonb")]
    public string PerShare { get; set; }

    /// <summary>The rule that wrote <see cref="PerShare"/>, or null.</summary>
    public int? PerShareVersion { get; set; }

    /// <summary>The content the per-share observation or attempt belongs to.</summary>
    public Guid? PerShareContentId { get; set; }

    /// <summary>Money and per-share reads have independent retry budgets.</summary>
    public int PerShareAttempts { get; set; }
}
