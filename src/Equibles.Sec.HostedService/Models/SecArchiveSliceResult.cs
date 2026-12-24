using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.HostedService.Models;

public sealed record SecArchiveSliceResult(SecArchiveSliceResult.SliceStatus Status)
{
    public enum SliceStatus
    {
        /// <summary>The slice ran and saved what it reached; <see cref="Phase"/> says what is proven.</summary>
        Advanced,

        /// <summary>The selection is not due, or another worker holds it.</summary>
        NotClaimed,

        /// <summary>Live work owns the issuer or kept the slice waiting too long.</summary>
        Yielded,

        /// <summary>
        /// No first fresh pass was reported within the longest pause: the scraper is still in it, or
        /// the host has none and must call <c>ISecArchiveWorkSignal.CompleteInitialFreshPass</c>.
        /// </summary>
        NotInitialized,

        /// <summary>The claim ran out and another worker took the selection over.</summary>
        LeaseLost,

        /// <summary>The slice failed as a whole and is due again after a delay.</summary>
        Failed,
    }

    /// <summary>Null when the slice changed nothing.</summary>
    public SecArchivePhase? Phase { get; init; }
    public DateTime? NextAttemptAt { get; init; }

    /// <summary>Null when the slice sent no SEC request.</summary>
    public SecArchiveSliceRun Enumeration { get; init; }

    /// <summary>Null until the listing is complete and verified.</summary>
    public SecArchiveStorageVerification Storage { get; init; }
    public SecArchiveReplayResult Notifications { get; init; }
}
