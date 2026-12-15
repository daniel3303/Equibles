using System.Collections;
using System.Reflection;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// Runs what a Company Facts import refuses at whichever commit this tool was built against: the balance-sheet
/// evaluator first, where the commit has one, then the quality filter without the balances it refused. Both are found
/// by name and called by reflection, since a base commit may lack the evaluator and grants this tool no access to the
/// filter; the facts refused are returned as indexes into the filer's facts.
/// </summary>
public static class QualityFilterReplay
{
    private const string ServicesNamespace = "Equibles.Sec.FinancialFacts.HostedService.Services";
    private const string FilterTypeName = $"{ServicesNamespace}.FinancialFactImportQualityFilter";
    private const string GateTypeName = $"{ServicesNamespace}.BalanceSheetRefusalGate";

    private const BindingFlags AnyStatic =
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Assembly Importer = typeof(FinancialFactsImportService).Assembly;

    private static readonly MethodInfo Apply =
        Importer.GetType(FilterTypeName, throwOnError: true)!.GetMethod("Apply", AnyStatic)
        ?? throw new InvalidOperationException($"{FilterTypeName}.Apply was not found.");

    // The evaluator and the filter as the import runs them; none before the importer had an evaluator.
    private static readonly MethodInfo JudgeImport = Importer
        .GetType(GateTypeName)
        ?.GetMethod("JudgeImport", AnyStatic);

    public static int[] Rejected(Filer filer)
    {
        if (filer.Facts.Count == 0)
            return [];

        var conceptIds = filer.ConceptIds.ToDictionary(pair => pair.Key, pair => pair.Value);
        var result = JudgeImport != null ? Judged(filer, conceptIds) : Filtered(filer, conceptIds);
        var rejected = (IEnumerable)(
            result.GetType().GetProperty("Rejected")?.GetValue(result)
            ?? throw new InvalidOperationException($"{FilterTypeName} returned no Rejected list.")
        );

        var index = new Dictionary<FinancialFact, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < filer.Facts.Count; i++)
            index[filer.Facts[i]] = i;

        return rejected.Cast<FinancialFact>().Select(f => index[f]).Order().ToArray();
    }

    private static object Filtered(
        Filer filer,
        Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds
    )
    {
        object[] arguments = Apply.GetParameters().Length switch
        {
            1 => [filer.Facts],
            2 => [filer.Facts, conceptIds],
            var count => throw new InvalidOperationException(
                $"{FilterTypeName}.Apply takes {count} parameters; this replay passes the facts and their concept ids."
            ),
        };
        return Apply.Invoke(null, arguments)!;
    }

    private static object Judged(
        Filer filer,
        Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds
    )
    {
        var judgement = JudgeImport.Invoke(
            null,
            [
                filer.Facts,
                conceptIds,
                conceptIds.ToDictionary(concept => concept.Value, concept => concept.Key),
                Array.Empty<FinancialFact>(),
            ]
        )!;
        return judgement.GetType().GetProperty("Quality")!.GetValue(judgement)!;
    }
}
