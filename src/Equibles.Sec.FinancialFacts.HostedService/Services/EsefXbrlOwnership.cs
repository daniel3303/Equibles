using System.Linq.Expressions;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

internal static class EsefXbrlOwnership
{
    // European XBRL rows written before source tracking were stamped Company Facts.
    internal static readonly FinancialFactSource[] StructuredSources =
    [
        FinancialFactSource.FilingXbrl,
        FinancialFactSource.CompanyFacts,
    ];

    internal static readonly Expression<Func<FinancialFact, bool>> Fact = row =>
        StructuredSources.Contains(row.Source) && DocumentType.Esef.Contains(row.Form);

    internal static readonly Expression<Func<FinancialFactRefusal, bool>> Refusal = row =>
        StructuredSources.Contains(row.Source) && DocumentType.Esef.Contains(row.Form);
}
