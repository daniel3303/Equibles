using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.FinancialFactsReplay;

/// <summary>What one filer's share counts are judged on, and the form of each accession.</summary>
public sealed record FilerCounts(
    long Cik,
    string Name,
    List<ShareCountFigure> Figures,
    Dictionary<string, string> Forms
);
