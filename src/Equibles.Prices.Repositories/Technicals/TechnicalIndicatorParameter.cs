namespace Equibles.Prices.Repositories.Technicals;

public sealed record TechnicalIndicatorParameter(
    string Name,
    string Description,
    decimal Default,
    decimal Min,
    decimal Max,
    bool WholeNumber = true
);
