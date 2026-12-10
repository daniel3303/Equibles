namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// The process-wide cap on the extra database connections holder list reads open to read their
/// parts side by side. A part that finds no free slot runs on its read's own connection instead,
/// so a busy process reads sequentially and never queues a request for a slot.
/// </summary>
public sealed class HolderListReadSlots
{
    /// <summary>The cap the default registration uses.</summary>
    public const int DefaultCapacity = 4;

    private readonly SemaphoreSlim _slots;

    public HolderListReadSlots(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        Capacity = capacity;
        _slots = new SemaphoreSlim(capacity, Math.Max(capacity, 1));
    }

    public int Capacity { get; }

    /// <summary>How many slots are free now.</summary>
    public int Free => _slots.CurrentCount;

    /// <summary>Takes a slot if one is free, without waiting.</summary>
    public bool TryTake() => _slots.Wait(0);

    public void Return() => _slots.Release();
}
