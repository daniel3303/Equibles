namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// A module that has work to finish after a CUSIP changes security, and says whether the last batch is
/// behind it. With none registered a conversion waits for nothing.
/// </summary>
public interface ICusipConversionGate
{
    /// <summary>What a new batch still waits for, in words for the log, or null when nothing.</summary>
    Task<string> WaitingFor(CancellationToken cancellationToken);

    /// <summary>
    /// The same for the next pass of an open <see cref="CusipConversionBatch"/>, which does not wait
    /// for the work that batch itself holds back.
    /// </summary>
    Task<string> WaitingFor(Guid ownBatchId, CancellationToken cancellationToken) =>
        WaitingFor(cancellationToken);
}
