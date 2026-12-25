using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.TestSupport;

/// <summary>
/// Consolidated income figures of seven foreign issuers, each version filed from 2023 at the earliest to 23 December
/// 2026, as stored from SEC Company Facts and, for KE Holdings, from the statement tables of its 6-Ks. HSBC, Sanofi and
/// Nanobiotix report half-years; Diversified Energy and Chaince Digital did until they moved to 10-Qs; UBS states
/// quarters beside its half-year in every report but that of 2026; KE Holdings reports quarters, and one of its 6-Ks
/// states six months only, for its cash flow.
/// </summary>
internal sealed class RecordedHalfYears
{
    public List<FinancialConcept> Concepts { get; } = [];
    public List<FinancialFact> Facts { get; } = [];

    /// <param name="company">The issuer's name in the recording.</param>
    /// <param name="filedBy">The last filing day to include, for a reader of a past day.</param>
    /// <param name="issuerId">The issuer the facts belong to.</param>
    public static RecordedHalfYears Of(
        string company,
        string filedBy = null,
        Guid issuerId = default
    )
    {
        var recorded = new RecordedHalfYears();
        var lastDay = filedBy == null ? DateOnly.MaxValue : Day(filedBy);
        var path = Path.Combine(
            AppContext.BaseDirectory,
            "TestAssets",
            "Sec",
            "HalfYears",
            "recorded.csv"
        );
        // Company,Taxonomy,Tag,Unit,PeriodStart,PeriodEnd,Value,FiscalYear,FiscalPeriod,Form,AccessionNumber,FiledDate
        foreach (var row in File.ReadLines(path).Select(line => line.Split(',')))
            if (row[0] == company && Day(row[11]) <= lastDay)
                recorded.Facts.Add(
                    new FinancialFact
                    {
                        EquityIssuerId = issuerId,
                        FinancialConceptId = recorded
                            .Concept(Enum.Parse<FactTaxonomy>(row[1]), row[2])
                            .Id,
                        Unit = row[3],
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = Day(row[4]),
                        PeriodEnd = Day(row[5]),
                        Value = decimal.Parse(row[6], CultureInfo.InvariantCulture),
                        FiscalYear = int.Parse(row[7], CultureInfo.InvariantCulture),
                        FiscalPeriod = Enum.Parse<SecFiscalPeriod>(row[8]),
                        Form =
                            row[9] == StatementTableForms.SixK.Value
                                ? StatementTableForms.SixK
                                : DocumentType.FromValue(row[9]),
                        Source =
                            row[9] == StatementTableForms.SixK.Value
                                ? FinancialFactSource.ReportedStatement
                                : FinancialFactSource.CompanyFacts,
                        AccessionNumber = row[10],
                        FiledDate = Day(row[11]),
                    }
                );
        return recorded;
    }

    private FinancialConcept Concept(FactTaxonomy taxonomy, string tag)
    {
        var concept = Concepts.Find(c => c.Taxonomy == taxonomy && c.Tag == tag);
        if (concept == null)
            Concepts.Add(
                concept = new FinancialConcept
                {
                    Id = Guid.NewGuid(),
                    Taxonomy = taxonomy,
                    Tag = tag,
                    Label = tag,
                }
            );
        return concept;
    }

    private static DateOnly Day(string text) =>
        DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
