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

    private IQueryable<Document> Eligible() =>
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
            );

    /// <summary>
    /// European inline reports whose present content this rule version has not settled. An SEC filing or an xBRL-JSON
    /// copy is never one. A report over the size limit or past the time limit is settled; another failure is tried again
    /// up to the ceiling.
    /// </summary>
    public IQueryable<Document> GetPending(int ruleVersion) =>
        Eligible()
            .Where(document =>
                !DbContext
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

    // A claim needs readable money evidence both before and after the file read. The retry ceiling only
    // applies when starting another attempt, since the fifth claim may still succeed.
    public IQueryable<PrintedMoneyScaleCheck> ReadableMoney(int moneyVersion)
    {
        var eligible = Eligible();
        return GetAll()
            .Where(check =>
                check.RuleVersion >= moneyVersion
                && check.Verdict != PrintedMoneyScaleVerdict.NotJudged
                && eligible.Any(document =>
                    document.Id == check.DocumentId && document.XbrlContentId == check.XbrlContentId
                )
            );
    }

    public IQueryable<PrintedMoneyScaleCheck> PendingPerShare(int moneyVersion, int version) =>
        ReadableMoney(moneyVersion)
            .Where(check =>
                check.PerShareContentId != check.XbrlContentId
                || check.PerShareVersion == null
                || check.PerShareVersion < version
                || (
                    check.PerShareVersion == version
                    && check.PerShare == null
                    && check.PerShareAttempts < PrintedMoneyScaleCheck.MaxAttempts
                )
            );

    /// <summary>
    /// Both checks share one selection. A recorded failure belongs only to its own content and rule.
    /// </summary>
    public IQueryable<PrintedScaleWork> GetOrderedPending(
        int ruleVersion,
        IReadOnlyCollection<Guid> first,
        int? perShareVersion = null
    )
    {
        var ids = first.ToList();
        var checks = GetAll();
        var pending = GetPending(ruleVersion)
            .Select(document => new
            {
                document.Id,
                ContentId = document.XbrlContentId.Value,
                document.ReportingDate,
                PerShare = false,
                Attempts = checks.Any(check =>
                        check.DocumentId == document.Id
                        && check.RuleVersion >= ruleVersion
                        && check.XbrlContentId == document.XbrlContentId
                    )
                        ? 1
                        : 0,
            });
        if (perShareVersion is { } version)
        {
            var shares = PendingPerShare(ruleVersion, version)
                .Select(check => new
                {
                    Id = check.DocumentId,
                    ContentId = check.XbrlContentId,
                    check.Document.ReportingDate,
                    PerShare = true,
                    Attempts =
                        check.PerShareContentId == check.XbrlContentId
                        && check.PerShareVersion == version
                            ? check.PerShareAttempts
                            : 0,
                });
            pending = pending.Concat(shares);
        }
        return pending
            .OrderBy(item => item.Attempts > 0)
            .ThenBy(item => item.PerShare)
            .ThenByDescending(item => !item.PerShare && ids.Contains(item.Id))
            .ThenByDescending(item => item.ReportingDate)
            .ThenBy(item => item.Id)
            .Select(item => new PrintedScaleWork(
                item.Id,
                item.ContentId,
                item.PerShare ? item.Attempts + 1 : null
            ));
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

/// <summary>Null attempt selects money. Otherwise the attempt is the proposed per-share claim.</summary>
public sealed record PrintedScaleWork(Guid DocumentId, Guid ContentId, int? PerShareAttempt);
