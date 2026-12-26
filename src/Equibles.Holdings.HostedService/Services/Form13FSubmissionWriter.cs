using Equibles.Data;
using Equibles.Holdings.Data.Models;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Stores filed 13F submissions by accession. A row read from an SEC data set replaces what the
/// import recorded, and a replayed import updates an unconfirmed row without overwriting one a
/// data set already confirmed.
/// </summary>
internal static class Form13FSubmissionWriter
{
    // Keeps one statement well under Postgres's 65,535 parameters.
    private const int BatchSize = 2000;

    internal static async Task Record(
        EquiblesFinancialDbContext dbContext,
        IEnumerable<Form13FSubmission> submissions,
        CancellationToken cancellationToken
    )
    {
        // One lock order for the bulk import, the realtime sweep and the data-set sync.
        // Collapse duplicate accessions first so ON CONFLICT DO UPDATE never touches a row twice.
        var ordered = submissions
            .GroupBy(row => row.AccessionNumber, StringComparer.Ordinal)
            .Select(group =>
                group.LastOrDefault(row => row.DataSetFileName != null) ?? group.Last()
            )
            .OrderBy(row => row.AccessionNumber, StringComparer.Ordinal);
        foreach (var batch in ordered.Chunk(BatchSize))
        {
            await dbContext
                .Set<Form13FSubmission>()
                .UpsertRange(batch)
                .On(row => row.AccessionNumber)
                .WhenMatched(
                    (existing, incoming) =>
                        new Form13FSubmission
                        {
                            FilerCik = incoming.FilerCik,
                            ReportDate = incoming.ReportDate,
                            FilingDate = incoming.FilingDate,
                            IsAmendment = incoming.IsAmendment,
                            AmendmentType = incoming.AmendmentType,
                            DataSetFileName = incoming.DataSetFileName,
                        }
                )
                .UpdateIf(
                    (existing, incoming) =>
                        incoming.DataSetFileName != null || existing.DataSetFileName == null
                )
                .RunAsync(cancellationToken);
        }
    }
}
