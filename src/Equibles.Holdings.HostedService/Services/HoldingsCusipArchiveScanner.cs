using System.IO.Compression;
using System.Runtime.CompilerServices;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using static Equibles.Holdings.HostedService.Services.HoldingsParsingHelper;

namespace Equibles.Holdings.HostedService.Services;

internal static class HoldingsCusipArchiveScanner
{
    // Cusips: the scanned CUSIPs the filing's info table names, uppercase.
    internal sealed record Filing(
        string AccessionNumber,
        string Cik,
        DateOnly FilingDate,
        IReadOnlyCollection<string> Cusips
    );

    // Every affected filing, not only each filer's earliest: recovery skips a stored tail that an
    // earlier filing left unchanged, so a later affected filing must be queued in its own right.
    internal static async Task<IReadOnlyList<Filing>> FindAffectedFilings(
        ZipArchive archive,
        HashSet<string> cusips,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        // Read the original source, before amendment deduplication and CUSIP mapping:
        // an unresolved position has no stored holding from which to discover its filer.
        var accessions = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        await foreach (
            var row in Read(
                archive,
                "INFOTABLE.tsv",
                ["ACCESSION_NUMBER", "CUSIP"],
                cancellationToken
            )
        )
        {
            var cusip = GetValue(row, "CUSIP");
            if (cusips.Contains(cusip))
            {
                var accession = GetValue(row, "ACCESSION_NUMBER");
                if (string.IsNullOrWhiteSpace(accession))
                    throw new InvalidDataException("A matching CUSIP has no accession number.");
                if (!accessions.TryGetValue(accession, out var named))
                    accessions[accession] = named = new SortedSet<string>(StringComparer.Ordinal);
                // Filers spell a CUSIP's letters in either case.
                named.Add(cusip.ToUpperInvariant());
            }
        }
        var found = new List<Filing>();
        await foreach (
            var row in Read(
                archive,
                "SUBMISSION.tsv",
                ["ACCESSION_NUMBER", "CIK", "FILING_DATE", "PERIODOFREPORT", "SUBMISSIONTYPE"],
                cancellationToken
            )
        )
        {
            var accession = GetValue(row, "ACCESSION_NUMBER");
            if (!accessions.Remove(accession, out var named))
                continue;
            // The importer stores positions only from a form its filing-type map reads as a 13F
            // report. A notice (13F-NT) can carry info-table rows, and recovery has none to replay.
            if (GetValue(row, "SUBMISSIONTYPE").ToHoldingsFilingType() != FilingType.Form13F)
                continue;
            var cik = NormalizeCik(GetValue(row, "CIK"));
            if (
                cik == null
                || !TryParseDateOnly(GetValue(row, "FILING_DATE"), out var filed)
                || !TryParseDateOnly(GetValue(row, "PERIODOFREPORT"), out var report)
            )
                throw new InvalidDataException($"Incomplete matched submission {accession}.");
            if (report < minReportDate)
                continue;
            found.Add(new Filing(accession, cik, filed, named));
        }
        if (accessions.Count != 0)
            throw new InvalidDataException("Matched accessions are missing from SUBMISSION.tsv.");
        return found
            .OrderBy(row => row.FilingDate)
            .ThenBy(row => row.AccessionNumber, StringComparer.Ordinal)
            .ToList();
    }

    private static async IAsyncEnumerable<Dictionary<string, string>> Read(
        ZipArchive archive,
        string name,
        string[] required,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var entry = FindEntry(archive, name) ?? throw new InvalidDataException($"Missing {name}.");
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        var header = await reader.ReadLineAsync(cancellationToken);
        var columns = header?.Split('\t').Select(column => column.Trim()).ToArray() ?? [];
        var selected = required
            .Select(column =>
            {
                var matches = Enumerable
                    .Range(0, columns.Length)
                    .Where(index =>
                        columns[index].Equals(column, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException(
                        $"Missing or duplicate {column} column in {name}."
                    );
                return (Name: column, Index: matches[0]);
            })
            .ToArray();
        var lastRequiredIndex = selected.Max(column => column.Index);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var values = line.Split('\t');
            if (values.Length <= lastRequiredIndex)
                throw new InvalidDataException($"Missing required fields in {name}.");
            // Match the importer’s tolerance for extra columns and omitted unused suffixes;
            // empty positional fields must not shift the accession or CUSIP column.
            var row = selected.ToDictionary(
                column => column.Name,
                column => values[column.Index].Trim(),
                StringComparer.OrdinalIgnoreCase
            );
            yield return row;
        }
    }
}
