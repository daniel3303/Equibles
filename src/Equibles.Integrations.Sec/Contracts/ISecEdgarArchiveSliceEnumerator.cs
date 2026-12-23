using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec.Contracts;

/// <summary>Archive enumeration in small slices that survive a restart and give way to live work.</summary>
public interface ISecEdgarArchiveSliceEnumerator
{
    /// <summary>
    /// Continues a selection from <paramref name="state"/> until the slice is spent, live work
    /// takes over, or the listing is verified. Every request, retries included, waits behind all
    /// other SEC requests and under the background admission ceiling. A filing that cannot be
    /// stored is recorded as a gap and never holds back a later one.
    /// </summary>
    Task<SecArchiveSliceRun> EnumerateArchiveSlice(
        SecArchiveSelection selection,
        SecArchiveSliceOptions options,
        SecArchiveResumeState state,
        ISecArchiveSliceStorage storage,
        CancellationToken cancellationToken = default
    );
}
