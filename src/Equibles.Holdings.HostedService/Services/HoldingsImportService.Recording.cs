using System.IO.Compression;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using static Equibles.Holdings.HostedService.Services.HoldingsParsingHelper;

namespace Equibles.Holdings.HostedService.Services;

public partial class HoldingsImportService
{
    // Use the same raw filing readers and judgement as import. Deliberately do not enter the
    // importer: even a replay with no positions can delete a book or publish an import event.
    internal async Task<int> RecordLate(
        ZipArchive archive,
        IReadOnlySet<string> requested,
        DateOnly minReportDate,
        CancellationToken token
    )
    {
        var context = new ImportContext
        {
            TsvParser = new TsvParser(),
            Archive = archive,
            MinReportDate = minReportDate,
            RecordOnly = true,
        };
        if (
            await ParseSubmissions(context, token) != true
            || !await ParseCoverPages(context, token)
        )
            return 0;
        var superseded = new Dictionary<string, string>();
        foreach (var book in SubmissionsByFilerAndPeriod(context))
        {
            var lastBase = book.FindLastIndex(s =>
                !IsNewHoldingsAmendment(s.AccessionNumber, context)
            );
            foreach (var prior in book.Take(lastBase))
                superseded[prior.AccessionNumber] = book[lastBase].AccessionNumber;
        }
        context.Submissions = context
            .Submissions.Where(pair =>
                requested.Contains(pair.Key)
                && pair.Value.FormType.ToHoldingsFilingType() == FilingType.Form13F
            )
            .ToDictionary();
        if (
            context.Submissions.Count == 0
            || await BuildCusipMapping(context, token) != CusipMappingOutcome.Mapped
        )
            return 0;
        await BuildPriceMap(context, token);
        await BuildSplitMap(context, token);
        await ParseOtherManagers(context, token);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var holders = await new InstitutionalHolderRepository(db).GetByCiks(
            context.Submissions.Values.Select(s => s.Cik),
            token
        );
        var ids = holders.ToLookup(h => CikNormalizer.Canonicalize(h.Cik), h => h.Id);
        var filings = new Dictionary<string, List<BufferedHoldingRow>>();
        await foreach (
            var source in context.TsvParser.ParseEntry(FindEntry(archive, "INFOTABLE.tsv"))
        )
        {
            token.ThrowIfCancellationRequested();
            var accession = GetValue(source, AccessionNumberColumn);
            var cusip = GetValue(source, "CUSIP");
            if (
                !context.Submissions.TryGetValue(accession, out var submission)
                || !context.CusipMapping.TryGetValue(cusip, out var target)
                || !TryParseDateOnly(submission.FilingDate, out var filed)
                || !TryParseDateOnly(submission.PeriodOfReport, out var report)
            )
                continue;
            var holder = ids[CikNormalizer.Canonicalize(submission.Cik)].FirstOrDefault();
            var (holding, manager, _, reported) = ParseHoldingRow(
                source,
                accession,
                cusip,
                target,
                holder,
                filed,
                report,
                context
            );
            if (!filings.TryGetValue(accession, out var rows))
                filings[accession] = rows = [];
            rows.Add(
                new BufferedHoldingRow
                {
                    Holding = holding,
                    ManagerEntry = manager,
                    ReportedValue = reported,
                    Source = LateSourcePart.Read(source, context),
                }
            );
        }

        var count = 0;
        foreach (
            var (accession, rows) in filings
                .OrderBy(pair => pair.Value[0].Holding.ReportDate)
                .ThenBy(pair => pair.Value[0].Holding.FilingDate)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
        )
        {
            var batch = Separate(rows, context, recording: true);
            if (batch == null)
                continue;
            await RepairSource(accession, rows, batch, context, token);
            var source = batch.Rows[0].Holding;
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var issuers = new EquityIssuerRepository(db);
            var ownerIds = batch
                .Rows.Select(row => row.Holding.EquityIssuerId)
                .Distinct()
                .Order()
                .ToList();
            await issuers.LockIssuersForNoKeyUpdate(ownerIds, token);
            var current = await LateWatch.Load(db, ownerIds, token);
            if (
                context
                    .Watches.Values.Where(w => ownerIds.Contains(w.IssuerId))
                    .Any(w => !w.Same(current.GetValueOrDefault(w.Cusip)))
            )
                continue;
            var result = await JudgeLate(db, batch, context, [], false, token);
            foreach (var row in result)
                if (superseded.TryGetValue(accession, out var replacement))
                {
                    row.SupersededBy = replacement;
                    row.SupersededByAddition = false;
                }
            var book = await LatePositionBook.Read(
                db,
                context.Submissions[accession].Cik,
                source.ReportDate,
                accession,
                token
            );
            LatePositionBook.Store(
                db,
                book,
                result,
                accession,
                source.FilingDate,
                IsNewHoldingsAmendment(accession, context),
                result
                    .Where(p => p.PublishedShares > 0 && p.SupersededBy == null)
                    .Select(p => p.EquityIssuerId)
                    .ToHashSet(),
                false
            );
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            db.ChangeTracker.Clear();
            count += result.Count;
        }
        return count;
    }
}
