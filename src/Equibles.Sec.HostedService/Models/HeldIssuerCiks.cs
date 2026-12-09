using Equibles.CommonStocks.Data.Helpers;

namespace Equibles.Sec.HostedService.Models;

/// <summary>
/// Every CIK a held issuer files under, primary or secondary, mapped to that issuer. A primary CIK
/// wins over another issuer's secondary claim; a CIK two issuers claim at the same rank links to
/// neither, because a filer is attributed only when its CIK names exactly one issuer.
/// </summary>
public sealed class HeldIssuerCiks
{
    private readonly Dictionary<string, Guid?> _byCanonicalCik;

    private HeldIssuerCiks(Dictionary<string, Guid?> byCanonicalCik)
    {
        _byCanonicalCik = byCanonicalCik;
    }

    public static HeldIssuerCiks Empty { get; } = new([]);

    /// <summary>The canonical CIKs that resolve to exactly one issuer.</summary>
    public IEnumerable<string> CanonicalCiks =>
        _byCanonicalCik.Where(pair => pair.Value != null).Select(pair => pair.Key);

    public static HeldIssuerCiks Build(
        IEnumerable<(Guid IssuerId, string Cik, IEnumerable<string> SecondaryCiks)> issuers
    )
    {
        var primary = new Dictionary<string, Guid?>();
        var secondary = new Dictionary<string, Guid?>();
        foreach (var (issuerId, cik, secondaryCiks) in issuers)
        {
            Claim(primary, cik, issuerId);
            foreach (var other in secondaryCiks ?? [])
                Claim(secondary, other, issuerId);
        }

        foreach (var (cik, issuerId) in secondary)
            primary.TryAdd(cik, issuerId);
        return new HeldIssuerCiks(primary);
    }

    /// <summary>The issuer that files under <paramref name="cik"/>, however it is padded; null when none or ambiguous.</summary>
    public Guid? Resolve(string cik)
    {
        var canonical = CikNormalizer.Canonicalize(cik);
        return canonical != null && _byCanonicalCik.TryGetValue(canonical, out var issuerId)
            ? issuerId
            : null;
    }

    private static void Claim(Dictionary<string, Guid?> claims, string cik, Guid issuerId)
    {
        var canonical = CikNormalizer.Canonicalize(cik);
        if (canonical == null)
            return;
        if (!claims.TryGetValue(canonical, out var existing))
            claims[canonical] = issuerId;
        else if (existing != issuerId)
            claims[canonical] = null;
    }
}
