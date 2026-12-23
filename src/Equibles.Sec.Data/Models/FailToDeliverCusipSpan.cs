using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// The first and last settlement dates on which the SEC fails archive pairs one symbol with one
/// CUSIP. The listed-CUSIP sweep widens it file by file and copies it onto the matching listed-CUSIP
/// claims only once it has read the whole archive, so no claim carries a half-read stretch and a
/// claim recorded later still gets the dates of files read before it existed.
/// </summary>
[PrimaryKey(nameof(Cusip), nameof(Symbol))]
public class FailToDeliverCusipSpan
{
    [MaxLength(9)]
    public string Cusip { get; set; }

    /// <summary>The symbol upper-cased with every character but A-Z and 0-9 removed, so "BRK.B"
    /// in the archive and a claim's "BRK-B" meet as "BRKB".</summary>
    [MaxLength(32)]
    public string Symbol { get; set; }

    public DateOnly FirstSettledOn { get; set; }

    public DateOnly LastSettledOn { get; set; }

    /// <summary>A symbol as <see cref="Symbol"/> keys it, matching the claim-side
    /// <c>regexp_replace</c> that dates claims.</summary>
    public static string SymbolKey(string symbol) =>
        string.Concat(
            symbol.ToUpperInvariant().Where(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
        );
}
