using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.Data;

// The kinds of a dividend row as the names a reader or another install exchanges: one per kind, in the enum's order.
public static class CashDividendKindNames
{
    private static readonly CashDividendKinds[] Each =
    [
        .. Enum.GetValues<CashDividendKinds>().Where(kind => kind != CashDividendKinds.None),
    ];

    // The kinds that hand capital back; the rest are income.
    public const CashDividendKinds ReturnsOfCapital =
        CashDividendKinds.Amortization | CashDividendKinds.CapitalReduction;

    public static IReadOnlyList<CashDividendKinds> Split(CashDividendKinds kinds) =>
        [.. Each.Where(kind => kinds.HasFlag(kind))];

    // The enum member names, stable across versions.
    public static List<string> Names(CashDividendKinds kinds) =>
        [.. Split(kinds).Select(kind => kind.ToString())];

    public static List<string> Labels(CashDividendKinds kinds) =>
        [
            .. Split(kinds)
                .Select(kind =>
                    typeof(CashDividendKinds)
                        .GetField(kind.ToString())
                        ?.GetCustomAttribute<DisplayAttribute>()
                        ?.Name
                    ?? kind.ToString()
                ),
        ];

    // The kinds a list of names states; none when any name is unknown, since a kind this version cannot read may be
    // one that returns capital.
    public static CashDividendKinds Parse(IEnumerable<string> names)
    {
        var kinds = CashDividendKinds.None;
        foreach (var name in names ?? [])
        {
            if (
                !Enum.TryParse<CashDividendKinds>(name, ignoreCase: true, out var kind)
                || !Each.Contains(kind)
            )
                return CashDividendKinds.None;
            kinds |= kind;
        }
        return kinds;
    }
}
