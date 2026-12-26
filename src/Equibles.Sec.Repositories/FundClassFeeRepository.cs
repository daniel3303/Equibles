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
        var dated =
            from fee in GetAll()
            where classIds.Contains(fee.ClassId) && fee.FilingDate <= asOf
            where fee.ProspectusDate == null || fee.ProspectusDate <= asOf
            where fee.EffectiveDate == null || fee.EffectiveDate <= asOf
            let prospectusOrFiling = fee.ProspectusDate ?? fee.FilingDate
            let baseDate = prospectusOrFiling > fee.FilingDate ? prospectusOrFiling : fee.FilingDate
            let effectiveOrBase = fee.EffectiveDate ?? baseDate
            select new
            {
                Fee = fee,
                ProspectusOrFiling = prospectusOrFiling,
                ActiveFrom = effectiveOrBase > baseDate ? effectiveOrBase : baseDate,
            };
        return dated
            .Where(row => row.Fee.SetAside == null)
            .Where(row =>
                !dated
                    .Where(later => later.Fee.ClassId == row.Fee.ClassId)
                    .Any(later =>
                        later.ProspectusOrFiling > row.ProspectusOrFiling
                        || later.ProspectusOrFiling == row.ProspectusOrFiling
                            && later.Fee.FilingDate > row.Fee.FilingDate
                    )
            )
            .Where(row =>
                !dated
                    .Where(later =>
                        later.Fee.ClassId == row.Fee.ClassId
                        && later.ProspectusOrFiling == row.ProspectusOrFiling
                        && later.Fee.FilingDate == row.Fee.FilingDate
                    )
                    .Any(later =>
                        later.ActiveFrom > row.ActiveFrom
                        || later.ActiveFrom == row.ActiveFrom
                            && string.Compare(later.Fee.AccessionNumber, row.Fee.AccessionNumber)
                                > 0
                    )
            )
            .Select(row => row.Fee);
    }
}
