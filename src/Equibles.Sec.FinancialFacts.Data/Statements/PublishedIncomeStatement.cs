using System.Text.RegularExpressions;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One stored income statement of the whole company with the filing it was read from, as
/// <see cref="BankStatedTotals"/> judges it. What the statement says of its filing and what the filing's own document
/// says stay apart, since both have to agree.
/// </summary>
public sealed record PublishedIncomeStatement(
    Guid EquityIssuerId,
    string AccessionNumber,
    DocumentType Form,
    DateOnly FiledDate,
    DateOnly PrimaryPeriodEnd,
    string Title,
    string Currency,
    long Scale,
    PublishedIncomeStatement.SourceFiling Filing,
    ReportedStatementPayload Payload
)
{
    // A consolidated title must identify that scope as a word. An unconsolidated or mixed title proves nothing.
    private static readonly Regex ConsolidatedTitle = new(
        @"^\s*(?:(?:unaudited|audited|condensed)\s+)*consolidated\b(?!\s+(?:and|or)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    /// <summary>The filing's document, as the filings themselves are stored.</summary>
    public sealed record SourceFiling(
        Guid DocumentId,
        Guid EquityIssuerId,
        string AccessionNumber,
        DocumentType Form,
        DateOnly FiledDate,
        DateOnly PeriodEnd
    );

    /// <summary>Whether the statement is the consolidated one of a quarterly or annual report, dated as its document is.</summary>
    internal bool IsOfItsReport =>
        (Form == DocumentType.TenQ || Form == DocumentType.TenK)
        && Title != null
        && ConsolidatedTitle.IsMatch(Title)
        && !string.IsNullOrEmpty(AccessionNumber)
        && Filing.EquityIssuerId == EquityIssuerId
        && Filing.AccessionNumber == AccessionNumber
        && Filing.Form == Form
        && Filing.FiledDate == FiledDate
        && Filing.PeriodEnd == PrimaryPeriodEnd;
}
