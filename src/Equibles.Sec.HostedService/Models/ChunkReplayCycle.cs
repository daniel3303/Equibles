namespace Equibles.Sec.HostedService.Models;

/// <summary>What one cycle of the chunk replay did.</summary>
public class ChunkReplayCycle
{
    /// <summary>Documents whose stored text was read and cut again.</summary>
    public int Admitted { get; set; }

    /// <summary>Documents whose passages came out unchanged, so only their version was written.</summary>
    public int Identical { get; set; }

    /// <summary>Documents whose passages were replaced.</summary>
    public List<Guid> Replaced { get; } = [];

    /// <summary>Documents another writer held or changed meanwhile.</summary>
    public int LeftToOthers { get; set; }

    public int Failed { get; set; }

    public int ChunksWritten { get; set; }

    /// <summary>How long each replaced document was locked for its replacement.</summary>
    public List<TimeSpan> LockedFor { get; } = [];

    /// <summary>Why the cycle took nothing, or stopped before its allowance; null otherwise.</summary>
    public string Hold { get; set; }
}
