using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>Whose number it was before the issuer took the symbol over, for a number refused as another registrant's.</summary>
/// <param name="IsStatedByAnother">An issuer that does not file as that company stated the symbol too.</param>
public sealed record OtherRegistrant(NamedPredecessor Named, bool IsStatedByAnother)
{
    /// <summary>How <see cref="UnrecordedVerdict.Path"/> begins when the number continues on its own symbol.</summary>
    public const string SameSymbolPath = "same symbol";

    /// <summary>The refusals that say the number was another registrant's.</summary>
    public static IReadOnlyList<CusipHandoverReason> Refusals { get; } =
    [CusipHandoverReason.OtherRegistrant, CusipHandoverReason.OwnershipFilersNameOther];

    public bool IsConfirmed => Named.IsCorroborated && !IsStatedByAnother;

    /// <summary>
    /// Refused as another registrant's, on the symbol the issuer still has. The rule gives neither
    /// reason to a number whose issuer filed a notice of succession.
    /// </summary>
    public static bool IsRefusedAsOther(UnrecordedVerdict verdict) =>
        verdict.Outcome == CusipHandoverOutcome.Refused
        && Refusals.Contains(verdict.Reason)
        && verdict.Path?.StartsWith(SameSymbolPath, StringComparison.Ordinal) == true;

    /// <param name="ciks">The CIKs that count as the issuer's own at the number.</param>
    /// <param name="filesAs">Whether an issuer files under a CIK.</param>
    public static OtherRegistrant Read(
        IReadOnlyCollection<OwnershipFiling> filings,
        DateOnly last,
        IReadOnlySet<string> ciks,
        IEnumerable<Guid> statedBy,
        Func<Guid, string, bool> filesAs
    )
    {
        var named = NamedPredecessor.Read(filings, last, ciks);
        return new(
            named,
            named.Company != null && statedBy.Any(issuer => !filesAs(issuer, named.Company))
        );
    }

    /// <summary>The other issuers that stated the symbol while the number traded under it.</summary>
    public static IReadOnlyList<Guid> StatedBy(
        SymbolStatements statements,
        CusipSpanArchive archive,
        Guid issuerId,
        string cusip,
        string symbol
    )
    {
        var under = archive.OfCusip(cusip).Where(span => span.Symbol == symbol).ToList();
        if (under.Count == 0)
            return [];
        var (first, last) = (under.Min(span => span.First), under.Max(span => span.Last));
        return statements
            .Others(issuerId, symbol)
            .Where(other => other.FiledOn.Any(date => date >= first && date <= last))
            .Select(other => other.IssuerId)
            .ToList();
    }

    /// <summary>
    /// The issuer's own CIKs and those it inherited along the proven numbers that follow on the same
    /// symbol: a filer that names one of them names the issuer.
    /// </summary>
    /// <param name="proven">The issuer's proven numbers.</param>
    /// <param name="next">The number after the one judged.</param>
    public static IReadOnlySet<string> CiksAt(
        IReadOnlySet<string> ownCiks,
        IEnumerable<ProvenStep> proven,
        string next
    )
    {
        var steps = proven.ToDictionary(step => step.Cusip, StringComparer.Ordinal);
        var ciks = ownCiks.ToHashSet(StringComparer.Ordinal);
        while (next != null && steps.Remove(next, out var step))
        {
            if (step.PredecessorCik != null)
                ciks.Add(step.PredecessorCik);
            next =
                step.Path?.StartsWith(SameSymbolPath, StringComparison.Ordinal) == true
                    ? step.NextCusip
                    : null;
        }
        return ciks;
    }

    public sealed record ProvenStep(
        string Cusip,
        string NextCusip,
        string Path,
        string PredecessorCik
    );
}
