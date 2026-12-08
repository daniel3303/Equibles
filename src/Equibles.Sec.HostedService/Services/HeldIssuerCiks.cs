using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// The issuers the platform already holds, by canonical CIK (primary or secondary), so a market-wide
/// reader links a notice to its issuer only through an authoritative SEC identifier.
/// </summary>
public sealed class HeldIssuerCiks
{
    private readonly Dictionary<string, Guid> _issuerByCik;

    public HeldIssuerCiks(Dictionary<string, Guid> issuerByCik)
    {
        _issuerByCik = issuerByCik;
    }

    public static HeldIssuerCiks None { get; } = new([]);

    public IReadOnlyCollection<string> Ciks => _issuerByCik.Keys;

    public Guid? Find(string cik) =>
        CikNormalizer.Canonicalize(cik) is { } canonical
        && _issuerByCik.TryGetValue(canonical, out var issuerId)
            ? issuerId
            : null;

    public static async Task<HeldIssuerCiks> Load(
        EquityIssuerRepository issuers,
        CancellationToken cancellationToken
    )
    {
        var rows = await issuers
            .GetAll()
            .Where(issuer => issuer.Cik != null)
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Cik,
                issuer.SecondaryCiks,
            })
            .ToListAsync(cancellationToken);

        // A primary CIK wins over another issuer's secondary claim on the same number.
        var issuerByCik = new Dictionary<string, Guid>();
        foreach (var row in rows)
        {
            if (CikNormalizer.Canonicalize(row.Cik) is { } primary)
                issuerByCik[primary] = row.Id;
        }

        foreach (var row in rows)
        {
            // The projection reads the column directly, so a row without secondary CIKs is null.
            foreach (var secondary in row.SecondaryCiks ?? [])
            {
                if (CikNormalizer.Canonicalize(secondary) is { } canonical)
                    issuerByCik.TryAdd(canonical, row.Id);
            }
        }

        return new HeldIssuerCiks(issuerByCik);
    }
}
