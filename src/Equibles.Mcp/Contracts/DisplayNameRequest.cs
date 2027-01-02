namespace Equibles.Mcp.Contracts;

/// <summary>The identity and exact filed evidence a host must match before supplying a display form.</summary>
public abstract record DisplayNameRequest(string FiledName)
{
    /// <summary>An issuer directory name, keyed by issuer ID.</summary>
    public sealed record Company(Guid IssuerId, string FiledName) : DisplayNameRequest(FiledName);

    /// <summary>A holder name, keyed by the holder's CIK exactly as stored.</summary>
    public sealed record InstitutionalHolder(string Cik, string FiledName)
        : DisplayNameRequest(FiledName);

    /// <summary>
    /// An owner keyed by its ten-digit CIK. For Form 144, <see cref="SellerLabel"/> is the exact
    /// seller name from that notice and <see cref="DisplayNameRequest.FiledName"/> is the current
    /// Form 3/4/5 owner name when on file.
    /// </summary>
    public sealed record InsiderOwner(string Cik, string FiledName, string SellerLabel = null)
        : DisplayNameRequest(FiledName);
}
