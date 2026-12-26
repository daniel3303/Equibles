using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class ReportedFinancialStatementRepository : BaseRepository<ReportedFinancialStatement>
{
    public ReportedFinancialStatementRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public override IQueryable<ReportedFinancialStatement> GetAll() =>
        ReportedStatementOwnership.Readable(DbContext, base.GetAll());

    public IQueryable<ReportedStatementOwnership> GetOwnership(IQueryable<Document> documents) =>
        ReportedStatementOwnership.Read(DbContext, documents);

    public IQueryable<ReportedStatementOwnership> GetOwnership(Document document) =>
        GetOwnership(DbContext.Set<Document>().Where(row => row.Id == document.Id));

    public Task<bool> HasTrackedOwnership(Guid issuerId, CancellationToken token) =>
        GetOwnership(DbContext.Set<Document>().Where(row => row.EquityIssuerId == issuerId))
            .AnyAsync(row => row.RequiresProof, token);

    public IQueryable<ReportedFinancialStatement> GetStoredByDocument(Document document) =>
        base.GetAll().Where(statement => statement.DocumentId == document.Id);

    /// <summary>Statements reconstructed from a specific filing.</summary>
    public IQueryable<ReportedFinancialStatement> GetByDocument(Document document) =>
        GetAll().Where(s => s.DocumentId == document.Id);

    /// <summary>
    /// The statements that speak for the whole company
    /// (<see cref="ReportedStatementQueries.OfTheCompany"/>).
    /// </summary>
    public IQueryable<ReportedFinancialStatement> GetOfTheCompany() => GetAll().OfTheCompany();

    /// <summary>
    /// Statements of a given kind that speak for the whole company, newest filing first.
    /// </summary>
    public IQueryable<ReportedFinancialStatement> GetByIssuerAndKind(
        Guid issuerId,
        ReportedStatementKind kind
    ) =>
        GetOfTheCompany()
            .Where(s => s.EquityIssuerId == issuerId && s.Kind == kind)
            .OrderByDescending(s => s.FiscalYear)
            .ThenByDescending(s => s.PrimaryPeriodEnd)
            .ThenByDescending(s => s.FiledDate);

    /// <summary>
    /// The primary statements of a kind whose own period ends on a date, newest filing first: the
    /// statement face a filer presented for that period, as first filed or as amended, among those
    /// filed by <paramref name="knownOn"/>. A statement of part of the company never stands in for
    /// the whole one.
    /// </summary>
    public IQueryable<ReportedFinancialStatement> GetPrimaryByPeriodEnd(
        Guid issuerId,
        ReportedStatementKind kind,
        DateOnly periodEnd,
        DateOnly? knownOn = null
    ) =>
        GetAll()
            .Where(s => knownOn == null || s.FiledDate <= knownOn)
            .OfTheCompany()
            .Where(s =>
                s.EquityIssuerId == issuerId
                && s.Kind == kind
                && !s.IsParenthetical
                && s.PrimaryPeriodEnd == periodEnd
            )
            .OrderByDescending(s => s.FiledDate)
            .ThenBy(s => s.Position);

    /// <summary>All statements a company has, used to discover the available kinds and periods.</summary>
    public IQueryable<ReportedFinancialStatement> GetByIssuerId(Guid issuerId) =>
        GetAll().Where(s => s.EquityIssuerId == issuerId);
}
