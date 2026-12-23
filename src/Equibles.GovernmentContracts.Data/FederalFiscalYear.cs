namespace Equibles.GovernmentContracts.Data;

/// <summary>The United States government's fiscal year, named for the calendar year it ends in: 2025 runs from 1 October 2024 to 30 September 2025.</summary>
public static class FederalFiscalYear
{
    public static int Of(DateOnly date) => date.Month >= 10 ? date.Year + 1 : date.Year;

    public static DateOnly Start(int fiscalYear) => new(fiscalYear - 1, 10, 1);

    public static DateOnly End(int fiscalYear) => new(fiscalYear, 9, 30);
}
