using System.Collections;
using System.Reflection;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// Runs the Company Facts quality filter of whichever commit this tool was built against. The
/// filter is internal, and a base commit grants this tool no access to it, so it is found by name
/// and called by reflection; the facts it refuses are returned as indexes into the filer's facts.
/// </summary>
public static class QualityFilterReplay
{
    private const string FilterTypeName =
        "Equibles.Sec.FinancialFacts.HostedService.Services.FinancialFactImportQualityFilter";

    private static readonly MethodInfo Apply =
        typeof(FinancialFactsImportService)
            .Assembly.GetType(FilterTypeName, throwOnError: true)!
            .GetMethod("Apply", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"{FilterTypeName}.Apply was not found.");

    public static int[] Rejected(Filer filer)
    {
        if (filer.Facts.Count == 0)
            return [];

        var conceptIds = filer.ConceptIds.ToDictionary(pair => pair.Key, pair => pair.Value);
        object[] arguments = Apply.GetParameters().Length switch
        {
            1 => [filer.Facts],
            2 => [filer.Facts, conceptIds],
            var count => throw new InvalidOperationException(
                $"{FilterTypeName}.Apply takes {count} parameters; this replay passes the facts and their concept ids."
            ),
        };
        var result = Apply.Invoke(null, arguments)!;
        var rejected = (IEnumerable)(
            result.GetType().GetProperty("Rejected")?.GetValue(result)
            ?? throw new InvalidOperationException(
                $"{FilterTypeName}.Apply returned no Rejected list."
            )
        );

        var index = new Dictionary<FinancialFact, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < filer.Facts.Count; i++)
            index[filer.Facts[i]] = i;

        return rejected.Cast<FinancialFact>().Select(f => index[f]).Order().ToArray();
    }
}
