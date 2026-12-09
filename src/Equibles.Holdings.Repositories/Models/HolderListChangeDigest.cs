namespace Equibles.Holdings.Repositories.Models;

/// <summary>One change log key's summed weight, as the digest query reads it.</summary>
public class HolderListChangeDigest
{
    public string Key { get; set; }
    public long Weight { get; set; }
}
