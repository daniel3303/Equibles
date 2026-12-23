using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class SecSubmissionPartyRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<SecSubmissionParty>(dbContext)
{
    public IQueryable<SecSubmissionParty> GetByAccessions(IReadOnlyCollection<string> accessions) =>
        GetAll().Where(party => accessions.Contains(party.AccessionNumber));

    /// <summary>Inserts the observation unless its accession, role, CIK and block are already recorded.</summary>
    public Task Record(SecSubmissionParty party, CancellationToken token)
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
