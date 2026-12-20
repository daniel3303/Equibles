namespace Equibles.Integrations.Sec.Models;

/// <summary>One read of SEC's ticker and exchange file, successful or not.</summary>
public sealed record SecTickerDirectoryCapture(Uri Url, DateTime RequestedAt)
{
    /// <summary>Requests sent, retried ones included; zero when the read ended before the first.</summary>
    public int RequestsSent { get; init; }

    /// <summary>When the last request was sent: the one answered, if any was.</summary>
    public DateTime? LastRequestSentAt { get; init; }

    /// <summary>When the whole file was in hand, or the read failed.</summary>
    public DateTime? CompletedAt { get; init; }

    /// <summary>SHA-256 of the file received; null when none was.</summary>
    public string Sha256 { get; init; }

    public string LastModified { get; init; }
    public string ETag { get; init; }
    public int RowsRead { get; init; }

    /// <summary>Rows read without a registrant or a ticker, which <see cref="Rows"/> leaves out.</summary>
    public int RowsUnusable { get; init; }

    /// <summary>
    /// Null when the read failed, or when the file is not laid out as known: no <c>data</c>, a
    /// missing column, or rows of which none names a registrant and a ticker.
    /// </summary>
    public IReadOnlyList<SecTickerDirectoryRow> Rows { get; init; }

    /// <summary>What ended the read, after retries; the caller gets the same exception.</summary>
    public Exception Failure { get; init; }

    /// <summary>The host was stopping and ended the read, so the failure is not the source's.</summary>
    public bool Abandoned { get; init; }
}
