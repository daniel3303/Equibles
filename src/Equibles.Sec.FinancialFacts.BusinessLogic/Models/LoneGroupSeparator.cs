namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// A text whose one separator groups three digits under its declared format, and would be the decimal separator under
/// the other one: the reading is a thousand times off if the filer declared the wrong format.
/// </summary>
public enum LoneGroupSeparator
{
    None,

    /// <summary><c>3,841</c> filed as dot-decimal: how a thousands figure is printed.</summary>
    AfterDigits,

    /// <summary><c>0,818</c> filed as dot-decimal: no thousands figure is printed with a leading zero.</summary>
    AfterZero,
}
