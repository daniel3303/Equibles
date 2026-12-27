using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class PrintedMoneyScaleCheckRepository : BaseRepository<PrintedMoneyScaleCheck>
{
    public PrintedMoneyScaleCheckRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<PrintedMoneyScaleCheck> GetByDocumentId(Guid documentId) =>
        GetAll().Where(check => check.DocumentId == documentId);

    /// <summary>
    /// European inline reports whose present content this rule version has not settled. An SEC filing or an xBRL-JSON
    /// copy is never one. A report over the size limit or past the time limit is settled; another failure is tried again
    /// up to the ceiling.
    /// </summary>
    public IQueryable<Document> GetPending(int ruleVersion) =>
        DbContext
            .Set<Document>()
            .Where(document =>
                (
                    document.DocumentType == DocumentType.EsefAnnualReport
                    || document.DocumentType == DocumentType.EsefReport
                )
                && document.XbrlStatus == XbrlCaptureStatus.Captured
                && (document.XbrlType == null || document.XbrlType == XbrlType.InlineIxbrl)
                && document.XbrlContentId != null
                && !DbContext
                    .Set<PrintedMoneyScaleCheck>()
                    .Any(check =>
                        check.DocumentId == document.Id
                        && check.RuleVersion >= ruleVersion
                        && check.XbrlContentId == document.XbrlContentId
                        && (
                            check.Verdict != PrintedMoneyScaleVerdict.NotJudged
                            || check.Reason == PrintedMoneyScaleReason.TooLarge
                            || check.Reason == PrintedMoneyScaleReason.TimedOut
                            || check.Attempts >= PrintedMoneyScaleCheck.MaxAttempts
                        )
                    )
            );

    /// <summary>
    /// The pending reports: those of <paramref name="first"/> before the rest, each group newest first. One that failed
    /// goes behind them all, or a few unreadable reports would hold every batch.
    /// </summary>
    public IQueryable<Document> GetOrderedPending(int ruleVersion, IReadOnlyCollection<Guid> first)
    {
        var ids = first.ToList();
        return GetPending(ruleVersion)
            .OrderBy(document =>
                DbContext
                    .Set<PrintedMoneyScaleCheck>()
                    .Any(check =>
                        check.DocumentId == document.Id
                        && check.RuleVersion >= ruleVersion
                        && check.XbrlContentId == document.XbrlContentId
                    )
            )
            .ThenByDescending(document => ids.Contains(document.Id))
            .ThenByDescending(document => document.ReportingDate)
            .ThenBy(document => document.Id);
    }

    /// <summary>The IFRS concept of total assets, which nearly every report states once per date.</summary>
    public IQueryable<Guid> GetTotalAssetsConcepts() =>
        DbContext
            .Set<FinancialConcept>()
            .Where(concept => concept.Taxonomy == FactTaxonomy.IfrsFull && concept.Tag == "Assets")
            .Select(concept => concept.Id);

    /// <summary>The total assets European reports state for the whole company, as stored.</summary>
    public IQueryable<FinancialFact> GetTotalAssets(IReadOnlyCollection<Guid> assetsConcepts)
    {
        // The concepts come first: the index of the facts takes a list of them and not a condition on their names.
        var concepts = assetsConcepts.ToList();
        return DbContext
            .Set<FinancialFact>()
            .Where(fact =>
                concepts.Contains(fact.FinancialConceptId)
                && fact.DimensionsKey == ""
                && fact.DocumentId != null
                && fact.Value > 0
                && (
                    fact.Form == DocumentType.EsefAnnualReport
                    || fact.Form == DocumentType.EsefReport
                )
            );
    }
}
