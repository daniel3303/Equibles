using System.ComponentModel.DataAnnotations;

namespace Equibles.Finra.Data.Models;

/// <summary>
/// A settlement date FINRA has published short interest for. The import finds dates only before the
/// first stored one and after the last, so a date between them whose rows were all refused or
/// withdrawn would never be read again without this record. It says nothing about which rows exist, so
/// nothing but the import reads it, and a date stays once recorded.
/// </summary>
public class ShortInterestSettlement
{
    [Key]
    public DateOnly SettlementDate { get; set; }
}
