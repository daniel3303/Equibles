using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class ReportedFinancialStatementRepository : BaseRepository<ReportedFinancialStatement>
{
    public ReportedFinancialStatementRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>Statements reconstructed from a specific filing.</summary>
    public IQueryable<ReportedFinancialStatement> GetByDocument(Document document) =>
        GetAll().Where(s => s.DocumentId == document.Id);

    /// <summary>Statements of a given kind for a company, newest filing first.</summary>
    public IQueryable<ReportedFinancialStatement> GetByIssuerAndKind(
        Guid issuerId,
        ReportedStatementKind kind
    ) =>
        GetAll()
            .Where(s => s.EquityIssuerId == issuerId && s.Kind == kind)
            .OrderByDescending(s => s.FiscalYear)
            .ThenByDescending(s => s.PrimaryPeriodEnd)
            .ThenByDescending(s => s.FiledDate);

    /// <summary>
    /// The primary statements of a kind whose own period ends on a date, newest filing first: the
    /// statement face a filer presented for that period, as first filed or as amended.
    /// </summary>
    public IQueryable<ReportedFinancialStatement> GetPrimaryByPeriodEnd(
        Guid issuerId,
        ReportedStatementKind kind,
        DateOnly periodEnd
    ) =>
        GetAll()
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
