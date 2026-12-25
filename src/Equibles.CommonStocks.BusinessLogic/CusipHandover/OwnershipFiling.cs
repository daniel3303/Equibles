namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A Schedule 13D or 13G filing that names a number. CIKs carry no leading zeros.</summary>
/// <param name="SubjectCik">The company the filing is about.</param>
/// <param name="IsStored">
/// The filing itself was read. Without it only a text search says that it names the number, and a
/// filing can quote another company's.
/// </param>
public sealed record OwnershipFiling(
    DateOnly FiledOn,
    string SubjectCik,
    IReadOnlySet<string> FilerCiks,
    bool IsStored
);
