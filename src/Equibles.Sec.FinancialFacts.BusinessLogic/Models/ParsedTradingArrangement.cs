namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// One insider trading arrangement a quarterly or annual report says a director or officer adopted
/// or terminated in the period (Regulation S-K Item 408(a)), read from the report's own tags.
/// A value the report does not state, or states twice with different values, is null.
/// </summary>
public class ParsedTradingArrangement
{
    /// <summary>The individual's name, as the report first states it for that tagged individual.</summary>
    public string IndividualName { get; init; }

    public string IndividualTitle { get; init; }

    /// <summary>SEC CIK of the registrant whose context states the arrangement, as the report writes it.</summary>
    public string FilerCik { get; init; }

    public bool Rule10b51Adopted { get; init; }

    public bool NonRule10b51Adopted { get; init; }

    public bool Rule10b51Terminated { get; init; }

    public bool NonRule10b51Terminated { get; init; }

    public DateOnly? AdoptionDate { get; init; }

    public DateOnly? TerminationDate { get; init; }

    public DateOnly? ExpirationDate { get; init; }

    public int? DurationDays { get; init; }

    /// <summary>Aggregate number of securities the arrangement covers.</summary>
    public decimal? SecuritiesAmount { get; init; }

    /// <summary>The report's own description of the arrangement's material terms, as plain text.</summary>
    public string Terms { get; init; }
}
