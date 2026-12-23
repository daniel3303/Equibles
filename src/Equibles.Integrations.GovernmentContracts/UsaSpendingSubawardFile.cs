using System.Globalization;
using System.IO.Compression;
using System.Text;
using Equibles.Integrations.Common.Csv;
using Equibles.Integrations.GovernmentContracts.Models;

namespace Equibles.Integrations.GovernmentContracts;

/// <summary>
/// Reads the contract subawards of a USAspending award download: a zip of one or more CSV
/// files (a large download is split), read one report at a time.
/// </summary>
public static class UsaSpendingSubawardFile
{
    private static readonly string[] Columns =
    [
        "subaward_sam_report_id",
        "prime_award_unique_key",
        "prime_award_awarding_agency_name",
        "prime_awardee_uei",
        "prime_awardee_name",
        "prime_awardee_parent_uei",
        "prime_awardee_parent_name",
        "prime_awardee_country_code",
        "subawardee_uei",
        "subawardee_name",
        "subawardee_parent_uei",
        "subawardee_parent_name",
        "subawardee_country_code",
        "subaward_action_date",
        "subaward_description",
    ];

    /// <summary>
    /// Every report in the archive's subaward files. An archive without one, or a file whose
    /// header lacks a column the import reads, is refused: a changed export must fail the
    /// download, never read as a year without reports.
    /// </summary>
    public static IEnumerable<UsaSpendingSubawardRow> Read(Stream archive)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        // A download asked for with prime award types also carries prime award files beside these.
        var files = zip
            .Entries.Where(entry =>
                entry.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                && entry.Name.Contains("Subawards", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        if (files.Count == 0)
            throw new InvalidDataException("The USAspending download holds no subaward file.");
        foreach (var entry in files)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            foreach (var row in ReadCsv(reader, entry.Name))
                yield return row;
        }
    }

    internal static IEnumerable<UsaSpendingSubawardRow> ReadCsv(TextReader reader, string name)
    {
        int[] at = null;
        foreach (var record in CsvRecordReader.Read(reader))
        {
            if (at == null)
            {
                at = Columns.Select(column => record.IndexOf(column)).ToArray();
                var missing = Columns.Where((_, index) => at[index] < 0).ToList();
                if (missing.Count > 0)
                    throw new InvalidDataException(
                        $"USAspending subaward file {name} lacks the column(s) {string.Join(", ", missing)}."
                    );
                continue;
            }

            // A blank line between records reads as one empty field.
            if (record.Count == 1 && record[0].Length == 0)
                continue;

            string Field(int column) =>
                at[column] < record.Count && record[at[column]].Trim() is { Length: > 0 } value
                    ? value
                    : null;

            yield return new UsaSpendingSubawardRow(
                Field(0),
                Field(1),
                Field(2),
                Field(3),
                Field(4),
                Field(5),
                Field(6),
                Field(7),
                Field(8),
                Field(9),
                Field(10),
                Field(11),
                Field(12),
                DateOnly.TryParseExact(
                    Field(13),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var actionDate
                )
                    ? actionDate
                    : null,
                Field(14)
            );
        }
    }
}
