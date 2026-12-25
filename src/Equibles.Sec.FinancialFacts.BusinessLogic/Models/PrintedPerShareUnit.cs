namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>The unit a report prints a per-share figure in, where the page binds one to that figure.</summary>
public enum PrintedPerShareUnit
{
    /// <summary>None is printed, or the page does not tell which figure it belongs to.</summary>
    None,

    /// <summary>Pence or cents.</summary>
    Minor,

    /// <summary>The main unit of the currency, also where a minor one is printed beside it.</summary>
    Main,
}
