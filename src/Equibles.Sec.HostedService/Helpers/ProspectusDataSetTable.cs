using System.IO.Compression;
using System.Text;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// Streams one tab-separated table of a prospectus data set by column name. The text table of one
/// quarter runs to hundreds of megabytes, so rows are never held. SEC writes these files unquoted,
/// so a row whose field count differs from the header is malformed and refused.
/// </summary>
internal sealed class ProspectusDataSetTable : IDisposable
{
    private readonly string _name;
    private readonly StreamReader _reader;
    private readonly Dictionary<string, int> _columns = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _columnCount;

    private ProspectusDataSetTable(string name, StreamReader reader, string[] requiredColumns)
    {
        _name = name;
        _reader = reader;
        var names = (reader.ReadLine() ?? "").Split('\t');
        _columnCount = names.Length;
        for (var index = 0; index < names.Length; index++)
            _columns.TryAdd(names[index].Trim(), index);
        var missing = requiredColumns.Where(column => !_columns.ContainsKey(column)).ToList();
        if (missing.Count > 0)
            throw new InvalidDataException(
                $"Prospectus data set table {name} lacks column(s) {string.Join(", ", missing)}."
            );
    }

    /// <summary>Opens a table and fails when a column it needs is missing, so a format change is loud.</summary>
    internal static ProspectusDataSetTable Open(
        ZipArchive archive,
        string name,
        params string[] requiredColumns
    )
    {
        var entry =
            archive.Entries.FirstOrDefault(entry =>
                entry.Name.Equals(name + ".tsv", StringComparison.OrdinalIgnoreCase)
            ) ?? throw new InvalidDataException($"The prospectus data set has no {name} table.");
        var stream = entry.Open();
        StreamReader reader = null;
        try
        {
            reader = new StreamReader(stream, Encoding.UTF8);
            return new ProspectusDataSetTable(name, reader, requiredColumns);
        }
        catch
        {
            if (reader != null)
                reader.Dispose();
            else
                stream.Dispose();
            throw;
        }
    }

    internal IEnumerable<string[]> Rows()
    {
        var lineNumber = 1;
        while (_reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (line.Length == 0)
                continue;
            var fields = line.Split('\t');
            if (fields.Length != _columnCount)
                throw new InvalidDataException(
                    $"Prospectus data set table {_name} line {lineNumber} has {fields.Length} fields; its header has {_columnCount}."
                );
            yield return fields;
        }
    }

    /// <summary>The trimmed value, or null when blank.</summary>
    internal string Value(string[] row, string column)
    {
        var value = row[_columns[column]].Trim();
        return value.Length == 0 ? null : value;
    }

    public void Dispose() => _reader.Dispose();
}
