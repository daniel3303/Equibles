namespace Equibles.Core.Contracts;

/// <summary>Whether a dividend belongs to the payer's normal schedule, as a source states it.</summary>
public enum DividendType
{
    /// <summary>No source states it, or what is stated does not settle it.</summary>
    Unknown,

    /// <summary>Part of the payer's normal schedule; the amount can vary.</summary>
    Regular,

    /// <summary>Paid outside the normal schedule, in whole.</summary>
    Special,

    /// <summary>A regular and a special payment on one ex-date, held as one amount.</summary>
    Mixed,
}
