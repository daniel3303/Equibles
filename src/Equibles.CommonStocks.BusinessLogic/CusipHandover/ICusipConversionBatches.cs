namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// A module that can bring in the work of many conversions at once, after the last of them, instead
/// of conversion by conversion. With none registered there is no batch, and each conversion is
/// followed on its own.
/// </summary>
public interface ICusipConversionBatches
{
    /// <summary>
    /// The open batch, or null. A pass asks before anything else: a batch that outlived a restart is
    /// finished by the opener its cause names, which announces again each conversion it cannot tell
    /// was announced.
    /// </summary>
    Task<CusipConversionBatch> GetOpen(CancellationToken cancellationToken);

    /// <summary>
    /// Opens a batch in the caller's own transaction, that of its first conversion, so neither is
    /// stored without the other. Returns null when an earlier batch is too recent; the conversion then
    /// goes on without one.
    /// </summary>
    /// <param name="timeLimit">How long it holds without being renewed; seven days from its start at most.</param>
    Task<CusipConversionBatch> Open(
        string cause,
        TimeSpan timeLimit,
        CusipConversionBatchCounts counts,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Gives the batch a new time limit from now after a completed pass. Returns false when it is no
    /// longer open.
    /// </summary>
    Task<bool> Renew(
        Guid batchId,
        TimeSpan timeLimit,
        CusipConversionBatchCounts counts,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Ends the batch and asks for its one replay. Returns false, asking for nothing, when it is no
    /// longer open.
    /// </summary>
    Task<bool> Close(Guid batchId, CancellationToken cancellationToken);
}
