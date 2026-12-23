using System.Data;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class SecSubmissionPartyRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<SecSubmissionParty>(dbContext)
{
    public IQueryable<SecSubmissionParty> GetByAccessions(IReadOnlyCollection<string> accessions) =>
        GetAll().Where(party => accessions.Contains(party.AccessionNumber));

    /// <summary>
    /// Records every party of one header together: with only some of them, a filing whose filer
    /// comes last would read as one that never names it as a filer. An observation already
    /// recorded for its accession, role, CIK and block is kept.
    /// </summary>
    public async Task Record(
        IReadOnlyCollection<SecSubmissionParty> header,
        CancellationToken token
    )
    {
        await using var transaction = await CreateTransaction(IsolationLevel.ReadCommitted, token);
        foreach (var party in header)
            await Insert(party, token);
        await transaction.CommitAsync(token);
    }

    private Task<int> Insert(SecSubmissionParty party, CancellationToken token)
    {
        var role = party.Role.ToString();
        return DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "SecSubmissionParty" (
                "Id", "AccessionNumber", "Role", "Cik", "BlockOrdinal", "ConformedName",
                "FileNumber", "FilingDate", "Form", "HeaderSource", "EvidenceDigest"
            )
            VALUES (
                {party.Id}, {party.AccessionNumber}, {role}, {party.Cik}, {party.BlockOrdinal},
                {party.ConformedName}, {party.FileNumber}, {party.FilingDate}, {party.Form},
                {party.HeaderSource}, {party.EvidenceDigest}
            )
            ON CONFLICT ("AccessionNumber", "Role", "Cik", "BlockOrdinal") DO NOTHING
            """,
            token
        );
    }
}
