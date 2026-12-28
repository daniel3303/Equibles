namespace Equibles.Finra.HostedService.Models;

/// <summary>What one pass did, or would do, with one dataset's rows dated before a fund's start.</summary>
public sealed record EarlySymbolRowCounts
{
    public string Dataset { get; init; }

    /// <summary>Rows under the fund's own symbol; each is moved, withdrawn, a collision or waits.</summary>
    public int Early { get; init; }
    public int Moved { get; init; }
    public int Withdrawn { get; init; }

    /// <summary>Rows left in place until a start of the earlier company's listing is settled.</summary>
    public int Waiting { get; init; }

    /// <summary>The rows that left the fund's listing.</summary>
    public int Taken => Early - Waiting;

    /// <summary>Rows dropped because the earlier company already has the same figures for the date.</summary>
    public int IdenticalCollisions { get; init; }

    /// <summary>Rows dropped because the earlier company's row for the date, which stands, differs.</summary>
    public int ConflictingCollisions { get; init; }

    /// <summary>
    /// Earlier rows left alone: under another symbol, the listing's own former name, or owned by
    /// another writer.
    /// </summary>
    public int Excluded { get; init; }

    /// <summary>Withdrawn rows a single stretch over all the earlier company's spans would have moved.</summary>
    public int MovableByHullOnly { get; init; }

    /// <summary>The first date of a row that left the fund's listing.</summary>
    public DateOnly? FirstTakenOn { get; init; }
}
