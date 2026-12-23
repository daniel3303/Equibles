using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class FundClassFeeRepository : BaseRepository<FundClassFee>
{
    public FundClassFeeRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>
    /// The usable fee of each class from its newest prospectus dated on or before the given day: a
    /// supplement replaces the prospectus it amends. A class whose newest prospectus is set aside
    /// returns nothing, because an older fee would then look like the answer.
    /// </summary>
    public IQueryable<FundClassFee> GetNewest(IReadOnlyCollection<string> classIds, DateOnly asOf)
    {
        var dated = GetAll()
            .Where(fee =>
                classIds.Contains(fee.ClassId)
                && fee.FilingDate <= asOf
                && (fee.ProspectusDate == null || fee.ProspectusDate <= asOf)
                && (fee.EffectiveDate == null || fee.EffectiveDate <= asOf)
            );
        return dated.Where(fee =>
            fee.SetAside == null
            && !dated.Any(later =>
                later.ClassId == fee.ClassId
                && (
                    (later.ProspectusDate ?? later.FilingDate)
                        > (fee.ProspectusDate ?? fee.FilingDate)
                    || (later.ProspectusDate ?? later.FilingDate)
                        == (fee.ProspectusDate ?? fee.FilingDate)
                        && (
                            later.FilingDate > fee.FilingDate
                            || later.FilingDate == fee.FilingDate
                                && string.Compare(later.AccessionNumber, fee.AccessionNumber) > 0
                        )
                )
            )
        );
    }
}
