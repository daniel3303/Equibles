using System.IO.Compression;
using System.Runtime.CompilerServices;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using static Equibles.Holdings.HostedService.Services.HoldingsParsingHelper;

namespace Equibles.Holdings.HostedService.Services;

internal static class HoldingsCusipArchiveScanner
{
    // One position grain the importer stores apart: a scanned CUSIP (uppercase) as shares or
    // principal, outright or as an option.
    internal readonly record struct Position(
        string Cusip,
        ShareType ShareType,
        OptionType? OptionType
    );

    internal sealed record Filing(
        string AccessionNumber,
        string Cik,
        DateOnly FilingDate,
        DateOnly ReportDate,
        IReadOnlyCollection<Position> Positions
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
        var accessions = new Dictionary<string, HashSet<Position>>(StringComparer.Ordinal);
        await foreach (
            var row in Read(
                archive,
                "INFOTABLE.tsv",
                ["ACCESSION_NUMBER", "CUSIP"],
                cancellationToken,
                // Read as the importer reads them: an archive without the column stores shares.
                optional: ["SSHPRNAMTTYPE", "PUTCALL"]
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
                    accessions[accession] = named = [];
                // Filers spell a CUSIP's letters in either case.
                named.Add(
                    new Position(
                        cusip.ToUpperInvariant(),
                        ParseShareType(GetValue(row, "SSHPRNAMTTYPE")),
                        ParseOptionType(GetValue(row, "PUTCALL"))
                    )
                );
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
            var form = GetValue(row, "SUBMISSIONTYPE");
            if (string.IsNullOrWhiteSpace(form))
                throw new InvalidDataException($"Matched submission {accession} has no form type.");
            // The importer stores positions only from a form its filing-type map reads as a 13F
            // report. A notice (13F-NT) can carry info-table rows, and recovery has none to replay.
            if (form.ToHoldingsFilingType() != FilingType.Form13F)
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
            found.Add(new Filing(accession, cik, filed, report, named));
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
        [EnumeratorCancellation] CancellationToken cancellationToken,
        string[] optional = null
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
        var extras = (optional ?? [])
            .Select(column =>
                (
                    Name: column,
                    Index: Array.FindIndex(
                        columns,
                        candidate => candidate.Equals(column, StringComparison.OrdinalIgnoreCase)
                    )
                )
            )
            .Where(column => column.Index >= 0)
            .ToArray();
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
            foreach (var column in extras)
                row[column.Name] =
                    column.Index < values.Length ? values[column.Index].Trim() : null;
            yield return row;
        }
    }
}
