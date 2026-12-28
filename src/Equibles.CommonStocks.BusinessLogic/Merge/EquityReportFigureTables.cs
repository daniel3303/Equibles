using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic.Merge;

/// <summary>
/// The tables whose rules declare report figures (<see cref="EquityReferenceRule.ReportFigures"/>), judged as one set
/// inside the merge's transaction: what is withdrawn, what stays in a governed range and who holds a figure at all.
/// </summary>
internal sealed class EquityReportFigureTables(
    EquiblesFinancialDbContext context,
    EquityReferencePolicy policy,
    EquityReferenceCatalog catalog
)
{
    private const string FinancialFactTable = "FinancialFact";
    private const string AccessionColumn = "AccessionNumber";
    private const string FormColumn = "Form";
    private const string PeriodEndColumn = "PeriodEnd";

    private readonly IReadOnlyList<string> _tables = policy
        .Rules.Where(rule => rule.ReportFigures)
        .Select(rule => rule.Table)
        .Order(StringComparer.Ordinal)
        .ToList();

    /// <summary>
    /// Why a declared table cannot be judged. Every merge asks, also one that withdraws nothing: rows whose issuer column
    /// the merge cannot follow would stay under the retired id. No statement names a table before this found none.
    /// </summary>
    public IReadOnlyList<string> Defects(EquityIssuerMergeRequest request)
    {
        var defects = new List<string>();
        foreach (var table in _tables)
        {
            if (catalog.Columns.All(column => column.Table != table))
            {
                // A host without the financial facts module has no such table. Its successor folds read none of its
                // figures unless they withdraw some.
                if (table == FinancialFactTable && request.SuccessorFold && !Withdraws(request))
                    continue;
                defects.Add(
                    $"{table} is declared as a report figure table but no such table exists."
                );
                continue;
            }
            // A generated owner is computed again from the row's other columns, so no merge can move it.
            Require(
                EquityIssuerMergeManager.IssuerColumnSuffix,
                "writable uuid",
                column => column.Type == "uuid" && !column.Generated
            );
            Require(AccessionColumn, "text", IsText);
            Require(FormColumn, "text", IsText);
            Require(PeriodEndColumn, "date", column => column.Type == "date");

            void Require(
                string name,
                string expected,
                Func<EquityReferenceCatalog.Column, bool> accepts
            )
            {
                var column = catalog.Columns.SingleOrDefault(row =>
                    row.Table == table && row.Name == name
                );
                if (column == null || !accepts(column))
                    defects.Add(
                        $"{table} is declared as a report figure table but has no {expected} column {name}."
                    );
            }
        }
        return defects;
    }

    /// <summary>Withdraws the retired rows the request names, each counted once however many prefixes and forms match it.</summary>
    public async Task Withdraw(
        EquityIssuerMergeRequest request,
        EquityIssuerMergeReport report,
        CancellationToken cancellationToken
    )
    {
        if (!Withdraws(request))
            return;
        // No bound withdraws every period; a bound leaves the later ones to follow the merge.
        var bound = request.SurvivorFiguresGovernThrough == null ? "" : " AND \"PeriodEnd\" <= {3}";
        foreach (var table in _tables)
        {
            var sql =
                $"DELETE FROM {Sql(table)} WHERE \"EquityIssuerId\" = {{0}}"
                + " AND (EXISTS (SELECT 1 FROM unnest({1}) AS named(prefix) WHERE starts_with(\"AccessionNumber\", named.prefix))"
                + " OR \"Form\" = ANY({2}))"
                + bound;
            List<object> values =
            [
                request.RetiredIssuerId,
                request.WithdrawnFactPrefixes.ToArray(),
                request.WithdrawnFactForms.ToArray(),
            ];
            if (request.SurvivorFiguresGovernThrough is { } through)
                values.Add(through);
            var rows = await context.Database.ExecuteSqlRawAsync(sql, values, cancellationToken);
            if (rows == 0)
                continue;
            report.WithdrawnFacts += rows;
            report.Withdrawals.Add(new EquityFigureWithdrawal(table, rows));
        }
    }

    public Task<bool> HoldsAny(Guid issuerId, CancellationToken cancellationToken) =>
        AnyTable("\"EquityIssuerId\" = {0}", [issuerId], cancellationToken);

    /// <summary>Whether a figure of the range is left; an undated one cannot be shown to lie after it.</summary>
    public Task<bool> HoldsAnyThrough(
        Guid issuerId,
        DateOnly through,
        CancellationToken cancellationToken
    ) =>
        AnyTable(
            "\"EquityIssuerId\" = {0} AND (\"PeriodEnd\" <= {1} OR \"PeriodEnd\" IS NULL)",
            [issuerId, through],
            cancellationToken
        );

    public bool AnyMoved(EquityIssuerMergeReport report) =>
        report.Changes.Any(change =>
            change.Moved > 0
            && change.Column == EquityIssuerMergeManager.IssuerColumnSuffix
            && _tables.Contains(change.Table, StringComparer.Ordinal)
        );

    private async Task<bool> AnyTable(
        string condition,
        object[] values,
        CancellationToken cancellationToken
    )
    {
        foreach (var table in _tables)
        {
            var sql = $"SELECT EXISTS (SELECT 1 FROM {Sql(table)} WHERE {condition}) AS \"Value\"";
            if (
                await context.Database.SqlQueryRaw<bool>(sql, values).SingleAsync(cancellationToken)
            )
                return true;
        }
        return false;
    }

    private static bool Withdraws(EquityIssuerMergeRequest request) =>
        request.WithdrawnFactPrefixes.Count > 0 || request.WithdrawnFactForms.Count > 0;

    // EF reads a raw statement as a format string, so a brace in a name is doubled as well.
    private static string Sql(string table) =>
        EquityReferenceRekeyer
            .Quote(table)
            .Replace("{", "{{", StringComparison.Ordinal)
            .Replace("}", "}}", StringComparison.Ordinal);

    // An array carries its element's name as well: character varying(64)[].
    private static bool IsText(EquityReferenceCatalog.Column column) =>
        column.Type is "text" or "character varying"
        || (
            column.Type.StartsWith("character varying(", StringComparison.Ordinal)
            && column.Type.EndsWith(')')
        );
}
