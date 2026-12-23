using Equibles.Data;
using Equibles.Holdings.Data.Models;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Stores filed 13F submissions by accession. A row read from an SEC data set replaces what the
/// import recorded; a row the import records never replaces a stored one.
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
        var ordered = submissions.OrderBy(row => row.AccessionNumber, StringComparer.Ordinal);
        foreach (var batch in ordered.Chunk(BatchSize))
        {
            var upsert = dbContext
                .Set<Form13FSubmission>()
                .UpsertRange(batch)
                .On(row => row.AccessionNumber);
            upsert =
                batch[0].DataSetFileName == null
                    ? upsert.NoUpdate()
                    : upsert.WhenMatched(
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
                    );
            await upsert.RunAsync(cancellationToken);
        }
    }
}
