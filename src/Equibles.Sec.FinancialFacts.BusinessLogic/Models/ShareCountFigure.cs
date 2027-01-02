using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>One consolidated US GAAP or cover page figure of one filing, as filed.</summary>
/// <param name="Decimals">The filed precision, as <see cref="FinancialFacts.Data.Models.FinancialFact.Decimals"/>.</param>
/// <param name="IsAmendment">Its filing amends another one.</param>
public sealed record ShareCountFigure(
    string Tag,
    string Unit,
    FactPeriodType PeriodType,
    DateOnly Start,
    DateOnly End,
    decimal Value,
    int? Decimals,
    string Accession,
    DateOnly Filed,
    bool IsAmendment = false
)
{
    /// <summary>It counts one day. A span never does, whatever day it ends on.</summary>
    public bool IsInstant => PeriodType == FactPeriodType.Instant && Start == End;
}
