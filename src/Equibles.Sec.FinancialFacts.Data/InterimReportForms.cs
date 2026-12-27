using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data;

/// <summary>
/// The forms an interim report of a company without 10-Qs comes on: the 6-K, the figures read from
/// its statement table included, and the national half-year reports a host collects beside SEC
/// filings. Such a host registers its own; without a registration only 6-Ks count.
/// </summary>
public sealed class InterimReportForms
{
    public static readonly InterimReportForms SixKOnly = new();

    private readonly HashSet<DocumentType> _national;

    public InterimReportForms(params DocumentType[] national)
    {
        _national = [.. national];
        All =
        [
            DocumentType.SixK,
            DocumentType.SixKa,
            StatementTableForms.SixK,
            StatementTableForms.SixKa,
            .. national,
        ];
    }

    /// <summary>Every such form as a fact stores it, for a query.</summary>
    public IReadOnlyList<DocumentType> All { get; }

    public bool IsNational(DocumentType form) => form != null && _national.Contains(form);

    public bool Contains(DocumentType form) => form != null && All.Contains(form);
}
