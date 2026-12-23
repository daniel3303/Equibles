using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class CusipArchiveFilingRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipArchiveFiling>(dbContext)
{
    /// <summary>Stores the filings not stored yet and returns how many were.</summary>
    public Task<int> Record(
        IReadOnlyCollection<CusipArchiveFiling> filings,
        CancellationToken cancellationToken
    ) =>
        DbContext.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "CusipArchiveFiling" ("Cusip", "AccessionNumber", "FilerCik", "ReportDate",
                "FilingDate", "IsAmendment", "IsRestated", "PositionsRead", "Shares", "FiledValue",
                "TitleOfClass")
            SELECT * FROM unnest(
                {filings.Select(row => row.Cusip).ToArray()}::text[],
                {filings.Select(row => row.AccessionNumber).ToArray()}::text[],
                {filings.Select(row => row.FilerCik).ToArray()}::text[],
                {filings.Select(row => row.ReportDate).ToArray()}::date[],
                {filings.Select(row => row.FilingDate).ToArray()}::date[],
                {filings.Select(row => row.IsAmendment).ToArray()}::boolean[],
                {filings.Select(row => row.IsRestated).ToArray()}::boolean[],
                {filings.Select(row => row.PositionsRead).ToArray()}::boolean[],
                {filings.Select(row => row.Shares).ToArray()}::bigint[],
                {filings.Select(row => row.FiledValue).ToArray()}::bigint[],
                {filings.Select(row => row.TitleOfClass).ToArray()}::text[])
            ON CONFLICT DO NOTHING
            """,
            cancellationToken
        );
}
