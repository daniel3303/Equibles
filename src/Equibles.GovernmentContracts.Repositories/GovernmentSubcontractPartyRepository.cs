using Equibles.Data;
using Equibles.GovernmentContracts.Data.Models;

namespace Equibles.GovernmentContracts.Repositories;

public class GovernmentSubcontractPartyRepository : BaseRepository<GovernmentSubcontractParty>
{
    public GovernmentSubcontractPartyRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<GovernmentSubcontractParty> GetByUeis(IReadOnlyCollection<string> ueis) =>
        GetAll().Where(party => ueis.Contains(party.Uei));

    /// <summary>
    /// Parties whose profile is due a reading: never read, or read before
    /// <paramref name="staleBefore"/>; one whose reading failed waits until
    /// <paramref name="failedBefore"/> has passed its failure. Never-read parties come first.
    /// </summary>
    public IQueryable<GovernmentSubcontractParty> GetDueForProfile(
        DateTime staleBefore,
        DateTime failedBefore
    ) =>
        GetAll()
            .Where(party =>
                (party.ProfileReadAt == null || party.ProfileReadAt < staleBefore)
                && (party.ProfileFailedAt == null || party.ProfileFailedAt < failedBefore)
            )
            .OrderBy(party => party.ProfileReadAt != null)
            .ThenBy(party => party.ProfileReadAt)
            .ThenBy(party => party.Uei);
}
