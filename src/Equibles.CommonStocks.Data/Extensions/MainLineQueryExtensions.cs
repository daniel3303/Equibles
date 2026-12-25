using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Extensions;

public static class MainLineQueryExtensions
{
    /// <summary>
    /// The id of the company's <see cref="UsEquityDirectory.MainLine"/>. A read of one company's rows compares its listing
    /// column with this scalar, so the planner walks the (listing, date) index and a latest-N read stops after N rows.
    /// </summary>
    public static IQueryable<Guid?> MainLineId(this DbContext context, Guid issuerId) =>
        context
            .Set<EquityIssuer>()
            .Where(issuer => issuer.Id == issuerId)
            .Select(issuer => (Guid?)UsEquityDirectory.MainLine(issuer).Id);
}
