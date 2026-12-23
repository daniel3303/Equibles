using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class FailToDeliverCusipSpanRepository : BaseRepository<FailToDeliverCusipSpan>
{
    public FailToDeliverCusipSpanRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>
    /// Widens each stored span to cover the given one, inserting pairs not seen before. Re-reading
    /// a file therefore changes nothing, so a sweep may widen before it advances its frontier.
    /// </summary>
    public Task Widen(
        IReadOnlyCollection<FailToDeliverCusipSpan> spans,
        CancellationToken cancellationToken
    )
    {
        if (spans.Count == 0)
            return Task.CompletedTask;
        var cusips = spans.Select(span => span.Cusip).ToArray();
        var symbols = spans.Select(span => span.Symbol).ToArray();
        var firsts = spans.Select(span => span.FirstSettledOn).ToArray();
        var lasts = spans.Select(span => span.LastSettledOn).ToArray();
        return DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "FailToDeliverCusipSpan" AS span
                ("Cusip", "Symbol", "FirstSettledOn", "LastSettledOn")
            SELECT * FROM unnest({cusips}::text[], {symbols}::text[], {firsts}::date[], {lasts}::date[])
            ON CONFLICT ("Cusip", "Symbol") DO UPDATE SET
                "FirstSettledOn" = LEAST(span."FirstSettledOn", EXCLUDED."FirstSettledOn"),
                "LastSettledOn" = GREATEST(span."LastSettledOn", EXCLUDED."LastSettledOn")
            WHERE EXCLUDED."FirstSettledOn" < span."FirstSettledOn"
                OR EXCLUDED."LastSettledOn" > span."LastSettledOn"
            """,
            cancellationToken
        );
    }

    /// <summary>
    /// Copies each span onto the listed-CUSIP claims of its CUSIP whose ticker strips to its symbol.
    /// Only the two date columns are written and they only widen, so the claim's owner never changes
    /// here. Callers run it only once the archive has been read through, since a claim dated from a
    /// partial read could look wholly after a stretch that in fact overlaps it.
    /// </summary>
    public Task<int> DateListedCusipClaims(CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            UPDATE "EquityListingCusipEvidence" AS claim SET
                "FirstSettledOn" = LEAST(claim."FirstSettledOn", span."FirstSettledOn"),
                "LastSettledOn" = GREATEST(claim."LastSettledOn", span."LastSettledOn")
            FROM "FailToDeliverCusipSpan" AS span
            WHERE span."Cusip" = upper(claim."Cusip")
                AND span."Symbol" = regexp_replace(upper(claim."ListedTicker"), '[^A-Z0-9]', '', 'g')
                AND (claim."FirstSettledOn" IS NULL
                    OR claim."LastSettledOn" IS NULL
                    OR span."FirstSettledOn" < claim."FirstSettledOn"
                    OR span."LastSettledOn" > claim."LastSettledOn")
            """,
            cancellationToken
        );
}
