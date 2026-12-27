using System.IO.Compression;
using Equibles.Core.Extensions;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using Equibles.Holdings.HostedService.Models;
using static Equibles.Holdings.HostedService.Services.HoldingsParsingHelper;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Reads every 13F holdings report a 13F data set lists, before the importer drops the ones a
/// later filing supersedes and whatever their period of report.
/// </summary>
internal static class Form13FSubmissionReader
{
    internal static async Task<List<Form13FSubmission>> Read(
        ZipArchive archive,
        string dataSetFileName,
        TsvParser tsvParser
    )
    {
        var submissions = new Dictionary<string, Form13FSubmission>(
            StringComparer.OrdinalIgnoreCase
        );
        await foreach (var row in tsvParser.ParseEntry(Required(archive, "SUBMISSION.tsv")))
        {
            var submission = Create(
                new SubmissionRow
                {
                    AccessionNumber = GetValue(row, "ACCESSION_NUMBER"),
                    Cik = GetValue(row, "CIK"),
                    FormType = GetValue(row, "SUBMISSIONTYPE"),
                    PeriodOfReport = GetValue(row, "PERIODOFREPORT"),
                    FilingDate = GetValue(row, "FILING_DATE"),
                    StatedFilingDate = GetValue(row, "STATED_FILING_DATE"),
                },
                amendmentType: null,
                dataSetFileName
            );
            if (submission != null)
                submissions[submission.AccessionNumber] = submission;
        }

        // Every 13F data set carries holdings reports; none means the table's layout changed.
        if (submissions.Count == 0)
            throw new InvalidDataException("The 13F data set has no readable 13F-HR submissions.");

        await foreach (var row in tsvParser.ParseEntry(Required(archive, "COVERPAGE.tsv")))
        {
            if (
                submissions.TryGetValue(
                    NormalizeIdentifier(GetValue(row, "ACCESSION_NUMBER")) ?? "",
                    out var submission
                )
            )
                submission.AmendmentType = ParseAmendmentType(GetValue(row, "AMENDMENTTYPE"));
        }

        return submissions.Values.ToList();
    }

    /// <summary>
    /// The stored form of a submission, or null when it is not a 13F holdings report or lacks a
    /// readable accession, filer or date.
    /// </summary>
    internal static Form13FSubmission Create(
        SubmissionRow row,
        string amendmentType,
        string dataSetFileName
    )
    {
        var accession = NormalizeIdentifier(row.AccessionNumber);
        var cik = NormalizeCik(row.Cik);
        var hasFilingDate =
            TryParseDateOnly(row.StatedFilingDate?.Trim(), out var filingDate)
            || TryParseDateOnly(row.FilingDate?.Trim(), out filingDate);
        if (
            row.FormType.ToHoldingsFilingType() != FilingType.Form13F
            || accession == null
            || cik == null
            || !TryParseDateOnly(row.PeriodOfReport?.Trim(), out var reportDate)
            || !hasFilingDate
        )
            return null;

        return new Form13FSubmission
        {
            AccessionNumber = accession.TruncateToFit(32),
            FilerCik = cik.TruncateToFit(16),
            ReportDate = reportDate,
            FilingDate = filingDate,
            IsAmendment = row.FormType.IsAmendmentFormType(),
            AmendmentType = ParseAmendmentType(amendmentType),
            DataSetFileName = dataSetFileName,
        };
    }

    private static Form13FAmendmentType? ParseAmendmentType(string value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "RESTATEMENT" => Form13FAmendmentType.Restatement,
            "NEW HOLDINGS" => Form13FAmendmentType.NewHoldings,
            _ => null,
        };

    private static ZipArchiveEntry Required(ZipArchive archive, string table) =>
        FindEntry(archive, table)
        ?? throw new InvalidDataException($"The 13F data set has no {table} table.");
}
