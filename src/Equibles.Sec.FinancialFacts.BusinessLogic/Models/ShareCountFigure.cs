namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>One consolidated US GAAP or cover page figure of one filing, as filed.</summary>
public sealed record ShareCountFigure(
    string Tag,
    string Unit,
    DateOnly Start,
    DateOnly End,
    decimal Value,
    int? Decimals,
    string Accession,
    DateOnly Filed
);
