namespace Equibles.Integrations.Sec.Models;

/// <summary>One read of SEC's ticker and exchange file, successful or not.</summary>
public sealed record SecTickerDirectoryCapture(Uri Url, DateTime RequestedAt)
{
    /// <summary>When the whole file was in hand, or the read failed.</summary>
    public DateTime? CompletedAt { get; init; }

    /// <summary>SHA-256 of the file received; null when none was.</summary>
    public string Sha256 { get; init; }

    public string LastModified { get; init; }
    public string ETag { get; init; }
    public int RowsRead { get; init; }

    /// <summary>Null when the read failed or the file's columns are not the known ones.</summary>
    public IReadOnlyList<SecTickerDirectoryRow> Rows { get; init; }

    /// <summary>What ended the read, after retries; the caller gets the same exception.</summary>
    public Exception Failure { get; init; }
}
