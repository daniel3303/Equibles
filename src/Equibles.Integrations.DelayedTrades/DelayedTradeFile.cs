using System.Security.Cryptography;
using System.Text;

namespace Equibles.Integrations.DelayedTrades;

// One fetch of a venue's post-trade file: the evidence a capture ledger records, plus the raw bytes to parse.
public sealed record DelayedTradeFile(
    string SourceKey,
    string LocationCode,
    DelayedTradeWindow Window,
    DelayedTradeFetchOutcome Outcome,
    string SourceUrl,
    string TermsUrl,
    string Sha256,
    long Bytes,
    DateTime FetchedAtUtc,
    byte[] Content
)
{
    // Set instead of Content when a session was spooled to disk from many parts; the fetcher's caller deletes it.
    public string SpoolPath { get; init; }

    // Further files the venue publishes for the same location and window, each fetched and recorded on its own
    // (Euronext's funds file beside its equities file): the session is every file's prints together, so a companion
    // that could not be fetched fails the whole read rather than leaving its lines out of a session marked whole.
    public IReadOnlyList<DelayedTradeFile> Companions { get; init; } = [];

    // This file, then its companions; a method, so a record's printed form never recurses into itself.
    public IEnumerable<DelayedTradeFile> Members() => [this, .. Companions];

    // What the session was read from: this file's hash alone, or every member's in order when it has companions,
    // so a companion that changed while this file did not still reads as a different session file.
    public string SessionSha256 =>
        Companions.Count == 0
            ? Sha256
            : Convert.ToHexStringLower(
                SHA256.HashData(
                    Encoding.ASCII.GetBytes(
                        string.Join('|', Members().Select(member => member.Sha256 ?? "-"))
                    )
                )
            );

    public long SessionBytes => Members().Sum(member => member.Bytes);
}
