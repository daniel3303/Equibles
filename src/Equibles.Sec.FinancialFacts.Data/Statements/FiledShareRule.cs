namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Why an SEC filing's IFRS weighted share count or earnings per share is in <see cref="Models.FinancialFactRefusal"/>:
/// the filing's own profit, and for a count another filing too, contradict the value as filed.
/// </summary>
public enum FiledShareRule
{
    /// <summary>An IFRS count proven a thousand or a million times off; the fact is stored at its real size.</summary>
    CorrectedShareCount = 1,

    /// <summary>A loss per share tagged without its sign; the fact is stored negated.</summary>
    CorrectedLossPerShare = 2,

    /// <summary>A positive figure beside a loss that does not add up to it; no fact is stored while that stands.</summary>
    UnprovenLossPerShare = 3,
}
